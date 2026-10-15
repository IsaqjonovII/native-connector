using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using OneC.Cloud;
using OneC.Supervisor;
using OneC.Sync.Abstractions;
using OneC.Sync.Targets.Rust;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// The AIBA Next cloud (aiba-next platform/src/modules/auth.rs) against a fake with its rules: JSON
/// login with <c>client: "connector"</c>, a one-use refresh token whose reuse ends the session, MFA
/// answered with a challenge, companies as <c>{items, count}</c>. Plus the multi-connection Rust
/// target the desktop syncs through. Nothing here talks to a real server.
/// </summary>
public class NextCloudTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiba-next-" + Guid.NewGuid().ToString("N"));
    private readonly FakeNext _next = new();

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private CloudClient Client() => new(CloudEnvironment.DevNext, new SessionStore(_dir), "test-device", _next);

    [Fact]
    public async Task LoginAsTheConnectorKeepsBothTokensEncrypted()
    {
        using var c = Client();
        var s = await c.LoginAsync(" dev_admin ", FakeNext.Password);
        Assert.Equal("dev_admin", s.UserId);                              // the token's sub: what the onec module checks
        Assert.Equal(("Dev", "Admin"), (s.FirstName, s.LastName));
        Assert.Equal("connector", _next.LastLoginClient);                  // refresh token in the body, 12 h access
        string file = File.ReadAllText(Path.Combine(_dir, "session.json"));
        Assert.DoesNotContain(s.AccessToken, file);
        Assert.DoesNotContain(s.RefreshToken, file);
        Assert.DoesNotContain(FakeNext.Password, file);
        using var again = Client();
        Assert.True(again.SignedIn);
    }

    [Fact]
    public async Task WrongPasswordAndSecondStepAreSaidPlainly()
    {
        using var c = Client();
        var wrong = await Assert.ThrowsAsync<CloudException>(() => c.LoginAsync("dev_admin", "nope"));
        Assert.Equal("Wrong login or password.", wrong.Message);
        _next.Mfa = true;
        var mfa = await Assert.ThrowsAsync<CloudException>(() => c.LoginAsync("dev_admin", FakeNext.Password));
        Assert.Contains("second step", mfa.Message);
        Assert.False(c.SignedIn);
        Assert.False(File.Exists(Path.Combine(_dir, "session.json")));
    }

    [Fact]
    public async Task CompaniesComeFromTheItemsList()
    {
        using var c = Client();
        await c.LoginAsync("dev_admin", FakeNext.Password);
        var list = await c.CompaniesAsync();
        Assert.Equal(new[] { ("5", "KAN MChJ", "301234567"), ("7", "Bilim", "309876543") }, list.Select(x => (x.Id, x.Name, x.Inn)));
    }

    [Fact]
    public async Task AnExpiredTokenIsRefreshedOnceWithTheCurrentRefreshToken()
    {
        using var c = Client();
        await c.LoginAsync("dev_admin", FakeNext.Password);
        _next.ExpireAccess();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => c.CompaniesAsync()));
        Assert.Equal(1, _next.Refreshes);
        Assert.Equal(0, _next.Reuses);
        Assert.True(c.SignedIn);
    }

    /// <summary>
    /// The app and its sync engine hold the same session in two processes. The one that refreshes
    /// second must take the stored tokens, not spend the old refresh token again — aiba-next answers
    /// that with "refresh token reused" and ends the session for both.
    /// </summary>
    [Fact]
    public async Task TheAppAndTheEngineShareOneRefreshWithoutReuse()
    {
        using var app = Client();
        await app.LoginAsync("dev_admin", FakeNext.Password);
        using var engine = Client();                                     // loaded from session.json, like the Supervisor
        _next.ExpireAccess();

        Assert.True(await engine.RefreshAccessAsync());
        Assert.Equal(1, _next.Refreshes);
        Assert.Equal(2, (await app.CompaniesAsync()).Count);              // app: 401 → adopts the engine's tokens
        Assert.Equal(1, _next.Refreshes);
        Assert.Equal(0, _next.Reuses);
        Assert.Equal(engine.Session!.AccessToken, app.Session!.AccessToken);
        Assert.True(app.SignedIn);
    }

    [Fact]
    public async Task SigningOutInTheAppEndsTheEnginesSessionToo()
    {
        using var app = Client();
        await app.LoginAsync("dev_admin", FakeNext.Password);
        using var engine = Client();
        app.SignOut();
        _next.ExpireAccess();
        Assert.False(await engine.RefreshAccessAsync());                 // no refresh behind the user's back
        Assert.Equal(0, _next.Refreshes);
        Assert.False(File.Exists(Path.Combine(_dir, "session.json")));
    }

    [Fact]
    public async Task OneEngineSyncsSeveralConnectionsEachUnderItsOwnPath()
    {
        var api = new FakeSyncApi();
        var http = new HttpClient(api) { BaseAddress = new Uri("https://dev-next.aiba.uz/") };
        var cred = new BearerCredential(_ => Task.FromResult("user-token"));
        var t = new RustConnectionsTarget(new[] { new RustSyncTarget(http, cred, "1"), new RustSyncTarget(http, cred, "2") });
        var cfg = await t.GetSyncConfigAsync("1", default);              // connection 1 has binding 15
        Assert.Equal("1", cfg.SharedPartitionId);

        var row = new SyncRow("k", 1, Encoding.UTF8.GetBytes("{}"));
        Assert.True((await t.UploadRowsAsync(new UploadBatch("b1", "15", "Document_X", new[] { row }), default)).Ok);
        Assert.True((await t.UploadRowsAsync(new UploadBatch("b2", "2", "Catalog_Y", new[] { row }), default)).Ok);
        Assert.Equal("/api/sync/v1/connections/1/rows", api.Paths[^2]);   // the binding's rows go to its connection
        Assert.Equal("/api/sync/v1/connections/2/rows", api.Paths[^1]);
        Assert.All(api.Auth, a => Assert.Equal("Bearer user-token", a));  // the user's token, never a service secret

        var unknown = await t.UploadRowsAsync(new UploadBatch("b3", "99", "Catalog_Y", new[] { row }), default);
        Assert.Equal(Outcome.Transient, unknown.Outcome);                 // never guessed into another connection
        await Assert.ThrowsAsync<ArgumentException>(() => t.GetPresenceAsync("3", default));
    }

    /// <summary>Each base's command runner leases only its own connection's writes, as the user.</summary>
    [Fact]
    public async Task EachBaseLeasesOnlyItsOwnConnectionsWrites()
    {
        var api = new FakeSyncApi();
        var http = new HttpClient(api) { BaseAddress = new Uri("https://dev-next.aiba.uz/") };
        var cred = new BearerCredential(_ => Task.FromResult("user-token"));
        var t = new RustConnectionsTarget(new[] { new RustSyncTarget(http, cred, "1"), new RustSyncTarget(http, cred, "2") });

        var leased = await t.Connection("2").LeaseCommandsAsync(1, 300, default);
        Assert.Equal("cmd-2", Assert.Single(leased).CommandId);
        Assert.Equal("/api/sync/v1/connections/2/commands/lease", api.Paths[^1]);
        Assert.Equal("Bearer user-token", api.Auth[^1]);
        Assert.Throws<ArgumentException>(() => t.Connection("3"));       // a base not linked here gets no runner
    }

    /// <summary>Write v2 D5: the lease names what this Connector runs, its machine and build; a v2 step comes back with its write id.</summary>
    [Fact]
    public async Task AV2LeaseNamesTheConnectorAndAV2OutcomeIsAlwaysReported()
    {
        var api = new FakeSyncApi();
        var http = new HttpClient(api) { BaseAddress = new Uri("https://dev-next.aiba.uz/") };
        var t = new RustSyncTarget(http, new BearerCredential(_ => Task.FromResult("user-token")), "4");
        var id = new RustSyncTarget.ConnectorIdentity(CommandRunner.Capabilities, "BUH-PC", "1.1.0");
        var c = Assert.Single(await t.LeaseCommandsAsync(1, 300, default, id));
        var lease = JsonNode.Parse(api.Bodies[^1])!;
        Assert.Contains("write.v2", lease["capabilities"]!.AsArray().Select(x => (string?)x));
        Assert.Equal("BUH-PC", (string?)lease["device"]!["machine"]);
        Assert.Equal("w-4", c.WriteId);
        Assert.Equal("1.2.0", t.MinConnectorVersion);
        Assert.True((await t.ReportCommandAsync(c, "retry", null, new JsonObject { ["layer"] = "Busy", ["started"] = false }, default)).Ok);
        var report = JsonNode.Parse(api.Bodies[^1])!;
        Assert.Equal("retry", (string?)report["state"]);
        Assert.Equal("lt", (string?)report["leaseToken"]);
        // An old-style lease (no identity) sends neither field.
        await t.LeaseCommandsAsync(1, 300, default);
        Assert.Null(JsonNode.Parse(api.Bodies[^1])!["capabilities"]);
    }

    /// <summary>aiba-next's auth rules, small: one user, rotating one-use refresh tokens, reuse = session ended.</summary>
    private sealed class FakeNext : HttpMessageHandler
    {
        public const string Password = "Pa55-word";
        private readonly HashSet<string> _validAccess = new();
        private readonly HashSet<string> _liveRefresh = new(), _spentRefresh = new();
        private int _n;
        public bool Mfa;
        public int Refreshes, Reuses;
        public string? LastLoginClient;

        public void ExpireAccess() { lock (_validAccess) _validAccess.Clear(); }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            string path = r.RequestUri!.AbsolutePath;
            var body = r.Content is null ? null : JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
            lock (_validAccess)
            {
                switch (path)
                {
                    case "/api/v2/auth/login":
                        if ((string?)body!["username"] != "dev_admin" || (string?)body["password"] != Password) return Json(401, new JsonObject { ["detail"] = "Login yoki parol noto'g'ri" });
                        LastLoginClient = (string?)body["client"];
                        if (Mfa) return Json(200, new JsonObject { ["mfa_required"] = true, ["challenge"] = "c1", ["expires_in"] = 300 });
                        return Tokens();
                    case "/api/v2/auth/refresh":
                        string presented = (string)body!["refresh_token"]!;
                        if (_spentRefresh.Contains(presented)) { Reuses++; _liveRefresh.Clear(); return Json(401, new JsonObject { ["detail"] = "refresh token reused" }); }
                        if (!_liveRefresh.Remove(presented)) return Json(401, new JsonObject { ["detail"] = "invalid refresh token" });
                        _spentRefresh.Add(presented);
                        Refreshes++;
                        return Tokens();
                    case "/api/v2/companies/":
                        if (r.Headers.Authorization?.Parameter is not { } a || !_validAccess.Contains(a)) return Json(401, new JsonObject { ["detail"] = "Invalid token" });
                        return Json(200, JsonNode.Parse("""{"items":[{"id":5,"name":"KAN MChJ","inn":"301234567","legal_form":"MChJ"},{"id":7,"name":"Bilim","inn":"309876543","legal_form":null}],"count":2}""")!);
                    default:
                        return Json(404, new JsonObject());
                }
            }
        }

        private HttpResponseMessage Tokens()
        {
            _n++;
            string access = Jwt("dev_admin", _n), refresh = "rt-" + _n;
            _validAccess.Add(access);
            _liveRefresh.Add(refresh);
            return Json(200, new JsonObject
            {
                ["access_token"] = access, ["token_type"] = "bearer", ["expires_in"] = 43200, ["username"] = "dev_admin",
                ["display_name"] = "Dev Admin", ["is_admin"] = true, ["role"] = "tenant_admin", ["tenant"] = "dev",
                ["refresh_token"] = refresh, ["refresh_expires_in"] = 2592000
            });
        }

        private static string Jwt(string sub, int n)
        {
            static string B(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return $"{B("{\"alg\":\"EdDSA\"}")}.{B($"{{\"sub\":\"{sub}\",\"tenant\":\"dev\",\"n\":{n}}}")}.sig";
        }

        private static HttpResponseMessage Json(int status, JsonNode body) =>
            new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    /// <summary>The sync API's config and rows routes, recording where each call went and with what credential.</summary>
    private sealed class FakeSyncApi : HttpMessageHandler
    {
        public readonly List<string> Paths = new(), Auth = new(), Bodies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            string path = r.RequestUri!.AbsolutePath;
            string body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            lock (Paths) { Paths.Add(path); Auth.Add(r.Headers.Authorization?.ToString() ?? ""); Bodies.Add(body); }
            if (path.EndsWith("/config", StringComparison.Ordinal))
                return Ok("""{"connectionId":"1","provider":"venkon","sharedPartition":"1","partitions":[{"partitionId":"1","orgRef":null,"companyId":"5"},{"partitionId":"15","orgRef":"org-a","companyId":"6"}]}""");
            if (path.EndsWith("/commands/lease", StringComparison.Ordinal))
            {
                string conn = path.Split('/')[^3];
                string write = JsonNode.Parse(body)?["capabilities"] is null ? "null" : $"\"w-{conn}\"";
                return Ok($$"""{"commands":[{"commandId":"cmd-{{conn}}","kind":"document.post","partition":"{{conn}}","payload":{"docType":"D","ref":"r"},"attempt":1,"leaseToken":"lt","writeId":{{write}}}],"minConnectorVersion":"1.2.0"}""");
            }
            if (path.EndsWith("/result", StringComparison.Ordinal))
                return Ok("""{"commandId":"cmd","state":"queued"}""");
            if (path.EndsWith("/rows", StringComparison.Ordinal) && r.Method == HttpMethod.Post)
            {
                int rows = JsonNode.Parse(await r.Content!.ReadAsStringAsync(ct))!["rows"]!.AsArray().Count;
                return Ok($$"""{"status":"{{new string('i', rows)}}","rejected":[]}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
