using System.Text.Json.Nodes;
using OneC.Interop;
using OneC.Sessions;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// D55: a base that stops answering. A 1C call cannot be interrupted, so a call that outlives its caller keeps its
/// thread (and budget) until it ends; the base then takes no work — renters fail at once, retryable, nothing started —
/// instead of opening replacement sessions that hang the same way. A Connect that outlives its caller goes on in the
/// background and joins the pool. No 1C here: the pool runs on a fake connection.
/// </summary>
public sealed class HungBaseTests
{
    private int _budget;

    private BasePool Pool(Func<OneCBase, object> connect, TimeSpan? connectWait = null) =>
        new(new object(),
            new OneCBase { Name = "kan", ConnectionString = "Srvr=\"x\";Ref=\"kan\";", MaxConcurrencyOverride = 2 },
            new PoolOptions { ConnectWait = connectWait ?? TimeSpan.FromSeconds(30), RentTimeout = TimeSpan.FromSeconds(5),
                              ValidateIdleAfter = TimeSpan.FromHours(1) },
            _ => { Interlocked.Increment(ref _budget); return null; },
            () => Interlocked.Decrement(ref _budget),
            _ => { })
        { ConnectForTest = connect };

    private static async Task Eventually(Func<bool> ok)
    {
        for (int i = 0; i < 200 && !ok(); i++) await Task.Delay(25);
        Assert.True(ok());
    }

