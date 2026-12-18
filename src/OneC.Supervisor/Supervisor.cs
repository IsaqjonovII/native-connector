using OneC.Ipc;
using System.Text.Json.Nodes;
using OneC.Interop;
using OneC.Sessions;

namespace OneC.Supervisor;

public sealed record SupervisorOptions
{
    public required string HostExe { get; init; }
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MonitorInterval { get; init; } = TimeSpan.FromSeconds(5);
    public int HostIdleTimeoutSeconds { get; init; } = 300;
    public int HostMaxWorkingSetMb { get; init; } = 1200;

    /// <summary>Per-host session budget; the host's in-flight request limit is 4× this.</summary>
    public int HostGlobalMaxSessions { get; init; } = 8;

    /// <summary>
    /// Recycle a host that holds no sessions yet still has a working set above this
    /// (DECISIONS D24): churn leaves native memory in comcntr that only ending the process
    /// returns. 400 MB sits well above a fresh host (~35 MB) and the residue after a single
    /// session cycle (~75–100 MB), and below what a churned file base retains (385–540 MB).
    /// Zero disables it.
    /// </summary>
    public int RecycleIdleAboveMb { get; init; } = 400;

    /// <summary>Restart backoff after a crash: 1 s, 2 s, 4 s … capped.</summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>D4: at most one host-fatal recycle per host in this window.</summary>
    public TimeSpan HostFatalRecycleWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>D4: how long a host-fatal host may drain its in-flight requests before it is recycled anyway.</summary>
    public TimeSpan HostFatalDrainTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// D55: a base whose pool is unavailable because calls hang inside 1C for this long is isolated — the other
    /// bases of its host move to a fresh process, the base gets a host of its own, and the old process (which alone
    /// can end the hung calls) is stopped once its in-flight requests finish. Zero disables it.
    /// </summary>
    public TimeSpan HungIsolateAfter { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>D55: at most this many isolations per base per hour; past it the base stays unavailable (bounded recovery).</summary>
    public int MaxIsolationsPerHour { get; init; } = 3;

    /// <summary>
    /// D55: a base unavailable because one Connect has run this long while it has no working session is isolated like a
    /// hung one. Long on purpose: eco's cold Connect took 287 s on a busy disk, and isolating starts it again from zero.
    /// Zero disables it.
    /// </summary>
    public TimeSpan StuckConnectIsolateAfter { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// D55: how long a retired host may finish the requests it still runs before it is stopped anyway. Longer than any
    /// request's deadline (a write on a slow file base takes minutes), so in practice it stops when they have answered.
    /// A request cut at the cap answers Transport: its v2 report says <c>started: true</c> and the module holds a create
    /// <c>uncertain</c> until reconciled — never a failure.
    /// </summary>
    public TimeSpan RetiredDrainTimeout { get; init; } = TimeSpan.FromMinutes(15);
}

public sealed record HostEvent(DateTime Utc, string Key, string What);

/// <summary>
/// D7: one base's health as the supervisor sees it (for the engine's status, A7). <see cref="HostReady"/>: the host
/// that serves the base is up and not draining. <see cref="ConnectFailuresInARow"/> / <see cref="BreakerOpen"/>: the
/// base's session pool in that host (the breaker opens at <see cref="BasePool.BreakerThreshold"/> failures).
/// <see cref="LastError"/>: why it is not healthy, or null.
/// </summary>
public sealed record BaseHealth(bool HostReady, int ConnectFailuresInARow, bool BreakerOpen, string? LastError,
                                string State = PoolStates.Healthy, int Hung = 0, long? ConnectingMs = null)
{
    /// <summary>
    /// D55: the base takes no work now — its host is down or draining, the connect breaker is open, or calls hang
    /// inside 1C. Its commands stay queued in the cloud instead of being leased and burned.
    /// </summary>
    public bool Unavailable => !HostReady || BreakerOpen || State == PoolStates.Unavailable;
}

/// <summary>
/// Owns one OneC.Host process per host key from <see cref="HostPlan"/>, keeps them alive,
/// and recycles them. Never loads comcntr itself (DECISIONS D02): it only reads the disk to
/// find installs and talks to its children over pipes.
/// </summary>
public sealed class Supervisor : IDisposable
{
    private readonly SupervisorOptions _opt;
    private readonly Dictionary<string, HostProcess> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _restarts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _nextStartUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<HostEvent> _events = new();
    private readonly object _lock = new();
    private readonly Dictionary<string, (HostProcess Host, DateTime CapUtc)> _draining = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (HostProcess Host, DateTime Utc, JsonObject Stats)> _stats = new(StringComparer.OrdinalIgnoreCase);
    private readonly HostFatalPolicy _fatal;
    private Timer? _monitor;
    private bool _disposed;

    public IReadOnlyList<(OneCBase Base, string Reason)> Unplaceable { get; private set; } = Array.Empty<(OneCBase, string)>();

    public Supervisor(SupervisorOptions opt)
    {
        if (!File.Exists(opt.HostExe)) throw new FileNotFoundException("OneC.Host.exe not found", opt.HostExe);
        _opt = opt;
        _fatal = new HostFatalPolicy(opt.HostFatalRecycleWindow);
    }

    public IReadOnlyList<HostEvent> Events { get { lock (_lock) return _events.ToList(); } }
    public IReadOnlyCollection<HostProcess> Hosts { get { lock (_lock) return _hosts.Values.ToList(); } }
    public int Restarts(string key) { lock (_lock) return _restarts.GetValueOrDefault(key); }

    /// <summary>Plans, starts every host, waits for each to report ready.</summary>
    public void Start(IEnumerable<OneCBase> bases, IReadOnlyList<PlatformInstall>? installs = null)
    {
        var (plan, bad) = HostPlan.Build(bases, installs ?? PlatformCatalog.Discover());
        Unplaceable = bad;
        foreach (var a in plan) StartHost(a);
        _monitor = new Timer(_ => Tick(), null, _opt.MonitorInterval, _opt.MonitorInterval);
    }

    /// <summary>Whether a host here serves the base (placed and not dropped).</summary>
    public bool Serves(string baseName)
    {
        lock (_lock)
            return _hosts.Values.Any(h => h.Assignment.Bases.Any(b => b.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase)));
    }

    public HostProcess HostFor(string baseName)
    {
        lock (_lock)
            return _hosts.Values.FirstOrDefault(h =>
                       h.Assignment.Bases.Any(b => b.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase)))
                   ?? throw new KeyNotFoundException($"no host serves base '{baseName}'");
    }

