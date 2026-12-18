using OneC.Host;
using OneC.Sessions;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// GPT review 2026-12-03, P0: the quiet attestation of a marker search must be established BEFORE the search, under a
/// fence no write passes, waiting ones included. Before the fix the counts were read after the search, so a write that
/// committed between the search and the count read as "nothing running" next to a "not found".
/// </summary>
public class WriteFenceTests
{
    private static OneCBase Server(string name) => new() { Name = name, ConnectionString = "Srvr=\"s\";Ref=\"r\";" };

    /// <summary>Runs <paramref name="work"/> on its own thread — never inlined onto the fence holder's thread, which
    /// passes its own fence (a Task waited on with .Result may run on the waiting thread).</summary>
    private static (Thread Thread, Func<Exception?> Error) OnThread(Action work)
    {
        Exception? error = null;
        var t = new Thread(() => { try { work(); } catch (Exception e) { error = e; } }) { IsBackground = true };
        t.Start();
        return (t, () => error);
    }

    /// <summary>
    /// The race, forced deterministically: the original write is inside its gate when the reconciliation starts and
    /// commits while the "search" runs. The fence's count was taken before the search, so it still says 1 — the
    /// attestation can never read "quiet" for a write that landed during the search.
    /// </summary>
    [Fact]
    public void AWriteThatCommitsDuringTheSearchIsStillCountedInFlight()
    {
        var gates = new WriteGates();
        var b = Server("fence-race");
        using var inside = new ManualResetEventSlim(false);
        using var commit = new ManualResetEventSlim(false);
        bool committed = false;
        var original = Task.Run(() => gates.Run(b, WriteKind.Create, TimeSpan.FromMinutes(1), () =>
        {
            inside.Set();
            commit.Wait();
            committed = true;                                  // the document lands in 1C here
            return 0;
        }, CancellationToken.None));
        Assert.True(inside.Wait(5000));

        int writing;
        using (var hold = gates.Quiesce(b.Name, TimeSpan.FromMilliseconds(200), CancellationToken.None))
        {
            writing = hold.Writing;
            // "The search" runs under the hold; the original write commits during it.
            commit.Set();
            Assert.True(original.Wait(5000));
            Assert.True(committed);
            Assert.Equal(0, gates.Running(b.Name));            // what the old code read after the search: "quiet"
        }
        Assert.Equal(1, writing);                              // the fenced count: not quiet, resolve refused
    }

    /// <summary>A write that arrives while the fence is closed waits (it is not counted, and it does not start); the
    /// holder's own search passes its own fence; after the hold the waiting write runs.</summary>
    [Fact]
    public void NoWriteStartsWhileTheFenceIsHeldButTheHoldersOwnSearchDoes()
    {
        var gates = new WriteGates();
        var b = Server("fence-hold");
        bool started = false;
        (Thread Thread, Func<Exception?> Error) late;
        using (var hold = gates.Quiesce(b.Name, TimeSpan.FromMilliseconds(100), CancellationToken.None))
        {
            Assert.Equal(0, hold.Writing);
            late = OnThread(() => gates.Run(b, WriteKind.Create, TimeSpan.FromSeconds(10), () => { started = true; return 1; }, CancellationToken.None));
            Assert.False(late.Thread.Join(300));               // held at the fence
            Assert.False(started);
            Assert.Equal(0, gates.InFlight(b.Name));           // not counted while it waits at the fence
            // The reconciliation's own marker search (same thread) goes through the gate.
            Assert.Equal(7, gates.Run(b, WriteKind.Create, TimeSpan.FromSeconds(1), () => 7, CancellationToken.None));
        }
        Assert.True(late.Thread.Join(5000));
        Assert.Null(late.Error());
        Assert.True(started);
    }

