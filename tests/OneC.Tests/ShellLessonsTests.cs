using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using OneC.Cloud;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// Old-connector lessons for the desktop shell and its cloud plumbing (PLAN-lessons-final.md, section C).
/// Nothing here talks to a real server.
/// </summary>
public class ShellLessonsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiba-shell-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    // ---------------- C1: only 400/401 from /auth/refresh ends the session ----------------

    private async Task<(CloudClient Client, RefreshFake Fake)> SignedInAsync()
    {
        var fake = new RefreshFake();
        var c = new CloudClient(CloudEnvironment.DevNext, new SessionStore(_dir), "test-device", fake);
        await c.LoginAsync("dev_admin", "pw");
        fake.ExpireAccess();
        return (c, fake);
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(500)]
    [InlineData(429)]
    [InlineData(403)]
    [InlineData(-1)]          // network error
    [InlineData(-2)]          // timeout
    public async Task ARefreshThatAibaCouldNotAnswerKeepsTheSession(int refreshStatus)
    {
        var (c, fake) = await SignedInAsync();
        using var _ = c;
        bool ended = false, signedOut = false;
        c.SessionEnded += (_, _) => ended = true;
        c.SignedOut += (_, _) => signedOut = true;
        fake.RefreshStatus = refreshStatus;

        var e = await Assert.ThrowsAsync<CloudException>(() => c.CompaniesAsync());
        Assert.Equal("cloud_unreachable", e.Code);
        Assert.Contains("unreachable", e.Message);
        Assert.True(c.SignedIn);
        Assert.True(c.CloudUnreachable);
        Assert.False(ended);
        Assert.False(signedOut);
        Assert.True(File.Exists(Path.Combine(_dir, "session.json")));
        Assert.Equal(RefreshOutcome.Unavailable, await c.RefreshAccessOutcomeAsync());

        // AIBA is back: the same refresh token still works, nothing was lost.
        fake.RefreshStatus = 200;
        Assert.Equal(2, (await c.CompaniesAsync()).Count);
        Assert.False(c.CloudUnreachable);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(400)]
    public async Task ARefusedRefreshEndsTheSessionOnceAndIsNeverSentAgain(int refreshStatus)
    {
        var (app, fake) = await SignedInAsync();
        using var _ = app;
        using var engine = new CloudClient(CloudEnvironment.DevNext, new SessionStore(_dir), "test-device", fake);
        int engineEnded = 0;
        engine.SessionEnded += (_, _) => engineEnded++;
        fake.RefreshStatus = refreshStatus;

        // The engine (another process in real life) is refused first: it forgets the session for everyone.
        Assert.Equal(RefreshOutcome.Refused, await engine.RefreshAccessOutcomeAsync());
        Assert.Equal(1, engineEnded);
        Assert.False(engine.SignedIn);
        Assert.False(File.Exists(Path.Combine(_dir, "session.json")));
        int posted = fake.RefreshCalls;

        // The app's next call: no second POST of the dead token, the session ends with the notice.
        bool appEnded = false, appSignedOut = false;
        app.SessionEnded += (_, _) => appEnded = true;
        app.SignedOut += (_, _) => appSignedOut = true;
        var e = await Assert.ThrowsAsync<CloudException>(() => app.CompaniesAsync());
        Assert.Equal(401, e.Status);
        Assert.True(appEnded);
        Assert.True(appSignedOut);
        Assert.Equal(posted, fake.RefreshCalls);
        Assert.Equal(RefreshOutcome.Refused, await engine.RefreshAccessOutcomeAsync());
        Assert.Equal(posted, fake.RefreshCalls);
        Assert.Equal(1, engineEnded);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.BadGateway, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public void OnlyA400Or401RefusesTheRefresh(HttpStatusCode status, bool refused) =>
        Assert.Equal(refused, CloudClient.RefreshRefused(status));

    // ---------------- C6: a damaged local file never loads as an empty list that a save writes over ----------------

    private string DataFile(string name)
    {
        Directory.CreateDirectory(_dir);
        return Path.Combine(_dir, name);
    }

    [Fact]
    public void ADamagedBaseListIsKeptAsideAndTheLastGoodCopyIsUsed()
    {
        var keepLog = OneC.Desktop.Services.DesktopLog.Write;
        OneC.Desktop.Services.DesktopLog.Write = _ => { };
        try
        {
            string file = DataFile("bases.json");
            var store = new OneC.Desktop.Services.BaseStore(file);
            store.Upsert(new OneC.Desktop.Services.StoredBase { Name = "kan", Server = "srv", Ref = "kan" });
            store.Upsert(new OneC.Desktop.Services.StoredBase { Name = "bilim", Server = "srv", Ref = "bilim" });   // bases.json.bak = [kan]
            File.WriteAllText(file, "[{\"Name\":\"kan\",\"Kind\":0,");                                      // a torn write

            var again = new OneC.Desktop.Services.BaseStore(file);
            Assert.Equal(new[] { "kan" }, again.Bases.Select(b => b.Name));                                // the last good copy, not []
            Assert.Contains("damaged", again.LoadError);
            Assert.Equal("[{\"Name\":\"kan\",\"Kind\":0,", File.ReadAllText(file + ".corrupt"));
            Assert.True(again.CanSave);

            // Loading the same damaged file again keeps it once, not once per load.
            _ = new OneC.Desktop.Services.BaseStore(file);
            Assert.Single(Directory.GetFiles(_dir, "bases.json.corrupt*"));

            // A second, different damage never overwrites the first kept copy.
            again.Upsert(new OneC.Desktop.Services.StoredBase { Name = "x", Server = "s", Ref = "x" });
            File.WriteAllText(file, "{oops");
            _ = new OneC.Desktop.Services.BaseStore(file);
            Assert.Equal(2, Directory.GetFiles(_dir, "bases.json.corrupt*").Length);
            Assert.Equal("[{\"Name\":\"kan\",\"Kind\":0,", File.ReadAllText(file + ".corrupt"));
        }
        finally { OneC.Desktop.Services.DesktopLog.Write = keepLog; }
    }

    [Fact]
    public void AnUnreadableBaseListIsNeverSavedOverAndLoadDoesNotThrow()
    {
        var keepLog = OneC.Desktop.Services.DesktopLog.Write;
        OneC.Desktop.Services.DesktopLog.Write = _ => { };
        try
        {
            string file = DataFile("bases.json");
            File.WriteAllText(file, "[{\"Name\":\"kan\",\"Server\":\"srv\",\"Ref\":\"kan\"}]");
            OneC.Desktop.Services.BaseStore store;
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))    // locked by another program
                store = new OneC.Desktop.Services.BaseStore(file);                                  // used to throw in the app's static init
            Assert.Empty(store.Bases);
            Assert.False(store.CanSave);
            Assert.Contains("could not be read", store.LoadError);
            Assert.Throws<InvalidOperationException>(() => store.Upsert(new OneC.Desktop.Services.StoredBase { Name = "y" }));
            Assert.Contains("kan", File.ReadAllText(file));                                          // the real list is intact
        }
        finally { OneC.Desktop.Services.DesktopLog.Write = keepLog; }
    }

    [Fact]
    public void ADamagedLinkFileIsKeptAsideAndNotWrittenOverWithNothing()
    {
        string file = DataFile("links.json");
        var links = new LinkStore(_dir);
        var link = new CloudLink("dev-next", "u", "kan", "17", "5", "KAN", "kan", "kan", "venkon", true, DateTime.UtcNow);
        links.Set(link);
        links.Set(link with { BaseName = "bilim", OneCId = "18" });                                  // links.json.bak = [kan]
        File.WriteAllText(file, "[{\"Env\":");

        var again = new LinkStore(_dir);
        Assert.Equal("17", again.Get("dev-next", "u", "kan")?.OneCId);
        Assert.NotNull(again.LoadError);
        Assert.True(File.Exists(file + ".corrupt"));

        File.Delete(file + ".bak");
        File.WriteAllText(file, "garbage");
        var none = new LinkStore(_dir);
        Assert.Empty(none.For("dev-next", "u"));
        Assert.Contains("no good copy", none.LoadError);
        Assert.Equal("garbage", File.ReadAllText(Directory.GetFiles(_dir, "links.json.corrupt-*").Single()));
    }

    [Fact]
    public void AHandEditedBaseListWithABomStillLoads()
    {
        string file = DataFile("bases.json");
        File.WriteAllText(file, "[{\"Name\":\"kan\",\"Server\":\"srv\",\"Ref\":\"kan\"}]", new UTF8Encoding(true));
        var store = new OneC.Desktop.Services.BaseStore(file);
        Assert.Equal("kan", Assert.Single(store.Bases).Name);
        Assert.Null(store.LoadError);
    }

    // ---------------- C3: a write on a file base holds sync off for its whole length ----------------

    [Fact]
    public void AWriteOnAFileBaseHoldsSyncOffUntilItEndsPlusTheQuietWindow()
    {
        var now = DateTimeOffset.Parse("2026-10-23T10:00:00Z");
        var leases = new OneC.Sync.Scheduling.SyncLeases(new OneC.Sync.Scheduling.SyncBudgets(), () => now);

        var scope = OneC.Supervisor.CommandRunner.YieldSync(leases, "document.create", "bilim", isFile: true);
        Assert.NotNull(scope);
        Assert.True(leases.ShouldYield("bilim"));
        now += TimeSpan.FromMinutes(3);                          // a long write: sync never comes back mid-write
        Assert.True(leases.ShouldYield("bilim"));
        Assert.Null(leases.TryAcquire("bilim", isFile: true));
        Assert.False(leases.ShouldYield("kan"));                 // other bases go on
        scope!.Dispose();
        Assert.True(leases.ShouldYield("bilim"));                // the quiet window starts at the END
        now += TimeSpan.FromSeconds(6);
        Assert.False(leases.ShouldYield("bilim"));
        scope.Dispose();                                         // twice is harmless
        Assert.False(leases.ShouldYield("bilim"));
    }

    [Theory]
    [InlineData("document.create", false)]                     // server base: its own free session, sync goes on
    [InlineData("document.get", true)]                         // a read never pauses sync
    [InlineData("tables", true)]
    public void ServerBasesAndReadsNeverPauseSync(string kind, bool isFile)
    {
        var leases = new OneC.Sync.Scheduling.SyncLeases(new OneC.Sync.Scheduling.SyncBudgets(), () => DateTimeOffset.UtcNow);
        Assert.Null(OneC.Supervisor.CommandRunner.YieldSync(leases, kind, "b", isFile));
        Assert.False(leases.ShouldYield("b"));
        Assert.Null(OneC.Supervisor.CommandRunner.YieldSync(null, "document.post", "b", true));   // no engine yet
    }

    // ---------------- C4: the engine restarts itself, 1 s → 60 s, at most 5 per 10 min ----------------

    [Fact]
    public void ADeadEngineIsRestartedWithABackoffAndACrashLoopIsCapped()
    {
        var p = new OneC.Desktop.Services.RestartPolicy();
        var t = DateTime.Parse("2026-10-23T10:00:00Z").ToUniversalTime();
        var delays = new List<TimeSpan?>();
        for (int i = 0; i < 6; i++) { delays.Add(p.Next(t, t - TimeSpan.FromSeconds(5))); t += TimeSpan.FromSeconds(30); }
        Assert.Equal(new TimeSpan?[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
                                       TimeSpan.FromSeconds(16), null }, delays);          // the 6th crash in 10 min: give up
        t += TimeSpan.FromMinutes(10);
        Assert.NotNull(p.Next(t, t - TimeSpan.FromSeconds(5)));                       // the window moved on

        var q = new OneC.Desktop.Services.RestartPolicy { MaxPerWindow = 100 };
        TimeSpan? last = null;
        for (int i = 0; i < 12; i++) last = q.Next(t.AddSeconds(i), null);
        Assert.Equal(TimeSpan.FromSeconds(60), last);                                   // capped at 60 s
        Assert.Equal(TimeSpan.FromSeconds(1), q.Next(t.AddHours(1), t.AddMinutes(30))); // a run that stayed up resets it
        q.Reset();
        Assert.Equal(TimeSpan.FromSeconds(1), q.Next(t.AddHours(2), null));            // a Restart click starts over
    }

    // ---------------- C5: Start with Windows is on after the first run ----------------

    [Theory]
    [InlineData(false, false, false, true, true)]      // first run: turn it on, remember
    [InlineData(false, false, true, false, true)]      // first run, already on: just remember
    [InlineData(true, false, false, false, false)]     // the user turned it off later: stays off
    [InlineData(false, true, false, false, false)]     // a dev copy never takes the Run entry
    public void AutostartIsOnAfterTheFirstRunOnly(bool decided, bool dev, bool on, bool enable, bool remember) =>
        Assert.Equal((enable, remember), OneC.Desktop.Services.AutostartDefault.Decide(decided, dev, on));

    // ---------------- C10: a connect probe is never killed; one per base at a time ----------------

    [Fact]
    public async Task ATimedOutProbeKeepsRunningAndNoSecondProcessIsStackedOnTheBase()
    {
        int started = 0;
        var oneC = new TaskCompletionSource<System.Text.Json.JsonElement>();
        var sup = new OneC.Desktop.Services.SupervisorProcess { ProbeRunner = (_, _, _) => { started++; return oneC.Task; } };

        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sup.ProbeAsync("bilim", "File=x;Usr=a;", "8.3.27", cts.Token));
        Assert.True(sup.ProbeRunning("bilim"));                                       // the caller gave up; the child did not die

        // Another login on the same base while it runs: refused, not a second process.
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => sup.ProbeAsync("bilim", "File=x;Usr=b;", "8.3.27", default));
        Assert.Contains("still waiting for 1C", e.Message);
        // The same login again joins the running check.
        var again = sup.ProbeAsync("BILIM", "File=x;Usr=a;", "8.3.27", default);
        Assert.Equal(1, started);
        oneC.SetResult(System.Text.Json.JsonDocument.Parse("""{"ok":true,"configuration":"БП"}""").RootElement.Clone());
        Assert.True((await again).GetProperty("ok").GetBoolean());
        Assert.False(sup.ProbeRunning("bilim"));
        await sup.ProbeAsync("bilim", "File=x;Usr=b;", "8.3.27", default);            // once it ended, a new check may start
        Assert.Equal(2, started);
    }

    [Fact]
    public void TheHostsTestAnswerReadsLikeAProbe()
    {
        var ok = OneC.Desktop.Services.SupervisorProcess.HostTestAnswer(
            new JsonObject { ["configuration"] = "БухгалтерияПредприятия", ["platformVersion"] = "8.3.27.1606", ["extra"] = 1 }, null);
        Assert.True(ok.GetProperty("ok").GetBoolean());
        Assert.Equal("8.3.27.1606", ok.GetProperty("platformVersion").GetString());
        var err = OneC.Desktop.Services.SupervisorProcess.HostTestAnswer(null,
            new OneC.Desktop.Services.EdgeException(422, "Connector", "Неправильное имя пользователя", new JsonObject { ["category"] = "auth" }));
        Assert.False(err.GetProperty("ok").GetBoolean());
        Assert.Equal("auth", err.GetProperty("code").GetString());
    }

    // ---------------- C1/C2/C9: the engine tells the app (session ended, update needed) ----------------

    [Fact]
    public void TheEngineSaysSessionEndedAndUpdateNeededOncePerChange()
    {
        var keep = OneC.Supervisor.AppSignals.Out;
        var sw = new StringWriter();
        try
        {
            OneC.Supervisor.AppSignals.Reset();
            OneC.Supervisor.AppSignals.Out = sw;
            OneC.Supervisor.AppSignals.UpdateRequired("1.2.0", "1.1.0");
            OneC.Supervisor.AppSignals.UpdateRequired("1.2.0", "1.1.0");          // every lease repeats it: one line
            OneC.Supervisor.AppSignals.SessionEnded();
            OneC.Supervisor.AppSignals.SessionEnded();
            OneC.Supervisor.AppSignals.UpdateRequired(null, "1.1.0");
        }
        finally
        {
            OneC.Supervisor.AppSignals.Out = keep;
            OneC.Supervisor.AppSignals.Reset();
        }
        var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(3, lines.Length);

        var app = new OneC.Desktop.Services.SupervisorProcess();
        int ended = 0, changed = 0;
        app.SessionEnded += (_, _) => ended++;
        app.UpdateRequiredChanged += (_, _) => changed++;
        app.OnSignalLine("not json, a stray line");
        app.OnSignalLine(lines[0]);
        Assert.Equal("1.2.0", app.UpdateRequired);
        app.OnSignalLine(lines[1]);
        Assert.Equal(1, ended);
        app.OnSignalLine(lines[2]);
        Assert.Null(app.UpdateRequired);
        Assert.Equal(2, changed);
    }

    // ---------------- C7: rotating, scrubbed logs and a support bundle ----------------

    [Fact]
    public void TheLogRotatesInsteadOfGrowingForever()
    {
        var log = new OneC.Desktop.Services.RotatingLog(DataFile("app.log"), maxBytes: 1000);
        for (int i = 0; i < 100; i++) log.Write($"line {i} " + new string('x', 50));
        Assert.True(new FileInfo(log.Path).Length < 1100);
        Assert.True(File.Exists(log.Path + ".old"));
        Assert.True(new FileInfo(log.Path + ".old").Length < 1100);
        Assert.Contains("line 99", File.ReadAllText(log.Path));
        Assert.Equal(2, Directory.GetFiles(_dir, "app.log*").Length);                 // never more than current + .old
    }

    [Theory]
    [InlineData("connect Srvr=\"s\";Ref=\"kan\";Usr=\"buh\";Pwd=\"Se;cr\"\"et\";", "Se;cr")]
    [InlineData("File=\"D:\\b\";Usr=a;Pwd=hunter2;", "hunter2")]
    [InlineData("{\"refresh_token\":\"rt-123\",\"x\":1}", "rt-123")]
    [InlineData("Authorization: Bearer eyJhbGciOi.abc-def_1", "eyJhbGciOi")]
    [InlineData("password=qwerty other", "qwerty")]
    public void SecretsNeverReachALog(string line, string secret)
    {
        string s = OneC.Desktop.Services.RotatingLog.Scrub(line);
        Assert.DoesNotContain(secret, s);
        Assert.Contains("***", s);
    }

    [Fact]
    public void TheSupportBundleTakesOnlyAllowedFilesScrubbed()
    {
        File.WriteAllText(DataFile("app.log"), "start\nconnect Usr=a;Pwd=topsecret;\n");
        File.WriteAllText(DataFile("engine.log"), "commands: lease: Transient 502\n");
        File.WriteAllText(DataFile("bases.json"), "[{\"PasswordProtected\":\"AQAAANCMnd8B\"}]");
        File.WriteAllText(DataFile("session.json"), "{\"Access\":\"x\"}");
        File.WriteAllText(DataFile("config.local.json"), "{}");
        string zip = Path.Combine(_dir, "out", "bundle.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        var added = OneC.Desktop.Services.SupportBundle.Create(_dir, zip);
        Assert.Equal(new[] { "app.log", "engine.log" }, added);
        using var z = System.IO.Compression.ZipFile.OpenRead(zip);
        Assert.Equal(new[] { "about.txt", "app.log", "engine.log" }, z.Entries.Select(e => e.FullName).OrderBy(n => n));
        using var r = new StreamReader(z.GetEntry("app.log")!.Open());
        string app = r.ReadToEnd();
        Assert.DoesNotContain("topsecret", app);
        Assert.Contains("start", app);
    }

    // ---------------- C8: hot-apply — restart only when the bases payload changed ----------------

    [Theory]
    [InlineData(true, "p1", "p1", "s1", "s1", "Nothing")]   // nothing changed: 0 restarts (was: one per call, two in LinkAsync)
    [InlineData(true, "p1", "p1", "s1", "s2", "Reload")]    // tables / links / full history / sign-in: in place, hosts untouched
    [InlineData(true, "p1", "p2", "s1", "s1", "Restart")]   // a base, a password or a version changed: hosts must restart
    [InlineData(true, "p1", "p2", "s1", "s2", "Restart")]
    [InlineData(true, "p1", "p1", null, "s1", "Restart")]   // sync turned on: a new --sync-config
    [InlineData(true, "p1", "p1", "s1", null, "Restart")]
    [InlineData(false, "p1", "p1", "s1", "s1", "Restart")]  // not running: start it
    public void OnlyABasesChangeRestartsTheEngine(bool running, string started, string now, string? applied, string? sync, string expected) =>
        Assert.Equal(expected, OneC.Desktop.Services.SupervisorProcess.Decide(running, started, now, applied, sync).ToString());

    [Fact]
    public async Task TheReloadRouteSwapsTheEngineOrSaysWhyNot()
    {
        var sup = new OneC.Supervisor.Supervisor(new OneC.Supervisor.SupervisorOptions { HostExe = typeof(ShellLessonsTests).Assembly.Location });
        await using var edge = new OneC.Supervisor.EdgeServer(sup, 0);
        static int Status(Microsoft.AspNetCore.Http.IResult r) => ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)r).StatusCode ?? 200;

        Assert.Equal(404, Status(await edge.ReloadSyncAsync()));                      // no --sync-config: the app restarts instead
        int calls = 0;
        edge.Reload = () => { calls++; throw new InvalidOperationException("no AIBA Next session"); };
        Assert.Equal(500, Status(await edge.ReloadSyncAsync()));                      // failed: the app falls back to a restart
        Assert.Null(edge.Sync);
        Assert.Equal(1, calls);
    }

    // ---------------- C2: one device lease; serial per (connection, lane), parallel across ----------------

    private static OneC.Supervisor.Supervisor IdleSupervisor() =>
        new(new OneC.Supervisor.SupervisorOptions { HostExe = typeof(ShellLessonsTests).Assembly.Location });

    [Fact]
    public async Task OneDeviceLeaseCarriesEveryConnectionAndThisInstall()
    {
        var api = new DeviceApi();
        var http = new HttpClient(api) { BaseAddress = new Uri("https://dev-next.aiba.uz/") };
        var lease = new OneC.Supervisor.DeviceLeaseClient(http, new OneC.Sync.Targets.Rust.BearerCredential(_ => Task.FromResult("tok")), "machine-guid", "inst-1");
        var id = new OneC.Sync.Targets.Rust.RustSyncTarget.ConnectorIdentity(OneC.Supervisor.CommandRunner.Capabilities, "BUH-PC", "1.1.0");
        api.Answers.Enqueue((200, """{"commands":[{"oneCId":"17","lane":"write","commandId":"c1","kind":"document.post","partition":"17","payload":{"docType":"D","ref":"r"},"attempt":2,"leaseToken":"lt1","writeId":"w1"}],"pollAfterMs":500,"minConnectorVersion":"1.0.0"}"""));

        var a = await lease.LeaseAsync(new[] { "17", "18" }, 4, 300, id, default);
        Assert.Equal(OneC.Supervisor.DeviceLeaseClient.LeaseOutcome.Ok, a.Outcome);
        var c = Assert.Single(a.Commands);
        Assert.Equal(("17", "write", "c1", 2, "lt1", "w1"), (c.OneCId, c.Lane, c.Command.CommandId, c.Command.Attempt, c.Command.LeaseToken, c.Command.WriteId));
        Assert.Equal(TimeSpan.FromMilliseconds(500), a.PollAfter);
        Assert.Equal("/api/sync/v1/devices/machine-guid/lease", api.Paths.Single());
        Assert.Equal("inst-1", api.InstallIds.Single());
        var body = JsonNode.Parse(api.Bodies.Single())!;
        Assert.Equal(new[] { "17", "18" }, body["connections"]!.AsArray().Select(x => (string?)x));
        Assert.Equal(new[] { "write", "read" }, body["lanes"]!.AsArray().Select(x => (string?)x));
        Assert.Equal("inst-1", (string?)body["device"]!["installId"]);
        Assert.Null(body["health"]);                                                   // all healthy: nothing extra on the wire
    }

    // D55: a base whose calls hang (or whose host is down) is not leased for — its commands stay queued in AIBA —
    // and AIBA is told why; a degraded one is still leased, with its reason.
    [Fact]
    public async Task AnUnavailableBaseIsNotLeasedForAndAibaIsToldWhy()
    {
        var api = new DeviceApi();
        var http = new HttpClient(api) { BaseAddress = new Uri("https://dev-next.aiba.uz/") };
        var cred = new OneC.Sync.Targets.Rust.BearerCredential(_ => Task.FromResult("tok"));
        await using var runner = new OneC.Supervisor.DeviceCommandRunner(IdleSupervisor(), new OneC.Supervisor.DeviceLeaseClient(http, cred, "d", "i"),
            id => new OneC.Sync.Targets.Rust.RustSyncTarget(http, cred, id), new[] { ("kan", "1"), ("eco", "2"), ("signum", "3") })
        {
            Every = TimeSpan.FromMilliseconds(20),
            NoDoorbell = true,
            HealthOverride = b => b switch
            {
                "eco" => new OneC.Supervisor.BaseHealth(true, 0, false, "'eco' is not answering: 1 call(s) still inside 1C",
                                                        OneC.Sessions.PoolStates.Unavailable, 1),
                "signum" => new OneC.Supervisor.BaseHealth(true, 1, false, "1 connect failure(s) in a row", OneC.Sessions.PoolStates.Degraded),
                _ => new OneC.Supervisor.BaseHealth(true, 0, false, null)
            }
        };
        runner.Start();
        await WaitUntil(() => { lock (api.Paths) return api.Bodies.Count > 0; });
        string first;
        lock (api.Paths) first = api.Bodies[0];
        var body = JsonNode.Parse(first)!;
        Assert.Equal(new[] { "1", "3" }, body["connections"]!.AsArray().Select(x => (string?)x).Order());
        Assert.Equal("unavailable", (string?)body["health"]!["2"]!["state"]);
        Assert.Contains("not answering", (string?)body["health"]!["2"]!["reason"]);
        Assert.Equal("degraded", (string?)body["health"]!["3"]!["state"]);
        Assert.Null(body["health"]!["1"]);
    }

    // GPT order 5: a computer whose only base is down still asks — with no connections and the health map — so AIBA
    // refuses a live write as base_unresponsive, not connector_offline; once healthy it sends an empty map, which
    // clears the earlier report.
    [Fact]
    public async Task EveryBaseDownStillReportsAndHealthyReportsAnEmptyMap()
    {
        var api = new DeviceApi();
        var http = new HttpClient(api) { BaseAddress = new Uri("https://dev-next.aiba.uz/") };
        var cred = new OneC.Sync.Targets.Rust.BearerCredential(_ => Task.FromResult("tok"));
        var down = true;
        await using var runner = new OneC.Supervisor.DeviceCommandRunner(IdleSupervisor(), new OneC.Supervisor.DeviceLeaseClient(http, cred, "d", "i"),
            id => new OneC.Sync.Targets.Rust.RustSyncTarget(http, cred, id), new[] { ("eco", "2") })
        {
            Every = TimeSpan.FromMilliseconds(20),
            NoDoorbell = true,
            HealthOverride = _ => Volatile.Read(ref down)
                ? new OneC.Supervisor.BaseHealth(true, 0, false, "'eco' is not answering: 1 call(s) still inside 1C", OneC.Sessions.PoolStates.Unavailable, 1)
                : new OneC.Supervisor.BaseHealth(true, 0, false, null)
        };
        runner.Start();
        await WaitUntil(() => { lock (api.Paths) return api.Paths.Any(p => p.Contains("/devices/")); });
        JsonNode first;
        lock (api.Paths) first = JsonNode.Parse(api.Bodies[api.Paths.FindIndex(p => p.Contains("/devices/"))])!;
        Assert.Empty(first["connections"]!.AsArray());
        Assert.Equal("unavailable", (string?)first["health"]!["2"]!["state"]);
        int seen;
        lock (api.Paths) seen = api.Paths.Count(p => p.Contains("/devices/"));
        Volatile.Write(ref down, false);
        await WaitUntil(() => { lock (api.Paths) return api.Paths.Count(p => p.Contains("/devices/")) > seen + 1; });
        JsonNode last;
        lock (api.Paths) last = JsonNode.Parse(api.Bodies[api.Paths.FindLastIndex(p => p.Contains("/devices/"))])!;
        Assert.Equal(new[] { "2" }, last["connections"]!.AsArray().Select(x => (string?)x));
        Assert.Empty(last["health"]!.AsObject());
    }

    [Theory]
    [InlineData(404, true, "NotSupported")]       // an older module: fall back to the per-connection lease
    [InlineData(401, false, "Auth")]              // refused and the session is gone: stop, tell the app
    [InlineData(401, true, "Transient")]          // AIBA could not refresh (unreachable): only back off
    [InlineData(502, true, "Transient")]
    [InlineData(403, true, "Transient")]
    public async Task TheDeviceLeaseSaysWhatToDoNext(int status, bool sessionAlive, string expected)
    {
        var api = new DeviceApi();
        api.Answers.Enqueue((status, "{}"));
        api.Answers.Enqueue((status, "{}"));
        var lease = new OneC.Supervisor.DeviceLeaseClient(new HttpClient(api) { BaseAddress = new Uri("https://dev-next.aiba.uz/") },
            new OneC.Sync.Targets.Rust.BearerCredential(_ => Task.FromResult("tok"), _ => Task.FromResult(false)), "d", "i", () => sessionAlive);
        var a = await lease.LeaseAsync(new[] { "1" }, 1, 300, new(Array.Empty<string>(), "m", "1.0.0"), default);
        Assert.Equal(expected, a.Outcome.ToString());
    }

    [Fact]
    public async Task CommandsRunSeriallyPerConnectionAndLaneAndInParallelAcross()
    {
        var api = new DeviceApi();
        api.Answers.Enqueue((200, """
            {"commands":[
              {"oneCId":"1","lane":"write","commandId":"a1","kind":"document.create","payload":{}},
              {"oneCId":"1","lane":"write","commandId":"a2","kind":"document.post","payload":{}},
              {"oneCId":"2","lane":"write","commandId":"b1","kind":"document.create","payload":{}},
              {"oneCId":"1","lane":"read","commandId":"r1","kind":"document.get","payload":{}}],"pollAfterMs":20}
            """));
        var http = new HttpClient(api) { BaseAddress = new Uri("https://dev-next.aiba.uz/") };
        var cred = new OneC.Sync.Targets.Rust.BearerCredential(_ => Task.FromResult("tok"));
        var events = new List<string>();
        var a1Running = new TaskCompletionSource();
        var releaseA1 = new TaskCompletionSource();
        await using var runner = new OneC.Supervisor.DeviceCommandRunner(IdleSupervisor(), new OneC.Supervisor.DeviceLeaseClient(http, cred, "d", "i"),
            id => new OneC.Sync.Targets.Rust.RustSyncTarget(http, cred, id), new[] { ("kan", "1"), ("bilim", "2") })
        {
            Every = TimeSpan.FromMilliseconds(20),
            ExecuteOverride = async (conn, c, ct) =>
            {
                lock (events) events.Add("start " + c.CommandId);
                if (c.CommandId == "a1") { a1Running.SetResult(); await releaseA1.Task; }
                lock (events) events.Add("end " + c.CommandId);
            }
        };
        runner.Start();
        await a1Running.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // a1 holds connection 1's write lane: the other connection and the read lane go on meanwhile.
        await WaitUntil(() => { lock (events) return events.Contains("end b1") && events.Contains("end r1"); });
        lock (events) Assert.DoesNotContain("start a2", events);
        releaseA1.SetResult();
        await WaitUntil(() => { lock (events) return events.Contains("end a2"); });
        lock (events) Assert.True(events.IndexOf("end a1") < events.IndexOf("start a2"));    // create before its post
        Assert.Equal("leasing", runner.State);
    }

    [Fact]
    public async Task AModuleWithoutTheDeviceRouteFallsBackAndARefusedSessionStops()
    {
        var api = new DeviceApi();
        api.Answers.Enqueue((404, "{}"));
        var http = new HttpClient(api) { BaseAddress = new Uri("https://dev-next.aiba.uz/") };
        var cred = new OneC.Sync.Targets.Rust.BearerCredential(_ => Task.FromResult("tok"));
        await using (var runner = new OneC.Supervisor.DeviceCommandRunner(IdleSupervisor(), new OneC.Supervisor.DeviceLeaseClient(http, cred, "d", "i"),
                         id => new OneC.Sync.Targets.Rust.RustSyncTarget(http, cred, id), new[] { ("kan", "1") }) { Every = TimeSpan.FromMilliseconds(20) })
        {
            runner.Start();
            await WaitUntil(() => runner.State == "fallback");
            await WaitUntil(() => { lock (api.Paths) return api.Paths.Any(p => p == "/api/sync/v1/connections/1/commands/lease"); });
        }

        var keep = OneC.Supervisor.AppSignals.Out;
        var sw = new StringWriter();
        try
        {
            OneC.Supervisor.AppSignals.Reset();
            OneC.Supervisor.AppSignals.Out = sw;
            var api2 = new DeviceApi();
            api2.Answers.Enqueue((401, "{}"));
            api2.Answers.Enqueue((401, "{}"));
            var http2 = new HttpClient(api2) { BaseAddress = new Uri("https://dev-next.aiba.uz/") };
            await using var stopped = new OneC.Supervisor.DeviceCommandRunner(IdleSupervisor(),
                new OneC.Supervisor.DeviceLeaseClient(http2, cred, "d", "i", () => false),
                id => new OneC.Sync.Targets.Rust.RustSyncTarget(http2, cred, id), new[] { ("kan", "1") }) { Every = TimeSpan.FromMilliseconds(20) };
            stopped.Start();
            await WaitUntil(() => stopped.State.StartsWith("stopped", StringComparison.Ordinal));
            await Task.Delay(100);
            lock (api2.Paths) Assert.Single(api2.Paths);                                  // no more leases with a dead session
            Assert.Contains("session_ended", sw.ToString());
        }
        finally
        {
            OneC.Supervisor.AppSignals.Out = keep;
            OneC.Supervisor.AppSignals.Reset();
        }
    }

    [Fact]
    public void EachInstallHasItsOwnStableId()
    {
        Directory.CreateDirectory(_dir);
        string a = DeviceId.InstallId(_dir);
        Assert.Equal(a, DeviceId.InstallId(_dir));
        string other = Path.Combine(_dir, "other-user");
        Assert.NotEqual(a, DeviceId.InstallId(other));                                     // a second Windows user on the same PC
        File.WriteAllText(Path.Combine(_dir, "install-id"), "garbage");
        string fixedId = DeviceId.InstallId(_dir);
        Assert.Equal(fixedId, DeviceId.InstallId(_dir));
    }

    private static async Task WaitUntil(Func<bool> cond)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!cond())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not met in 5 s");
            await Task.Delay(10);
        }
    }

    /// <summary>The device lease route (queued answers, then an empty lease) plus the old per-connection lease.</summary>
    private sealed class DeviceApi : HttpMessageHandler
    {
        public readonly Queue<(int Status, string Body)> Answers = new();
        public readonly List<string> Paths = new(), Bodies = new(), InstallIds = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            string body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            string path = r.RequestUri!.AbsolutePath;
            (int Status, string Body) a;
            lock (Paths)
            {
                Paths.Add(path);
                Bodies.Add(body);
                if (r.Headers.TryGetValues("X-Install-Id", out var v)) InstallIds.Add(v.First());
                a = path.Contains("/devices/") && Answers.Count > 0 ? Answers.Dequeue() : (200, """{"commands":[]}""");
            }
            return new HttpResponseMessage((HttpStatusCode)a.Status) { Content = new StringContent(a.Body, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>AIBA Next login/refresh/companies, with a switchable refresh answer.</summary>
    internal sealed class RefreshFake : HttpMessageHandler
    {
        private readonly HashSet<string> _valid = new();
        private int _n;
        public int RefreshStatus = 200;
        public int RefreshCalls;

        public void ExpireAccess() { lock (_valid) _valid.Clear(); }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            string path = r.RequestUri!.AbsolutePath;
            if (r.Content is not null) await r.Content.ReadAsStringAsync(ct);
            lock (_valid)
            {
                switch (path)
                {
                    case "/api/v2/auth/login":
                        return Tokens();
                    case "/api/v2/auth/refresh":
                        RefreshCalls++;
                        if (RefreshStatus == -1) throw new HttpRequestException("No such host is known.");
                        if (RefreshStatus == -2) throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
                        if (RefreshStatus != 200) return Json(RefreshStatus, new JsonObject { ["detail"] = "nope" });
                        return Tokens();
                    case "/api/v2/companies/":
                        if (r.Headers.Authorization?.Parameter is not { } a || !_valid.Contains(a)) return Json(401, new JsonObject { ["detail"] = "Invalid token" });
                        return Json(200, JsonNode.Parse("""{"items":[{"id":5,"name":"A"},{"id":7,"name":"B"}],"count":2}""")!);
                    default:
                        return Json(404, new JsonObject());
                }
            }
        }

        private HttpResponseMessage Tokens()
        {
            _n++;
            static string B(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            string access = $"{B("{\"alg\":\"EdDSA\"}")}.{B($"{{\"sub\":\"dev_admin\",\"n\":{_n}}}")}.sig";
            _valid.Add(access);
            return Json(200, new JsonObject { ["access_token"] = access, ["refresh_token"] = "rt-" + _n, ["display_name"] = "Dev Admin" });
        }

        private static HttpResponseMessage Json(int status, JsonNode body) =>
            new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}