    /// <summary>A call whose caller gives up only once it is inside "1C" (a fixed timer can fire before the session
    /// thread starts it under load, and a call cancelled before it starts is not hung).</summary>
    private static async Task CancelInside1C(SessionWorker w, ManualResetEventSlim answer, ManualResetEventSlim? inside = null)
    {
        using var started = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        var call = Task.Run(() => w.Execute(_ => { started.Set(); inside?.Set(); answer.Wait(); }, cts.Token));
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task ACallThatOutlivesItsCallerHoldsItsBudgetAndTheBaseStopsTakingWorkUntilItReturns()
    {
        using var pool = Pool(_ => new object());
        using var inside1C = new ManualResetEventSlim(false);
        using var answer = new ManualResetEventSlim(false);

        var w = pool.Rent();
        await CancelInside1C(w, answer, inside1C);
        Assert.True(w.IsAbandoned);
        pool.Return(w);                                         // must not wait for the hung thread

        var s = pool.Stats();
        Assert.Equal((1, 0, PoolStates.Unavailable), (s.Hung, s.Live, s.State));
        Assert.NotNull(s.HungSinceUtc);
        Assert.Equal(1, Volatile.Read(ref _budget));            // the hung session still costs its budget

        var t0 = DateTime.UtcNow;
        var refused = Assert.Throws<OneCException>(() => pool.Rent());
        Assert.True(DateTime.UtcNow - t0 < TimeSpan.FromSeconds(1));
        Assert.Equal(ErrorCategory.Unresponsive, refused.Category);
        Assert.True(refused.IsRetryable);
        Assert.Contains("not answering", refused.Message);
        Assert.Equal(1, pool.Stats().Created);                  // no replacement session was opened

        answer.Set();                                           // 1C finally answers
        await w.Exited.WaitAsync(TimeSpan.FromSeconds(5));
        await Eventually(() => pool.Stats().Hung == 0 && Volatile.Read(ref _budget) == 0);
        Assert.Equal(PoolStates.Healthy, pool.Stats().State);

        var again = pool.Rent();                                // takes work again
        Assert.Equal(42, again.Execute(_ => 42));
        pool.Return(again);
    }

    [Fact]
    public async Task AConnectThatOutlivesItsCallerGoesOnAndJoinsThePool()
    {
        using var connecting = new ManualResetEventSlim(false);
        using var finish = new ManualResetEventSlim(false);
        int connects = 0;
        using var pool = Pool(_ => { Interlocked.Increment(ref connects); connecting.Set(); finish.Wait(); return new object(); },
                              connectWait: TimeSpan.FromMilliseconds(200));

        var first = Assert.Throws<OneCException>(() => pool.Rent());
        Assert.Equal(ErrorCategory.Unresponsive, first.Category);
        Assert.True(first.IsRetryable);
        Assert.True(connecting.Wait(TimeSpan.FromSeconds(5)));  // the session thread may start late under load
        Assert.Equal(1, Volatile.Read(ref _budget));            // the running Connect keeps its slot
        Assert.Equal(PoolStates.Unavailable, pool.Stats().State);
        Assert.NotNull(pool.Stats().ConnectingMs);

        // Past its wait, nobody starts a second Connect: the next renter is refused at once.
        Assert.Equal(ErrorCategory.Unresponsive, Assert.Throws<OneCException>(() => pool.Rent()).Category);
        Assert.Equal(1, Volatile.Read(ref connects));

        finish.Set();                                           // the Connect ends well: the session joins the pool
        await Eventually(() => pool.Stats().Idle == 1);
        var s = pool.Stats();
        Assert.Equal((1, 1L, PoolStates.Healthy), (s.Live, s.Created, s.State));
        Assert.Null(s.ConnectingMs);

        var w = pool.Rent();
        Assert.Equal(7, w.Execute(_ => 7));
        pool.Return(w);
        Assert.Equal(1, Volatile.Read(ref connects));           // it was that session, not a new one
        Assert.Equal(1, Volatile.Read(ref _budget));
    }

    [Fact]
    public async Task AHandedOffConnectKeepsItsMemoryReservationUntilItEnds()
    {
        using var connecting = new ManualResetEventSlim(false);
        using var finish = new ManualResetEventSlim(false);
        int released = 0;
        using var pool = new BasePool(new object(),
            new OneCBase { Name = "kan", ConnectionString = "Srvr=\"x\";Ref=\"kan\";", MaxConcurrencyOverride = 2 },
            new PoolOptions { ConnectWait = TimeSpan.FromMilliseconds(200), RentTimeout = TimeSpan.FromSeconds(5),
                              ValidateIdleAfter = TimeSpan.FromHours(1) },
            _ => null, () => { }, _ => Interlocked.Increment(ref released))
        { ConnectForTest = _ => { connecting.Set(); finish.Wait(); return new object(); } };

        Assert.Equal(ErrorCategory.Unresponsive, Assert.Throws<OneCException>(() => pool.Rent()).Category);
        Assert.True(connecting.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, Volatile.Read(ref released));           // still connecting: its estimated cost stays reserved
        finish.Set();
        await Eventually(() => pool.Stats().Idle == 1);
        Assert.Equal(1, Volatile.Read(ref released));           // released once, when the Connect ended
    }

    [Fact]
    public async Task EverySlowConnectIsTrackedNotJustTheLastOneHandedOff()
    {
        using var slowA = new ManualResetEventSlim(false);
        using var slowB = new ManualResetEventSlim(false);
        using var entered = new CountdownEvent(2);
        int connects = 0;
        using var pool = new BasePool(new object(),
            new OneCBase { Name = "kan", ConnectionString = "Srvr=\"x\";Ref=\"kan\";", MaxConcurrencyOverride = 3 },
            new PoolOptions { ConnectWait = TimeSpan.FromMilliseconds(300), SlowConnect = TimeSpan.FromSeconds(30),
                              RentTimeout = TimeSpan.FromSeconds(5), ValidateIdleAfter = TimeSpan.FromHours(1) },
            _ => null, () => { }, _ => { })
        {
            ConnectForTest = _ =>
            {
                int n = Interlocked.Increment(ref connects);
                if (n == 1) return new object();                // the warm session
                entered.Signal();
                (n == 2 ? slowA : slowB).Wait();
                return new object();
            }
        };
        var busy = pool.Rent();                                 // a working session: two quick connects may overlap
        var renters = Enumerable.Range(0, 2).Select(_ => Task.Run(() => Assert.Throws<OneCException>(() => pool.Rent()))).ToArray();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        await Task.WhenAll(renters);                            // both handed off to the background

        slowB.Set();                                            // one ends; the other still runs
        await Eventually(() => pool.Stats().Live == 2);
        Assert.NotNull(pool.Stats().ConnectingMs);
        Assert.Equal(PoolStates.Degraded, pool.Stats().State);

        slowA.Set();
        await Eventually(() => pool.Stats().Live == 3);
        Assert.Null(pool.Stats().ConnectingMs);
        pool.Return(busy);
    }

    private BasePool EcoPool(Func<OneCBase, object> connect, TimeSpan slowConnect, int maxSessions = 2) =>
        new(new object(),
            new OneCBase { Name = "eco", ConnectionString = "Srvr=\"x\";Ref=\"eco\";", MaxConcurrencyOverride = maxSessions },
            new PoolOptions { ConnectWait = TimeSpan.FromSeconds(10), SlowConnect = slowConnect,
                              RentTimeout = TimeSpan.FromSeconds(10), ValidateIdleAfter = TimeSpan.FromHours(1) },
            _ => { Interlocked.Increment(ref _budget); return null; }, () => Interlocked.Decrement(ref _budget), _ => { })
        { ConnectForTest = connect };

    [Fact]
    public async Task AColdBasesFirstConnectIsWaitedForNotDoubled()
    {
        using var finish = new ManualResetEventSlim(false);
        int connects = 0;
        using var pool = EcoPool(_ => { Interlocked.Increment(ref connects); finish.Wait(); return new object(); },
                                 slowConnect: TimeSpan.FromMinutes(1));

        // Both renters arrive at once on a base with no session yet (live: two 245 s Connects to eco at t=0).
        var first = Task.Run(() => pool.Rent());
        var second = Task.Run(() => pool.Rent());
        await Eventually(() => Volatile.Read(ref connects) == 1);
        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref connects));           // the other renter waits instead of connecting too
        finish.Set();
        var done = await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        var a = await done;
        pool.Return(a);                                         // handed to the waiting renter
        var b = await (done == first ? second : first).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(a, b);
        Assert.Equal(1, Volatile.Read(ref connects));
        pool.Return(b);
    }

    [Fact]
    public async Task ASlowExtraConnectOnAWorkingBaseOnlyDegradesIt()
    {
        using var finish = new ManualResetEventSlim(false);
        int connects = 0;
        using var pool = new BasePool(new object(),
            new OneCBase { Name = "eco", ConnectionString = "Srvr=\"x\";Ref=\"eco\";", MaxConcurrencyOverride = 2 },
            new PoolOptions { ConnectWait = TimeSpan.FromMilliseconds(200), RentTimeout = TimeSpan.FromSeconds(5),
                              ValidateIdleAfter = TimeSpan.FromHours(1) },
            _ => { Interlocked.Increment(ref _budget); return null; }, () => Interlocked.Decrement(ref _budget), _ => { })
        { ConnectForTest = _ => { if (Interlocked.Increment(ref connects) > 1) finish.Wait(); return new object(); } };
        var working = pool.Rent();                              // a long write holds the base's one session

        // A second renter opens another session; that Connect outlives its wait and goes on in the background.
        Assert.Equal(ErrorCategory.Unresponsive, Assert.Throws<OneCException>(() => pool.Rent()).Category);
        var s = pool.Stats();
        Assert.Equal(PoolStates.Degraded, s.State);             // not unavailable: the base still has a working session
        Assert.NotNull(s.ConnectingMs);

        var next = Task.Run(() => pool.Rent());                 // waits for the working session, is not refused
        pool.Return(working);
        Assert.Same(working, await next.WaitAsync(TimeSpan.FromSeconds(5)));
        finish.Set();
        await Eventually(() => pool.Stats().Live == 2);
        pool.Return(working);
    }

    [Fact]
    public async Task ARenterThatWaitedOutAnotherOnesConnectGetsARetryableRefusal()
    {
        using var finish = new ManualResetEventSlim(false);
        using var pool = new BasePool(new object(),
            new OneCBase { Name = "eco", ConnectionString = "Srvr=\"x\";Ref=\"eco\";", MaxConcurrencyOverride = 2 },
            new PoolOptions { ConnectWait = TimeSpan.FromSeconds(10), RentTimeout = TimeSpan.FromMilliseconds(300),
                              ValidateIdleAfter = TimeSpan.FromHours(1) },
            _ => { Interlocked.Increment(ref _budget); return null; }, () => Interlocked.Decrement(ref _budget), _ => { })
        { ConnectForTest = _ => { finish.Wait(); return new object(); } };
        var first = Task.Run(() => pool.Rent());
        await Eventually(() => pool.Stats().ConnectingMs is not null);

        var refused = Assert.Throws<OneCException>(() => pool.Rent());   // live: HTTP 500 after 60 s, not retryable
        Assert.Equal(ErrorCategory.Unresponsive, refused.Category);
        Assert.True(refused.IsRetryable);
        Assert.Contains("still connecting", refused.Message);
        finish.Set();
        pool.Return(await first.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ASlowConnectOnAWarmBaseIsWaitedForNotDoubled()
    {
        using var finish = new ManualResetEventSlim(false);
        int connects = 0;
        using var pool = EcoPool(_ => { if (Interlocked.Increment(ref connects) > 1) finish.Wait(); return new object(); },
                                 slowConnect: TimeSpan.FromMilliseconds(100), maxSessions: 4);
        var busy = pool.Rent();                                 // warm base, its one session in use

        var second = Task.Run(() => pool.Rent());               // may open a second session: quick ones overlap
        await Eventually(() => Volatile.Read(ref connects) == 2);
        await Task.Delay(300);                                  // that Connect is now slow
        var third = Task.Run(() => pool.Rent());
        await Task.Delay(300);
        Assert.Equal(2, Volatile.Read(ref connects));           // the third renter does not start a third Connect
        pool.Return(busy);                                      // ...and gets the session handed back instead
        Assert.Same(busy, await third.WaitAsync(TimeSpan.FromSeconds(5)));
        finish.Set();
        pool.Return(await second.WaitAsync(TimeSpan.FromSeconds(5)));
        pool.Return(busy);
        Assert.Equal(2, Volatile.Read(ref connects));
    }

    [Fact]
    public async Task ARunningConnectShowsInTheStatsAndASlowOneDegradesTheBase()
    {
        using var finish = new ManualResetEventSlim(false);
        using var pool = EcoPool(_ => { finish.Wait(); return new object(); }, slowConnect: TimeSpan.FromMilliseconds(200));
        var renter = Task.Run(() => pool.Rent());
        await Eventually(() => pool.Stats().ConnectingMs is not null);
        Assert.Equal(PoolStates.Healthy, pool.Stats().State);   // a connect under SlowConnect is normal
        await Eventually(() => pool.Stats().State == PoolStates.Degraded);
        Assert.Contains("a connect has been running", pool.Stats().StateReason);
        finish.Set();
        pool.Return(await renter.WaitAsync(TimeSpan.FromSeconds(5)));
        var s = pool.Stats();
        Assert.Equal((PoolStates.Healthy, (long?)null), (s.State, s.ConnectingMs));
        Assert.True(s.LastConnectMs >= 200);
    }

    [Fact]
    public void ABaseSlowToOpenKeepsItsNewestSessionLonger()
    {
        using var slow = EcoPool(_ => { Thread.Sleep(150); return new object(); }, slowConnect: TimeSpan.FromMilliseconds(50));
        using var quick = EcoPool(_ => new object(), slowConnect: TimeSpan.FromMilliseconds(50));
        slow.Return(slow.Rent());
        quick.Return(quick.Rent());
        var now = DateTime.UtcNow;

        Assert.Equal(1, quick.Sweep(now + TimeSpan.FromMinutes(10)));   // ordinary IdleTimeout: 5 min
        Assert.Equal(0, slow.Sweep(now + TimeSpan.FromMinutes(10)));    // kept: the next Connect would be slow again
        Assert.Equal(1, slow.Sweep(now + TimeSpan.FromMinutes(61)));    // SlowBaseIdleTimeout: 60 min
    }

    [Fact]
    public async Task ALateConnectThatFailsGivesItsBudgetBackAndCountsForTheBreaker()
    {
        using var finish = new ManualResetEventSlim(false);
        using var pool = Pool(_ => { finish.Wait(); throw OneCException.Host("no licence", new ErrorContext("kan", null), "Connect"); },
                              connectWait: TimeSpan.FromMilliseconds(100));
        Assert.Throws<OneCException>(() => pool.Rent());
        finish.Set();
        await Eventually(() => pool.Stats().ConnectingMs is null && Volatile.Read(ref _budget) == 0);
        var s = pool.Stats();
        Assert.Equal((0, 1), (s.Live, s.ConnectFailuresInARow));
        Assert.Equal("no licence", s.LastConnectError);
        Assert.Equal(PoolStates.Degraded, s.State);
    }

    [Fact]
    public void AnOrdinaryTimeoutBeforeTheCallStartedDoesNotHangTheBase()
    {
        using var pool = Pool(_ => new object());
        var w = pool.Rent();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => w.Execute(_ => 1, cts.Token));
        Assert.False(w.IsAbandoned);
        pool.Return(w);
        Assert.Equal((0, PoolStates.Healthy), (pool.Stats().Hung, pool.Stats().State));
    }

    [Fact]
    public async Task PoolEventsAreWrittenForConnectsHungCallsAndRetirements()
    {
        string name = "log" + Guid.NewGuid().ToString("N")[..8];
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        string tag = $" base={name}";
        PoolLog.Sink = e => { int i = e.IndexOf(tag, StringComparison.Ordinal); if (i > 0) seen.Enqueue(e[..i] + e[(i + tag.Length)..]); };
        try
        {
            using var answer = new ManualResetEventSlim(false);
            using var pool = new BasePool(new object(),
                new OneCBase { Name = name, ConnectionString = "Srvr=\"x\";Ref=\"x\";", MaxConcurrencyOverride = 2 },
                new PoolOptions { ConnectWait = TimeSpan.FromSeconds(10), RentTimeout = TimeSpan.FromSeconds(5),
                                  ValidateIdleAfter = TimeSpan.FromHours(1) },
                _ => null, () => { }, _ => { })
            { ConnectForTest = _ => new object() };
            var w = pool.Rent();
            await CancelInside1C(w, answer);
            pool.Return(w);
            answer.Set();
            await w.Exited.WaitAsync(TimeSpan.FromSeconds(5));
            await Eventually(() => pool.Stats().Hung == 0);         // released by a continuation of the thread's exit
            pool.Return(pool.Rent());
            pool.Sweep(DateTime.UtcNow + TimeSpan.FromHours(2));
            await Eventually(() => seen.Any(e => e.StartsWith("hung_returned")));
            var log = seen.ToArray();
            Assert.Contains(log, e => e == "connect_start sessions=0");
            Assert.Contains(log, e => e.StartsWith("connect_end session=") && e.Contains(" ms="));
            Assert.Contains(log, e => e.StartsWith("call_hung session=") && e.Contains(" hung=1"));
            Assert.Contains(log, e => e.StartsWith("hung_returned session="));
            Assert.Contains(log, e => e.StartsWith("session_closed session=") && e.Contains(" reason=idle"));
        }
        finally { PoolLog.Sink = null; }
    }

    [Fact]
    public void TheSupervisorReadsThePoolsState()
    {
        var stats = JsonNode.Parse("""
            {"pools":[{"baseName":"eco","connectFailuresInARow":0,"breakerOpen":false,"hung":1,"state":"unavailable",
                       "stateReason":"'eco' is not answering: 1 call(s) still inside 1C"},
                      {"baseName":"kan","connectFailuresInARow":0,"breakerOpen":false,"hung":0,"state":"healthy"}]}
            """)!.AsObject();
        var eco = OneC.Supervisor.Supervisor.FromStats(stats, "eco");
        Assert.True(eco.Unavailable);
        Assert.Equal(1, eco.Hung);
        Assert.Contains("not answering", eco.LastError);
        Assert.False(OneC.Supervisor.Supervisor.FromStats(stats, "kan").Unavailable);
        // An older host without "state": the breaker alone decides, as before.
        var old = JsonNode.Parse("""{"pools":[{"baseName":"x","connectFailuresInARow":3}]}""")!.AsObject();
        Assert.True(OneC.Supervisor.Supervisor.FromStats(old, "x").Unavailable);
        // A Connect that never returns: unavailable with no hung call, its running time read for isolation.
        var stuck = JsonNode.Parse("""{"pools":[{"baseName":"eco","hung":0,"connectingMs":900000,"state":"unavailable"}]}""")!.AsObject();
        Assert.Equal(900_000L, OneC.Supervisor.Supervisor.FromStats(stuck, "eco").ConnectingMs);
    }

    [Fact]
    public void AWriteCutByAStoppedHostReportsStartedSoTheModuleHoldsItUncertain()
    {
        var cut = OneC.Ipc.IpcError.Of(OneC.Ipc.Layers.Transport, "8.3.15.1565-x64: host exited (code -1)", retryable: true);
        Assert.True(OneC.Supervisor.CommandRunner.Retryable(cut));
        Assert.True(OneC.Supervisor.CommandRunner.V2Error(cut)!["started"]!.GetValue<bool>());
    }

    [Fact]
    public void PoolEventsNeverCarryAConnectionStringOrMoreThanTheFirstLineOfAnError()
    {
        string name = "sec" + Guid.NewGuid().ToString("N")[..8];
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        PoolLog.Sink = e => { if (e.Contains($" base={name}")) seen.Enqueue(e); };
        try
        {
            using var pool = new BasePool(new object(),
                new OneCBase { Name = name, ConnectionString = "Srvr=\"x\";Ref=\"x\";Usr=\"u\";Pwd=\"hunter2\";", MaxConcurrencyOverride = 1 },
                new PoolOptions { ConnectWait = TimeSpan.FromSeconds(10), RentTimeout = TimeSpan.FromSeconds(5),
                                  ValidateIdleAfter = TimeSpan.FromHours(1) },
                _ => null, () => { }, _ => { })
            { ConnectForTest = _ => throw new InvalidOperationException("line one\nPwd=\"hunter2\" second line") };
            Assert.ThrowsAny<Exception>(() => pool.Rent());
            Assert.Contains(seen, e => e.StartsWith("connect_failed") && e.Contains("line one"));
            Assert.DoesNotContain(seen, e => e.Contains("hunter2") || e.Contains("Srvr="));
        }
        finally { PoolLog.Sink = null; }
    }

    [Fact]
    public void AnIsolatedHostHasItsOwnPipeSafeKey()
    {
        var install = new PlatformInstall("8.3.15.1565", "x64", @"C:\p\comcntr.dll");
        var shared = new HostAssignment(install, new List<OneCBase>());
        var iso = shared with { IsolatedBase = "бус бизнес !" };
        Assert.NotEqual(shared.Key, iso.Key);
        Assert.StartsWith(shared.Key + "_iso_", iso.Key);
        OneC.Ipc.PipeNames.For(iso.Key, 1);                     // does not throw
    }
}
