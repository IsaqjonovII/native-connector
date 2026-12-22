using System.Collections.Concurrent;
using System.Diagnostics;
using OneC.Interop;

namespace OneC.Sessions;

/// <summary>
/// What a unit of work sees: the live 1C connection plus the error context to stamp on
/// anything that goes wrong. Every COM object reached from <see cref="Connection"/> is
/// created on this worker's thread and must be released there — put it in a ComScope.
/// </summary>
public sealed class SessionContext
{
    public required object Connection { get; init; }
    public required ErrorContext Error { get; init; }
    public required int SessionId { get; init; }
    public required OneCBase Base { get; init; }
}

/// <summary>
/// One 1C session pinned to one dedicated thread. Every call into this session — including
/// the Connect that opens it and the release that closes it — runs on that thread, so a
/// wrong-thread COM release is structurally impossible rather than merely discouraged.
/// </summary>
public sealed class SessionWorker : IDisposable
{
    // Bounded on principle. Only the one caller holding this session from the pool can
    // enqueue, and Execute blocks until its item finishes, so the real depth is 1.
    private readonly BlockingCollection<Action> _queue = new(new ConcurrentQueue<Action>(), 8);
    private readonly Thread _thread;
    private readonly object _connector;
    private readonly ManualResetEventSlim _ready = new(false);

    private object? _connection;
    private Exception? _startupError;
    private volatile bool _broken;
    private volatile bool _disposed;
    private volatile bool _abandoned;
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _handleVotes;

    public int Id { get; }
    public OneCBase Base { get; }
    public long ConnectMs { get; private set; }
    /// <summary>Time spent queued on the machine-wide file-connect lock (file bases only).</summary>
    public long LockWaitMs { get; private set; }
    public DateTime LastUsedUtc { get; private set; } = DateTime.UtcNow;
    public long OperationCount { get; private set; }
    public string? PlatformVersion { get; private set; }
    public bool IsBroken => _broken;

    /// <summary>
    /// A call (or the Connect) outlived the caller that waited for it: the session thread is still inside 1C and
    /// may never come back. Such a session is never reused or joined on a caller's thread (DECISIONS D55).
    /// </summary>
    public bool IsAbandoned => _abandoned;

    /// <summary>Completes when the session thread has ended — its 1C connection, if any, released.</summary>
    public Task Exited => _exited.Task;

    /// <summary>Tests only: replaces the 1C Connect and its first touch (a fake connection, a delay, a throw).</summary>
    private Func<OneCBase, object>? _connectForTest;

