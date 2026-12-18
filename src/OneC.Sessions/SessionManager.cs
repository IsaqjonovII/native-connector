using System.Diagnostics;
using OneC.Interop;

namespace OneC.Sessions;

public sealed record PoolStats(
    string BaseName, string Kind, int Live, int Idle, int InUse,
    long Created, long Retired, long Recycled, long Evicted, long Broken, long Rents, long Waits,
    long ConnectRetries = 0, int ConnectFailuresInARow = 0,
    string? LastConnectError = null, bool BreakerOpen = false,
    // D55: calls still inside 1C after their callers gave up, and a Connect that outlived its first caller.
    int Hung = 0, DateTime? HungSinceUtc = null, long? ConnectingMs = null, long? LastConnectMs = null,
    string State = PoolStates.Healthy, string? StateReason = null);

/// <summary>A base's health as its pool sees it (D55). The supervisor and the cloud read the same words.</summary>
public static class PoolStates
{
    /// <summary>Answering (or not used yet).</summary>
    public const string Healthy = "healthy";
    /// <summary>Answering, with trouble: a hung call below the limit, a Connect still running, recent connect failures.</summary>
    public const string Degraded = "degraded";
    /// <summary>Not taking work: the connect breaker is open, too many calls hang, or a Connect runs past its wait.</summary>
    public const string Unavailable = "unavailable";
}

/// <summary>
/// Warm sessions for one base. Lazy: nothing exists until the first Rent. Bounded: never
/// more than min(PerBaseMaxSessions, base.MaxConcurrency). Sessions that go idle past the
/// timeout are retired so an occasionally used base stops costing RAM.
/// </summary>
public sealed class BasePool : IDisposable
{
    private readonly object _connector;
    private readonly PoolOptions _opt;
    private readonly SemaphoreSlim _slots;
    private readonly Stack<SessionWorker> _idle = new();
    private readonly HashSet<SessionWorker> _all = new();
    private readonly object _lock = new();
    private readonly Func<OneCBase, string?> _tryTakeBudget;
    private readonly Action _returnBudget;
    private readonly Action<OneCBase> _connected;

    private int _nextId;
    private long _created, _retired, _recycled, _evicted, _broken, _rents, _waits;
    private bool _disposed;

    public OneCBase Base { get; }
    public int MaxSessions { get; }

    /// <summary>Tests only: replaces the 1C Connect of this pool's sessions.</summary>
    internal Func<OneCBase, object>? ConnectForTest { get; init; }

    internal BasePool(object connector, OneCBase b, PoolOptions opt,
                      Func<OneCBase, string?> tryTakeBudget, Action returnBudget,
                      Action<OneCBase> connected)
    {
        _connector = connector;
        Base = b;
        _opt = opt;
        _tryTakeBudget = tryTakeBudget;
        _returnBudget = returnBudget;
        _connected = connected;
        MaxSessions = Math.Max(1, Math.Min(opt.PerBaseMaxSessions, b.MaxConcurrency));
        _slots = new SemaphoreSlim(MaxSessions, MaxSessions);
    }

    public PoolStats Stats()
    {
        lock (_lock)
        {
            int failures = Volatile.Read(ref _connectFailures);
            // The base's health as the cloud should see it (A7): open while connects fail and the cooldown runs.
            bool breaker = failures >= BreakerThreshold && DateTime.UtcNow - _lastConnectFailureUtc < BreakerCooldown;
            DateTime? hungSince = _hung.Select(w => w.BusySinceUtc).Where(t => t is not null).Min();
            // The oldest Connect still running: handed off to the background, or still waited for by its renter.
            DateTime? openSince = _connecting.Select(w => w.OpenedUtc).Concat(_opening).Cast<DateTime?>().Min();
            long? connectingMs = openSince is { } o ? (long)(DateTime.UtcNow - o).TotalMilliseconds : null;
            string? down = breaker ? $"connect failed {failures} times in a row: {_lastConnectError?.Message}" : UnresponsiveLocked();
            string? trouble = _hung.Count > 0 ? $"{_hung.Count} call(s) still inside 1C after their callers gave up"
                            : connectingMs is { } ms && (_connecting.Count > 0 || ms > _opt.SlowConnect.TotalMilliseconds)
                                ? $"a connect has been running for {ms / 1000} s"
                            : failures > 0 ? $"{failures} connect failure(s) in a row" : null;
            return new PoolStats(Base.Name, Base.Kind, _all.Count, _idle.Count,
                                 _all.Count - _idle.Count, _created, _retired, _recycled,
                                 _evicted, _broken,
                                 _rents, _waits, Interlocked.Read(ref _connectRetries),
                                 failures, failures > 0 ? _lastConnectError?.Message : null, breaker,
                                 _hung.Count, hungSince, connectingMs, _lastConnectMs,
                                 down is not null ? PoolStates.Unavailable : trouble is not null ? PoolStates.Degraded : PoolStates.Healthy,
                                 down ?? trouble);
        }
    }

