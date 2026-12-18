using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using OneC.EventLog;
using OneC.Ipc;
using OneC.Supervisor;
using OneC.Sync.Engine;
using OneC.Sync.Scheduling;
using OneC.Sync.Source;
using OneC.Sync.Stub;
using OneC.SyncState;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// The hybrid prototype (docs/1c-revise step 4): logs read locally or through 1C behind one interface, a log
/// that disappears and comes back, one table 1C refuses, noise that must cost nothing, machine budgets.
/// </summary>
public sealed class HybridSyncTests : IDisposable
{
    private const string LogGuid = "11111111-2222-3333-4444-555555555555", Segment = "20260930000000.lgp";
    private readonly string _dir = Directory.CreateTempSubdirectory("aiba-hybrid-").FullName;
    private readonly string _log;
    private readonly FakeOneC _onec = new();
    private static readonly TablePlan Cat = new("Catalog_Cat", "Cat", Families.Catalog, false), Bad = new("Catalog_Bad", "Bad", Families.Catalog, false);

    public HybridSyncTests()
    {
        _log = Path.Combine(_dir, "1Cv8Log");
        Directory.CreateDirectory(_log);
        File.WriteAllText(Path.Combine(_log, "1Cv8.lgf"), $"\uFEFF1CV8LOG(ver 2.0)\r\n{LogGuid}\r\n\r\n{{4,\"_$Data$_.Update\",1}},\r\n{{4,\"_$Session$_.Start\",2}},\r\n" +
            $"{{5,{Guid.NewGuid()},\"Справочник.Cat\",1}},\r\n{{5,{Guid.NewGuid()},\"Справочник.NotSynced\",2}},\r\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_log, Segment), $"\uFEFF1CV8LOG(ver 2.0)\r\n{LogGuid}\r\n\r\n", new UTF8Encoding(false));
        _onec.Tables["Cat"] = Enumerable.Range(1, 5).Select(FakeOneC.CatalogRow).ToList();
        _onec.Tables["Bad"] = Enumerable.Range(1, 5).Select(FakeOneC.CatalogRow).ToList();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>Appends a log record: <paramref name="meta"/> 1 = Cat, 2 = a table nobody syncs; <paramref name="ev"/> 1 = data update, 2 = a sign-in.</summary>
    private void Log(int ev, int meta, int item)
    {
        string g = FakeOneC.Guid(item).Replace("-", "");
        string hex = g[16..20] + g[20..32] + g[12..16] + g[8..12] + g[0..8];
        File.AppendAllText(Path.Combine(_log, Segment), $"{{20260930101500,N,\r\n{{0,0}},1,1,1,1,{ev},I,\"\",{meta},\r\n{{\"R\",1:{hex}}},\"\",1,1,0,1,0,\r\n{{0}}\r\n}},\r\n", new UTF8Encoding(false));
    }

    private void Rename(int item, string name, long version)
    {
        var r = _onec.Tables["Cat"].Single(x => (string)x["id"]! == FakeOneC.Guid(item));
        r["name"] = name; r["dataVersion"] = FakeOneC.Version(version);
    }

    private SyncEngineHost Engine(StubSyncTarget target, SyncDb db, EngineOptions? options, params TablePlan[] tables) =>
        new(db, target, _onec, new[] { new BasePlan("b", false, _log, "conn", tables) },
            new SyncBudgets { FeedPollActive = TimeSpan.Zero, FeedPollIdle = TimeSpan.Zero }, options);

    private static async Task Until(SyncEngineHost host, Func<bool> done, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until) { host.Scheduler.Tick(); if (done()) return; await Task.Delay(30); }
        Assert.Fail("not reached: " + string.Join("; ", host.Status().Select(s => $"{s.Mode} {s.Reason} pending {s.PendingWork} err {s.LastError}")));
    }

    private static async Task For(SyncEngineHost host, double seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until) { host.Scheduler.Tick(); await Task.Delay(30); }
    }

    private static string? Mode(SyncEngineHost h) => h.Status()[0].Mode;

    // ---------------- where logs are ----------------