    /// <summary>A write waiting for its gate (not yet inside) is in flight too: the fence waits for it to leave.</summary>
    [Fact]
    public void AWriteWaitingForItsGateIsCountedAndDrained()
    {
        var gates = new WriteGates();
        var b = Server("fence-wait");
        using var holding = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        // Post's limit is 1: the first holds it, the second waits for the gate.
        var first = Task.Run(() => gates.Run(b, WriteKind.Post, TimeSpan.FromMinutes(1), () => { holding.Set(); release.Wait(); return 0; }, CancellationToken.None));
        Assert.True(holding.Wait(5000));
        var second = Task.Run(() => gates.Run(b, WriteKind.Post, TimeSpan.FromMinutes(1), () => 0, CancellationToken.None));
        Assert.True(SpinWait.SpinUntil(() => gates.InFlight(b.Name) == 2, 5000));   // it reached the gate and waits
        using (var hold = gates.Quiesce(b.Name, TimeSpan.FromMilliseconds(200), CancellationToken.None))
            Assert.Equal(2, hold.Writing);                     // the running one and the waiting one
        release.Set();
        Assert.True(Task.WaitAll(new Task[] { first, second }, 5000));
        using (var hold = gates.Quiesce(b.Name, TimeSpan.FromSeconds(2), CancellationToken.None))
            Assert.Equal(0, hold.Writing);                     // drained: quiet
    }

    /// <summary>
    /// GPT P0 (fence archive review): a reconciliation cancelled after it closed the fence but before the writes in
    /// flight drained must open the fence again — else every later write of the base waits at it and fails Busy.
    /// </summary>
    [Fact]
    public void ACancelledQuiesceOpensTheFenceAgain()
    {
        var gates = new WriteGates();
        var b = Server("fence-cancel");
        using var holding = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var running = Task.Run(() => gates.Run(b, WriteKind.Create, TimeSpan.FromMinutes(1), () => { holding.Set(); release.Wait(); return 0; }, CancellationToken.None));
        Assert.True(holding.Wait(5000));
        using var cancel = new CancellationTokenSource();
        Exception? error = null;
        var reconcile = OnThread(() =>
        {
            try { using var _ = gates.Quiesce(b.Name, TimeSpan.FromSeconds(30), cancel.Token); }
            catch (Exception e) { error = e; }
        });
        // The fence is closed and the reconciliation waits for the running write: a new write is held at the fence.
        bool lateStarted = false;
        var late = OnThread(() => gates.Run(b, WriteKind.Create, TimeSpan.FromSeconds(20), () => { lateStarted = true; return 1; }, CancellationToken.None));
        Assert.False(late.Thread.Join(300));
        Assert.False(lateStarted);
        cancel.Cancel();
        Assert.True(reconcile.Thread.Join(5000));
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        // Opened again: the held write starts while the original one is still running.
        Assert.True(late.Thread.Join(5000));
        Assert.Null(late.Error());
        Assert.True(lateStarted);
        release.Set();
        Assert.True(running.Wait(5000));
        using (var hold = gates.Quiesce(b.Name, TimeSpan.FromSeconds(2), CancellationToken.None))
            Assert.Equal(0, hold.Writing);
    }

    /// <summary>A write that cannot pass a held fence within its budget is Busy — nothing started, retryable.</summary>
    [Fact]
    public void AWriteThatCannotPassTheFenceIsBusyNotStarted()
    {
        var gates = new WriteGates();
        var b = Server("fence-busy");
        bool ran = false;
        using var hold = gates.Quiesce(b.Name, TimeSpan.FromMilliseconds(50), CancellationToken.None);
        WriteRejected? e = null;
        var other = OnThread(() => e = Assert.Throws<WriteRejected>(() =>
            WriteWait.Gated(gates, b, WriteKind.Create, DateTime.UtcNow.AddMilliseconds(200), s => { ran = true; return 1; }, CancellationToken.None)));
        Assert.True(other.Thread.Join(5000));
        Assert.Null(other.Error());
        Assert.NotNull(e);
        Assert.True(e!.InFlight);
        Assert.Contains("reconciled", e.Message);
        Assert.False(ran);
    }
}
