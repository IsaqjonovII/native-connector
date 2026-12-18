using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OneC.Sync.Targets.Rust;

namespace OneC.Supervisor;

/// <summary>
/// C2 / B5: the device lease — ONE call for all of this Connector's connections instead of one per linked base every
/// 2 s (a 350-base RDP box sent ~175 lease requests a second). Contract (PLAN-lessons-final.md "Device lease"):
/// <c>POST /api/sync/v1/devices/{deviceId}/lease</c>, header <c>X-Install-Id</c>, body
/// <c>{connections:[oneCId], max, lanes:["write","read"], leaseSeconds, capabilities, device}</c> →
/// <c>{commands:[{oneCId, lane, commandId, kind, partition, payload, attempt, leaseToken, writeId}], pollAfterMs,
/// minConnectorVersion}</c>. The module still checks access per connection, the writer pin and stale leases, and
/// hands out at most one command per (connection, lane). Results go back on the per-connection result route, as today.
/// </summary>
public sealed class DeviceLeaseClient(HttpClient http, IRustCredential credential, string deviceId, string installId,
                                      Func<bool>? sessionAlive = null)
{
    public enum LeaseOutcome { Ok, NotSupported, Auth, Transient }

    public sealed record Leased(string OneCId, string Lane, RustSyncTarget.LeasedCommand Command);

    /// <param name="Refused">Connections the module would not lease for, with its status (403 no access, 404 / 410 gone,
    /// 503 busy): one bad connection never fails the whole device call.</param>
    public sealed record Answer(LeaseOutcome Outcome, IReadOnlyList<Leased> Commands, TimeSpan? PollAfter, string? MinConnectorVersion,
                                string? Message, TimeSpan? RetryAfter = null, IReadOnlyList<(string OneCId, int Status)>? Refused = null,
                                string? ConfigStamp = null);

    public string DeviceId => deviceId;
    public string InstallId => installId;

    /// <summary>M3: this device's doorbell on the same AIBA, as the same user. <c>null</c> without a base address.</summary>
    public Doorbell? CreateDoorbell(Func<IReadOnlyList<string>> connections, Action ring) =>
        http.BaseAddress is { } root ? new Doorbell(root, credential, deviceId, installId, connections, ring) : null;

    /// <param name="health">D55: connections whose base is not healthy here (<c>degraded</c> / <c>unavailable</c>) and why —
    /// sent as <c>health:{oneCId:{state, reason}}</c> so AIBA can show it and refuse a Live write before it starts.</param>
    public async Task<Answer> LeaseAsync(IReadOnlyList<string> connections, int max, int leaseSeconds, RustSyncTarget.ConnectorIdentity identity,
                                         CancellationToken ct, IReadOnlyDictionary<string, BaseHealth>? health = null)
    {
        var request = new JsonObject
        {
            ["connections"] = new JsonArray(connections.Select(c => (JsonNode)c).ToArray()),
            ["max"] = max,
            ["lanes"] = new JsonArray("write", "read"),
            ["leaseSeconds"] = leaseSeconds,
            ["capabilities"] = new JsonArray(identity.Capabilities.Select(c => (JsonNode)c).ToArray()),
            // `instance`: this run of the Connector (Supervisor.Instance) — AIBA stamps it on what it hands out, so a
            // later quiet attestation can be bound to the executor that ran the attempt (an older module ignores it).
            ["device"] = new JsonObject { ["machine"] = identity.Machine, ["appVersion"] = identity.AppVersion, ["installId"] = installId,
                                          ["instance"] = Supervisor.Instance }
        };
        // Always sent when known, empty when every base is healthy: AIBA then tells "healthy" from a Connector
        // too old to say (no field), and clears an earlier `unavailable` as soon as the base answers again.
        if (health is not null)
            request["health"] = new JsonObject(health.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)new JsonObject
            {
                ["state"] = kv.Value.Unavailable ? OneC.Sessions.PoolStates.Unavailable : kv.Value.State,
                ["reason"] = kv.Value.LastError
            })));
        string body = request.ToJsonString();
        for (int attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"api/sync/v1/devices/{Uri.EscapeDataString(deviceId)}/lease")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.Add("X-Install-Id", installId);
            credential.Apply(req, await credential.GetAsync(ct));
            HttpResponseMessage resp;
            try { resp = await http.SendAsync(req, ct); }
            catch (HttpRequestException e) { return Fail(LeaseOutcome.Transient, e.Message); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return Fail(LeaseOutcome.Transient, "timeout"); }
            using (resp)
            {
                string text = await resp.Content.ReadAsStringAsync(ct);
                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    if (attempt == 0 && await credential.RefreshAsync(ct)) continue;
                    // Refused for good only when the session itself is gone (C1: a refresh that AIBA could not
                    // answer keeps the session — that is a transient failure, not "sign in again").
                    return Fail(sessionAlive?.Invoke() == true ? LeaseOutcome.Transient : LeaseOutcome.Auth, "401 " + Short(text));
                }
                if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                    return Fail(LeaseOutcome.NotSupported, $"{(int)resp.StatusCode} {Short(text)}");
                if (!resp.IsSuccessStatusCode)
                    return Fail(LeaseOutcome.Transient, $"{(int)resp.StatusCode} {Short(text)}", resp.Headers.RetryAfter?.Delta);
                JsonNode? json;
                try { json = text.Length == 0 ? null : JsonNode.Parse(text); }
                catch (JsonException) { return Fail(LeaseOutcome.Transient, "not JSON: " + Short(text)); }
                return Parse(json);
            }
        }
    }

    /// <summary>The lease answer. Pure; unit-tested.</summary>
    public static Answer Parse(JsonNode? json)
    {
        var list = new List<Leased>();
        foreach (var c in (json?["commands"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            // Read without trusting the types: one malformed row must not throw away the commands leased with it.
            if (c["oneCId"] is not JsonValue cv || !cv.TryGetValue(out string? conn) || conn is not { Length: > 0 }) continue;
            if (RustSyncTarget.ReadLeased(c, conn) is not { } cmd) continue;
            list.Add(new Leased(conn, c["lane"] is JsonValue lv && lv.TryGetValue(out string? lane) ? lane : "write", cmd));
        }
        TimeSpan? poll = json?["pollAfterMs"] is JsonValue v && v.TryGetValue(out long ms) && ms > 0 ? TimeSpan.FromMilliseconds(ms) : null;
        var refused = (json?["refused"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Where(r => (string?)r["oneCId"] is { Length: > 0 })
            .Select(r => ((string)r["oneCId"]!, (int?)r["status"] ?? 0)).ToList();
        // configStamp: changes when a listed base's table list (or AIBA's defaults) changed — the app then asks for them.
        string? stamp = json?["configStamp"] is JsonValue s && s.TryGetValue(out string? st) && st.Length > 0 ? st : null;
        return new Answer(LeaseOutcome.Ok, list, poll, (string?)json?["minConnectorVersion"], null, Refused: refused, ConfigStamp: stamp);
    }

    private static Answer Fail(LeaseOutcome o, string message, TimeSpan? retryAfter = null) =>
        new(o, Array.Empty<Leased>(), null, null, message, retryAfter);

    private static string Short(string s) => s.Length > 200 ? s[..200] : s;
}

/// <summary>
/// C2: runs this device's commands from <see cref="DeviceLeaseClient"/>. Serial per (connection, lane) — a create and
/// the post after it stay in order, a 240 s write never shares a lane with another — and parallel (bounded) across
/// connections, so one slow base does not hold 349 others. Each command runs through that connection's
/// <see cref="CommandRunner"/> (same mapping, C3 sync yield, reporting). When the module has no device route (404) it
/// falls back to the per-connection runners. A refused session (401 after the refresh, session gone) stops leasing
/// and tells the app (<see cref="AppSignals.SessionEnded"/>); a cloud that does not answer only backs off.
/// </summary>
public sealed class DeviceCommandRunner : IAsyncDisposable
{
    private readonly Supervisor _sup;
    private readonly object _gate = new();
    private DeviceLeaseClient _lease;
    private Func<string, RustSyncTarget> _connection;
    private Dictionary<string, (string BaseName, CommandRunner Runner)> _runners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _tails = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0);
    private SemaphoreSlim _parallel;
    private Task? _loop;
    private Doorbell? _bell;
    private bool _fallback;
    private OneC.Sync.Scheduling.SyncLeases? _leases;

    public DeviceCommandRunner(Supervisor sup, DeviceLeaseClient lease, Func<string, RustSyncTarget> connection,
                               IReadOnlyList<(string BaseName, string OneCId)> connections, int maxParallel = 8)
    {
        _sup = sup;
        _lease = lease;
        _connection = connection;
        _parallel = new SemaphoreSlim(Math.Max(1, maxParallel));
        MaxParallel = Math.Max(1, maxParallel);
        UpdateConnections(connections);
    }

    public int MaxParallel { get; }
    public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>The idle poll while the doorbell is connected (AIBA reads a Connector as online for 30 s after a lease).</summary>
    public TimeSpan IdleWithDoorbell { get; init; } = TimeSpan.FromSeconds(10);
    public int LeaseSeconds { get; init; } = 300;
    /// <summary>At most this many commands per lease call (the module also caps one per (connection, lane)).</summary>
    public int MaxPerLease { get; init; } = 64;
    public RustSyncTarget.ConnectorIdentity Identity { get; init; } = new(CommandRunner.Capabilities, Environment.MachineName, CommandRunner.AppVersion);

    /// <summary>Tests only: runs one command instead of the connection's <see cref="CommandRunner.ExecuteAsync"/>.</summary>
    public Func<string, RustSyncTarget.LeasedCommand, CancellationToken, Task>? ExecuteOverride { get; init; }

    /// <summary>"leasing", "fallback" (per-connection runners), "stopped: …".</summary>
    public string State { get; private set; } = "idle";

    public string? UpdateRequired { get; private set; }

    /// <summary>C3: the sync engine's leases, forwarded to every connection's runner.</summary>
    public OneC.Sync.Scheduling.SyncLeases? Leases
    {
        get => _leases;
        set
        {
            lock (_gate)
            {
                _leases = value;
                foreach (var r in _runners.Values) r.Runner.Leases = value;
            }
        }
    }

    private Action<string>? _written;

    /// <summary>A write landed in a base (its name): forwarded to every connection's runner.</summary>
    public Action<string>? Written
    {
        get => _written;
        set
        {
            lock (_gate)
            {
                _written = value;
                foreach (var r in _runners.Values) r.Runner.Written = value;
            }
        }
    }

    private Func<string, IReadOnlyList<string>?, bool, CancellationToken, Task<OneC.Sync.Engine.PullResult>>? _pull;

    /// <summary>sync.pull: the sync engine's pull, forwarded to every connection's runner.</summary>
    public Func<string, IReadOnlyList<string>?, bool, CancellationToken, Task<OneC.Sync.Engine.PullResult>>? Pull
    {
        get => _pull;
        set
        {
            lock (_gate)
            {
                _pull = value;
                foreach (var r in _runners.Values) r.Runner.Pull = value;
            }
        }
    }

    /// <summary>The (base, connection) pairs this device serves.</summary>
    public IReadOnlyList<string> Connections { get { lock (_gate) return _runners.Keys.ToList(); } }

    /// <summary>
    /// A reload changed the linked bases (and, after a new sign-in, the client and target): new connections get a
    /// runner, removed ones lose theirs (a command already running finishes). The lease loop itself keeps running.
    /// </summary>
    public void UpdateConnections(IReadOnlyList<(string BaseName, string OneCId)> connections, DeviceLeaseClient? lease = null,
                                  Func<string, RustSyncTarget>? connection = null)
    {
        List<CommandRunner> gone, started = new();
        bool newLease = lease is not null && !ReferenceEquals(lease, _lease);
        List<string> before;
        lock (_gate) before = _runners.Keys.Order(StringComparer.Ordinal).ToList();
        lock (_gate)
        {
            bool rebuildAll = connection is not null;
            if (lease is not null) _lease = lease;
            if (connection is not null) _connection = connection;
            var next = new Dictionary<string, (string, CommandRunner)>(StringComparer.Ordinal);
            foreach (var (name, id) in connections.DistinctBy(c => c.OneCId))
            {
                if (!rebuildAll && _runners.TryGetValue(id, out var have) && have.BaseName == name) { next[id] = have; continue; }
                var r = new CommandRunner(_sup, _connection(id), name)
                {
                    Leases = _leases, Every = Every, LeaseSeconds = LeaseSeconds, Identity = Identity, ConnectionId = id,
                    Written = _written, Pull = _pull
                };
                next[id] = (name, r);
                if (_fallback) started.Add(r);
            }
            gone = _runners.Where(kv => !next.TryGetValue(kv.Key, out var n) || !ReferenceEquals(n.Item2, kv.Value.Runner))
                           .Select(kv => kv.Value.Runner).ToList();
            _runners = next;
        }
        foreach (var r in started) r.Start();
        foreach (var r in gone) _ = r.DisposeAsync().AsTask();
        if (_loop is not null)
        {
            // A new sign-in: the old doorbell rings as the old session. Otherwise a changed set only re-dials.
            if (newLease) RestartDoorbell();
            else if (!before.SequenceEqual(Connections.Order(StringComparer.Ordinal))) _bell?.Reconnect();
        }
        Wake();
    }

    public void Start()
    {
        State = "leasing";
        _loop = Task.Run(() => LoopAsync(_stop.Token));
        RestartDoorbell();
    }

    /// <summary>M3: "connected", "connecting", "not offered", "stopped" (<see cref="Doorbell.State"/>), or "off".</summary>
    public string DoorbellState => _bell?.State ?? "off";

    /// <summary>Tests only: no doorbell even when the lease client could dial one.</summary>
    public bool NoDoorbell { get; init; }

    private void RestartDoorbell()
    {
        if (NoDoorbell) return;
        var old = _bell;
        DeviceLeaseClient lease;
        lock (_gate) lease = _lease;
        _bell = lease.CreateDoorbell(() => Connections, Wake);
        _bell?.Start();
        if (old is not null) _ = old.DisposeAsync().AsTask();
    }

    /// <summary>Lease now instead of after the poll interval (a finished command, a new connection, a push).</summary>
    public void Wake()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (ObjectDisposedException) { }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        TimeSpan backoff = TimeSpan.Zero;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait = Every;
            try
            {
                List<(string Id, string BaseName)> served;
                DeviceLeaseClient lease;
                lock (_gate) { served = _runners.Select(kv => (kv.Key, kv.Value.BaseName)).ToList(); lease = _lease; }
                // D55: a base that takes no work now (host down, breaker open, calls hanging inside 1C) is not leased
                // for: its commands stay queued in AIBA instead of each waiting out its deadline here. AIBA is told why.
                var health = new Dictionary<string, BaseHealth>(StringComparer.Ordinal);
                foreach (var (id, name) in served)
                    if (HealthOf(name) is { } h && (h.Unavailable || h.State != OneC.Sessions.PoolStates.Healthy)) health[id] = h;
                var ids = served.Where(s => !(health.TryGetValue(s.Id, out var h) && h.Unavailable)).Select(s => s.Id).ToList();
                // Every base down still asks (with no connections): it is the only way AIBA hears "base unresponsive"
                // instead of reading a silent computer as offline.
                if (ids.Count > 0 || health.Count > 0)
                {
                    var a = await lease.LeaseAsync(ids, Math.Clamp(ids.Count * 2, 1, MaxPerLease), LeaseSeconds, Identity, ct, health);
                    switch (a.Outcome)
                    {
                        case DeviceLeaseClient.LeaseOutcome.NotSupported:
                            Console.Error.WriteLine($"commands: no device lease on this module ({a.Message}) — one lease per connection instead");
                            StartFallback();
                            return;
                        case DeviceLeaseClient.LeaseOutcome.Auth:
                            State = "stopped: AIBA ended the session — sign in again";
                            Console.Error.WriteLine("commands: " + State);
                            AppSignals.SessionEnded();
                            return;
                        case DeviceLeaseClient.LeaseOutcome.Transient:
                            backoff = Backoff(backoff);
                            wait = a.RetryAfter is { } ra && ra > backoff ? ra : backoff;
                            Console.Error.WriteLine($"commands: device lease {a.Message} — again in {wait.TotalSeconds:0} s");
                            break;
                        default:
                            backoff = TimeSpan.Zero;
                            CheckVersion(a.MinConnectorVersion);
                            if (a.ConfigStamp is { } cs) AppSignals.ConfigStamp(cs);
                            DropRefused(a.Refused);
                            foreach (var l in a.Commands) Dispatch(l, ct);
                            wait = a.PollAfter ?? Every;
                            // The doorbell wakes this loop the moment AIBA queues work, so an idle poll is only the
                            // presence stamp ("online" = leased within 30 s): every 10 s, not every 2 s.
                            if (a.Commands.Count == 0 && DoorbellState == "connected" && wait < IdleWithDoorbell) wait = IdleWithDoorbell;
                            break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                backoff = Backoff(backoff);
                wait = backoff;
                Console.Error.WriteLine($"commands: {e.Message}");
            }
            try { await _wake.WaitAsync(wait, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// Connections the module refused for good (403 no access, 404 / 410 deleted) leave the lease until the next reload
    /// (the app's links decide again then); a busy one (503) stays. The device and the other connections go on.
    /// </summary>
    private void DropRefused(IReadOnlyList<(string OneCId, int Status)>? refused)
    {
        if (refused is not { Count: > 0 }) return;
        var gone = new List<CommandRunner>();
        lock (_gate)
            foreach (var (id, status) in refused.Where(r => r.Status is 403 or 404 or 410))
                if (_runners.Remove(id, out var r))
                {
                    gone.Add(r.Runner);
                    Console.Error.WriteLine($"commands: {r.BaseName} ({id}) refused by AIBA ({status}) — no longer leased");
                }
        foreach (var r in gone) _ = r.DisposeAsync().AsTask();
    }

    /// <summary>A served base's health; null for one no host here serves (leased as before — nothing to say about it).</summary>
    private BaseHealth? HealthOf(string baseName)
    {
        if (HealthOverride is { } fake) return fake(baseName);
        return _sup.Serves(baseName) ? _sup.BaseHealth(baseName) : null;
    }

    /// <summary>Tests only: a base's health instead of the supervisor's.</summary>
    public Func<string, BaseHealth?>? HealthOverride { get; init; }

    /// <summary>2 s, 4 s … 60 s. Pure.</summary>
    public static TimeSpan Backoff(TimeSpan last) =>
        last <= TimeSpan.Zero ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(Math.Min(60, last.TotalSeconds * 2));

    private void CheckVersion(string? min)
    {
        string? need = min is not null && CommandRunner.Older(CommandRunner.AppVersion, min) ? min : null;
        UpdateRequired = need;
        if (min is not null) AppSignals.UpdateRequired(need, CommandRunner.AppVersion);
    }

    /// <summary>Queues a command behind the one before it in the same (connection, lane); across lanes and connections they run in parallel.</summary>
    private void Dispatch(DeviceLeaseClient.Leased l, CancellationToken ct)
    {
        string key = l.OneCId + "|" + l.Lane;
        lock (_gate)
        {
            var before = _tails.GetValueOrDefault(key) ?? Task.CompletedTask;
            var mine = RunAfterAsync(before, l, ct);
            _tails[key] = mine;
            _ = mine.ContinueWith(_ =>
            {
                lock (_gate) if (_tails.TryGetValue(key, out var t) && t == mine) _tails.Remove(key);
                Wake();                                          // the lane is free: its next command can come now
            }, TaskScheduler.Default);
        }
    }

    private async Task RunAfterAsync(Task before, DeviceLeaseClient.Leased l, CancellationToken ct)
    {
        try { await before; } catch { }
        await _parallel.WaitAsync(ct);
        try
        {
            if (ExecuteOverride is { } run) { await run(l.OneCId, l.Command, ct); return; }
            CommandRunner? runner;
            lock (_gate) runner = _runners.GetValueOrDefault(l.OneCId).Runner;
            // A connection unlinked meanwhile: not run here (nothing started); its lease runs out and the module decides.
            if (runner is null) { Console.Error.WriteLine($"command {l.Command.CommandId}: connection {l.OneCId} is no longer served here"); return; }
            await runner.ExecuteAsync(l.Command, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { Console.Error.WriteLine($"command {l.Command.CommandId} {l.Command.Kind}: {e.Message}"); }
        finally { _parallel.Release(); }
    }

    /// <summary>The module has no device route: every connection leases on its own, as before.</summary>
    private void StartFallback()
    {
        List<CommandRunner> runners;
        lock (_gate)
        {
            _fallback = true;
            runners = _runners.Values.Select(r => r.Runner).ToList();
        }
        State = "fallback";
        foreach (var r in runners) r.Start();
    }

    /// <summary>Commands this device ran or is running (tests, status).</summary>
    public int InFlight { get { lock (_gate) return _tails.Count; } }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_bell is not null) await _bell.DisposeAsync();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        Task[] tails;
        lock (_gate) tails = _tails.Values.ToArray();
        try { await Task.WhenAll(tails); } catch { }
        List<CommandRunner> runners;
        lock (_gate) runners = _runners.Values.Select(r => r.Runner).ToList();
        foreach (var r in runners) await r.DisposeAsync();
        _stop.Dispose();
        _wake.Dispose();
    }
}