    /// <summary>Routes a request to the host that serves the base.</summary>
    public Task<IpcResponse> SendAsync(string baseName, string op, JsonObject? args = null,
                                       int? deadlineMs = null, CancellationToken ct = default)
    {
        HostProcess h;
        try { h = HostFor(baseName); }
        catch (KeyNotFoundException e)
        {
            return Task.FromResult(IpcResponse.Failure(0, IpcError.Of(Layers.Host, e.Message, kind: ErrorKinds.NotFound), 0));
        }
        // Counted before the search too (GPT review 2026-12-03): a retired process that still held the base when the
        // search began may have committed during it, even if it exited by the time the answer came.
        int othersBefore = op == Ops.FindMarker ? OtherProcesses(baseName) : 0;
        var sent = WatchHostFatal(h, h.SendAsync(op, baseName, args, deadlineMs, ct));
        return op == Ops.FindMarker ? WithOtherProcesses(baseName, othersBefore, sent) : sent;
    }

    /// <summary>
    /// This Connector's run (a new value each start): bound to every ack and to every quiet attestation, so AIBA can
    /// tell "the same executor says nothing of the base runs" from "a restarted one says so" (GPT review 2026-12-03, P1).
    /// </summary>
    public static string Instance { get; } = $"{Environment.ProcessId}-{Guid.NewGuid():N}";