    // ---- D55: a base that stops answering ----
    // A 1C call cannot be interrupted. When its caller gives up, the session stays inside 1C ("hung"): it leaves the
    // pool but keeps its budget slot until its thread really ends. A Connect that outlives its caller goes on in the
    // background and joins the pool if it succeeds. Past the limits below the base takes no work — renters fail at
    // once, retryable and with nothing started — so a dead base cannot fill the host with replacement sessions.

    private readonly HashSet<SessionWorker> _hung = new();
    /// <summary>Connects that outlived their renters and go on in the background — several when warm-base connects all turn slow.</summary>
    private readonly List<SessionWorker> _connecting = new();
    private long? _lastConnectMs;
    /// <summary>When each Connect still waited for by its renter was claimed (AcquireSession step 2).</summary>
    private readonly List<DateTime> _opening = new();

    /// <summary>Hung calls that make the base unavailable: half its sessions, at least one.</summary>
    public int HungLimit => Math.Max(1, MaxSessions / 2);

    /// <summary>Why the base takes no work now, or null. Caller holds <c>_lock</c>.</summary>
    private string? UnresponsiveLocked()
    {
        if (_hung.Count >= HungLimit)
        {
            var since = _hung.Select(w => w.BusySinceUtc).Where(t => t is not null).Min();
            return $"'{Base.Name}' is not answering: {_hung.Count} call(s) still inside 1C" +
                   (since is { } s ? $" since {s.ToLocalTime():HH:mm:ss}" : "") +
                   " after their callers gave up; no new session is opened until they return";
        }
        // Only a base with no working session is down for a slow Connect. With one, an extra Connect running long
        // (eco: a second session opened while a 180 s write held the first) only degrades it: renters wait for the
        // working session instead of being refused (live, 2026-12-03, eco dropped from the lease that way).
        if (_all.Count == 0 && _connecting.Count > 0 && DateTime.UtcNow - _connecting.Min(w => w.OpenedUtc) is var running &&
            running > _opt.ConnectWait)
            return $"'{Base.Name}' is not answering: a connect has been running for " +
                   $"{running.TotalSeconds:F0} s; no other one is started until it finishes";
        return null;
    }

    private const string ConnectRunning = "a connect for this base is still running";

    private OneCException Unresponsive(string why) =>
        OneCException.Host(why, new ErrorContext(Base.Name, null), "Rent", category: ErrorCategory.Unresponsive, retryable: true);

    /// <summary>A session whose call outlived its caller: out of the pool, budget kept until its thread ends.</summary>
    private void Abandon(SessionWorker w)
    {
        lock (_lock)
        {
            if (!_all.Remove(w)) return;
            _hung.Add(w);
            _broken++;
        }
        var since = w.BusySinceUtc ?? DateTime.UtcNow;
        PoolLog.Write(Base.Name, "call_hung", $"session={w.Id} busyMs={(long)(DateTime.UtcNow - since).TotalMilliseconds} hung={HungCount}");
        w.Dispose();                                            // never joins an abandoned thread
        _ = w.Exited.ContinueWith(_ =>
        {
            lock (_lock) _hung.Remove(w);
            _returnBudget();
            PoolLog.Write(Base.Name, "hung_returned", $"session={w.Id} ms={(long)(DateTime.UtcNow - since).TotalMilliseconds} hung={HungCount}");
        }, TaskScheduler.Default);
    }

    private int HungCount { get { lock (_lock) return _hung.Count; } }

    /// <summary>A Connect that outlived its first caller (called on that caller's thread, before it throws).</summary>
    private void StillConnecting(SessionWorker w)
    {
        lock (_lock) _connecting.Add(w);
        PoolLog.Write(Base.Name, "connect_handoff", $"session={w.Id} ms={(long)(DateTime.UtcNow - w.OpenedUtc).TotalMilliseconds}");
        _ = w.Connected.ContinueWith(_ => LateConnect(w), TaskScheduler.Default);
    }