    [Fact]
    public void TwoClustersOnOneMachineAreToldApartByTheBasesPort()
    {
        string a = Path.Combine(_dir, "srv15"), b = Path.Combine(_dir, "srv27");
        string ga = Guid.NewGuid().ToString(), gb = Guid.NewGuid().ToString();
        foreach (var (root, port, g) in new[] { (a, 1541, ga), (b, 2541, gb) })
        {
            Directory.CreateDirectory(Path.Combine(root, $"reg_{port}", g, "1Cv8Log"));
            File.WriteAllText(Path.Combine(root, $"reg_{port}", "1CV8Clst.lst"), $"{{1,\r\n{{{g},\"Same\",\"\",\"PostgreSQL\",\"x\"}}\r\n}}");
        }
        var two = new LogLocator(() => new[] { $"ragent.exe -regport 1541 -d \"{a}\"", $"\"C:\\x y\\ragent.exe\" -srvc -regport 2541 -d \"{b}\"", $"\"C:\\x y\\ragent.exe\"  -regport 2541 -d \"{b}\\\\\"" });
        Assert.Contains(ga, two.Resolve("Srvr=\"localhost\";Ref=\"Same\"").Dir);                      // no port = 1541
        Assert.Contains(gb, two.Resolve("Srvr=\"localhost:2541\";Ref=\"Same\"").Dir);                 // the same agent seen as service and process
        Assert.Equal("ragent_port_not_found", two.Resolve("Srvr=\"localhost:3541\";Ref=\"Same\"").Error);
        var clash = new LogLocator(() => new[] { $"ragent.exe -regport 1541 -d \"{a}\"", $"ragent.exe -regport 1541 -d \"{b}\"" });
        Assert.Equal("ragent_ambiguous", clash.Resolve("Srvr=\"localhost\";Ref=\"Same\"").Error);      // still never a guess
    }

    [Fact]
    public void ARemoteLogIsNamedByServerAndBaseOnly()
    {
        var a = RemoteLogAddress.Of("Srvr=\"MG-Signum1C\";Ref=\"Канслер\";Usr=x")!;
        Assert.Equal("onec:mg-signum1c:1541/Канслер", a.ToString());
        Assert.Equal(a, RemoteLogAddress.Parse(a.ToString()));
        Assert.Equal("host:2541", RemoteLogAddress.ServerKey("HOST:2541"));
        Assert.Null(RemoteLogAddress.Of("File=\"D:\\x\";"));
        Assert.Throws<ArgumentException>(() => RemoteLogAddress.Parse("onec:/x"));
        Assert.Throws<ArgumentException>(() => RemoteLogAddress.Parse(@"C:\logs"));
    }

    // ---------------- reading through 1C ----------------

    /// <summary>Answers like AIBA_LogGate does, from the local folder; a carrier in <see cref="Down"/> fails.</summary>
    private sealed class FakeGate(string log)
    {
        public readonly HashSet<string> Down = new();
        public readonly List<(string Base, string What)> Asked = new();
        public int Cap = 300;                                                                          // about two records

        public Task<IpcResponse> Send(string baseName, string op, JsonObject a, int ms, CancellationToken ct)
        {
            string fn = (string?)a["function"] ?? op;
            lock (Asked) Asked.Add((baseName, fn));
            if (Down.Contains(baseName)) return Task.FromResult(IpcResponse.Failure(0, IpcError.Of(Layers.Connector, "server is down"), 0));
            if (op == Ops.Extension) return Task.FromResult(IpcResponse.Success(0, new JsonObject { ["changed"] = true }, 0));
            var args = a["args"]!.AsArray();
            string text = fn switch
            {
                "Журналы" => string.Join('\n', ((string)args[0]!).Split('\n').Where(n => n != "Unknown").Select(n => $"{LogGuid}\t{n}\t{Segment}\t{new FileInfo(Path.Combine(log, Segment)).Length}")),
                "Размеры" => string.Join('\n', ((string)args[0]!).Split('\n').Select(_ => new FileInfo(Path.Combine(log, Segment)).Length)),
                "Сегменты" => Segment,
                _ => Read((string)args[1]!, (long)args[2]!, (int)args[3]!)
            };
            return Task.FromResult(IpcResponse.Success(0, new JsonObject { ["text"] = text }, 0));
        }

        private string Read(string file, long from, int count)
        {
            var c = LocalLogFiles.Instance.Read(log, file, from, Math.Min(count, Cap));                // the extension caps every call too
            return $"{c.Length}|{Convert.ToBase64String(c.Bytes)}";
        }
    }