    private SessionWorker(object connector, OneCBase b, int id)
    {
        _connector = connector;
        Base = b;
        Id = id;
        _thread = new Thread(Pump, 1024 * 1024)
        {
            IsBackground = true,
            Name = $"onec-session-{b.Name}-{id}"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>Opens the session. Throws <see cref="OneCException"/> if 1C refuses.</summary>
    public static SessionWorker Open(object connector, OneCBase b, int id) =>
        Open(connector, b, id, Timeout.InfiniteTimeSpan, _ => { });

    /// <summary>
    /// Opens the session, waiting at most <paramref name="wait"/> (or until <paramref name="ct"/>). A Connect still
    /// running then cannot be interrupted: the worker is handed to <paramref name="stillConnecting"/> — it goes on
    /// connecting on its own thread and its owner decides what a late session is for — and the caller gets a
    /// retryable <see cref="ErrorCategory.Unresponsive"/> error (or the cancellation).
    /// </summary>
    public static SessionWorker Open(object connector, OneCBase b, int id, TimeSpan wait,
                                     Action<SessionWorker> stillConnecting, CancellationToken ct = default,
                                     Func<OneCBase, object>? connectForTest = null)
    {
        var w = new SessionWorker(connector, b, id) { _connectForTest = connectForTest };
        w._thread.Start();
        bool ready;
        try { ready = w._ready.Wait(wait, ct); }
        catch (OperationCanceledException)
        {
            w._abandoned = true;
            stillConnecting(w);
            throw;
        }
        if (!ready)
        {
            w._abandoned = true;
            stillConnecting(w);
            throw OneCException.Host(
                $"connect to '{b.Name}' did not finish within {wait.TotalSeconds:F0}s; it goes on in the background " +
                "and no other session is opened for this base meanwhile", new ErrorContext(b.Name, null), "Connect",
                category: ErrorCategory.Unresponsive, retryable: true);
        }
        if (w._startupError is not null)
        {
            w.Dispose();
            throw w._startupError;
        }
        return w;
    }

    /// <summary>A Connect that outlived its first caller finished well: the session is an ordinary one again.</summary>
    internal void Adopt() => _abandoned = false;

    /// <summary>Whether the Connect has finished, and its error if it failed (for a worker handed to its owner unconnected).</summary>
    public (bool Done, Exception? Error) ConnectState => (_ready.IsSet, _startupError);

    /// <summary>Completes when the Connect has finished, either way.</summary>
    public Task Connected => _connectedTask.Task;
    private readonly TaskCompletionSource _connectedTask = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Pump()
    {
        try
        {
            try { PumpCore(); }
            catch (ObjectDisposedException) { /* the queue went away under a thread that came back late */ }
        }
        finally
        {
            _connectedTask.TrySetResult();
            _exited.TrySetResult();
            ReleaseHandles();
        }
    }

    /// <summary>
    /// The queue and the ready event are disposed by whichever of <see cref="Dispose"/> and the session thread comes
    /// last: a thread abandoned inside 1C may come back long after Dispose, and must not find them gone.
    /// </summary>
    private void ReleaseHandles()
    {
        if (Interlocked.Increment(ref _handleVotes) != 2) return;
        _queue.Dispose();
        _ready.Dispose();
    }

    private void PumpCore()
    {
        var ctx = new ErrorContext(Base.Name, null);
        try
        {
            if (_connectForTest is { } fake)
            {
                var sw = Stopwatch.StartNew();
                _connection = fake(Base);
                ConnectMs = sw.ElapsedMilliseconds;
            }
            else ConnectToOneC(ctx);
        }
        catch (Exception ex)
        {
            _startupError = ex as OneCException
                            ?? OneCException.Host(ex.Message, ctx, "Connect", inner: ex);
        }
        finally
        {
            _ready.Set();
            _connectedTask.TrySetResult();
        }

        if (_startupError is not null) return;

        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try { work(); } catch { /* each item captures its own outcome */ }
        }

        // Shutdown runs here, on the creating thread, which is the whole point.
        if (_connection is not null)
        {
            using var r = ComRef.Own(_connection, $"connection[{Base.Name}#{Id}]");
            _connection = null;
        }
    }

    private void ConnectToOneC(ErrorContext ctx)
    {
        var sw = Stopwatch.StartNew();
        if (Base.IsFile)
        {
            // Old adapter parity (main.os:2177 ФайловаяБазаДоступна): a missing file base is
            // answered from the file system, never by a failing COM Connect — which is also
            // the call path that once crashed the process (DECISIONS D27).
            string? dir = Base.FilePath;
            if (string.IsNullOrWhiteSpace(dir) || !File.Exists(Path.Combine(dir, "1Cv8.1CD")))
                // Retryable and NOT "not found": a share or disk that is briefly away must not read as
                // "this table does not exist" (it switched tables off with complete coverage).
                throw OneCException.Host($"1Cv8.1CD not found at: {dir}", ctx, "Connect",
                                         category: ErrorCategory.Path, retryable: true);
        }

        // File-base Connects queue machine-wide (FileConnectLock); server Connects never wait.
        using (Base.IsFile ? FileConnectLock.Acquire() : null)
        {
            LockWaitMs = sw.ElapsedMilliseconds;
            // Vtable, not IDispatch: the connector's IDispatch needs the registered type
            // library (ConnectorApi), and the host must not depend on registry state.
            _connection = ConnectorApi.Connect(_connector, Base.ConnectionString, ctx);
        }
        ConnectMs = sw.ElapsedMilliseconds;
        PlatformVersion = ReadPlatformVersion(_connection, ctx);
        // A Connect that returned is not yet a working session: rights, licence and role failures often show
        // only on the first real call (old adapter main.os:1081). Touched here, its error becomes the startup
        // error — with its category, and counted by the pool's breaker — instead of a pooled session that
        // fails every request.
        using (var scope = new ComScope())
        {
            var md = scope.Track(Dispatch.Get(_connection, "Метаданные", ctx), "Метаданные");
            Dispatch.GetString(md, "Имя", ctx);
        }
    }

    private static string? ReadPlatformVersion(object connection, ErrorContext ctx)
    {
        try
        {
            using var scope = new ComScope();
            var si = scope.Track(Dispatch.Call(connection, "NewObject", ctx, "СистемнаяИнформация"),
                                 "СистемнаяИнформация");
            return Dispatch.GetString(si, "ВерсияПриложения", ctx);
        }
        catch { return null; }
    }

    /// <summary>Runs <paramref name="work"/> on this session's thread and returns its result.</summary>
    public T Execute<T>(Func<SessionContext, T> work, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_connection is null)
            throw OneCException.Host("session is not connected", new ErrorContext(Base.Name, PlatformVersion), "Execute");

        var ctx = new SessionContext
        {
            Connection = _connection,
            Error = new ErrorContext(Base.Name, PlatformVersion),
            SessionId = Id,
            Base = Base
        };

        // Not disposed when the caller gives up: the item may still set it from the session thread.
        var done = new ManualResetEventSlim(false);
        T result = default!;
        Exception? error = null;
        int state = 0;                                          // 0 queued, 1 running, 2 dropped before it ran

        _queue.Add(() =>
        {
            if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;   // its caller gave up before it started
            Interlocked.Exchange(ref _busySinceTicks, DateTime.UtcNow.Ticks);
            try { result = work(ctx); }
            catch (Exception ex)
            {
                error = ex;
                if (ex is OneCException oe && oe.IsSessionFatal) _broken = true;
                if (ex is System.Runtime.InteropServices.InvalidComObjectException) _broken = true;
            }
            finally
            {
                Interlocked.Exchange(ref _busySinceTicks, 0);
                done.Set();
            }
        }, ct);

        try { done.Wait(ct); }
        catch (OperationCanceledException)
        {
            // The work item is still queued or running on the session thread. Handing this
            // session back to the pool would let that item fire under the next renter, so
            // the session is retired instead. One that already runs is inside 1C, where it
            // cannot be interrupted: the session is abandoned, never joined (D55).
            _broken = true;
            if (Interlocked.CompareExchange(ref state, 2, 0) != 0) _abandoned = true;
            throw;
        }
        done.Dispose();
        LastUsedUtc = DateTime.UtcNow;
        OperationCount++;
        // Keeps the session thread's stack; a bare `throw error` would restart it here.
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return result;
    }