    private void LateConnect(SessionWorker w)
    {
        var (_, error) = w.ConnectState;
        bool disposed;
        int sessions;
        lock (_lock)
        {
            _connecting.Remove(w);
            disposed = _disposed;
            if (error is null && !disposed) { _all.Add(w); _created++; _lastConnectMs = w.ConnectMs; }
            sessions = _all.Count;
        }
        // The up-front memory reservation lasts as long as the Connect does (TryCreate keeps it on hand-off).
        _connected(Base);
        PoolLog.Write(Base.Name, error is null ? "connect_late_end" : "connect_late_failed",
                      $"session={w.Id} ms={w.ConnectMs} sessions={sessions}" + (error is null ? "" : $" error={LogText(error)}"));
        if (error is not null || disposed)
        {
            if (error is OneCException oe) ConnectFailed(oe);
            w.Dispose();
            _returnBudget();
            return;
        }
        // A late session is a good session: it goes to the oldest waiter, or idle.
        ConnectSucceeded();
        w.Adopt();
        Park(w);
    }

    private void ConnectFailed(OneCException oe)
    {
        lock (_lock) { _lastConnectError = oe; _lastConnectFailureUtc = DateTime.UtcNow; }
        if (Interlocked.Increment(ref _connectFailures) == BreakerThreshold)
            PoolLog.Write(Base.Name, "breaker_open", $"failures={BreakerThreshold} cooldownS={BreakerCooldown.TotalSeconds:F0} error={LogText(oe)}");
    }

    private void ConnectSucceeded()
    {
        if (Interlocked.Exchange(ref _connectFailures, 0) >= BreakerThreshold) PoolLog.Write(Base.Name, "breaker_closed", "");
    }

    /// <summary>An error for the pool log: its category and first line only — never a connection string or payload.</summary>
    private static string LogText(Exception e)
    {
        string first = e.Message.Split('\n')[0].Trim();
        if (first.Length > 160) first = first[..160];
        return e is OneCException oe ? $"{oe.Category}:\"{first}\"" : $"{e.GetType().Name}:\"{first}\"";
    }

    public SessionWorker Rent(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Interlocked.Increment(ref _rents);
        string? down;
        lock (_lock) down = UnresponsiveLocked();
        if (down is not null) throw Unresponsive(down);

        var sw = Stopwatch.StartNew();
        if (!_slots.Wait(_opt.RentTimeout, ct))
            throw OneCException.Host(
                $"no session slot for '{Base.Name}' within {_opt.RentTimeout.TotalSeconds:F0}s " +
                $"(cap {MaxSessions})", new ErrorContext(Base.Name, null), "Rent");
        if (sw.ElapsedMilliseconds > 1) Interlocked.Increment(ref _waits);

        try
        {
            return AcquireSession(ct);
        }
        catch
        {
            _slots.Release();
            throw;
        }
    }

    /// <summary>
    /// Renters refused by the memory budget wait here, first come first served. A returned
    /// session is handed straight to the oldest waiter instead of going back on the idle
    /// stack. Before this, waiters polled every 25 ms while the active renter returned and
    /// re-rented its session in the same instant — a waiter starved for the full 60 s rent
    /// timeout (MultiBaseTests.PressureEvicts…, 2026-09-24).
    /// </summary>
    private readonly LinkedList<TaskCompletionSource<SessionWorker>> _waiters = new();

