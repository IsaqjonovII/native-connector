using System.Collections.Concurrent;
using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

public enum WriteKind { Create, Update, Post, MarkDeleted, Delete }

/// <summary>
/// Per-base, per-operation concurrency ceilings for writes, separate from the session pool
/// cap. The numbers are the measured limits from DOTNET_ONEC_CONCURRENCY_RESEARCH.md
/// (DECISIONS D12): direct delete ran ~10× slower than create with a 9 s tail, and
/// mixed-type posting at K=4 failed 6 of 20. Gates are taken BEFORE renting a session, so a
/// queued post never sits on a session a read could use.
/// </summary>
public sealed class WriteGates
{
    private readonly ConcurrentDictionary<(string Base, WriteKind Kind), SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<string, int> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Fence> _fences = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// The base whose fence this THREAD holds: its own marker search (run synchronously on the same thread) passes the
    /// fence it closed. Thread-static, not AsyncLocal: a task started while the fence is held must not inherit the pass.
    /// </summary>
    [ThreadStatic] private static string? _fenceOwner;

    /// <summary>Writes of the base inside their gate now, any kind (D55, resolve_not_landed evidence).</summary>
    public int Running(string baseName) => _running.TryGetValue(baseName, out int n) ? n : 0;

    /// <summary>
    /// Per-base execution fence (GPT review 2026-12-03, resolve_not_landed). <see cref="InFlight"/> counts every
    /// write from the moment it asks for its gate — waiting ones too — until it leaves. While <see cref="Closed"/>,
    /// no new write enters (it waits within its own budget and is answered Busy, nothing started).
    /// </summary>
    private sealed class Fence
    {
        public int InFlight;
        public bool Closed;
    }

    /// <summary>
    /// What a closed fence proves: <see cref="Writing"/> writes of the base were still in flight (arrived, waiting or
    /// running) when <see cref="AtUtc"/> came, after waiting for them up to the drain budget. While held, nothing new
    /// enters — so a marker search run under it cannot be overtaken by a write of this process that commits after it.
    /// </summary>
    public sealed class FenceHold : IDisposable
    {
        private readonly WriteGates _owner;
        private readonly string _base;
        private readonly string? _previousOwner;
        private int _disposed;
        public int Writing { get; }
        public DateTime AtUtc { get; }

        internal FenceHold(WriteGates owner, string baseName, int writing, string? previousOwner)
        {
            (_owner, _base, Writing, AtUtc, _previousOwner) = (owner, baseName, writing, DateTime.UtcNow, previousOwner);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _fenceOwner = _previousOwner;
            _owner.Open(_base);
        }
    }

    private Fence FenceOf(string baseName) => _fences.GetOrAdd(baseName, _ => new Fence());

    /// <summary>Writes of the base in flight now — arrived, waiting for their gate, or running.</summary>
    public int InFlight(string baseName)
    {
        var f = FenceOf(baseName);
        lock (f) return f.InFlight;
    }

    /// <summary>
    /// Closes the base's fence: new writes stop entering, then waits up to <paramref name="drain"/> for the ones
    /// already in flight to leave. A second reconciliation of the same base waits for the first (within
    /// <paramref name="drain"/>; else Busy, nothing searched). The hold's <see cref="FenceHold.Writing"/> is the
    /// in-flight count at the end of the wait: 0 = nothing of this process was writing the base, and nothing will
    /// start until the hold is disposed.
    /// </summary>
    public FenceHold Quiesce(string baseName, TimeSpan drain, CancellationToken ct)
    {
        var f = FenceOf(baseName);
        var until = DateTime.UtcNow + drain;
        lock (f)
        {
            while (f.Closed)
            {
                if (!WaitPulse(f, until, ct))
                    throw WriteRejected.GateFull($"another reconciliation of '{baseName}' is running; try again");
            }
            f.Closed = true;
            try
            {
                while (f.InFlight > 0 && WaitPulse(f, until, ct)) { }
            }
            catch
            {
                // Cancelled (or anything else) before the hold exists: nobody would ever open the fence again and
                // every later write of the base would wait at it and fail Busy (GPT P0, 2026-12-03).
                f.Closed = false;
                Monitor.PulseAll(f);
                throw;
            }
            var previous = _fenceOwner;
            _fenceOwner = baseName;
            return new FenceHold(this, baseName, f.InFlight, previous);
        }
    }

    private void Open(string baseName)
    {
        var f = FenceOf(baseName);
        lock (f)
        {
            f.Closed = false;
            Monitor.PulseAll(f);
        }
    }

    /// <summary>Waits on the fence's monitor until pulsed or <paramref name="until"/>; false = time is up. Caller holds the lock.</summary>
    private static bool WaitPulse(Fence f, DateTime until, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var left = until - DateTime.UtcNow;
        if (left <= TimeSpan.Zero) return false;
        // Short slices so a cancel is seen without a registration on the monitor.
        Monitor.Wait(f, left < TimeSpan.FromMilliseconds(200) ? left : TimeSpan.FromMilliseconds(200));
        return true;
    }

    /// <summary>A write arrives: counted in flight unless the fence is closed — then it waits for it, within its budget.</summary>
    private void Arrive(Fence f, string baseName, DateTime until, CancellationToken ct)
    {
        lock (f)
        {
            while (f.Closed)
            {
                if (!WaitPulse(f, until, ct))
                    throw WriteRejected.GateFull($"'{baseName}' is being reconciled (a marker search for an uncertain write); nothing was written — try again");
            }
            f.InFlight++;
        }
    }

    private static void Leave(Fence f)
    {
        lock (f)
        {
            f.InFlight--;
            Monitor.PulseAll(f);
        }
    }

    public static int Limit(OneCBase b, WriteKind k) => k switch
    {
        WriteKind.Create => b.IsFile ? 2 : 4,
        WriteKind.Update => 2,
        WriteKind.MarkDeleted => 2,
        WriteKind.Post => 1,
        WriteKind.Delete => 1,
        _ => 1
    };

    public T Run<T>(OneCBase b, WriteKind k, TimeSpan timeout, Func<T> work, CancellationToken ct)
    {
        // One gate per (registered base, kind): bounded by configuration, not by traffic.
        var gate = _gates.GetOrAdd((b.Name.ToLowerInvariant(), k), _ => new SemaphoreSlim(Limit(b, k)));
        var until = DateTime.UtcNow + timeout;
        // The fence first (counted in flight while waiting for the gate); the holder's own search passes it.
        var fence = string.Equals(_fenceOwner, b.Name, StringComparison.OrdinalIgnoreCase) ? null : FenceOf(b.Name);
        if (fence is not null) Arrive(fence, b.Name, until, ct);
        try
        {
            var left = until - DateTime.UtcNow;
            if (!gate.Wait(left > TimeSpan.Zero ? left : TimeSpan.Zero, ct))
                // Nothing has started: a busy answer the caller may repeat (layer Busy), not a refusal.
                throw WriteRejected.GateFull($"{k} gate for '{b.Name}' stayed full for {timeout.TotalSeconds:F0}s (limit {Limit(b, k)})");
            _running.AddOrUpdate(b.Name, 1, (_, n) => n + 1);
            try { return work(); }
            finally
            {
                _running.AddOrUpdate(b.Name, 0, (_, n) => Math.Max(0, n - 1));
                gate.Release();
            }
        }
        // A call that outlives its caller is already counted hung by the session pool when its exception gets here
        // (SessionManager.Park → Abandon runs on the renter's thread before Use throws), so leaving the fence never
        // opens a window where the call is neither in flight nor hung.
        finally { if (fence is not null) Leave(fence); }
    }
}