    public void Execute(Action<SessionContext> work, CancellationToken ct = default)
        => Execute<object?>(c => { work(c); return null; }, ct);

    public void MarkBroken() => _broken = true;

    private long _busySinceTicks;

    /// <summary>When the call now running on the session thread started; null when it is idle.</summary>
    public DateTime? BusySinceUtc =>
        Interlocked.Read(ref _busySinceTicks) is var t and > 0 ? new DateTime(t, DateTimeKind.Utc) : null;

    public DateTime OpenedUtc { get; } = DateTime.UtcNow;
    private DateTime _staleCheckedUtc = DateTime.MinValue;
    private bool _staleCheckOff;

    /// <summary>
    /// Has the base's configuration changed under this session (a dynamic update)? 1C's own
    /// <c>КонфигурацияБазыДанныхИзмененаДинамически()</c>, at most once per <paramref name="every"/>; the cheap
    /// probe (<see cref="Probe"/>) still answers on such a session, while writes fail with v8srvr…/Config/… errors
    /// (old adapter main.os:1118 СессияОтстаётОтКонфигурации). A check that throws on a session younger than
    /// 60 s is switched off for it (the old adapter's guard: some configurations refuse the call); on an older
    /// session a throw counts as stale.
    /// </summary>
    public bool IsStale(TimeSpan every)
    {
        if (_staleCheckOff || _broken || _disposed || _connection is null) return false;
        var now = DateTime.UtcNow;
        if (now - _staleCheckedUtc < every) return false;
        _staleCheckedUtc = now;
        try
        {
            return Execute(ctx => Dispatch.Call(ctx.Connection, "КонфигурацияБазыДанныхИзмененаДинамически", ctx.Error) is true);
        }
        catch (Exception)
        {
            if (now - OpenedUtc < TimeSpan.FromSeconds(60)) { _staleCheckOff = true; return false; }
            return true;
        }
    }

    /// <summary>
    /// Is the 1C session still alive? A metadata read on the session thread — the old adapter's
    /// СоединениеЖиво check (main.os:882). False, and the session is marked broken, if it fails.
    /// </summary>
    public bool Probe()
    {
        if (_broken || _disposed || _connection is null) return false;
        try
        {
            Execute(ctx =>
            {
                using var scope = new ComScope();
                scope.Track(Dispatch.Get(ctx.Connection, "Метаданные", ctx.Error), "Метаданные");
            });
            return true;
        }
        catch (Exception)
        {
            _broken = true;
            return false;
        }
    }

    /// <summary>Test hook: release the connection behind the pool's back, as a dead server would.</summary>
    internal void KillConnectionForTest() =>
        Execute(_ =>
        {
            var c = _connection;
            if (c is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(c);
        });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.CompleteAdding();
        // An abandoned session's thread is inside 1C and may never come back: it is never waited for on a
        // caller's thread. It ends on its own (releasing its connection there) when 1C answers, or with the process.
        if (!_abandoned && _thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(30));
        ReleaseHandles();
    }
}