    private SessionWorker AcquireSession(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + _opt.RentTimeout;
        TaskCompletionSource<SessionWorker>? ticket = null;
        LinkedListNode<TaskCompletionSource<SessionWorker>>? node = null;
        bool delivered = false;
        try
        {
            while (true)
            {
                // 1. An idle session — but never jump the queue of earlier waiters.
                SessionWorker? w = null;
                var discard = new List<SessionWorker>();
                lock (_lock)
                {
                    bool myTurn = node is null ? _waiters.Count == 0 : _waiters.First == node;
                    while (myTurn && _idle.Count > 0)
                    {
                        var c = _idle.Pop();
                        if (!c.IsBroken && !ShouldRecycle(c) && !OpenedBeforeStale(c)) { w = c; break; }
                        discard.Add(c);
                        Unregister(c, c.IsBroken ? null : "recycle");
                    }
                }
                // Disposing joins the session thread, so it happens outside the lock.
                foreach (var victim in discard) victim.Dispose();

                // An idle session may have died underneath us (server restart, dropped
                // network). Probe it before handing it out — outside the lock, it is a COM call.
                if (w is not null && DateTime.UtcNow - w.LastUsedUtc > _opt.ValidateIdleAfter && !w.Probe())
                {
                    lock (_lock) Unregister(w, null);
                    w.Dispose();
                    Interlocked.Increment(ref _probeFailures);
                    PoolLog.Write(Base.Name, "probe_failed", $"session={w.Id}");
                    continue;                                   // try the next idle one, or create
                }
                if (w is not null) { delivered = true; return w; }

                // 2. A new session, if the budget allows — and if no Connect for this base is still running: a late
                // one joins the pool and is handed to the oldest waiter (D55). A base that stopped answering
                // meanwhile fails the wait at once.
                string? down;
                DateTime? opening = null;
                lock (_lock)
                {
                    // A cold base's first Connect, or any slow one (eco: 245 s), is waited for, not doubled: a second
                    // Connect competes for the same disk and licence and takes as long. Quick ones on a warm base overlap.
                    // Checked and claimed under one lock, so two renters arriving together cannot both start one.
                    bool connecting = _connecting.Count > 0 ||
                                      (_all.Count == 0 && _opening.Count > 0) ||
                                      _opening.Any(t => DateTime.UtcNow - t > _opt.SlowConnect);
                    down = UnresponsiveLocked();
                    if (down is null && !connecting) { opening = DateTime.UtcNow; _opening.Add(opening.Value); }
                }
                if (down is not null) throw Unresponsive(down);
                string? refusal = ConnectRunning;
                SessionWorker? created = null;
                if (opening is { } started)
                {
                    try { created = TryCreate(ct, out refusal); }
                    finally { lock (_lock) _opening.Remove(started); }
                }
                if (created is not null) { delivered = true; return created; }

                // 3. Memory pressure, not a permanent failure: queue for a handed-back session.
                // Safe from deadlock because the first session for a base is always allowed.
                if (ticket is null)
                {
                    ticket = new TaskCompletionSource<SessionWorker>(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (_lock) node = _waiters.AddLast(ticket);
                }
                var remaining = deadline - DateTime.UtcNow;
                // Waited the whole time for another renter's Connect: nothing was started here, try again later.
                if (remaining <= TimeSpan.Zero && refusal == ConnectRunning)
                    throw Unresponsive($"'{Base.Name}' is still connecting; no session was free within " +
                                       $"{_opt.RentTimeout.TotalSeconds:0} s and nothing was started");
                if (remaining <= TimeSpan.Zero)
                    throw OneCException.Host(
                        $"cannot open a new session for '{Base.Name}': {refusal}",
                        new ErrorContext(Base.Name, null), "Rent");

                // Wake on a handoff, or every 500 ms to retry creation — memory can also free
                // up when another base's idle sessions retire.
                try { ticket.Task.Wait((int)Math.Min(500, remaining.TotalMilliseconds), ct); }
                catch (AggregateException) { }
                if (ticket.Task.IsCompletedSuccessfully) { delivered = true; return ticket.Task.Result; }
            }
        }
        finally
        {
            if (node is not null)
                lock (_lock) { if (node.List is not null) _waiters.Remove(node); }
            // A handoff can land just as this renter gives up (timeout / cancel). The session
            // is not lost: it goes on to the next waiter or back to idle.
            if (!delivered && ticket is { Task.IsCompletedSuccessfully: true }) Park(ticket.Task.Result);
        }
    }

    private bool ShouldRecycle(SessionWorker w) =>
        _opt.RecycleAfterOperations > 0 && w.OperationCount >= _opt.RecycleAfterOperations;

    // When one session finds the configuration changed, every session opened before that moment is behind it
    // too (up to 4 share the old config): none of them is handed out again, each is closed as it comes back.
    private DateTime _staleAtUtc = DateTime.MinValue;
    private long _staleDrains;
    public long StaleDrains => Interlocked.Read(ref _staleDrains);

    private bool OpenedBeforeStale(SessionWorker w) => w.OpenedUtc <= _staleAtUtc;

    /// <summary>The base's configuration changed: retire every session opened until now (idle ones at once).</summary>
    public void MarkStale()
    {
        List<SessionWorker> idle;
        lock (_lock)
        {
            _staleAtUtc = DateTime.UtcNow;
            idle = _idle.ToList();
            _idle.Clear();
            foreach (var w in idle) Unregister(w, "recycle");
        }
        Interlocked.Increment(ref _staleDrains);
        foreach (var w in idle) w.Dispose();
    }

    /// <summary>
    /// Connect, retrying only failures classified retryable — in practice the file-base
    /// temp-database sharing violation when several sessions open at once. Deterministic
    /// failures (credentials, missing base, version mismatch) fail on the first attempt.
    /// </summary>
    private SessionWorker OpenWithRetry(CancellationToken ct, Action<SessionWorker> stillConnecting)
    {
        const int attempts = 3;
        bool handedOff = false;
        void HandOff(SessionWorker w) { handedOff = true; stillConnecting(w); }
        for (int i = 1; ; i++)
        {
            try { return SessionWorker.Open(_connector, Base, Interlocked.Increment(ref _nextId), _opt.ConnectWait, HandOff, ct, ConnectForTest); }
            // A Connect still running is never doubled by a retry (D55).
            catch (OneCException oe) when (oe.IsRetryable && i < attempts && !handedOff)
            {
                Interlocked.Increment(ref _connectRetries);
                if (ct.WaitHandle.WaitOne(250 * i)) ct.ThrowIfCancellationRequested();
            }
        }
    }

    private long _connectRetries;
    public long ConnectRetries => Interlocked.Read(ref _connectRetries);

    // Circuit breaker, ported from the old adapter (main.os:2065 ЗафиксироватьНеудачуПодключения
    // / :2089 ПодключениеВОстывании): after 3 failed Connects in a row, fail fast for 60 s, then
    // let one attempt through (half-open). A dead server or a wrong password must not make every
    // request pay a full Connect — an unreachable server alone costs ~33 s per attempt.
    public const int BreakerThreshold = 3;
    public static readonly TimeSpan BreakerCooldown = TimeSpan.FromSeconds(60);
    private int _connectFailures;
    private long _probeFailures;
    public long ProbeFailures => Interlocked.Read(ref _probeFailures);
    private DateTime _lastConnectFailureUtc;
    private OneCException? _lastConnectError;

    public int ConsecutiveConnectFailures => Volatile.Read(ref _connectFailures);

    /// <summary>Returns a new session, or null plus the reason the budget said no.</summary>
    private SessionWorker? TryCreate(CancellationToken ct, out string? refusal)
    {
        OneCException? last;
        DateTime lastAt;
        lock (_lock) { last = _lastConnectError; lastAt = _lastConnectFailureUtc; }
        if (Volatile.Read(ref _connectFailures) >= BreakerThreshold && DateTime.UtcNow - lastAt < BreakerCooldown)
        {
            var retryAt = lastAt + BreakerCooldown;
            throw OneCException.Host(
                $"'{Base.Name}' failed to connect {_connectFailures} times in a row; not trying again until " +
                $"{retryAt.ToLocalTime():HH:mm:ss}. Last error: {last?.Message}",
                new ErrorContext(Base.Name, null), "Connect",
                category: last?.Category ?? ErrorCategory.Unknown, retryable: true);
        }

        refusal = _tryTakeBudget(Base);
        // Logged when the budget starts saying no, not on every renter that hears it again.
        if (refusal is not null)
        {
            if (Interlocked.Exchange(ref _refusing, 1) == 0) PoolLog.Write(Base.Name, "budget_refused", $"reason=\"{refusal}\"");
            return null;
        }
        Volatile.Write(ref _refusing, 0);
        bool handedOff = false;
        int live;
        lock (_lock) live = _all.Count;
        PoolLog.Write(Base.Name, "connect_start", $"sessions={live}");
        var sw = Stopwatch.StartNew();
        try
        {
            var w = OpenWithRetry(ct, late => { handedOff = true; StillConnecting(late); });
            lock (_lock) { _all.Add(w); _created++; _lastConnectMs = w.ConnectMs; live = _all.Count; }
            ConnectSucceeded();
            PoolLog.Write(Base.Name, "connect_end", $"session={w.Id} ms={w.ConnectMs} sessions={live}");
            return w;
        }
        catch (Exception ex)
        {
            // A Connect still running keeps its budget slot; it is given back when that Connect ends (LateConnect).
            if (handedOff) throw;
            PoolLog.Write(Base.Name, "connect_failed", $"ms={sw.ElapsedMilliseconds} error={LogText(ex)}");
            _returnBudget();
            if (ex is OneCException oe) ConnectFailed(oe);
            throw;
        }
        finally
        {
            // Connected or failed, the session's real cost is now in the working set (or nowhere) — drop the up-front
            // reservation. A Connect handed off to the background still costs it: LateConnect drops it when it ends.
            if (!handedOff) _connected(Base);
        }
    }

    private int _refusing;

    public void Return(SessionWorker w)
    {
        Park(w);
        _slots.Release();
    }

    /// <summary>
    /// A session coming back: dropped if unhealthy, else handed to the oldest waiter, else put
    /// on the idle stack. Touches no rent slot — the caller owns that accounting.
    /// </summary>
    private void Park(SessionWorker w)
    {
        if (w.IsAbandoned) { Abandon(w); return; }
        bool drop;
        lock (_lock)
        {
            drop = _disposed || w.IsBroken || ShouldRecycle(w) || OpenedBeforeStale(w);
            if (drop) Unregister(w, w.IsBroken ? null : "recycle");
            else
            {
                bool handed = false;
                while (!handed && _waiters.First is { } first)
                {
                    _waiters.RemoveFirst();
                    handed = first.Value.TrySetResult(w);
                }
                if (!handed) _idle.Push(w);
            }
        }
        if (drop) w.Dispose();          // joins a thread — never under the lock
    }

    /// <summary>
    /// Drops a session from the pool's books and gives its budget slot back. Does NOT
    /// dispose it: disposing joins the session thread, and holding <c>_lock</c> across a
    /// join would let one slow shutdown block every other rent on this base.
    /// Caller holds <c>_lock</c> and must dispose the worker afterwards.
    /// </summary>
    private void Unregister(SessionWorker w, string? reason)
    {
        if (!_all.Remove(w)) return;
        switch (reason)
        {
            case "recycle": _recycled++; break;
            case "evict": _evicted++; break;
            case null: _broken++; break;
            default: _retired++; break;       // "idle"
        }
        _returnBudget();
        PoolLog.Write(Base.Name, "session_closed", $"session={w.Id} reason={reason ?? "broken"} sessions={_all.Count}");
    }

    /// <summary>Retires idle sessions older than the timeout. Returns how many went away.</summary>
    public int Sweep(DateTime nowUtc)
    {
        var doomed = new List<SessionWorker>();
        lock (_lock)
        {
            if (_idle.Count == 0) return 0;
            var keep = new Stack<SessionWorker>();
            var ordered = _idle.ToArray();       // newest first
            _idle.Clear();
            int warmKept = 0;
            // A base slow to open (eco: 245 s on a busy disk) keeps its newest session longer: the next call would pay
            // that Connect again. Memory pressure can still evict it (RetireOneIdle).
            bool slowToOpen = _lastConnectMs is { } connectMs && connectMs > _opt.SlowConnect.TotalMilliseconds;
            // Walk newest-first so the survivors are the most recently used ones.
            for (int i = 0; i < ordered.Length; i++)
            {
                var w = ordered[i];
                var timeout = slowToOpen && i == 0 ? _opt.SlowBaseIdleTimeout : _opt.IdleTimeout;
                bool stale = nowUtc - w.LastUsedUtc > timeout;
                if (!stale || warmKept < _opt.PerBaseMinWarm) { keep.Push(w); warmKept++; }
                else doomed.Add(w);
            }
            // keep was pushed oldest-last; restore original newest-on-top ordering
            foreach (var w in keep) _idle.Push(w);
            foreach (var w in doomed) Unregister(w, "idle");
        }
        foreach (var w in doomed) w.Dispose();
        return doomed.Count;
    }

    /// <summary>Test hook: every idle session's 1C connection dies, as on a server restart.</summary>
    internal int KillIdleConnectionsForTest()
    {
        List<SessionWorker> idle;
        lock (_lock) idle = _idle.ToList();
        foreach (var w in idle) w.KillConnectionForTest();
        return idle.Count;
    }

    /// <summary>Retires the single least recently used idle session. Used to free budget.</summary>
    public bool RetireOneIdle()
    {
        SessionWorker victim;
        lock (_lock)
        {
            if (_idle.Count == 0) return false;
            victim = _idle.OrderBy(w => w.LastUsedUtc).First();
            var rest = _idle.Where(w => !ReferenceEquals(w, victim)).ToList();
            _idle.Clear();
            for (int i = rest.Count - 1; i >= 0; i--) _idle.Push(rest[i]);
            Unregister(victim, "evict");
        }
        victim.Dispose();
        return true;
    }

    public DateTime? OldestIdleUtc
    {
        get { lock (_lock) return _idle.Count == 0 ? null : _idle.Min(w => w.LastUsedUtc); }
    }

    public void Dispose()
    {
        List<SessionWorker> all, connecting;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            all = _all.ToList();
            _all.Clear();
            _idle.Clear();
            connecting = _connecting.ToList();
        }
        foreach (var w in all) { w.Dispose(); _returnBudget(); }
        // Hung and connecting sessions give their budget back when their threads end (Abandon / LateConnect).
        foreach (var c in connecting) c.Dispose();
        _slots.Dispose();
    }
}