    /// <summary>Retired processes of this Connector that served the base and still run.</summary>
    private int OtherProcesses(string baseName)
    {
        lock (_lock)
            return _retired.Count(x => x.Host.State is not (HostState.Exited or HostState.Failed) &&
                                       x.Host.Assignment.Bases.Any(b => b.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Host processes on this machine that this Connector does not run: left over by an earlier run of it (a crash
    /// leaves its hosts behind, maybe inside a COM call), or another Windows user's Connector. Counted by the host
    /// executable's name; any of them may hold an old write's call, so a restarted executor's quiet needs 0 here.
    /// </summary>
    private int ForeignHosts()
    {
        HashSet<int> mine;
        lock (_lock)
            mine = _hosts.Values.Concat(_retired.Select(x => x.Host)).Select(x => x.Pid).OfType<int>().ToHashSet();
        string name = Path.GetFileNameWithoutExtension(_opt.HostExe);
        int n = 0;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
            using (p)
                if (!mine.Contains(p.Id)) n++;
        return n;
    }

    /// <summary>
    /// A marker search that found nothing says whether the write's own call could still land somewhere (D55,
    /// resolve_not_landed): the serving host counted its hung calls; this adds the retired processes that served the
    /// base and still run — one of them may hold the call. <c>quiet.otherProcesses = 0</c> and <c>quiet.hung = 0</c>:
    /// no call of the base is inside 1C anywhere on this Connector.
    /// </summary>
    private async Task<IpcResponse> WithOtherProcesses(string baseName, int othersBefore, Task<IpcResponse> sent)
    {
        var r = await sent.ConfigureAwait(false);
        if (r.Ok && r.Result is JsonObject o && o["quiet"] is JsonObject quiet)
        {
            quiet["otherProcesses"] = Math.Max(othersBefore, OtherProcesses(baseName));
            quiet["foreignHosts"] = ForeignHosts();
            quiet["executorInstance"] = Instance;
        }
        return r;
    }

    /// <summary>D4: a host-fatal answer (the process's COM connector is dead, TYPE_E_CANTLOADLIBRARY) recycles the host.</summary>
    private async Task<IpcResponse> WatchHostFatal(HostProcess h, Task<IpcResponse> send)
    {
        var r = await send.ConfigureAwait(false);
        if (r.Error is { HostFatal: true } e) NoteHostFatal(h, e.Message);
        return r;
    }

    /// <summary>
    /// D4: the host said its COM connector is dead — it heals only in a new process. Drain it (new requests
    /// get Busy, the in-flight ones finish or <see cref="SupervisorOptions.HostFatalDrainTimeout"/> passes),
    /// then recycle it through the restart backoff — at most once per host per
    /// <see cref="SupervisorOptions.HostFatalRecycleWindow"/>. True when a drain started.
    /// </summary>
    internal bool NoteHostFatal(HostProcess h, string why)
    {
        if (_disposed || h.Draining) return false;
        if (!_fatal.TryTake(h.Key, DateTime.UtcNow))
        {
            if (_fatal.Suppressed(h.Key) == 1)
                Log(h.Key, $"host-fatal again within {_opt.HostFatalRecycleWindow.TotalMinutes:F0} min of the last recycle: not recycling ({why})");
            return false;
        }
        if (!h.BeginDrain(why)) return false;
        lock (_lock) _draining[h.Key] = (h, DateTime.UtcNow + _opt.HostFatalDrainTimeout);
        Log(h.Key, $"host-fatal: draining {h.InFlight} in-flight request(s), then recycling ({why})");
        ThreadPool.QueueUserWorkItem(_ => Tick());
        return true;
    }

    /// <summary>
    /// D7: the health of one base for the engine's status (A7). Cheap: the host's pool numbers come from one
    /// <c>stats</c> call per host, cached 10 s.
    /// </summary>
    public BaseHealth BaseHealth(string baseName)
    {
        HostProcess? h;
        lock (_lock)
            h = _hosts.Values.FirstOrDefault(x => x.Assignment.Bases.Any(b => b.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase)));
        if (h is null)
        {
            string? why = Unplaceable.FirstOrDefault(u => u.Base.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase)).Reason;
            return new BaseHealth(false, 0, false, why ?? $"no host serves base '{baseName}'");
        }
        if (h.Draining) return new BaseHealth(false, 0, false, $"host {h.Key} is restarting after a fatal COM error: {h.DrainReason}");
        if (h.State != HostState.Ready)
            return new BaseHealth(false, 0, false, $"host {h.Key} is {h.State}" + (h.LastError is { Length: > 0 } le ? $": {le}" : ""));
        return FromStats(StatsOf(h), baseName);
    }

    /// <summary>A ready host's numbers for one base: its pool entry in the host's <c>stats</c> (none yet = never rented = healthy).</summary>
    internal static BaseHealth FromStats(JsonObject? stats, string baseName)
    {
        if (stats?["pools"] is not JsonArray pools) return new BaseHealth(true, 0, false, null);
        var pool = pools.OfType<JsonObject>().FirstOrDefault(p =>
            string.Equals(p["baseName"]?.GetValue<string>(), baseName, StringComparison.OrdinalIgnoreCase));
        if (pool is null) return new BaseHealth(true, 0, false, null);
        int failures = pool["connectFailuresInARow"] is JsonValue fv && fv.TryGetValue(out int f) ? f : 0;
        // lastConnectError / breakerOpen are read when the host sends them (request to the pool owner); until
        // then the breaker is taken as open from the count, as BasePool opens it.
        bool breaker = pool["breakerOpen"] is JsonValue bv && bv.TryGetValue(out bool bo) ? bo : failures >= BasePool.BreakerThreshold;
        string? error = pool["lastConnectError"] is JsonValue ev && ev.TryGetValue(out string? es) && es.Length > 0 ? es
                      : failures > 0 ? $"{failures} connect failure(s) in a row" : null;
        // D55: hosts that send the pool's own state; an older host's numbers read as before.
        string state = pool["state"] is JsonValue sv && sv.TryGetValue(out string? st) && st is { Length: > 0 } ? st
                     : breaker ? PoolStates.Unavailable : failures > 0 ? PoolStates.Degraded : PoolStates.Healthy;
        if (pool["stateReason"] is JsonValue rv && rv.TryGetValue(out string? reason) && reason is { Length: > 0 }) error = reason;
        int hung = pool["hung"] is JsonValue hv && hv.TryGetValue(out int hn) ? hn : 0;
        long? connecting = pool["connectingMs"] is JsonValue cv && cv.TryGetValue(out long cms) ? cms : null;
        return new BaseHealth(true, failures, breaker, error, state, hung, connecting);
    }

    private JsonObject? StatsOf(HostProcess h)
    {
        lock (_lock)
            if (_stats.TryGetValue(h.Key, out var c) && ReferenceEquals(c.Host, h) && DateTime.UtcNow - c.Utc < TimeSpan.FromSeconds(10))
                return c.Stats;
        var r = h.Send(Ops.Stats, deadlineMs: 3_000);
        if (!r.Ok || r.Result is not JsonObject s) return null;
        lock (_lock) _stats[h.Key] = (h, DateTime.UtcNow, s);
        return s;
    }

    public IpcResponse Send(string baseName, string op, JsonObject? args = null, int? deadlineMs = null)
        => SendAsync(baseName, op, args, deadlineMs).GetAwaiter().GetResult();

    private readonly OneC.EventLog.LogLocator _logs = new();
    private readonly OneC.EventLog.EventLogReader _logReader = new();

    /// <summary>
    /// Data changes from the base's 1C event log after <paramref name="cursor"/> (null = start at
    /// the tail). Served here, from files — no host round trip, no 1C session (D36).
    /// </summary>
    public OneC.EventLog.ChangeBatch Changes(string baseName, OneC.EventLog.LogCursor? cursor, long maxBytes)
    {
        OneCBase b;
        lock (_lock)
            b = _hosts.Values.SelectMany(h => h.Assignment.Bases).Concat(Unplaceable.Select(u => u.Base))
                      .FirstOrDefault(x => x.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"base '{baseName}' not registered");
        var (dir, error) = _logs.Resolve(b.ConnectionString);
        if (dir is null) throw new InvalidOperationException($"event log of '{baseName}' is not readable here: {error}");
        return _logReader.Read(dir, cursor, maxBytes);
    }

    /// <summary>Every configured base, where it is served, and the ones that could not be placed.</summary>
    public IReadOnlyList<(string Base, string Kind, string? HostKey)> Bases()
    {
        lock (_lock)
            return _hosts.Values.SelectMany(h => h.Assignment.Bases.Select(b => (b.Name, b.Kind, (string?)h.Key)))
                         .Concat(Unplaceable.Select(u => (u.Base.Name, u.Base.Kind, (string?)null)))
                         .ToList();
    }

    private void StartHost(HostAssignment a)
    {
        var h = Launch(a, BudgetFor(a));
        bool disposed;
        lock (_lock)
        {
            disposed = _disposed;
            if (!disposed) _hosts[a.Key] = h;
        }
        if (disposed) { h.Dispose(); return; }
        bool ok = h.WaitReady(_opt.StartTimeout);
        Log(a.Key, ok ? Ready(h) : $"did not become ready: state={h.State} error={h.LastError}");
    }

    /// <summary>Tests only: a host start that fails before its process exists.</summary>
    internal Func<HostAssignment, bool>? FailStartForTest { get; set; }

    /// <summary>Starts a host process and returns it unrouted: the caller puts it in <c>_hosts</c>.</summary>
    private HostProcess Launch(HostAssignment a, (int Sessions, int Mb) budget)
    {
        if (FailStartForTest?.Invoke(a) == true) throw new InvalidOperationException($"host {a.Key} failed to start (test)");
        var h = new HostProcess(a);
        h.PoolEvent = what =>
        {
            Log(a.Key, $"pool pid={h.Pid} {what}");
            Console.Error.WriteLine($"pool {a.Key} pid={h.Pid} {what}");
        };
        h.Start(_opt.HostExe, _opt.HostIdleTimeoutSeconds, budget.Mb, budget.Sessions, _opt.StartTimeout);
        return h;
    }

    private static string Ready(HostProcess h) =>
        $"ready pid={h.Pid} comcntr={h.ReadyInfo?["comcntrVersion"]} bases={string.Join(",", h.Assignment.Bases.Select(b => b.Name))} " +
        $"budget={h.Budget.Sessions} session(s)/{h.Budget.WorkingSetMb} MB";

    // ---- D55: one platform's budget, shared by its processes ----
    // Normally one process per platform holds the whole budget. An isolation adds processes — the isolated base's own
    // host, and the retired one until it stops — so the budget is split instead of multiplied: the isolated host gets a
    // quarter, the shared host the rest minus what retired hosts still hold. The shared host never drops below a
    // quarter either: while a retired host finishes its last requests, the platform may pass its budget by that much.

    private (int Sessions, int Mb) IsolatedShare()
    {
        int s = Math.Max(1, _opt.HostGlobalMaxSessions / 4);
        return (s, Math.Max(1, _opt.HostMaxWorkingSetMb * s / Math.Max(1, _opt.HostGlobalMaxSessions)));
    }

    private (int Sessions, int Mb) SharedShare(string platform, (int Sessions, int Mb) alsoHeld)
    {
        int s = _opt.HostGlobalMaxSessions - alsoHeld.Sessions, mb = _opt.HostMaxWorkingSetMb - alsoHeld.Mb;
        lock (_lock)
            foreach (var iso in _hosts.Values.Where(h => h.Assignment.IsolatedBase is not null &&
                                                         h.Assignment.Install.HostKey.Equals(platform, StringComparison.OrdinalIgnoreCase)))
            {
                s -= iso.Budget.Sessions;
                mb -= iso.Budget.WorkingSetMb;
            }
        var floor = IsolatedShare();
        return (Math.Max(floor.Sessions, s), Math.Max(floor.Mb, mb));
    }

    private (int Sessions, int Mb) BudgetFor(HostAssignment a) =>
        a.IsolatedBase is not null ? IsolatedShare() : SharedShare(a.Install.HostKey, RetiredHeld(a.Install.HostKey));

    /// <summary>What a host holds now: its sessions (its budget when it does not answer) and its working set.</summary>
    private static (int Sessions, int Mb) Held(HostProcess h)
    {
        var r = h.Send(Ops.Stats, deadlineMs: 3_000);
        int sessions = r.Ok && r.Result?["sessions"] is JsonValue v && v.TryGetValue(out int n) ? n : h.Budget.Sessions;
        return (sessions, (int)h.Memory().WorkingSetMb);
    }

    private (int Sessions, int Mb) RetiredHeld(string platform)
    {
        List<HostProcess> retired;
        lock (_lock)
            retired = _retired.Select(r => r.Host)
                              .Where(h => h.Assignment.Install.HostKey.Equals(platform, StringComparison.OrdinalIgnoreCase)).ToList();
        int s = 0, mb = 0;
        foreach (var h in retired) { var (hs, hm) = Held(h); s += hs; mb += hm; }
        return (s, mb);
    }

    /// <summary>Moves the platform's shared host to its share once retired hosts stopped holding theirs.</summary>
    private void Rebalance(string platform)
    {
        HostProcess? shared;
        lock (_lock) shared = _hosts.TryGetValue(platform, out var h) && h.Assignment.IsolatedBase is null ? h : null;
        if (shared is null || shared.State != HostState.Ready || shared.Draining) return;
        var want = SharedShare(platform, RetiredHeld(platform));
        if (want == shared.Budget) return;
        Log(platform, shared.SetBudget(want.Sessions, want.Mb)
            ? $"budget now {want.Sessions} session(s)/{want.Mb} MB"
            : $"budget change to {want.Sessions} session(s)/{want.Mb} MB refused by the host");
    }

    /// <summary>One monitor pass: restart dead hosts, recycle bloated idle ones.</summary>
    public void Tick()
    {
        if (_disposed) return;
        // A restart can take up to StartTimeout; never let the timer run two passes at once
        // and start two replacements for one dead host.
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        // Runs on a Timer thread: an exception escaping here would terminate the supervisor
        // and, with it, every host. Log and carry on to the next pass.
        try { TickCore(); }
        catch (Exception ex) { Log("supervisor", $"monitor pass failed: {ex.GetType().Name}: {ex.Message}"); }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    private int _ticking;

    private void TickCore()
    {
        // D4: a host-fatal host is recycled once it has drained (or its drain cap passed), through the backoff.
        List<(HostProcess Host, DateTime CapUtc)> draining;
        lock (_lock) draining = _draining.Values.ToList();
        foreach (var (h, cap) in draining)
        {
            bool current;
            lock (_lock) current = _hosts.TryGetValue(h.Key, out var cur) && ReferenceEquals(cur, h);
            if (!current) { lock (_lock) _draining.Remove(h.Key); continue; }     // already replaced
            if (h.InFlight > 0 && DateTime.UtcNow < cap) continue;
            if (RestartWithBackoff(h, $"host-fatal ({h.DrainReason}); {h.InFlight} request(s) still in flight"))
                lock (_lock) _draining.Remove(h.Key);
        }

        List<HostProcess> hosts;
        lock (_lock) hosts = _hosts.Values.ToList();

        foreach (var h in hosts)
        {
            if (h.Draining) continue;                                             // handled above
            if (h.StuckInExit)
            {
                // Its Exited event fires once the kill lands; the next pass restarts it.
                Log(h.Key, "host stuck in its own exit (exit code set, process still running): killing it");
                h.Kill();
                continue;
            }
            if (h.PipeBroken)
            {
                // Alive but unreachable: every request would fail with "pipe broken" until someone restarts it.
                Log(h.Key, "pipe broken while the host runs: restarting it");
                h.Kill();
                continue;
            }
            if (h.State is HostState.Exited or HostState.Failed)
            {
                RestartWithBackoff(h, $"host exited (code {h.ExitCode}, state {h.State}, last error: {h.LastError ?? "-"})");
                continue;
            }
            if (h.State != HostState.Ready) continue;

            var (ws, _) = h.Memory();
            // 1C never gives a closed session's memory back (8.3.27: 2 live sessions, 5.2 GB after a 200-base
            // run), so a busy host is never idle enough for the recycle below: past its budget it is renewed —
            // a fresh process takes its routes, the old one finishes what it runs and stops.
            if (h.Budget.WorkingSetMb > 0 && ws > h.Budget.WorkingSetMb * RenewAboveShare)
            {
                Renew(h, $"{ws} MB of its {h.Budget.WorkingSetMb} MB budget");
                continue;
            }
            if (_opt.RecycleIdleAboveMb <= 0) continue;
            if (ws <= _opt.RecycleIdleAboveMb || h.InFlight > 0) continue;   // a request still waiting for its Connect has no session yet

            // Only recycle a host with NO sessions at all: every base has gone quiet and been
            // idle-retired, so what is left is comcntr's churn residue (D24). Recycling a host
            // that still holds warm sessions would cause the very churn D24 says to avoid,
            // and cutting an in-flight request is never acceptable.
            var stats = h.Send(Ops.Stats, deadlineMs: 10_000);
            if (!stats.Ok) { Log(h.Key, "stats failed during recycle check: " + stats.Error?.Message); continue; }
            int sessions = stats.Result?["sessions"]?.GetValue<int>() ?? 1;
            if (sessions == 0) Recycle(h, $"no sessions, {ws} MB > {_opt.RecycleIdleAboveMb} MB");
        }

        IsolateHungBases();
        StopRetired();
    }

    // ---- D55: a base whose calls hang inside 1C ----

    private readonly Dictionary<string, DateTime> _hungSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DateTime>> _isolations = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(HostProcess Host, DateTime CapUtc)> _retired = new();

    /// <summary>
    /// A hung 1C call ends only with its process. A base unavailable because of hung calls for
    /// <see cref="SupervisorOptions.HungIsolateAfter"/>, or because one Connect has run for
    /// <see cref="SupervisorOptions.StuckConnectIsolateAfter"/>, is isolated: its host's other bases move to a fresh
    /// process (they never wait on the hung one), the base gets a host of its own, and the old process is stopped once
    /// its in-flight requests finish — which ends the hung calls. Bounded per base per hour.
    /// </summary>
    private void IsolateHungBases()
    {
        if (_opt.HungIsolateAfter <= TimeSpan.Zero && _opt.StuckConnectIsolateAfter <= TimeSpan.Zero) return;
        List<HostProcess> hosts;
        lock (_lock) hosts = _hosts.Values.Where(h => h.State == HostState.Ready && !h.Draining).ToList();
        var now = DateTime.UtcNow;
        var stillHung = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in hosts)
        {
            foreach (var b in h.Assignment.Bases)
            {
                var health = FromStats(StatsOf(h), b.Name);
                if (health.State != PoolStates.Unavailable) continue;
                bool hung = health.Hung > 0 && _opt.HungIsolateAfter > TimeSpan.Zero;
                bool stuckConnect = _opt.StuckConnectIsolateAfter > TimeSpan.Zero && health.ConnectingMs is { } cms &&
                                    cms >= _opt.StuckConnectIsolateAfter.TotalMilliseconds;
                if (!hung && !stuckConnect) continue;
                stillHung.Add(b.Name);
                DateTime since;
                lock (_lock) since = _hungSince.TryGetValue(b.Name, out var s) ? s : _hungSince[b.Name] = now;
                if (!stuckConnect && now - since < _opt.HungIsolateAfter) continue;
                if (!TakeIsolation(b.Name, now))
                {
                    Log(h.Key, $"'{b.Name}' still hangs, but it was isolated {_opt.MaxIsolationsPerHour} times this hour: left unavailable ({health.LastError})");
                    continue;
                }
                lock (_lock) _hungSince.Remove(b.Name);
                Isolate(h, b, health.LastError);
                break;                                          // this host is retired (or kept, if isolation failed)
            }
        }
        lock (_lock)
            foreach (var gone in _hungSince.Keys.Where(k => !stillHung.Contains(k)).ToList()) _hungSince.Remove(gone);
    }

    private bool TakeIsolation(string baseName, DateTime now)
    {
        lock (_lock)
        {
            var list = _isolations.TryGetValue(baseName, out var l) ? l : _isolations[baseName] = new List<DateTime>();
            list.RemoveAll(t => now - t > TimeSpan.FromHours(1));
            if (list.Count >= _opt.MaxIsolationsPerHour) return false;
            list.Add(now);
            return true;
        }
    }

    /// <summary>
    /// Two phases. The replacements — a fresh process for the other bases, one of its own for the sick base — start
    /// beside the old process and must both be ready before any route moves; if either fails, both are stopped and
    /// every route stays where it was. Then the routes switch in one step, the old process stops admitting work
    /// (requests that already picked it get Busy, nothing started) and is retired: stopped once its in-flight
    /// requests have answered (<see cref="StopRetired"/>).
    /// </summary>
    internal void Isolate(HostProcess old, OneCBase sick, string? why)
    {
        var rest = old.Assignment.Bases.Where(b => !ReferenceEquals(b, sick)).ToList();
        string platform = old.Assignment.Install.HostKey;
        Log(old.Key, $"isolating '{sick.Name}' ({why}); " +
                     (rest.Count > 0 ? $"{string.Join(",", rest.Select(b => b.Name))} move to a fresh process" : "no other base here"));
        // The old process keeps what it holds until it stops: it counts against the platform's budget meanwhile.
        var held = Held(old);
        var isoShare = IsolatedShare();
        var isoAssignment = new HostAssignment(old.Assignment.Install, new List<OneCBase> { sick }) { IsolatedBase = sick.Name };
        HostProcess? restHost = null, isoHost = null;
        string? failed = null;
        try
        {
            if (rest.Count > 0)
                restHost = Launch(old.Assignment with { Bases = rest },
                                  SharedShare(platform, (isoShare.Sessions + held.Sessions, isoShare.Mb + held.Mb)));
            isoHost = Launch(isoAssignment, isoShare);
            if (restHost is not null && !restHost.WaitReady(_opt.StartTimeout))
                failed = $"{restHost.Key} did not become ready: state={restHost.State} error={restHost.LastError}";
            else if (!isoHost.WaitReady(_opt.StartTimeout))
                failed = $"{isoHost.Key} did not become ready: state={isoHost.State} error={isoHost.LastError}";
        }
        catch (Exception ex) { failed = $"{ex.GetType().Name}: {ex.Message}"; }
        if (failed is null)
            lock (_lock)
            {
                if (_disposed) failed = "the supervisor is shutting down";
                else if (!_hosts.TryGetValue(old.Key, out var cur) || !ReferenceEquals(cur, old)) failed = "the old host was replaced meanwhile";
                else
                {
                    if (restHost is not null) _hosts[old.Key] = restHost;
                    else _hosts.Remove(old.Key);
                    _hosts[isoHost!.Key] = isoHost;
                    _stats.Remove(old.Key);
                    _retired.Add((old, DateTime.UtcNow + _opt.RetiredDrainTimeout));
                }
            }
        if (failed is not null)
        {
            Log(old.Key, $"isolation of '{sick.Name}' abandoned, every route stays on pid={old.Pid}: {failed}");
            restHost?.Dispose();
            isoHost?.Dispose();
            return;
        }
        old.BeginDrain($"retired: '{sick.Name}' was isolated");
        Log(old.Key, $"routes moved; pid={old.Pid} retired with {old.InFlight} request(s) in flight, holding {held.Sessions} session(s)/{held.Mb} MB");
        if (restHost is not null) Log(restHost.Key, Ready(restHost));
        Log(isoHost!.Key, Ready(isoHost));
    }

    /// <summary>Share of a host's memory budget past which it is renewed (<see cref="Renew"/>).</summary>
    public const double RenewAboveShare = 0.85;

    /// <summary>
    /// A fresh process for the same bases starts beside the old one; once it is ready the routes switch in one step
    /// and the old process is retired like an isolated one (<see cref="StopRetired"/>): requests already on it finish,
    /// new ones go to the fresh process, nothing waits for the swap. If the fresh process fails, the old keeps serving.
    /// </summary>
    internal void Renew(HostProcess old, string why)
    {
        var held = Held(old);
        HostProcess? fresh = null;
        string? failed = null;
        try
        {
            fresh = Launch(old.Assignment, (old.Budget.Sessions, old.Budget.WorkingSetMb));
            if (!fresh.WaitReady(_opt.StartTimeout)) failed = $"{fresh.Key} did not become ready: state={fresh.State} error={fresh.LastError}";
        }
        catch (Exception ex) { failed = $"{ex.GetType().Name}: {ex.Message}"; }
        if (failed is null)
            lock (_lock)
            {
                if (_disposed) failed = "the supervisor is shutting down";
                else if (!_hosts.TryGetValue(old.Key, out var cur) || !ReferenceEquals(cur, old)) failed = "the old host was replaced meanwhile";
                else
                {
                    _hosts[old.Key] = fresh!;
                    _stats.Remove(old.Key);
                    _retired.Add((old, DateTime.UtcNow + _opt.RetiredDrainTimeout));
                }
            }
        if (failed is not null)
        {
            Log(old.Key, $"renewal ({why}) abandoned, pid={old.Pid} keeps serving: {failed}");
            fresh?.Dispose();
            return;
        }
        old.BeginDrain($"renewed: {why}");
        Log(old.Key, $"renewed ({why}): pid={old.Pid} retired with {old.InFlight} request(s) in flight, holding {held.Sessions} session(s)/{held.Mb} MB; {Ready(fresh!)}");
    }

    /// <summary>
    /// Stops retired hosts once their in-flight requests have answered — that ends their hung calls — or at
    /// <see cref="SupervisorOptions.RetiredDrainTimeout"/>. Then the platform's shared host gets the budget back.
    /// </summary>
    private void StopRetired()
    {
        List<(HostProcess Host, DateTime CapUtc)> done;
        lock (_lock)
        {
            done = _retired.Where(r => r.Host.InFlight == 0 || DateTime.UtcNow >= r.CapUtc).ToList();
            foreach (var d in done) _retired.Remove(d);
        }
        foreach (var (h, _) in done)
        {
            int cut = h.InFlight;
            Log(h.Key, cut == 0
                ? $"retired host pid={h.Pid} stopped (no request in flight)"
                : $"retired host pid={h.Pid} stopped at its {_opt.RetiredDrainTimeout.TotalMinutes:F0} min cap with {cut} request(s) " +
                  "in flight: they answer Transport, so their writes report started=true and stay uncertain until reconciled");
            h.Kill();
            h.Dispose();
        }
        foreach (var platform in done.Select(d => d.Host.Assignment.Install.HostKey).Distinct(StringComparer.OrdinalIgnoreCase))
            Rebalance(platform);
    }

    /// <summary>Graceful stop and fresh start. Returns the replacement.</summary>
    public HostProcess Recycle(HostProcess h, string why)
    {
        Log(h.Key, "recycle: " + why);
        h.Stop(TimeSpan.FromSeconds(15));
        h.Dispose();
        StartHost(h.Assignment);
        lock (_lock) return _hosts[h.Key];
    }

    /// <summary>False when the backoff says not yet (the next pass tries again).</summary>
    private bool RestartWithBackoff(HostProcess dead, string why)
    {
        DateTime now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_nextStartUtc.TryGetValue(dead.Key, out var at) && now < at) return false;
            int n = _restarts[dead.Key] = _restarts.GetValueOrDefault(dead.Key) + 1;
            var delay = TimeSpan.FromSeconds(Math.Min(_opt.MaxBackoff.TotalSeconds, Math.Pow(2, n - 1)));
            _nextStartUtc[dead.Key] = now + delay;
        }
        Log(dead.Key, "restart: " + why);
        dead.Dispose();
        StartHost(dead.Assignment);
        return true;
    }

    private void Log(string key, string what)
    {
        lock (_lock) { _events.Add(new HostEvent(DateTime.UtcNow, key, what)); if (_events.Count > 1000) _events.RemoveAt(0); }
    }

    public void Dispose()
    {
        List<HostProcess> hosts;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            // Retired hosts too: they left the routes but still run (D55).
            hosts = _hosts.Values.Concat(_retired.Select(r => r.Host)).Distinct().ToList();
            _hosts.Clear();
            _retired.Clear();
            _draining.Clear();
        }
        _monitor?.Dispose();
        Parallel.ForEach(hosts, h => h.Dispose());
    }
}