    [Fact]
    public async Task ALogReadThroughOneCGivesTheSameEventsAsTheFile()
    {
        var gate = new FakeGate(_log);
        await using var src = new RemoteLogSource(new LogReaderConfig("srv:1541", new[] { "one", "two" }, true), new[] { "Base", "Unknown" }, new ExtensionFile("x.cfe", "1"), gate.Send);
        var logs = new LogSources(new[] { src });
        const string address = "onec:srv:1541/Base";
        Assert.Throws<LogUnavailableException>(() => logs.Segments(address));                          // nothing known before the first look
        await src.LookAsync(CancellationToken.None);
        Assert.Null(logs.Stat("onec:srv:1541/Unknown"));                                               // not in this cluster
        long before = logs.Stat(address)!.Value.Length;

        var remote = new EventLogReader(logs); var local = new EventLogReader();
        var cr = remote.Handshake(address); var cl = local.Handshake(_log);
        Assert.Equal(cl, cr);
        for (int i = 1; i <= 5; i++) Log(1, 1, i);
        Log(2, 1, 1);
        await src.LookAsync(CancellationToken.None);
        Assert.True(logs.Stat(address)!.Value.Length > before);

        var got = new List<ChangeEvent>(); ChangeBatch b;
        do { b = remote.Read(address, cr, maxBytes: 4096); got.AddRange(b.Events); cr = b.Cursor!; } while (b.More);       // in pieces: nothing lost, no false reset
        Assert.False(b.Reset);
        Assert.Equal(local.Read(_log, cl).Events, got);
        Assert.Equal(5, got.Count);
        Assert.Equal(Ops.Extension, gate.Asked[0].What);                                               // installed before the first call
        Assert.Single(gate.Asked, a => a.What == Ops.Extension);
        Assert.Contains(gate.Asked, a => a.What == "Размеры");
    }

    [Fact]
    public async Task AnotherCarrierTakesOverAndAnOutageOfAllIsAnOutageNotAnEmptyLog()
    {
        var gate = new FakeGate(_log) { Cap = 4096 };
        await using var src = new RemoteLogSource(new LogReaderConfig("srv:1541", new[] { "one", "two" }, false), new[] { "Base" }, null, gate.Send) { StaleAfter = TimeSpan.FromMilliseconds(300), CarrierPause = TimeSpan.Zero };
        await src.LookAsync(CancellationToken.None);
        Assert.Equal("one", src.Active);
        gate.Down.Add("one");
        await src.LookAsync(CancellationToken.None);
        Assert.Equal(("two", 1L), (src.Active, src.Failovers));
        gate.Down.Add("two");
        await Assert.ThrowsAsync<LogUnavailableException>(() => src.LookAsync(CancellationToken.None));
        await Task.Delay(400);
        Assert.Null(src.Stat("Base"));                                                                 // stale sizes say nothing
        Assert.Throws<LogUnavailableException>(() => src.Read("Base", Segment, 0, 10));
        gate.Down.Clear();
        await src.LookAsync(CancellationToken.None);
        Assert.NotNull(src.Stat("Base"));
        Assert.Equal("one", src.Active);                                                               // back to the preferred one
    }

    // ---------------- the engine over them ----------------

    [Fact]
    public async Task LogNoiseCostsNoCloudCallAndNoRead()
    {
        var target = new StubSyncTarget(StubMode.V3);
        using var db = SyncDb.Open(Path.Combine(_dir, "sync.db"));
        using var host = Engine(target, db, null, Cat);
        await Until(host, () => Mode(host) == SyncModes.Incremental);
        Log(1, 1, 1); Rename(1, "renamed", 2);
        await Until(host, () => target.Calls.Count(c => c.StartsWith("upload", StringComparison.Ordinal)) == 2 && host.Status()[0] is { PendingWork: 0, Active: false });
        await For(host, 0.3);
        int calls = target.Calls.Count, reads = _onec.Reads; long activations = host.Scheduler.Activations; string? cursor = host.Status()[0].Cursor;
        for (int i = 0; i < 20; i++) { Log(2, 1, 1); Log(1, 2, 1); await For(host, 0.04); }            // sign-ins, and changes of a table nobody syncs
        await For(host, 0.3);
        Assert.True(host.Scheduler.Activations > activations);
        Assert.NotEqual(cursor, host.Status()[0].Cursor);                                              // read and passed over
        Assert.Equal((calls, reads), (target.Calls.Count, _onec.Reads));
        Log(1, 1, 2); Rename(2, "after the noise", 2);
        await Until(host, () => target.Calls.Count(c => c.StartsWith("upload", StringComparison.Ordinal)) == 3);
    }