/// <summary>
/// Everything the host owns on the 1C side: one connector, one pool per base, one global
/// session budget, one sweeper. Bases are registered cheaply; sessions appear on demand.
/// </summary>
public sealed class SessionManager : IDisposable
{
    private readonly object _connector;
    private readonly PoolOptions _opt;
    private readonly object _admitLock = new();
    private long _pendingMb;
    private readonly Dictionary<string, BasePool> _pools = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, OneCBase> _bases = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly Timer _sweeper;
    private int _budgetUsed;
    private bool _disposed;

    public PoolOptions Options => _opt;
    public string ComcntrPath { get; }

    private long _sweepFailures;
    public long SweepFailures => Interlocked.Read(ref _sweepFailures);
    public string? LastSweepError { get; private set; }
    public int BudgetUsed => Volatile.Read(ref _budgetUsed);

    public SessionManager(string comcntrPath, PoolOptions? options = null)
    {
        _opt = options ?? new PoolOptions();
        ComActivator.Bind(comcntrPath);
        ComcntrPath = ComActivator.BoundPath!;
        // The process-lifetime connector: never released, because releasing the last one and
        // creating another crashes comcntr (DECISIONS D20). Managers come and go; it stays.
        _connector = ComActivator.SharedConnector();
        if (_opt.ConnectorPoolCapacity > 0)
        {
            var ctx = new ErrorContext(null, null);
            ConnectorApi.SetPool(_connector, _opt.ConnectorPoolCapacity, 60, ctx);
        }
        // Timer thread: an escaping exception would terminate the host process.
        _sweeper = new Timer(_ =>
        {
            try { SweepIdle(); }
            catch (Exception ex) { Interlocked.Increment(ref _sweepFailures); LastSweepError = ex.Message; }
        }, null, _opt.SweepInterval, _opt.SweepInterval);
    }

