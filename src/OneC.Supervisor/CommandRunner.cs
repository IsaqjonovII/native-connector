using System.Text.Json;
using System.Text.Json.Nodes;
using OneC.Ipc;
using OneC.Sync.Abstractions;
using OneC.Sync.Targets.Rust;

namespace OneC.Supervisor;

/// <summary>
/// R9 (PYTHON_TO_RUST_MIGRATION_PLAN): normal writes the cloud stored as commands on the Rust module
/// (RUST_SYNC_CONTRACT §9), pulled — the Supervisor opens nothing inbound (D41) — and run through this
/// Supervisor's own OneC.Host, with exactly the host's write operations: create, update, post, unpost,
/// mark for deletion. The host keeps its own guards (AIBA ownership marker, no exchange mode, D18/D38).
/// One command at a time, oldest first, so a create and the post that follows it run in order.
/// <para>Outcome: a host answer, or an error the caller can act on (validation, refusal, a 1C error that
/// is not retryable), is reported as succeeded / failed with 1C's own message. A v1 command the host
/// certainly never began (<c>Busy</c>) is reported <c>retry</c> with <c>started: false</c>, so the module may
/// queue it again. A transport failure, a timeout, a dead host or a retryable 1C error is NOT reported: it may
/// have landed, so the lease runs out and the module holds the command <c>uncertain</c> until its outcome is
/// reconciled — it is never handed out again blindly (IPC_CONTRACT.md §9).
/// The change itself reaches the cloud through Sync, never from this result.</para>
/// <para>Write v2 (1c-arch WRITE_V2_CONTRACT.md): the lease names this Connector's
/// <see cref="Capabilities"/>, machine and build, so the module hands a v2 step only to a Connector that
/// runs it. A v2 step's EVERY outcome is reported — a retryable one as <c>retry</c> with its layer — so the
/// module can tell a write that never started from one that may have landed; the module, not this
/// Connector, decides whether it runs again. The generic reads (<c>document.get</c>, <c>findByMarker</c>,
/// catalog, chart, tables, test) and <c>metadata.refresh</c> run here too: the module builds documents,
/// the Connector only executes and reads.</para>
/// </summary>
public sealed class CommandRunner(Supervisor sup, RustSyncTarget target, string baseName) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0);
    private Task? _loop;

    /// <summary>What this build runs (WRITE_V2_CONTRACT.md §2). Never announce one that is not implemented.</summary>
    public static readonly IReadOnlyList<string> Capabilities =
        new[] { "write.v2", "body.autofill", "body.fillFromBasis", "body.fillFromBasis.verify", "body.duplicateGuard", "body.duplicateGuard.rows", "body.fitText", "body.strict", "read.v1", "metadata.refresh",
                "document.validate", "metadata.catalogs", "body.createdRefs", "body.createSpec", "body.resolvedRefs",
                AdapterReadCapability, SyncPullCapability, CommandEnvelopeCapability };

    /// <summary>This build answers the cloud's <c>adapter_read</c> (QUERY) as the command <c>adapter.read</c>.</summary>
    public const string AdapterReadCapability = "adapter.read.v1";

    /// <summary>A reply bigger than this would not fit the module's result route (8 MiB wire limit): it is answered as an error instead.</summary>
    public const int AdapterReadMaxBytes = 7 * 1024 * 1024;

    /// <summary>This build reads the typed command envelope (IPC_CONTRACT.md §9, <c>v</c> 1..2) and refuses what it cannot run with a stable code.</summary>
    public const string CommandEnvelopeCapability = "command.v2";

    /// <summary>Where acknowledgements, progress and results go besides the cloud's result route (default: the log).</summary>
    public ICommandEvents Events { get; init; } = new LogCommandEvents();

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>The cloud connection this runner serves; a row naming another <c>oneCId</c> is refused, never run here. Null = not checked.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>Tests only: answers the host call instead of the Supervisor.</summary>
    internal Func<string, JsonObject, int, CancellationToken, Task<IpcResponse>>? HostOverride { get; init; }

    /// <summary>Tests only: takes the report instead of the cloud's result route.</summary>
    internal Func<RustSyncTarget.LeasedCommand, string, JsonNode?, JsonNode?, CancellationToken, Task<TargetResult>>? ReportOverride { get; init; }

    private Task<IpcResponse> HostAsync(string op, JsonObject args, int deadlineMs, CancellationToken ct) =>
        HostOverride is { } h ? h(op, args, deadlineMs, ct) : sup.SendAsync(baseName, op, args, deadlineMs, ct);

    private Task<TargetResult> ReportAsync(RustSyncTarget.LeasedCommand c, string state, JsonNode? result, JsonNode? error, CancellationToken ct) =>
        ReportOverride is { } r ? r(c, state, result, error, ct) : target.ReportCommandAsync(c, state, result, error, ct);

    private Task<TargetResult> ReportAsync(RustSyncTarget.LeasedCommand c, bool succeeded, JsonNode? result, JsonNode? error, CancellationToken ct) =>
        ReportAsync(c, succeeded ? "succeeded" : "failed", result, error, ct);

    /// <summary>Tests only: takes an ack / progress post instead of the cloud's event route.</summary>
    internal Func<RustSyncTarget.LeasedCommand, JsonObject, CancellationToken, Task<TargetResult>>? EventOverride { get; init; }

    private Task<TargetResult> PostEventAsync(RustSyncTarget.LeasedCommand c, JsonObject evt, CancellationToken ct) =>
        EventOverride is { } e ? e(c, evt, ct) : target.PostCommandEventAsync(c, evt, ct);

    /// <summary>Waits between ack tries (a lost answer or a passing outage). Its length + 1 is the number of tries.</summary>
    public IReadOnlyList<TimeSpan> AckBackoff { get; init; } = [TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1500)];

    /// <summary>One ack or progress post may take this long before it counts as lost.</summary>
    public TimeSpan EventTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Progress notes waiting to go up; when full the oldest is dropped (the module keeps only the highest seq anyway).</summary>
    public const int ProgressQueue = 64;

    private readonly object _progressGate = new();
    private System.Threading.Channels.Channel<(RustSyncTarget.LeasedCommand C, JsonObject Event)>? _progress;
    private Task? _progressLoop;
    private long _progressLost;

    /// <summary>Progress notes the cloud did not take: refused, lost, or dropped from a full queue (not told apart).</summary>
    public long ProgressLost => Interlocked.Read(ref _progressLost);

    /// <summary>This Connector build, as the module's health card shows it.</summary>
    public static string AppVersion { get; } =
        (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(CommandRunner).Assembly)
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion?.Split('+')[0]
        ?? "0.0.0";

    /// <summary>
    /// D53: polling is this phase's transport only. The command model (id, payload, state, result,
    /// idempotency, lease, retry) lives on the backend and does not depend on it: a future push channel
    /// calls <see cref="Wake"/> (lease now instead of after the interval) — or hands a leased command to
    /// <see cref="ExecuteAsync"/> — and nothing else changes.
    /// </summary>
    public void Wake() => _wake.Release();

    public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(2);
    public int LeaseSeconds { get; init; } = 300;
    public int DeadlineMs { get; init; } = 240_000;
    public long Ran => Interlocked.Read(ref _ran);
    private long _ran;

    /// <summary>The module asks for a newer Connector than this one (the lease answer's <c>minConnectorVersion</c>).</summary>
    public string? UpdateRequired { get; private set; }

    public RustSyncTarget.ConnectorIdentity Identity { get; init; } = new(Capabilities, Environment.MachineName, AppVersion);

    public void Start() => _loop = Task.Run(() => LoopAsync(_stop.Token));

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var leased = await target.LeaseCommandsAsync(1, LeaseSeconds, ct, Identity);
                CheckVersion(target.MinConnectorVersion);
                foreach (var c in leased) await ExecuteAsync(c, ct);
                if (leased.Count > 0) continue;                                  // more may be waiting
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { Console.Error.WriteLine($"commands: {e.Message}"); }
            try { await _wake.WaitAsync(Every, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private void CheckVersion(string? min)
    {
        string? need = min is not null && Older(AppVersion, min) ? min : null;
        if (need is not null && need != UpdateRequired)
            Console.Error.WriteLine($"commands: the cloud asks for Connector {need} or newer; this is {AppVersion} — update the app");
        UpdateRequired = need;
        // C9: the app shows it (a banner and one notice), once per change — not on every lease.
        if (min is not null) AppSignals.UpdateRequired(need, AppVersion);
    }

    /// <summary><paramref name="have"/> &lt; <paramref name="min"/> by numeric version parts (pre-release tags ignored).</summary>
    public static bool Older(string have, string min) =>
        Version.TryParse(have.Split('-', '+')[0], out var h) && Version.TryParse(min.Split('-', '+')[0], out var m) && h < m;

    /// <summary>The host operation and its arguments for a command; null = not a command this Connector runs.</summary>
    public static (string Op, JsonObject Args)? Map(string kind, JsonObject p)
    {
        JsonObject Args(params string[] keys)
        {
            var a = new JsonObject();
            foreach (var k in keys)
                if (p[k] is { } v) a[k] = v.DeepClone();
            return a;
        }
        JsonObject Renamed(params (string From, string To)[] keys)
        {
            var a = new JsonObject();
            foreach (var (from, to) in keys)
                if (p[from] is { } v) a[to] = v.DeepClone();
            return a;
        }
        return kind switch
        {
            "document.create" => (Ops.Create, Args("docType", "body", "post")),
            // Preflight (capability document.validate): not a mutation — no startBy, never retried as a write.
            "document.validate" => (Ops.Validate, Args("docType", "body")),
            "document.update" => (Ops.Update, Args("docType", "ref", "fields", "post", "autoUnpost", "expected", "expectedVersion")),
            "document.post" => (Ops.Post, Args("docType", "ref")),
            "document.unpost" => (Ops.Unpost, Args("docType", "ref")),
            "document.markDeleted" => (Ops.MarkDeleted, Args("docType", "ref")),
            "catalog.create" => (Ops.CatalogCreate, Args("catalog", "body")),
            "catalog.update" => (Ops.CatalogUpdate, Args("catalog", "ref", "expected", "set")),
            // Write v2 generic reads (capability read.v1): each is an existing host read.
            "document.get" => (Ops.Document, Renamed(("docType", "document"), ("ref", "id"))),
            "document.findByMarker" => (Ops.FindMarker, Args("docType", "marker", "attest", "refsAt")),
            "catalog.get" => (Ops.Catalog, Renamed(("catalog", "catalog"), ("ref", "id"))),
            "catalog.list" => (Ops.Catalog, Args("catalog", "limit", "after")),
            "chart" => (Ops.Chart, Renamed(("name", "chart"))),
            "tables" => (Ops.Tables, new JsonObject()),
            "test" => (Ops.Test, new JsonObject()),
            _ => null
        };
    }

    /// <summary>Repeating later can succeed — not a final answer. Whether it was certainly not started is <see cref="CommandError.FromHost"/>'s <c>started</c>.</summary>
    public static bool Retryable(IpcError e) =>
        e.Retryable || e.HostFatal || e.Layer is Layers.Transport or Layers.Busy or Layers.Timeout or Layers.Cancelled;

    /// <summary>
    /// <see cref="Retryable"/> for an <c>adapter.read</c>: a 1C runtime exception (an unknown field in the filter, a
    /// query 1C refused) is 1C's answer, not a lost one — the old adapter answered it as HTTP 500 at once, and callers
    /// depend on that (the contract-read canary). Retrying it would only fail the same way until the read dies.
    /// </summary>
    public static bool ReadRetryable(IpcError e) => !(e.Layer == Layers.Runtime && !e.HostFatal) && Retryable(e);

    /// <summary>
    /// The error a v2 report carries: the host's error plus <c>started</c>. False only when the host
    /// certainly did not begin the write (its gate, or another write of the same marker, kept it out:
    /// <c>Busy</c>). Every other retryable outcome — a timeout, a pipe that broke, a host that died or
    /// stopped answering — may have left the request inside 1C, so it says <c>true</c> and the module
    /// marks a create <c>uncertain</c> instead of running it again (QA 2026-10-14).
    /// </summary>
    public static JsonNode? V2Error(IpcError e) => CommandError.FromHost(e, true).ToJson();

    /// <summary>
    /// C3: the sync engine's leases, set once the engine runs (null = no engine: writes do not yield anything).
    /// On a FILE base a write holds sync off for its whole length and the quiet window after it — dbeng8 is one
    /// shared file, so a sync page next to a write slows both. Server bases keep their own free session and
    /// never pause sync for a write.
    /// </summary>
    public OneC.Sync.Scheduling.SyncLeases? Leases { get; set; }

    /// <summary>Is the base a file base? Default: the Supervisor's own base list.</summary>
    public Func<string, bool> IsFileBase { get; init; } = name => sup.Bases().Any(b =>
        b.Base.Equals(name, StringComparison.OrdinalIgnoreCase) && b.Kind == "FILE");

    /// <summary>The command kinds that change 1C (C3 yields sync only for these).</summary>
    public static bool IsWrite(string kind) => kind is "document.create" or "document.update" or "document.post"
        or "document.unpost" or "document.markDeleted" or "catalog.create" or "catalog.update";

    /// <summary>
    /// C3: while a write runs on a file base, sync yields (<c>Foreground</c>); when it ends, the quiet window starts
    /// (<c>NoteWrite</c>) — from the write's END, so sync never comes back mid-write. Null when nothing yields. Pure; unit-tested.
    /// </summary>
    public static IDisposable? YieldSync(OneC.Sync.Scheduling.SyncLeases? leases, string kind, string baseName, bool isFile)
    {
        if (leases is null || !isFile || !IsWrite(kind)) return null;
        var fg = leases.Foreground(baseName);
        return new EndScope(() =>
        {
            leases.NoteWrite(baseName);
            fg.Dispose();
        });
    }

    private sealed class EndScope(Action end) : IDisposable
    {
        private Action? _end = end;
        public void Dispose() => Interlocked.Exchange(ref _end, null)?.Invoke();
    }

    /// <summary>
    /// The typed command of a lease row (IPC_CONTRACT.md §9). A command built by hand (no <see cref="RustSyncTarget.LeasedCommand.Row"/>)
    /// is typed from its v1 fields. Pure.
    /// </summary>
    public static CommandParse Envelope(RustSyncTarget.LeasedCommand c)
    {
        var row = c.Row ?? new JsonObject
        {
            ["commandId"] = c.CommandId, ["kind"] = c.Kind, ["partition"] = c.Partition, ["payload"] = c.Payload.DeepClone(),
            ["attempt"] = c.Attempt, ["leaseToken"] = c.LeaseToken
        };
        if (c.Row is null && c.WriteId is not null) row["writeId"] = c.WriteId;
        // The partition a device lease filled in for a row without one.
        if (row["partition"] is null && row["oneCId"] is null && c.Partition.Length > 0) row["partition"] = c.Partition;
        return CommandEnvelope.Parse(row);
    }

    /// <summary>
    /// Whether this Connector may start a typed command now: it is for the native executor over COM, for this connection,
    /// of a kind this build runs, and not past its <c>expiresAt</c>. Null = admitted. Pure; unit-tested.
    /// </summary>
    public static CommandIssue? Admit(CommandEnvelope e, DateTimeOffset now, string? connectionId, string? rowOneCId)
    {
        if (e.Executor != Executor.Native)
            return new(CommandCodes.WrongExecutor, "executor", $"executor '{CommandWire.Name(e.Executor)}' is not this Connector (native)");
        if (e.Method != ConnectionMethod.Com)
            return new(CommandCodes.UnsupportedMethod, "method", $"method '{CommandWire.Name(e.Method)}' is not run by the native Connector (com only)");
        if (e.Version >= CommandWire.CurrentVersion)
        {
            // v2: the row names its connection (Parse requires oneCId) and it must be exactly the one this runner serves —
            // never the connection a wrapper happened to deliver it on.
            if (connectionId is null)
                return new(CommandCodes.WrongConnection, "oneCId", $"the command is for connection {e.ConnectionId}; this runner's connection is unknown, so a v2 command is not run");
            if (!string.Equals(connectionId, e.ConnectionId, StringComparison.Ordinal))
                return new(CommandCodes.WrongConnection, "oneCId", $"the command is for connection {e.ConnectionId}; this runner serves {connectionId}");
        }
        else if (connectionId is not null && rowOneCId is not null && !string.Equals(connectionId, rowOneCId, StringComparison.Ordinal))
            return new(CommandCodes.WrongConnection, "oneCId", $"the command is for connection {rowOneCId}; this runner serves {connectionId}");
        if (e.Kind is not ("metadata.refresh" or AdapterReadKind or SyncPullKind) && Map(e.Kind, e.Payload) is null)
            return new(CommandCodes.CapabilityMissing, "kind", $"this Connector does not run {e.Kind}");
        return e.CheckStart(now);
    }

    /// <summary>
    /// Runs one leased command through the host and reports its outcome — whatever delivered it. The row is typed and
    /// admitted first; a refusal is reported <c>failed</c> with a stable code and <c>started: false</c> (nothing reached 1C).
    /// The report body is unchanged (state, result, error); the typed identity travels on <see cref="Events"/>.
    /// </summary>
    public async Task ExecuteAsync(RustSyncTarget.LeasedCommand c, CancellationToken ct)
    {
        Interlocked.Increment(ref _ran);
        var parsed = Envelope(c);
        string? rowOneCId = c.Row?["oneCId"] is JsonValue ov && ov.TryGetValue(out string? oc) ? oc : null;
        var received = Clock.GetUtcNow();
        if (parsed.Envelope is not { } parsedEnv)
        {
            var id = CommandIdentity.Unparsed(c.CommandId, c.WriteId, c.Partition, c.Kind, c.Attempt);
            await FinishAsync(c, id, null, CommandOutcome.Failed, null, CommandError.Refused(parsed.Issues), ct);
            return;
        }
        var env = parsedEnv with { BaseName = baseName };
        if (Admit(env, received, ConnectionId, rowOneCId) is { } refusal)
        {
            await FinishAsync(c, env.Identity, null, CommandOutcome.Failed, null, CommandError.Refused([refusal]), ct);
            return;
        }
        int timeoutMs = env.Deadline.TimeoutMs ?? DeadlineMs;
        var ack = new CommandAck(env.Identity, received, Identity.Machine, Identity.AppVersion, timeoutMs, env.Deadline.ExpiresAt);
        Events.Ack(ack);
        // A typed (v2) row starts only once the cloud has stored its ack; a v1 row never had an ack route.
        bool forward = env.Version >= CommandWire.CurrentVersion;
        if (forward && await ConfirmStartAsync(c, env, ack, ct) != StartGate.Confirmed) return;
        if (env.Kind == "metadata.refresh")
        {
            await RefreshMetadataAsync(c, env, forward, timeoutMs, ct);
            return;
        }
        if (env.Kind == AdapterReadKind)
        {
            await AdapterReadAsync(c, env, forward, timeoutMs, ct);
            return;
        }
        if (env.Kind == SyncPullKind)
        {
            await SyncPullAsync(c, env, forward, timeoutMs, ct);
            return;
        }
        bool v2 = env.WriteId is not null;
        var call = Map(env.Kind, env.Payload)!.Value;
        // Only the module's proof of a first delivery lets a create skip its full-table marker check on a window miss.
        if (env.FirstAttempt && env.Kind == "document.create") call.Args["firstAttempt"] = true;
        // A live mutation also must not begin while waiting inside the host past its start deadline (that wait is Busy).
        if (env.Mode == ExecutionMode.Live && env.Deadline.ExpiresAt is { } startBy && IsWrite(env.Kind))
            call.Args["startBy"] = startBy.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        // The final admission boundary: the ack round trip took time, so the start deadline is checked once more here.
        if (forward && env.CheckStart(Clock.GetUtcNow()) is { } late)
        {
            await FinishAsync(c, env.Identity, null, CommandOutcome.Failed, null, CommandError.Refused([late]), ct);
            return;
        }
        var started = Clock.GetUtcNow();
        Progress(c, forward, new CommandProgress(env.Identity, 1, started, CommandPhases.Dispatched));
        IpcResponse resp;
        using (YieldSync(Leases, env.Kind, baseName, Leases is not null && IsFileBase(baseName)))
            resp = await HostAsync(call.Op, call.Args, timeoutMs, ct);
        if (!resp.Ok && Retryable(resp.Error!))
        {
            Console.Error.WriteLine($"command {c.CommandId} {c.Kind} attempt {c.Attempt}: {resp.Error!.Layer} {resp.Error.Message} — not final");
            if (!v2)
            {
                // v1: only a PROVEN not-started outcome (Busy: the host's gate kept it out) is reported, as `retry` with
                // `started: false`, so the module may queue it again. Anything else (timeout, broken pipe, host died, a
                // retryable 1C error) may have landed: it is NOT reported, the lease runs out and the module holds the
                // command as `uncertain` for reconciliation — never handed out again blindly.
                if (resp.Error.Layer == Layers.Busy)
                {
                    await FinishAsync(c, env.Identity, started, CommandOutcome.Retry, null, CommandError.FromHost(resp.Error, true), ct);
                    return;
                }
                Events.Result(Result(env.Identity, started, CommandOutcome.Retry, null, CommandError.FromHost(resp.Error, true)));
                return;
            }
            var err = CommandError.FromHost(resp.Error, v2);
            // The module decides: re-queue with a backoff, or `uncertain` for a create that may have landed.
            await FinishAsync(c, env.Identity, started, CommandOutcome.Retry, null, err, ct);
            return;
        }
        await FinishAsync(c, env.Identity, started, resp.Ok ? CommandOutcome.Succeeded : CommandOutcome.Failed, resp.Ok ? resp.Result : null,
                          resp.Ok ? null : CommandError.FromHost(resp.Error!, v2), ct);
    }

    private CommandResult Result(CommandIdentity id, DateTimeOffset? started, CommandOutcome state, JsonNode? result, CommandError? error)
    {
        var finished = Clock.GetUtcNow();
        long ms = started is { } s ? (long)(finished - s).TotalMilliseconds : 0;
        return new CommandResult(id, state, started, finished, ms, result, error);
    }

    /// <summary>Reports the final answer of this attempt on the result route (v1 body) and tells <see cref="Events"/>.</summary>
    private async Task FinishAsync(RustSyncTarget.LeasedCommand c, CommandIdentity id, DateTimeOffset? started, CommandOutcome state, JsonNode? result, CommandError? error, CancellationToken ct)
    {
        var res = Result(id, started, state, result, error);
        Events.Result(res);
        if (state == CommandOutcome.Succeeded && IsWrite(c.Kind)) Written?.Invoke(baseName);
        var (st, body, err) = res.ToReport();
        var r = await ReportAsync(c, st, body, err, ct);
        if (!r.Ok) Console.Error.WriteLine($"command {c.CommandId}: {st} report {r.Outcome} {r.Message}");
    }

    /// <summary>A write landed in 1C: the caller waits for it in AIBA, so its base is synced before routine work.</summary>
    public Action<string>? Written { get; set; }

    /// <summary>What the cloud said to a v2 ack.</summary>
    public enum StartGate
    {
        /// <summary>The ack is stored: the command may start.</summary>
        Confirmed,
        /// <summary>The cloud refused it (another lease, another tenant or base, past the start deadline, …): never start.</summary>
        Refused,
        /// <summary>No answer after every try: never start. The module re-queues an unacknowledged lease when it runs out.</summary>
        Unconfirmed
    }

    /// <summary>
    /// A v2 command starts only after the cloud has STORED its ack (IPC_CONTRACT.md §9): then a lease that runs out with no
    /// ack is proven not started and the module can hand it out again, while an acked one that runs out may be inside 1C.
    /// Bounded: <see cref="AckBackoff"/>.Count + 1 tries, each at most <see cref="EventTimeout"/>, never past the command's
    /// start deadline. A repeated ack after a lost answer is idempotent on the module. Refused or unconfirmed: nothing is
    /// started and nothing is reported — the module owns the command's state.
    /// </summary>
    internal async Task<StartGate> ConfirmStartAsync(RustSyncTarget.LeasedCommand c, CommandEnvelope env, CommandAck ack, CancellationToken ct)
    {
        var evt = ack.ToJson();
        for (int attempt = 0; ; attempt++)
        {
            if (env.CheckStart(Clock.GetUtcNow()) is not null) return StartGate.Refused;
            TargetResult r;
            using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                t.CancelAfter(EventTimeout);
                try { r = await PostEventAsync(c, evt, t.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { r = new TargetResult(Outcome.Transient, null, "timeout"); }
                catch (HttpRequestException e) { r = new TargetResult(Outcome.Transient, null, e.Message); }
            }
            if (r.Ok) return StartGate.Confirmed;
            bool again = r.Outcome is Outcome.Transient or Outcome.RateLimited;
            if (!again)
            {
                Console.Error.WriteLine($"command {c.CommandId} attempt {c.Attempt}: ack refused ({r.Outcome} {r.Message}) — not started");
                return StartGate.Refused;
            }
            if (attempt >= AckBackoff.Count)
            {
                Console.Error.WriteLine($"command {c.CommandId} attempt {c.Attempt}: ack not confirmed ({r.Message}) — not started");
                return StartGate.Unconfirmed;
            }
            var wait = r.RetryAfter is { } ra && ra > AckBackoff[attempt] ? ra : AckBackoff[attempt];
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        }
    }

    /// <summary>
    /// A live note: always to <see cref="Events"/>; for a v2 command whose ack is stored, also up to the cloud — never
    /// waited for. One sender, a bounded queue (oldest dropped when full), one try per note: progress is advisory, the
    /// module keeps the highest seq, and it never counts as a result.
    /// </summary>
    private void Progress(RustSyncTarget.LeasedCommand c, bool forward, CommandProgress p)
    {
        Events.Progress(p);
        if (!forward) return;
        lock (_progressGate)
        {
            if (_progress is null)
            {
                _progress = System.Threading.Channels.Channel.CreateBounded<(RustSyncTarget.LeasedCommand, JsonObject)>(
                    new System.Threading.Channels.BoundedChannelOptions(ProgressQueue)
                    {
                        FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest, SingleReader = true
                    },
                    _ => Interlocked.Increment(ref _progressLost));
                var reader = _progress.Reader;
                _progressLoop = Task.Run(() => SendProgressAsync(reader, _stop.Token));
            }
            if (!_progress.Writer.TryWrite((c, p.ToJson()))) Interlocked.Increment(ref _progressLost);
        }
    }

    private async Task SendProgressAsync(System.Threading.Channels.ChannelReader<(RustSyncTarget.LeasedCommand C, JsonObject Event)> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var (c, evt) in reader.ReadAllAsync(ct))
            {
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(EventTimeout);
                try
                {
                    if (!(await PostEventAsync(c, evt, t.Token)).Ok) Interlocked.Increment(ref _progressLost);
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _progressLost);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Sends what is queued, then stops the progress sender (tests; dispose).</summary>
    internal async Task DrainProgressAsync()
    {
        Task? loop;
        lock (_progressGate)
        {
            _progress?.Writer.TryComplete();
            loop = _progressLoop;
        }
        if (loop is not null) await loop;
    }

    // ---------------- adapter.read (the cloud's adapter_read on a native base) ----------------

    /// <summary>The command kind the module queues for a native base's <c>adapter_read</c>.</summary>
    public const string AdapterReadKind = "adapter.read";

    /// <summary>
    /// The old connector's <c>adapter_read_result</c> shape, so the cloud reads a native base exactly like a relayed one:
    /// <c>{ok:true, status, body}</c> when 1C answered (<c>body.success</c> tells success), <c>{ok:false, error, error_code}</c>
    /// when the request never ran. QUERY runs <see cref="Ops.Query"/>. GET answers the old adapter's routes the backend
    /// uses (NATIVE-GET-PARITY.md) from the host's own reads — <c>catalogs/&lt;N&gt;[/&lt;id&gt;]</c> and
    /// <c>documents/&lt;T&gt;[/&lt;id&gt;]</c> through <see cref="Ops.Catalog"/> / <see cref="Ops.Document"/> (the D33 row
    /// shapes), <c>schema/documents|catalogs/&lt;N&gt;</c> and <c>enums/&lt;N&gt;</c> through <see cref="Ops.AdapterSchema"/>;
    /// see <see cref="ParseAdapterGet"/>. Any other GET is refused with <c>unsupported</c> — never answered with a guess.
    /// </summary>
    private async Task AdapterReadAsync(RustSyncTarget.LeasedCommand c, CommandEnvelope env, bool forward, int timeoutMs, CancellationToken ct)
    {
        var started = Clock.GetUtcNow();
        Progress(c, forward, new CommandProgress(env.Identity, 1, started, CommandPhases.Dispatched));
        string method = (string?)env.Payload["method"] ?? "";
        if (method == "GET")
        {
            var get = ParseAdapterGet(env.Payload);
            if (get.Reply is { } now)
            {
                await FinishAsync(c, env.Identity, started, CommandOutcome.Succeeded, now, null, ct);
                return;
            }
            var got = await HostAsync(get.Op!, get.Args!, timeoutMs, ct);
            if (!got.Ok && ReadRetryable(got.Error!))
            {
                await FinishAsync(c, env.Identity, started, CommandOutcome.Retry, null, CommandError.FromHost(got.Error!, false), ct);
                return;
            }
            await FinishAsync(c, env.Identity, started, CommandOutcome.Succeeded, AdapterGetReply(get, got), null, ct);
            return;
        }
        if (method == VatRegulatedMethod)
        {
            var vat = await HostAsync(Ops.VatRegulated, new JsonObject
            {
                ["org_inn"] = env.Payload["org_inn"]?.DeepClone(),
                ["year"] = env.Payload["year"]?.DeepClone(),
                ["month"] = env.Payload["month"]?.DeepClone(),
            }, timeoutMs, ct);
            if (!vat.Ok && ReadRetryable(vat.Error!))
            {
                await FinishAsync(c, env.Identity, started, CommandOutcome.Retry, null, CommandError.FromHost(vat.Error!, false), ct);
                return;
            }
            await FinishAsync(c, env.Identity, started, CommandOutcome.Succeeded, VatRegulatedReply(vat), null, ct);
            return;
        }
        if (method != "QUERY")
        {
            await FinishAsync(c, env.Identity, started, CommandOutcome.Succeeded,
                AdapterReadRefused($"method {method} is not run by the native Connector (QUERY, GET and {VatRegulatedMethod} only)", "unsupported"), null, ct);
            return;
        }
        var args = new JsonObject { ["query"] = env.Payload["query"]?.DeepClone() };
        if (env.Payload["strict"] is JsonValue sv && sv.TryGetValue(out bool strict)) args["strict"] = strict;
        // refs:"guid" — reference cells as GUIDs (native only; the old adapter ignores it and answers names).
        if (env.Payload["refs"] is JsonValue rv && rv.TryGetValue(out string? refs) && refs == "guid") args["refs"] = refs;
        var resp = await HostAsync(Ops.Query, args, timeoutMs, ct);
        if (!resp.Ok && ReadRetryable(resp.Error!))
        {
            // Nothing changed in 1C (a read): the module queues it again with a backoff, or gives up.
            await FinishAsync(c, env.Identity, started, CommandOutcome.Retry, null, CommandError.FromHost(resp.Error!, false), ct);
            return;
        }
        await FinishAsync(c, env.Identity, started, CommandOutcome.Succeeded, AdapterReadReply(resp), null, ct);
    }

    /// <summary>The <c>adapter_read_result</c> body for a host answer to <see cref="Ops.Query"/>. Pure; unit-tested.</summary>
    public static JsonObject AdapterReadReply(IpcResponse resp)
    {
        if (!resp.Ok)
        {
            var e = resp.Error!;
            return e.Layer == Layers.Validation
                ? AdapterReadRefused(e.Message, "validation")
                : new JsonObject { ["ok"] = true, ["status"] = 500, ["body"] = new JsonObject { ["success"] = false, ["error"] = e.Message } };
        }
        var rows = resp.Result?["rows"]?.DeepClone() ?? new JsonArray();
        return Capped(Answer(200, new JsonObject { ["success"] = true, ["data"] = rows }), "ПЕРВЫЕ / ГДЕ / fewer columns");
    }

    /// <summary>The cloud's <c>adapter_read</c> method for the saved regulated «Расчет НДС» (module <c>vat/regulated</c>).</summary>
    public const string VatRegulatedMethod = "VAT_REGULATED";

    /// <summary>
    /// The old <c>/report-vat</c> answer for a host answer to <see cref="Ops.VatRegulated"/>: <c>200 {success, data}</c>
    /// (a month with no saved report included — <c>data.found:false</c>, not an error), <c>400 {success:false, error}</c>
    /// when 1C or the request refused it. Pure; unit-tested.
    /// </summary>
    public static JsonObject VatRegulatedReply(IpcResponse resp) =>
        resp.Ok
            ? Capped(Answer(200, new JsonObject { ["success"] = true, ["data"] = resp.Result?["data"]?.DeepClone() }), "one month, one organisation")
            : Answer(400, new JsonObject { ["success"] = false, ["error"] = resp.Error!.Message });

    private static JsonObject AdapterReadRefused(string error, string code) =>
        new() { ["ok"] = false, ["status"] = null, ["body"] = null, ["error"] = error, ["error_code"] = code };

    private static JsonObject Answer(int status, JsonObject body) => new() { ["ok"] = true, ["status"] = status, ["body"] = body };

    /// <summary>A reply bigger than <see cref="AdapterReadMaxBytes"/> is refused <c>too_large</c> instead.</summary>
    private static JsonObject Capped(JsonObject reply, string narrow)
    {
        int bytes = System.Text.Encoding.UTF8.GetByteCount(reply.ToJsonString());
        return bytes > AdapterReadMaxBytes
            ? AdapterReadRefused($"the answer is {bytes} bytes, over the {AdapterReadMaxBytes}-byte limit; narrow it ({narrow})", "too_large")
            : reply;
    }

    // ---------------- adapter.read GET: the old adapter's routes over the host's reads ----------------

    /// <summary>
    /// A GET mapped onto one host read: <see cref="Route"/> = catalog | catalogs | document | documents | schema;
    /// <see cref="Name"/> = the catalog / document / enum named in the path. <see cref="Reply"/> set = answered (or
    /// refused) without 1C.
    /// </summary>
    public sealed record AdapterGet(string Route, string Name, string? Op, JsonObject? Args, JsonObject? Reply = null);

    /// <summary>The path roots a native <c>adapter_read</c> GET may name (the module checks the same).</summary>
    public static readonly IReadOnlyList<string> AdapterGetRoots = ["catalogs", "documents", "enums", "schema", "metadata", "calcTypes"];

    /// <summary>The old router's service words (main.os:25578). Checked as a SUBSTRING of this text, as the old
    /// СтрНайти did, so the catalog route takes exactly the filters the old one took.</summary>
    private const string CatalogServiceParams = "limit,offset,fields,post,after,syncOrder,cursorDate,tabular,skipTotal,exchange,hard,bulk,to,from,refs";

    /// <summary>The documents route's own exclusion list (main.os:26101): every other key is a filter.</summary>
    private static readonly HashSet<string> DocumentServiceParams = new(StringComparer.Ordinal)
    {
        "limit", "offset", "fields", "cursorDate", "syncOrder", "after", "tabular", "bulk", "from", "to", "skipTotal", "refs"
    };

    /// <summary>The old single-element "not found" text (main.os:8413).</summary>
    public const string ElementNotFound = "Элемент не найден";

    /// <summary>
    /// The host read for a GET <c>{path, params:[[k,v],…]}</c> (NATIVE-GET-PARITY.md). Params follow the old router:
    /// <c>limit</c> (100) / <c>offset</c> / <c>fields</c> (<c>-</c> = every attribute, no tabular section, as the old
    /// code did) / <c>after</c> / <c>skipTotal</c>, and every other key an equality filter (<c>_ownerInn</c>,
    /// <c>_refs</c>, <c>{"ref":…}</c>, <c>{"enum":…,"in":[…]}</c> are the host's). Documents add <c>from</c>/<c>to</c>,
    /// <c>cursorDate</c>, <c>syncOrder</c>, <c>tabular</c>, <c>refs=objects</c>; a filtered list skips its count
    /// (total_count -1). Pure; unit-tested.
    /// </summary>
    public static AdapterGet ParseAdapterGet(JsonObject payload)
    {
        string path = ((string?)payload["path"] ?? "").Trim();
        var p = new Dictionary<string, string>(StringComparer.Ordinal);
        int q = path.IndexOf('?');
        if (q >= 0)
        {
            foreach (var pair in path[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                p[Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq])] = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            }
            path = path[..q];
        }
        if (payload["params"] is JsonArray list)
            foreach (var kv in list.OfType<JsonArray>().Where(kv => kv.Count == 2 && kv[0] is JsonValue))
                p[kv[0]!.ToString()] = kv[1] switch { null => "", JsonValue v => v.ToString(), var n => n.ToJsonString() };

        AdapterGet Now(JsonObject reply) => new("none", "", null, null, reply);
        var seg = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToList();
        if (seg.Count > 0 && seg[0] == "api") seg.RemoveAt(0);
        if (seg.Count == 0 || !AdapterGetRoots.Contains(seg[0]))
            return Now(AdapterReadRefused($"GET '{path}' is outside {string.Join("|", AdapterGetRoots)}", "validation"));
        if (seg.Any(s => s.Trim() is "." or ".." || s.Contains('/') || s.Contains('\\')))
            return Now(AdapterReadRefused($"GET '{path}' holds a relative or nested segment", "validation"));

        try
        {
            switch (seg[0], seg.Count)
            {
                case ("catalogs", 2):
                {
                    var a = new JsonObject { ["catalog"] = seg[1], ["limit"] = Int(p, "limit", 100), ["offset"] = Int(p, "offset", 0) };
                    Projection(a, p, catalog: true);
                    var filters = new JsonObject();
                    foreach (var (k, v) in p)
                        if (k.Length > 0 && !CatalogServiceParams.Contains(k, StringComparison.Ordinal)) filters[k] = v;
                    if (filters.Count > 0) a["filters"] = filters;
                    if (p.GetValueOrDefault("after") is { Length: > 0 } after) a["after"] = after;
                    a["skipTotal"] = Flag(p, "skipTotal", false);
                    return new("catalogs", seg[1], Ops.Catalog, a);
                }
                case ("catalogs", 3):
                    return Guid.TryParse(seg[2], out _)
                        ? new("catalog", seg[1], Ops.Catalog, new JsonObject { ["catalog"] = seg[1], ["id"] = seg[2], ["tabular"] = false })
                        : Now(Answer(200, new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["error"] = ElementNotFound } }));
                case ("documents", 2):
                {
                    var a = new JsonObject
                    {
                        ["document"] = seg[1], ["limit"] = Int(p, "limit", 100), ["offset"] = Int(p, "offset", 0),
                        ["order"] = p.GetValueOrDefault("syncOrder")?.Trim().ToLowerInvariant() == "asc" ? "asc" : "desc",
                        ["tabular"] = Flag(p, "tabular", true)
                    };
                    Projection(a, p, catalog: false);
                    var filters = new JsonObject();
                    foreach (var (k, v) in p)
                        if (!DocumentServiceParams.Contains(k)) filters[k] = v;
                    if (filters.Count > 0) a["filters"] = filters;
                    if (p.GetValueOrDefault("after") is { Length: > 0 } after) a["after"] = after;
                    // An unreadable date is ignored, as the old ПрочитатьДатуJSON in a Попытка was.
                    foreach (var k in new[] { "cursorDate", "from", "to" })
                        if (p.GetValueOrDefault(k) is { Length: > 0 } d && DateTime.TryParse(d, System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.RoundtripKind, out _))
                            a[k] = d;
                    a["skipTotal"] = Flag(p, "skipTotal", false) || filters.Count > 0;
                    if (p.GetValueOrDefault("refs")?.Trim().ToLowerInvariant() == "objects") a["refs"] = "objects";
                    return new("documents", seg[1], Ops.Document, a);
                }
                case ("documents", 3) when seg[2] != "batch":
                    return Guid.TryParse(seg[2], out _)
                        ? new("document", seg[1], Ops.Document, new JsonObject { ["document"] = seg[1], ["id"] = seg[2] })
                        : Now(Answer(200, new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["error"] = ElementNotFound } }));
                case ("schema", 3) when seg[1] is "documents" or "catalogs":
                    return new("schema", seg[2], Ops.AdapterSchema,
                               new JsonObject { ["kind"] = seg[1] == "documents" ? "document" : "catalog", ["name"] = seg[2] });
                case ("enums", 2):
                    return new("schema", seg[1], Ops.AdapterSchema, new JsonObject { ["kind"] = "enum", ["name"] = seg[1] });
            }
        }
        catch (FormatException e)
        {
            // The old Число("x") threw inside the router's Попытка: a 500.
            return Now(Answer(500, new JsonObject { ["success"] = false, ["error"] = e.Message }));
        }
        return Now(AdapterReadRefused($"GET '{path}' is not answered by the native Connector (it reads catalogs/<N>[/<id>], " +
                                      "documents/<T>[/<id>], schema/documents|catalogs/<N>, enums/<N>)", "unsupported"));
    }

    /// <summary><c>fields</c>: a list → those attributes; <c>-</c> → every attribute, and for a catalog no tabular section
    /// (the old empty list fell through to «all», main.os:7781 / :9493).</summary>
    private static void Projection(JsonObject a, Dictionary<string, string> p, bool catalog)
    {
        string? fields = p.GetValueOrDefault("fields");
        if (fields == "-") { if (catalog) a["tabular"] = false; }
        else if (!string.IsNullOrEmpty(fields)) a["fields"] = new JsonArray(fields.Split(',').Select(f => (JsonNode)f).ToArray());
    }

    private static int Int(Dictionary<string, string> p, string k, int fallback)
    {
        if (p.GetValueOrDefault(k) is not { } s) return fallback;
        return int.TryParse(s.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int n)
            ? n : throw new FormatException($"'{k}' = '{s}' is not a number");
    }

    /// <summary>ПрочитатьБулевоПараметр (main.os:3947): yes-words → true, no-words → false, anything else the default.</summary>
    private static bool Flag(Dictionary<string, string> p, string k, bool fallback) =>
        p.GetValueOrDefault(k)?.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "да" or "истина" => true,
            "0" or "false" or "no" or "нет" or "ложь" => false,
            _ => fallback
        };

    /// <summary>The old route's body for a host answer to <paramref name="g"/> (retryable errors are the caller's). Pure; unit-tested.</summary>
    public static JsonObject AdapterGetReply(AdapterGet g, IpcResponse resp)
    {
        if (!resp.Ok)
        {
            var e = resp.Error!;
            bool missing = e.Kind == ErrorKinds.NotFound;
            bool noMeta = missing && e.NotFoundScope == "metadata";
            string text = string.IsNullOrWhiteSpace(e.Message) ? "1C error without a description" : e.Message;
            switch (g.Route)
            {
                // The single-element routes answered every failure inside data (main.os:8413 / :8304 / :10195).
                case "catalog" or "document":
                    string error = noMeta ? (g.Route == "catalog" ? "Справочник не найден: " : "Документ не найден: ") + g.Name
                                 : missing ? ElementNotFound : text;
                    return Answer(200, new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["error"] = error } });
                case "catalogs":
                    return noMeta
                        ? Answer(404, new JsonObject { ["success"] = false, ["error"] = "Справочник не найден: " + g.Name, ["code"] = "CATALOG_NOT_FOUND" })
                        : Answer(500, new JsonObject { ["success"] = false, ["error"] = text, ["code"] = "CATALOG_READ_FAILED" });
                case "documents" when noMeta:
                    // An unknown document type lists nothing (main.os:9440).
                    return Answer(200, new JsonObject
                    {
                        ["success"] = true, ["data"] = new JsonArray(), ["total_count"] = 0, ["next_cursor_date"] = null, ["next_cursor_skip"] = null
                    });
                default:
                    // An unknown filter key fails 1C's query: the canary (AibaFailCheck) depends on this 500.
                    return Answer(500, new JsonObject { ["success"] = false, ["error"] = text });
            }
        }
        var r = resp.Result as JsonObject ?? new JsonObject();
        JsonNode? Take(string k) => r[k]?.DeepClone();
        var body = g.Route switch
        {
            "catalog" or "document" => new JsonObject { ["success"] = true, ["data"] = Take("row") },
            "catalogs" => new JsonObject { ["success"] = true, ["data"] = Take("rows") ?? new JsonArray(), ["total_count"] = Take("totalCount") },
            "documents" => new JsonObject
            {
                ["success"] = true, ["data"] = Take("rows") ?? new JsonArray(), ["total_count"] = Take("totalCount"),
                ["next_cursor_date"] = Take("nextCursorDate"), ["next_cursor_skip"] = Take("nextCursorSkip")
            },
            _ => new JsonObject { ["success"] = true, ["data"] = Take("data") }
        };
        return Capped(Answer(200, body), "limit / fields / tabular=false");
    }

    // ---------------- sync.pull (AIBA's «Sinxronlash» on a native base) ----------------

    /// <summary>The command kind the module queues for the old relay's <c>pull_now</c> / <c>pull_now_v2</c> / <c>read_table</c>.</summary>
    public const string SyncPullKind = "sync.pull";

    /// <summary>This build runs <see cref="SyncPullKind"/>.</summary>
    public const string SyncPullCapability = "sync.pull.v1";

    public const int SyncPullMaxTables = 50;

    /// <summary>
    /// The sync engine's <see cref="OneC.Sync.Engine.SyncEngineHost.PullAsync"/> for (base, tables, full); null = no engine
    /// runs here (the pull is answered <c>retry</c>).
    /// </summary>
    public Func<string, IReadOnlyList<string>?, bool, CancellationToken, Task<OneC.Sync.Engine.PullResult>>? Pull { get; set; }

    /// <summary>A sync.pull payload: <c>{tables?: [1..50 mirror table names], full?: bool, deadline_ms?: int &gt; 0}</c>.</summary>
    public sealed record SyncPullArgs(IReadOnlyList<string>? Tables, bool Full, int? DeadlineMs);

    /// <summary>The payload, or why it is refused. Pure; unit-tested.</summary>
    public static (SyncPullArgs? Args, string? Error) ParseSyncPull(JsonObject p)
    {
        List<string>? tables = null;
        if (p["tables"] is { } tn)
        {
            if (tn is not JsonArray arr || arr.Count is 0 or > SyncPullMaxTables)
                return (null, $"tables must be a list of 1..{SyncPullMaxTables} table names");
            tables = new List<string>();
            foreach (var n in arr)
            {
                if (n is not JsonValue v || !v.TryGetValue(out string? s) || string.IsNullOrWhiteSpace(s)) return (null, "tables must hold table names (non-empty strings)");
                tables.Add(s);
            }
        }
        bool full = false;
        if (p["full"] is { } fn && (fn is not JsonValue fv || !fv.TryGetValue(out full))) return (null, "full must be true or false");
        int? deadline = null;
        if (p["deadline_ms"] is { } dn)
        {
            if (dn is not JsonValue dv || !dv.TryGetValue(out int ms) || ms <= 0) return (null, "deadline_ms must be a positive integer");
            deadline = ms;
        }
        return (new SyncPullArgs(tables, full, deadline), null);
    }

    /// <summary>
    /// sync.pull — a read (nothing is written to 1C). The base syncs now through its sync engine
    /// (<see cref="OneC.Sync.Engine.SyncEngineHost.PullAsync"/>): named tables (or every table with <c>full</c>) are read
    /// again in full and uploaded through the normal sync target; with neither, the base's normal run is awaited. Never
    /// past <c>deadline_ms</c> (nor the command's own timeout).
    /// <para>Result: <c>{ok:true, tables:{"&lt;table&gt;":{rows:n}}}</c> (rows uploaded; <c>{}</c> and <c>rows:0</c> are
    /// successes). Failed with <c>{ok:false, error}</c> as a whole — no per-table partial result — when the payload is
    /// bad, a table is not synced for this base, 1C does not have or refuses it, the base's sync is paused, or the
    /// deadline passed (error code <c>timeout</c>). <c>retry</c> when the engine or the cloud did not answer (no engine
    /// running, an upload or 1C failure that a later try can get past).</para>
    /// </summary>
    private async Task SyncPullAsync(RustSyncTarget.LeasedCommand c, CommandEnvelope env, bool forward, int timeoutMs, CancellationToken ct)
    {
        var started = Clock.GetUtcNow();
        Progress(c, forward, new CommandProgress(env.Identity, 1, started, CommandPhases.Dispatched));
        Task Failed(string error, string code, string layer) => FinishAsync(c, env.Identity, started, CommandOutcome.Failed,
            new JsonObject { ["ok"] = false, ["error"] = error }, new CommandError(IpcError.Of(layer, error), code), ct);
        Task Retry(string error) => FinishAsync(c, env.Identity, started, CommandOutcome.Retry, null,
            new CommandError(IpcError.Of(Layers.Transport, error, retryable: true)), ct);

        var (args, bad) = ParseSyncPull(env.Payload);
        if (args is null)
        {
            await Failed(bad!, CommandCodes.InvalidPayload, Layers.Validation);
            return;
        }
        if (Pull is not { } pull)
        {
            await Retry("the sync engine is not running on this Connector");
            return;
        }
        int deadlineMs = Math.Min(args.DeadlineMs ?? timeoutMs, timeoutMs);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(deadlineMs), Clock);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        OneC.Sync.Engine.PullResult r;
        try { r = await pull(baseName, args.Tables, args.Full, both.Token); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            await Failed($"sync.pull: the deadline of {deadlineMs} ms passed before the base was synced", "timeout", Layers.Timeout);
            return;
        }
        catch (Exception e)
        {
            await Retry($"sync.pull: {e.Message}");
            return;
        }
        if (r.Error is { } error)
        {
            if (r.Retryable) await Retry(error);
            else await Failed(error, "sync_pull_refused", Layers.Validation);
            return;
        }
        var tables = new JsonObject();
        foreach (var (table, rows) in r.Rows ?? new Dictionary<string, long>()) tables[table] = new JsonObject { ["rows"] = rows };
        await FinishAsync(c, env.Identity, started, CommandOutcome.Succeeded, new JsonObject { ["ok"] = true, ["tables"] = tables }, null, ct);
    }

    // ---------------- metadata.refresh (WRITE_V2_CONTRACT.md §9) ----------------

    internal const string ManifestTable = "Meta1C_Write_Manifest";
    internal const string SchemaTable = "Meta1C_Write_Schema";
    internal const string EnumTable = "Meta1C_Write_Enum";
    internal const string ChartTable = "Meta1C_Write_Chart";
    internal const string CatalogCoreTable = "Meta1C_Write_CatalogCore";

    /// <summary>The old Connector's <c>catalogsCore</c> floor (connector config.ts): small catalogs the cloud reads by id.</summary>
    public static readonly IReadOnlyList<string> CoreCatalogs = ["Организации", "Склады", "Валюты", "ТипыЦенНоменклатуры", "ПрочиеДоходыИРасходы"];

    /// <summary>A core catalog is read up to this many rows, as the old preload did.</summary>
    public const int CoreCatalogMaxRows = 5000;

    /// <summary>
    /// A snapshot of the write metadata as <c>META1C_WRITE_*</c> rows with stable keys, into the command's
    /// partition; after a full snapshot the keys it did not send are deleted, so a removed attribute or enum
    /// member never lingers. Reported succeeded with the counts, or failed / retry like any v2 step.
    /// </summary>
    private async Task RefreshMetadataAsync(RustSyncTarget.LeasedCommand c, CommandEnvelope env, bool forward, int timeoutMs, CancellationToken ct)
    {
        var started = Clock.GetUtcNow();
        int seq = 0;
        Progress(c, forward, new CommandProgress(env.Identity, ++seq, started, CommandPhases.Dispatched));
        Task Fail(IpcError e) => FinishAsync(c, env.Identity, started, Retryable(e) ? CommandOutcome.Retry : CommandOutcome.Failed, null,
                                             CommandError.FromHost(e, true), ct);
        var args = new JsonObject();
        if (env.Payload["docTypes"] is JsonArray d) args["docTypes"] = d.DeepClone();
        if (env.Payload["enums"] is JsonArray e) args["enums"] = e.DeepClone();
        if (env.Payload["catalogs"] is JsonArray cs) args["catalogs"] = cs.DeepClone();
        var resp = await HostAsync(Ops.WriteMetadata, args, timeoutMs, ct);
        if (!resp.Ok)
        {
            await Fail(resp.Error!);
            return;
        }
        var snap = resp.Result!.AsObject();
        var charts = new List<JsonObject>();
        foreach (var chart in (env.Payload["charts"] as JsonArray)?.Select(n => (string)n!) ?? new[] { "Хозрасчетный" })
            for (int offset = 0; ; offset += 1000)
            {
                var page = await HostAsync(Ops.Chart, new JsonObject { ["chart"] = chart, ["limit"] = 1000, ["offset"] = offset }, timeoutMs, ct);
                if (!page.Ok)
                {
                    await Fail(page.Error!);
                    return;
                }
                foreach (var row in (page.Result!["rows"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var r = (JsonObject)row.DeepClone();
                    r["chart"] = chart;
                    charts.Add(r);
                }
                if (page.Result!["hasMore"]?.GetValue<bool>() != true) break;
            }
        // The old Connector's write package carried the small core catalogs too (Meta1C_Write_CatalogCore,
        // connector config.ts catalogsCore): the cloud reads currencies, warehouses, price types and the
        // other-income analytics by id from it. One not in this configuration contributes no rows.
        var catalogs = new List<JsonObject>();
        var catalogsRead = new List<string>();
        foreach (var name in CoreCatalogs)
        {
            var page = await HostAsync(Ops.Catalog, new JsonObject { ["catalog"] = name, ["limit"] = CoreCatalogMaxRows, ["skipTotal"] = true }, timeoutMs, ct);
            if (!page.Ok)
            {
                if (page.Error!.Kind == ErrorKinds.NotFound && page.Error.NotFoundScope == "metadata") continue;
                await Fail(page.Error);
                return;
            }
            catalogsRead.Add(name);
            foreach (var row in (page.Result!["rows"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var r = (JsonObject)row.DeepClone();
                r["catalogName"] = name;
                catalogs.Add(r);
            }
        }
        var tables = MetadataRows(snap, charts, DateTimeOffset.UtcNow, baseName, catalogs);
        var read = ReadNamespaces(snap, charts.Select(r => (string?)r["chart"] ?? "").Concat(
            (env.Payload["charts"] as JsonArray)?.Select(n => (string?)n ?? "") ?? new[] { "Хозрасчетный" }), catalogsRead);
        int sent = 0, deleted = 0, rejected = 0, done = 0;
        Task Transport(string message) => FinishAsync(c, env.Identity, started, CommandOutcome.Retry, null,
                                                      new CommandError(IpcError.Of(Layers.Transport, message)), ct);
        try
        {
            foreach (var (table, rows) in tables)
            {
                Progress(c, forward, new CommandProgress(env.Identity, ++seq, Clock.GetUtcNow(), CommandPhases.Uploading, table, done++, tables.Count));
                // The attempt is part of every batch id: a retried refresh re-sends rows with a new
                // generatedAt, and a reused id with another body is refused (batch_id_reused).
                var up = await target.UploadRowsAsync(new UploadBatch($"meta:{c.CommandId}:{c.Attempt}:{table}", c.Partition, table,
                    rows.Select(r => new SyncRow(r.Key, null, System.Text.Encoding.UTF8.GetBytes(r.Value.ToJsonString()))).ToList()), ct);
                if (!up.Ok)
                {
                    await Transport($"upload {table}: {up.Outcome}");
                    return;
                }
                sent += rows.Count;
                rejected += up.Rejected.Count;
                // Reconcile only what this refresh actually read: the schemas of the documents it asked for,
                // the members of the enums it read, the accounts of the charts it read. Rows of anything else
                // (an earlier partial refresh, another chart, the old Connector's dump) are left alone.
                var live = rows.Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
                var stale = new List<string>();
                await foreach (var s in target.ReadRowsAsync(c.Partition, table, keysOnly: true, ct: ct))
                    if (!live.Contains(s.Key) && InReadScope(s.Key, read)) stale.Add(s.Key);
                if (stale.Count == 0) continue;
                var del = await target.DeleteRowsAsync(new DeleteBatch($"meta-del:{c.CommandId}:{c.Attempt}:{table}", c.Partition, table, stale, "metadata snapshot"), ct);
                if (!del.Ok)
                {
                    await Transport($"reconcile {table}: {del.Outcome}");
                    return;
                }
                deleted += del.Deleted;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A read of the stored keys that failed must still answer: the module re-queues the refresh.
            await Transport(ex.Message);
            return;
        }
        if (rejected > 0)
        {
            // The module refused rows (a partition that takes no reference data, a bad key): the snapshot
            // is incomplete, so it is not a success the module may build documents from.
            await FinishAsync(c, env.Identity, started, CommandOutcome.Failed, null,
                new CommandError(IpcError.Of(Layers.Validation, $"the cloud refused {rejected} of {sent} metadata row(s)"), "rows_rejected"), ct);
            return;
        }
        await FinishAsync(c, env.Identity, started, CommandOutcome.Succeeded, new JsonObject
        {
            ["configurationVersion"] = snap["configurationVersion"]?.DeepClone(),
            ["rows"] = sent, ["deleted"] = deleted, ["missing"] = snap["missing"]?.DeepClone()
        }, null, ct);
    }

    /// <summary>The key prefixes this refresh read: <c>manifest</c>, <c>schema:&lt;Doc&gt;</c>, <c>enum:&lt;Enum&gt;.</c>, <c>chart:&lt;Chart&gt;:</c>, <c>catalog:&lt;Catalog&gt;:</c>.</summary>
    public static HashSet<string> ReadNamespaces(JsonObject snap, IEnumerable<string> charts, IEnumerable<string>? catalogs = null)
    {
        var read = new HashSet<string>(StringComparer.Ordinal) { "manifest" };
        foreach (var c in catalogs ?? []) read.Add($"catalog:{c}:");
        foreach (var d in (snap["documents"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            read.Add("schema:" + (string?)d["name"]);
        foreach (var k in (snap["catalogs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            read.Add("schema:catalog:" + (string?)k["name"]);
        foreach (var e in (snap["enums"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            read.Add($"enum:{(string?)e["enumName"]}.");
        foreach (var m in (snap["missing"] as JsonArray ?? new JsonArray()).Select(n => (string?)n ?? ""))
        {
            if (m.StartsWith("document:", StringComparison.Ordinal)) read.Add("schema:" + m["document:".Length..]);
            else if (m.StartsWith("catalog:", StringComparison.Ordinal)) read.Add("schema:" + m);
            else if (m.StartsWith("enum:", StringComparison.Ordinal)) read.Add($"enum:{m["enum:".Length..]}.");
        }
        foreach (var ch in charts.Where(x => x.Length > 0)) read.Add($"chart:{ch}:");
        return read;
    }

    /// <summary>Was <paramref name="key"/> inside what this refresh read (so its absence means it is gone)? Pure.</summary>
    public static bool InReadScope(string key, HashSet<string> read) =>
        read.Contains(key) || read.Any(p => p.EndsWith('.') || p.EndsWith(':') ? key.StartsWith(p, StringComparison.Ordinal) : false);

    /// <summary>The rows of each metadata table, keyed for reconcile (contract §9). Pure; unit-tested.</summary>
    public static List<(string Table, List<KeyValuePair<string, JsonObject>> Rows)> MetadataRows(
        JsonObject snap, IReadOnlyList<JsonObject> chartRows, DateTimeOffset now, string adapterDbName,
        IReadOnlyList<JsonObject>? catalogRows = null)
    {
        var manifest = new List<KeyValuePair<string, JsonObject>>
        {
            new("manifest", new JsonObject
            {
                ["generatedAt"] = now.ToString("O"), ["adapterDbName"] = adapterDbName,
                ["configurationVersion"] = snap["configurationVersion"]?.DeepClone(), ["configuration"] = snap["configuration"]?.DeepClone(),
                ["source"] = "connector-v2"
            })
        };
        var schemas = new List<KeyValuePair<string, JsonObject>>();
        foreach (var doc in (snap["documents"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            string name = (string)doc["name"]!;
            schemas.Add(new("schema:" + name, new JsonObject
            {
                ["documentName"] = name,
                ["schema"] = new JsonObject
                {
                    ["name"] = name, ["synonym"] = doc["synonym"]?.DeepClone(),
                    ["attributes"] = doc["attributes"]?.DeepClone(), ["tabularSections"] = new JsonArray(
                        (doc["tabularSections"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(t => (JsonNode)new JsonObject
                        {
                            ["name"] = t["name"]?.DeepClone(), ["columns"] = t["columns"]?.DeepClone()
                        }).ToArray())
                }
            }));
        }
        // GPT A: catalog schemas in the same table, keyed apart (`schema:catalog:<name>` — a document name is an
        // identifier, so it never holds a colon). Scoped by base (the partition) and configuration revision (the
        // manifest's configurationVersion of the same refresh). The name is `catalogName` only, never `schema.name`:
        // every document-schema reader (operation_kinds, ved, bank_posting) falls back to `schema.name` when a row
        // has no `documentName`, and would take a catalog for a document.
        foreach (var cat in (snap["catalogs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            string name = (string)cat["name"]!;
            schemas.Add(new("schema:catalog:" + name, new JsonObject
            {
                ["catalogName"] = name,
                ["configurationVersion"] = snap["configurationVersion"]?.DeepClone(),
                ["schema"] = new JsonObject
                {
                    ["synonym"] = cat["synonym"]?.DeepClone(),
                    ["hasCode"] = cat["hasCode"]?.DeepClone(), ["hasOwner"] = cat["hasOwner"]?.DeepClone(),
                    ["attributes"] = cat["attributes"]?.DeepClone(), ["tabularSections"] = cat["tabularSections"]?.DeepClone()
                }
            }));
        }
        var enums = (snap["enums"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(e => new KeyValuePair<string, JsonObject>($"enum:{(string)e["enumName"]!}.{(string)e["name"]!}", new JsonObject
            {
                ["enumName"] = e["enumName"]?.DeepClone(), ["name"] = e["name"]?.DeepClone(),
                ["synonym"] = e["synonym"]?.DeepClone(), ["order"] = e["order"]?.DeepClone()
            })).ToList();
        // A code seen twice keeps the live, postable row: a deletion-marked duplicate must not push out the
        // account the module's reader needs.
        static int Rank(JsonObject r) =>
            (r["ПометкаУдаления"]?.GetValueKind() == System.Text.Json.JsonValueKind.True ? 2 : 0) +
            (r["ЗапретитьИспользоватьВПроводках"]?.GetValueKind() == System.Text.Json.JsonValueKind.True ? 1 : 0);
        var chart = chartRows
            .Where(r => r["Код"] is not null || r["code"] is not null)
            .OrderBy(Rank)
            .Select(r => new KeyValuePair<string, JsonObject>($"chart:{(string?)r["chart"]}:{(string?)(r["Код"] ?? r["code"])}", r))
            .DistinctBy(r => r.Key, StringComparer.Ordinal).ToList();
        var core = (catalogRows ?? [])
            .Where(r => r["id"] is not null && r["catalogName"] is not null)
            .Select(r => new KeyValuePair<string, JsonObject>($"catalog:{(string?)r["catalogName"]}:{(string?)r["id"]}", r))
            .DistinctBy(r => r.Key, StringComparer.Ordinal).ToList();
        return new()
        {
            (ManifestTable, manifest), (SchemaTable, schemas), (EnumTable, enums), (ChartTable, chart), (CatalogCoreTable, core)
        };
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        await DrainProgressAsync();
        _stop.Dispose();
        _wake.Dispose();
    }
}
