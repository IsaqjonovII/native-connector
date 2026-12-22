using OneC.Sessions;

namespace OneC.Host;

/// <summary>
/// One write's "has it started?" flag, shared by the caller and the session thread. Once the caller
/// gives up (<see cref="Abandon"/>), a work item still queued on the session thread can never start —
/// so "nothing started" stays true after it was reported.
/// </summary>
internal sealed class WriteStart
{
    private const int Waiting = 0, Started = 1, Abandoned = 2;
    private int _state;

    /// <summary>On the session thread, right before the write's first COM call: false = do not start.</summary>
    public bool TryStart(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) Interlocked.CompareExchange(ref _state, Abandoned, Waiting);
        return Interlocked.CompareExchange(ref _state, Started, Waiting) == Waiting;
    }

    /// <summary>The caller gave up: true when the work never started (and now never will).</summary>
    public bool Abandon()
    {
        Interlocked.CompareExchange(ref _state, Abandoned, Waiting);
        return Volatile.Read(ref _state) == Abandoned;
    }

    public bool HasStarted => Volatile.Read(ref _state) == Started;
}

/// <summary>
/// W3: the busy waits in front of a write — the marker stripe, then the base's write gate, then a
/// session — share ONE budget (<see cref="WriteService.GateTimeout"/>) and end at the command's deadline
/// at the latest. Before, stripe 2 min + gate 2 min could pass the 240 s command deadline: the host
/// answered Timeout, the supervisor reported the create <c>started:true</c> and the module marked it
/// <c>uncertain</c>, though nothing had reached 1C. Now a deadline (or a cancel) that fires before the
/// work begins is answered Busy — retryable, <c>started:false</c> — and Timeout is kept for work that
/// really began.
/// </summary>
internal static class WriteWait
{
    private static readonly AsyncLocal<DateTime?> StartByUtc = new();

    /// <summary>
    /// A live command's start deadline (the request's <c>startBy</c>) for every write this request runs, until the
    /// returned scope ends. Every write's wait budget ends there at the latest (<see cref="Budget"/>), so no live
    /// mutation — create, update, post, unpost, mark-deleted, catalog writes — begins after the time a person was promised.
    /// </summary>
    public static IDisposable StartBy(DateTime? utc)
    {
        var previous = StartByUtc.Value;
        StartByUtc.Value = utc;
        return new Restore(previous);
    }

    /// <summary>The wait budget of one write: <paramref name="gateTimeout"/> from now, cut at the request's start deadline.</summary>
    public static DateTime Budget(TimeSpan gateTimeout) => Cap(DateTime.UtcNow + gateTimeout);

    /// <summary><paramref name="untilUtc"/>, cut at the request's start deadline when that is earlier.</summary>
    public static DateTime Cap(DateTime untilUtc) => StartByUtc.Value is { } s && s < untilUtc ? s : untilUtc;

    private sealed class Restore(DateTime? previous) : IDisposable
    {
        public void Dispose() => StartByUtc.Value = previous;
    }

    public static TimeSpan Left(DateTime untilUtc)
    {
        var t = untilUtc - DateTime.UtcNow;
        return t > TimeSpan.Zero ? t : TimeSpan.Zero;
    }

    /// <summary>Takes the marker stripe within the shared budget: full → marker in flight; deadline → not started. Both Busy.</summary>
    public static void EnterStripe(SemaphoreSlim stripe, string marker, DateTime untilUtc, CancellationToken ct)
    {
        bool got;
        try { got = stripe.Wait(Left(untilUtc), ct); }
        catch (OperationCanceledException) { throw NotStarted($"another write with marker '{marker}' was still running"); }
        if (!got) throw WriteRejected.MarkerInFlight(marker);
    }

    /// <summary>
    /// <paramref name="use"/> inside the write gate, with what is left of the budget. <paramref name="use"/>
    /// must call <see cref="WriteStart.TryStart"/> on the session thread before the first COM call of the
    /// write and not start when it says false.
    /// </summary>
    public static T Gated<T>(WriteGates gates, OneCBase b, WriteKind kind, DateTime untilUtc,
                             Func<WriteStart, T> use, CancellationToken ct)
    {
        var start = new WriteStart();
        try { return gates.Run(b, kind, Left(untilUtc), () => use(start), ct); }
        catch (OperationCanceledException) when (start.Abandon())
        {
            throw NotStarted($"waiting for the {kind} gate or a session of '{b.Name}'");
        }
    }

    internal static WriteRejected NotStarted(string what) =>
        WriteRejected.GateFull($"the command's deadline passed before the write started ({what}); nothing was written — try again");
}