    /// <summary>Registers a base. Creates no session and costs no 1C resources.</summary>
    public void Register(OneCBase b)
    {
        lock (_lock) _bases[b.Name] = b;
    }

    public IReadOnlyCollection<OneCBase> Bases { get { lock (_lock) return _bases.Values.ToList(); } }

    public OneCBase GetBase(string baseName)
    {
        lock (_lock)
            return _bases.TryGetValue(baseName, out var b)
                ? b
                : throw OneCException.Host($"base '{baseName}' is not registered",
                                           new ErrorContext(baseName, null), "GetBase", notFound: OneCException.MissingBase);
    }

    private BasePool PoolFor(string baseName)
    {
        lock (_lock)
        {
            if (_pools.TryGetValue(baseName, out var p)) return p;
            if (!_bases.TryGetValue(baseName, out var b))
                throw OneCException.Host($"base '{baseName}' is not registered",
                                         new ErrorContext(baseName, null), "PoolFor", notFound: OneCException.MissingBase);
            p = new BasePool(_connector, b, _opt, TryTakeBudget, ReturnBudget, Connected);
            _pools[baseName] = p;
            return p;
        }
    }

    /// <summary>
    /// Two ceilings, not one: a session count and a working-set budget. A file-base session
    /// costs about four times a server one, so counting alone would let one host reach
    /// 1.7 GB while another sits at 400 MB. Returns null on success, or why it refused.
    ///
    /// Admission is serialised and reserves the new session's estimated cost until it has
    /// connected. Without that, concurrent renters all read the working set before any new
    /// session had grown it, and a 600 MB ceiling let the host reach 753 MB (milestone 2.2).
    /// </summary>
    private string? TryTakeBudget(OneCBase b)
    {
        lock (_admitLock)
        {
            while (true)
            {
                int used = Volatile.Read(ref _budgetUsed);

                var (maxSessions, maxMb) = Budget;
                if (used >= maxSessions)
                {
                    // Full. Reclaim somebody's idle session rather than failing outright: an
                    // idle session for another base must never block live work.
                    if (EvictOneIdleAnywhere(b.Name)) continue;
                    return $"host session budget exhausted ({maxSessions} sessions)";
                }

                long ws = CurrentWorkingSetMb();
                long pending = Volatile.Read(ref _pendingMb);
                if (used > 0 && ws + pending + b.EstimatedSessionMb > maxMb)
                {
                    if (EvictOneIdleAnywhere(b.Name)) continue;
                    return $"memory budget exhausted (working set {ws} MB + {pending} MB connecting " +
                           $"+ ~{b.EstimatedSessionMb} MB for a {b.Kind} session would pass " +
                           $"{maxMb} MB)";
                }

                Interlocked.Increment(ref _budgetUsed);
                Interlocked.Add(ref _pendingMb, b.EstimatedSessionMb);
                return null;
            }
        }
    }