    [Fact]
    public async Task ALostLogFallsBackAndComesBackFromItsCursor()
    {
        var target = new StubSyncTarget(StubMode.V3);
        using var db = SyncDb.Open(Path.Combine(_dir, "sync.db"));
        using var host = Engine(target, db, new EngineOptions { FeedLostAfter = TimeSpan.FromMilliseconds(400), LogRetryEvery = TimeSpan.FromMilliseconds(100), FallbackEvery = TimeSpan.FromHours(1) }, Cat);
        await Until(host, () => Mode(host) == SyncModes.Incremental);
        string away = _log + ".away";
        Directory.Move(_log, away);
        await Until(host, () => Mode(host) == SyncModes.Fallback);                                     // timed passes meanwhile, not silence
        await Until(host, () => host.Status()[0] is { Active: false, PendingWork: 0 });
        // 1C went on writing; the timed pass has just run, so only the log can tell about this one.
        Directory.Move(away, _log);
        Log(1, 1, 3); Rename(3, "changed while away", 2);
        int versionScans = _onec.VersionReads;
        await Until(host, () => Mode(host) == SyncModes.Incremental && target.Calls.Count(c => c.StartsWith("upload", StringComparison.Ordinal)) >= 2);
        Assert.Equal(versionScans, _onec.VersionReads);                                                // from the cursor, not by scanning the base again
    }

    [Fact]
    public async Task ATableOneCRefusesDoesNotHoldBackTheOthersAndIsTriedAgain()
    {
        var target = new StubSyncTarget(StubMode.V3);
        bool refused = true;
        _onec.FailWith = t => refused && t == "Bad" ? new OneCTableRefusedException("module does not compile") : null;
        using var db = SyncDb.Open(Path.Combine(_dir, "sync.db"));
        using var host = Engine(target, db, new EngineOptions { RefusedRetryEvery = TimeSpan.FromSeconds(1.5) }, Bad, Cat);
        await Until(host, () => Mode(host) == SyncModes.Incremental);
        Assert.Equal((5, 0), (target.Count("conn", Cat.Table), target.Count("conn", Bad.Table)));
        var bad = host.TableStatus("b").Single(t => t.Table == Bad.Table);
        Assert.Equal(("refused", "module does not compile"), (bad.State, bad.Missing));
        Log(1, 1, 1); Rename(1, "still followed", 2);
        await Until(host, () => target.Calls.Count(c => c.StartsWith("upload", StringComparison.Ordinal)) >= 2);
        refused = false;                                                                               // the configuration was fixed
        await Until(host, () => target.Count("conn", Bad.Table) == 5 && Mode(host) == SyncModes.Incremental);
        Assert.Equal("synced", host.TableStatus("b").Single(t => t.Table == Bad.Table).State);
    }

    [Fact]
    public async Task ShortOfMemoryOnlyChangesGoOn()
    {
        var target = new StubSyncTarget(StubMode.V3);
        bool low = true;
        using var db = SyncDb.Open(Path.Combine(_dir, "sync.db"));
        using var host = new SyncEngineHost(db, target, _onec, new[] { new BasePlan("b", false, null, "conn", new[] { Cat }) }) { LowMemory = () => low };
        await For(host, 0.5);
        Assert.Equal(0, target.Count("conn", Cat.Table));                                              // a first copy waits
        low = false;
        await Until(host, () => target.Count("conn", Cat.Table) == 5);
    }

    [Fact]
    public void TheMachineDecidesHowManyBasesRunAtOnce()
    {
        var small = MachineBudget.For(8 * 1024, 4); var office = MachineBudget.For(16 * 1024, 8); var big = MachineBudget.For(128 * 1024, 32);
        Assert.Equal((4, 2), (small.HostSessions, small.Sync.MaxActiveBases));
        Assert.Equal((8, 4), (office.HostSessions, office.Sync.MaxActiveBases));
        Assert.Equal((24, 12, 6000), (big.HostSessions, big.Sync.MaxActiveBases, big.HostWorkingSetMb));
        foreach (var b in new[] { small, office, big }) Assert.Equal(b.HostSessions - 2, b.Sync.SyncSessionsGlobal);        // a user always finds a free one
        Assert.Equal(3, MachineBudget.For(16 * 1024, 8, new JsonObject { ["activeBases"] = 3 }).Sync.MaxActiveBases);
    }

    [Fact]
    public void TheConnectorNeverRunsTheExtensionOpsForTheCloud()
    {
        foreach (var kind in new[] { Ops.Extension, Ops.Logs, "logs.read", "extension.install" }) Assert.Null(CommandRunner.Map(kind, new JsonObject()));
    }
}