    private void Connected(OneCBase b) => Interlocked.Add(ref _pendingMb, -b.EstimatedSessionMb);

    private int _maxSessions = -1, _maxWorkingSetMb = -1;

    /// <summary>
    /// The host's session and working-set ceilings: <see cref="PoolOptions"/> until the supervisor moves them (D55 —
    /// while a base is isolated, the processes of one platform share one budget). Lowering never closes a session in
    /// use; new ones are refused, and idle ones of other bases evicted, until the host is back under it.
    /// </summary>
    public (int Sessions, int WorkingSetMb) Budget
    {
        get
        {
            int s = Volatile.Read(ref _maxSessions), mb = Volatile.Read(ref _maxWorkingSetMb);
            return (s < 0 ? _opt.GlobalMaxSessions : s, mb < 0 ? _opt.MaxWorkingSetMb : mb);
        }
    }

    public void SetBudget(int sessions, int workingSetMb)
    {
        if (sessions < 1) throw new ArgumentOutOfRangeException(nameof(sessions), "at least one session");
        if (workingSetMb < 1) throw new ArgumentOutOfRangeException(nameof(workingSetMb), "at least 1 MB");
        lock (_admitLock)
        {
            Volatile.Write(ref _maxSessions, sessions);
            Volatile.Write(ref _maxWorkingSetMb, workingSetMb);
        }
    }

    private static long CurrentWorkingSetMb()
    {
        using var p = Process.GetCurrentProcess();
        p.Refresh();
        return p.WorkingSet64 / 1024 / 1024;
    }

    private void ReturnBudget() => Interlocked.Decrement(ref _budgetUsed);

    /// <summary>
    /// Frees one idle session from any OTHER base. Never from the requesting base: evicting
    /// your own idle session to open a new one for yourself is net zero sessions plus a
    /// reconnect — milestone 2.2 caught a file base doing exactly that under pressure. The
    /// requester should wait for its own idle session instead, which Rent already does.
    /// </summary>
    private bool EvictOneIdleAnywhere(string requestingBase)
    {
        List<BasePool> pools;
        lock (_lock) pools = _pools.Values.ToList();
        foreach (var p in pools.Where(p => !p.Base.Name.Equals(requestingBase, StringComparison.OrdinalIgnoreCase))
                               .OrderBy(p => p.OldestIdleUtc ?? DateTime.MaxValue))
            if (p.RetireOneIdle()) return true;
        return false;
    }

    /// <summary>A base's configuration changed under its sessions (they were all retired): drop what was cached from its metadata.</summary>
    public event Action<string>? BaseStale;

    /// <summary>How often a session asks 1C whether the configuration changed under it (~2 ms a call).</summary>
    public static readonly TimeSpan StaleCheckEvery = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Borrows a session for one base and guarantees it goes back. A session the base's configuration has moved
    /// past is never used: checked before the work (at most once a second per session — a write after a pause is
    /// always checked), and an error that says so (v8srvr…/Config/…) retires every session of the base.
    /// </summary>
    public T Use<T>(string baseName, Func<SessionContext, T> work, CancellationToken ct = default)
    {
        var pool = PoolFor(baseName);
        var w = pool.Rent(ct);
        if (w.IsStale(StaleCheckEvery))
        {
            w.MarkBroken();
            pool.Return(w);
            Stale(pool);
            w = pool.Rent(ct);                                  // opened after the change
        }
        if (HostFaults.TakeHang(baseName) is var hang and > 0)
        {
            var real = work;
            work = c => { Thread.Sleep(hang); return real(c); };
        }
        try { return w.Execute(work, ct); }
        catch (OneCException oe) when (oe.IsSessionFatal)
        {
            w.MarkBroken();
            if (oe.IsStaleConfig) Stale(pool);
            throw;
        }
        finally { pool.Return(w); }
    }

    private void Stale(BasePool pool)
    {
        pool.MarkStale();
        try { BaseStale?.Invoke(pool.Base.Name); } catch { /* a listener's failure must not fail the read */ }
    }

    public void Use(string baseName, Action<SessionContext> work, CancellationToken ct = default)
        => Use<object?>(baseName, c => { work(c); return null; }, ct);

    public int SweepIdle()
    {
        if (_disposed) return 0;
        List<BasePool> pools;
        lock (_lock) pools = _pools.Values.ToList();
        var now = DateTime.UtcNow;
        return pools.Sum(p => p.Sweep(now));
    }

    public IReadOnlyList<PoolStats> Stats()
    {
        lock (_lock) return _pools.Values.Select(p => p.Stats()).ToList();
    }

    /// <summary>D55: calls of the base still inside 1C after their callers gave up (0 when it has no pool yet).</summary>
    public int HungCalls(string baseName)
    {
        BasePool? p;
        lock (_lock) _pools.TryGetValue(baseName, out p);
        return p?.Stats().Hung ?? 0;
    }

    internal int KillIdleConnectionsForTest(string baseName)
    {
        BasePool? p;
        lock (_lock) _pools.TryGetValue(baseName, out p);
        return p?.KillIdleConnectionsForTest() ?? 0;
    }

    internal long ProbeFailures(string baseName)
    {
        BasePool? p;
        lock (_lock) _pools.TryGetValue(baseName, out p);
        return p?.ProbeFailures ?? 0;
    }

    /// <summary>Drops every session for a base but keeps it registered.</summary>
    public void DrainBase(string baseName)
    {
        BasePool? p;
        lock (_lock) { _pools.Remove(baseName, out p); }
        p?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sweeper.Dispose();
        List<BasePool> pools;
        lock (_lock) { pools = _pools.Values.ToList(); _pools.Clear(); }
        foreach (var p in pools) p.Dispose();
        // The connector is deliberately not released: see ComActivator.SharedConnector.
    }
}
