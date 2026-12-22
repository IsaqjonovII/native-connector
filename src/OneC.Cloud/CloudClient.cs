using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OneC.Cloud;

/// <summary>
/// The AIBA cloud as the old Connector uses it (specs/2026-09-30-auth-and-cloud-link.md):
///   - login: form POST <c>{api}/auth/login</c> (phone, password) → access (1 day) + refresh (30 days);
///   - every call: <c>Authorization: Bearer</c> + <c>X-Device-Id</c>, nothing else (no company header);
///   - 401 → one refresh (<c>POST {api}/auth/refresh</c>, same refresh token back), one retry;
///     never for <c>/auth/*</c>; a failed refresh signs out;
///   - companies: <c>{api}/company/</c>, paged; 1C links: <c>{1c}/onec</c> on backend/1c.
/// On AIBA Next (<see cref="CloudEnvironment.IsNext"/>, aiba-next platform/src/modules/auth.rs):
///   - login: JSON POST <c>/api/v2/auth/login</c> (username, password, <c>client: "connector"</c>) →
///     a 12 h access token (claims sub = username, tenant) + a 30-day refresh token in the body;
///   - refresh: JSON POST <c>/api/v2/auth/refresh</c> — the refresh token is ONE-USE: each refresh returns a
///     new one, and showing a spent one again ends the whole session ("reuse"). The app and its sync engine
///     (another process) share the session, so a refresh runs under a cross-process lock and first re-reads
///     the stored session: whoever refreshed already, the other adopts its tokens instead of reusing;
///   - companies: <c>/api/v2/companies/</c> <c>{items, count}</c>; 1C records: the BFF's <c>/api/v2/1c/onec</c>
///     pipe to the tenant's onec module (same shapes as backend/1c).
/// Never logs request bodies, tokens or the /user/me body (it carries third-party OAuth tokens).
/// </summary>
public sealed class CloudClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly SessionStore _store;
    private readonly string _deviceId;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public CloudEnvironment Env { get; }
    public CloudSession? Session { get; private set; }
    public bool SignedIn => Session is not null;

    /// <summary>The session ended (refresh refused, or sign-out). Raised on the calling thread.</summary>
    public event EventHandler? SignedOut;
    /// <summary>The cloud refused the session (refresh token rejected): signed out without the user asking.</summary>
    public event EventHandler? SessionEnded;

    public CloudClient(CloudEnvironment env, SessionStore store, string deviceId, HttpMessageHandler? handler = null)
    {
        Env = env;
        _store = store;
        _deviceId = deviceId;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(30);
        Session = store.Load(env.Key);
    }

    // ---------------- auth ----------------

    /// <summary>+998 numbers are the norm; a bare 9-digit local number gets +998. The backend
    /// parses with default region US, so a number without the country code is refused (spec §1).</summary>
    public static string NormalizePhone(string input)
    {
        string digits = new(input.Where(char.IsDigit).ToArray());
        if (digits.Length == 9) return "+998" + digits;
        return digits.Length == 0 ? "" : "+" + digits;
    }

    /// <param name="login">The phone number on the legacy cloud; the AIBA username on AIBA Next.</param>
    public async Task<CloudSession> LoginAsync(string login, string password, CancellationToken ct = default)
    {
        if (Env.IsNext) return await LoginNextAsync(login.Trim(), password, ct);
        string e164 = NormalizePhone(login);
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(Env.ApiBase, "auth/login"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["phone"] = e164, ["password"] = password, ["is_socket_device"] = "false"
            })
        };
        req.Headers.Add("X-Device-Id", _deviceId);
        using var resp = await _http.SendAsync(req, ct);
        var body = await ReadJson(resp, ct);
        if (!resp.IsSuccessStatusCode) throw Error(resp.StatusCode, body);

        string access = body?["access_token"]?.GetValue<string>() ?? throw new CloudException(0, "bad_response", "The login answer had no token.");
        string refresh = body["refresh_token"]?.GetValue<string>() ?? "";

        // Names from /user/me; the user id from the token itself — backend/1c compares userId
        // with the JWT's sub (spec §5.1), so that is the id that must be sent.
        string first = "", last = "";
        using (var me = new HttpRequestMessage(HttpMethod.Get, new Uri(Env.ApiBase, "user/me")))
        {
            me.Headers.Authorization = new("Bearer", access);
            me.Headers.Add("X-Device-Id", _deviceId);
            using var mr = await _http.SendAsync(me, ct);
            var m = await ReadJson(mr, ct);
            if (!mr.IsSuccessStatusCode) throw Error(mr.StatusCode, m);
            first = m?["first_name"]?.GetValueKind() == JsonValueKind.String ? m["first_name"]!.GetValue<string>() : "";
            last = m?["last_name"]?.GetValueKind() == JsonValueKind.String ? m["last_name"]!.GetValue<string>() : "";
        }
        string userId = JwtSubject(access) ?? throw new CloudException(0, "bad_response", "The login token has no user id.");

        Session = new CloudSession(Env.Key, userId, e164, first, last, access, refresh);
        _store.Save(Session);
        return Session;
    }

    private async Task<CloudSession> LoginNextAsync(string username, string password, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(Env.ApiBase, "auth/login"))
        {
            Content = JsonContent.Create(new { username, password, client = "connector", device_name = Environment.MachineName })
        };
        req.Headers.Add("X-Device-Id", _deviceId);
        using var resp = await _http.SendAsync(req, ct);
        var body = await ReadJson(resp, ct);
        // Every wrong login or password is one 401, by design (no user enumeration).
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            throw new CloudException(401, "auth.password_incorrect", "Wrong login or password.");
        if (!resp.IsSuccessStatusCode) throw Error(resp.StatusCode, body);
        if (body?["mfa_required"] is not null || body?["challenge"] is not null)
            throw new CloudException(403, "auth.mfa_required",
                "This account signs in with a second step (a code). AIBA Connector cannot do that yet: use an account without it.");
        Session = NextSession(body, null) ?? throw new CloudException(0, "bad_response", "The login answer had no token.");
        _store.Save(Session);
        return Session;
    }

    /// <summary>A session from an AIBA Next login/refresh answer; the user id is the token's <c>sub</c> (the username).</summary>
    private CloudSession? NextSession(JsonNode? body, CloudSession? before)
    {
        if (body?["access_token"]?.GetValue<string>() is not { Length: > 0 } access) return null;
        string refresh = body["refresh_token"]?.GetValue<string>() is { Length: > 0 } r ? r : before?.RefreshToken ?? "";
        string user = JwtSubject(access) ?? OneCRecord.Str(body["username"]) ?? "";
        if (user.Length == 0) return null;
        string name = OneCRecord.Str(body["display_name"])?.Trim() ?? "";
        int sp = name.IndexOf(' ');
        return new CloudSession(Env.Key, user, user, sp > 0 ? name[..sp] : name, sp > 0 ? name[(sp + 1)..] : "", access, refresh);
    }

    /// <summary>
    /// Local sign-out, as the old app does (it never calls the server logout, which needs an
    /// fsm_token — spec open question 6). backend/1c checks only signature + expiry, so the
    /// token is deleted here and forgotten.
    /// </summary>
    public void SignOut()
    {
        Session = null;
        _store.Clear();
        SignedOut?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// After a 401 from another service (backend/1c called by the sync engine): one refresh of the
    /// current access token. False when there is no session, the refresh was refused, or the cloud did
    /// not answer (<see cref="RefreshAccessOutcomeAsync"/> tells those apart).
    /// </summary>
    public async Task<bool> RefreshAccessAsync(CancellationToken ct = default) =>
        await RefreshAccessOutcomeAsync(ct) == RefreshOutcome.Refreshed;

    /// <summary>
    /// The same refresh, with why it failed: <see cref="RefreshOutcome.Refused"/> = the session is over (sign in
    /// again); <see cref="RefreshOutcome.Unavailable"/> = AIBA did not answer properly (5xx, 429, network,
    /// timeout): the tokens are kept and the next 401 tries again.
    /// </summary>
    public Task<RefreshOutcome> RefreshAccessOutcomeAsync(CancellationToken ct = default) =>
        Session is { } s ? RefreshAsync(s.AccessToken, ct) : Task.FromResult(RefreshOutcome.Refused);

    /// <summary>Did the last refresh fail only because AIBA was not reachable (the session is kept)?</summary>
    public bool CloudUnreachable { get; private set; }

    /// <summary>
    /// C1 (old connector fb18336): only a 400 or 401 from <c>/auth/refresh</c> ends the session. A 5xx, a 429, a
    /// network error or a timeout keeps the tokens — a gateway blip or a backend restart must not sign out every
    /// Connector in the fleet. Pure; unit-tested.
    /// </summary>
    public static bool RefreshRefused(HttpStatusCode status) => status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized;

    // The refresh token the cloud refused: never POSTed again (each one would look like an attack to its rate limiter).
    private string? _refusedRefresh;

    private async Task<RefreshOutcome> RefreshAsync(string staleAccess, CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct);
        FileStream? crossProcess = null;
        bool ended = false;
        try
        {
            var s = Session;
            if (s is null) return RefreshOutcome.Refused;
            if (s.AccessToken != staleAccess) return RefreshOutcome.Refreshed;   // another call already refreshed
            // The sync engine (another process) uses the same session: one refresh at a time, and
            // whoever comes second takes the tokens the first one stored (AIBA Next spends a refresh
            // token on use — sending it twice would end the session).
            crossProcess = await LockAsync(Path.Combine(_store.Dir, "session.lock"), ct);
            var stored = _store.Load(Env.Key);
            // Signed out (or another user signed in) meanwhile, in the other process: this session is over.
            if (stored is null || stored.UserId != s.UserId) return RefreshOutcome.Refused;
            if (stored.AccessToken != staleAccess)
            {
                Session = stored;
                CloudUnreachable = false;
                return RefreshOutcome.Refreshed;
            }
            if (s.RefreshToken.Length == 0 || s.RefreshToken == _refusedRefresh) return RefreshOutcome.Refused;
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(Env.ApiBase, "auth/refresh"))
            {
                Content = JsonContent.Create(new { refresh_token = s.RefreshToken })
            };
            req.Headers.Add("X-Device-Id", _deviceId);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (!RefreshRefused(resp.StatusCode))
                {
                    CloudUnreachable = true;
                    return RefreshOutcome.Unavailable;
                }
                // Refused: the session is over for every process on this data folder. Forget it here too
                // (the stored copy is still the one refused — checked under the lock above), so no process
                // presents the dead token again.
                _refusedRefresh = s.RefreshToken;
                _store.Clear();
                Session = null;
                CloudUnreachable = false;
                ended = true;
                return RefreshOutcome.Refused;
            }
            var body = await ReadJson(resp, ct);
            if (Env.IsNext)
            {
                // A 2xx without a usable session is a broken answer, not a refusal: keep the tokens.
                if (NextSession(body, s) is not { } fresh || fresh.UserId != s.UserId) { CloudUnreachable = true; return RefreshOutcome.Unavailable; }
                Session = fresh;
            }
            else
            {
                if (body?["access_token"]?.GetValue<string>() is not { Length: > 0 } access) { CloudUnreachable = true; return RefreshOutcome.Unavailable; }
                string refresh = body["refresh_token"]?.GetValue<string>() is { Length: > 0 } r ? r : s.RefreshToken;
                Session = s with { AccessToken = access, RefreshToken = refresh };
            }
            _store.Save(Session);
            CloudUnreachable = false;
            return RefreshOutcome.Refreshed;
        }
        catch (HttpRequestException) { CloudUnreachable = true; return RefreshOutcome.Unavailable; }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { CloudUnreachable = true; return RefreshOutcome.Unavailable; }
        finally
        {
            crossProcess?.Dispose();
            _refreshGate.Release();
            if (ended) SessionEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// The cloud (or the sync engine, which shares this session) refused the session: tell the user and sign out.
    /// No-op when already signed out.
    /// </summary>
    public void EndSession()
    {
        if (Session is null) return;
        SessionEnded?.Invoke(this, EventArgs.Empty);
        SignOut();
    }

    /// <summary>An exclusive lock shared by every process on this data folder (the file stays; only the open handle locks).</summary>
    private static async Task<FileStream> LockAsync(string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var until = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { await Task.Delay(100, ct); }
        }
    }

    /// <summary>Sends with the current token; on 401 refreshes once and retries once.</summary>
    private async Task<JsonNode?> SendAsync(Func<HttpRequestMessage> make, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            var s = Session ?? throw new CloudException(401, "not_signed_in", "Sign in to the AIBA cloud first.");
            using var req = make();
            req.Headers.Authorization = new("Bearer", s.AccessToken);
            req.Headers.Add("X-Device-Id", _deviceId);
            using var resp = await _http.SendAsync(req, ct);
            var body = await ReadJson(resp, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                var outcome = await RefreshAsync(s.AccessToken, ct);
                if (outcome == RefreshOutcome.Refreshed) continue;
                // C1: AIBA not answering is not the end of the session — keep the tokens, say so, try again later.
                if (outcome == RefreshOutcome.Unavailable)
                    throw new CloudException(503, "cloud_unreachable", CloudException.Friendly(503, "cloud_unreachable"));
                if (Session is not null) EndSession();
                else SignOut();                                          // the refresh already said SessionEnded
                throw new CloudException(401, "auth.session_ended", CloudException.Friendly(401, "auth.invalid_refresh_token"));
            }
            if (!resp.IsSuccessStatusCode) throw Error(resp.StatusCode, body);
            return body;
        }
    }

    // ---------------- companies and 1C links ----------------

    /// <summary>All pages of <c>GET /company/</c> (both paging spellings, as the old app sends).</summary>
    public async Task<List<CloudCompany>> CompaniesAsync(CancellationToken ct = default)
    {
        var list = new List<CloudCompany>();
        if (Env.IsNext)
        {
            // One answer, no paging: an admin gets every company of the tenant, a user the ones they work for.
            var all = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(Env.ApiBase, "companies/")), ct);
            foreach (var c in all?["items"]?.AsArray() ?? new JsonArray())
                list.Add(new CloudCompany(OneCRecord.Str(c!["id"]) ?? "", OneCRecord.Str(c["name"]) ?? "",
                                          OneCRecord.Str(c["inn"]) ?? "", OneCRecord.Str(c["legal_form"]) ?? "", false));
            return list;
        }
        for (int page = 1, pages = 1; page <= pages && page <= 100; page++)
        {
            int p = page;
            var body = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get,
                new Uri(Env.ApiBase, $"company/?pageNumber={p}&pageSize=50&page={p}&size=50")), ct);
            pages = body?["pages"]?.GetValue<int>() ?? 1;
            foreach (var c in body?["results"]?.AsArray() ?? new JsonArray())
                list.Add(new CloudCompany(OneCRecord.Str(c!["id"]) ?? "", OneCRecord.Str(c["name"]) ?? "",
                                          OneCRecord.Str(c["inn"]) ?? "", OneCRecord.Str(c["form"]) ?? "",
                                          c["is_default"]?.GetValueKind() == JsonValueKind.True));
        }
        return list;
    }

    /// <summary>The company's 1C connections, without records being deleted (old app: info-base.ts:217).</summary>
    public async Task<List<OneCRecord>> OneCListAsync(string companyId, CancellationToken ct = default)
    {
        var list = new List<OneCRecord>();
        string cid = Uri.EscapeDataString(companyId);
        for (int page = 1, pages = 1; page <= pages && page <= 100; page++)
        {
            int p = page;
            var body = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get,
                new Uri(Env.OneCBase, $"onec?page={p}&size=50&companyId={cid}")), ct);
            pages = body?["pages"]?.GetValue<int>() ?? 1;
            foreach (var n in body?["items"]?.AsArray() ?? new JsonArray())
            {
                var r = OneCRecord.From(n!);
                if (r.Status != "deleting") list.Add(r);
            }
        }
        return list;
    }

    /// <summary><c>POST /onec</c>. 409 = a record with this company + odataName + name exists.
    /// <paramref name="version"/> may be null: backend/1c's OneCCreate.version is optional.</summary>
    public async Task<OneCRecord> OneCCreateAsync(string companyId, string name, string odataName, string provider,
                                                  string? version, CancellationToken ct = default)
    {
        if (provider is not ("unisoft" or "venkon")) throw new ArgumentException("provider must be unisoft or venkon", nameof(provider));
        string userId = Session?.UserId ?? throw new CloudException(401, "not_signed_in", "Sign in to the AIBA cloud first.");
        var body = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, new Uri(Env.OneCBase, "onec"))
        {
            Content = JsonContent.Create(new { userId, companyId, name, odataName, provider, version })
        }, ct);
        var node = body is JsonArray a && a.Count > 0 ? a[0]! : body!;
        return OneCRecord.From(node);
    }

    /// <summary>
    /// <c>DELETE /onec/connection/{id}</c>: the record turns "deleting" and backend/1c purges it
    /// with all its synced data in the background (v2 onec.py:171-201). Cannot be undone. 404 / 410
    /// mean it is already gone, as the old app counts them (accounting/page.tsx:148-165).
    /// </summary>
    public async Task OneCDeleteAsync(string oneCId, CancellationToken ct = default)
    {
        try
        {
            await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete,
                new Uri(Env.OneCBase, $"onec/connection/{Uri.EscapeDataString(oneCId)}")), ct);
        }
        catch (CloudException ex) when (ex.Status is 404 or 410) { }
    }

    /// <summary>
    /// The tables AIBA wants synced for this infobase, as 1C names: <c>GET /onec/{id}/sync-tables/effective</c> — the
    /// stored list, else the module's defaults for the base's software and revision. A module without that route
    /// (404) is asked <c>GET /onec/{id}/sync-tables</c>: the stored list only, empty when none is set (the app's
    /// own defaults then apply).
    /// </summary>
    public async Task<List<string>> OneCSyncTablesAsync(string oneCId, CancellationToken ct = default)
    {
        string id = Uri.EscapeDataString(oneCId);
        JsonNode? body;
        try { body = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(Env.OneCBase, $"onec/{id}/sync-tables/effective")), ct); }
        catch (CloudException ex) when (ex.Status == 404)
        {
            body = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(Env.OneCBase, $"onec/{id}/sync-tables")), ct);
        }
        return (body?["tables"] as JsonArray ?? new JsonArray())
               .Select(t => OneCRecord.Str(t?["table"])).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
    }

    /// <summary>One base's answer of <see cref="DeviceConfigAsync"/>: its new stamp and its tables, as 1C names.</summary>
    public sealed record BaseConfig(string Stamp, string Source, List<string> Tables);

    /// <summary>What <see cref="DeviceConfigAsync"/> got back: only the bases whose stamp changed, the ones AIBA refused,
    /// and the device stamp for all the bases asked (what the lease answers as <c>configStamp</c>).</summary>
    public sealed record DeviceConfig(Dictionary<string, BaseConfig> Changed, List<string> Refused, string ConfigStamp);

    /// <summary>
    /// <c>POST /api/sync/v1/devices/{device}/config</c> with the stamp this app holds per base (<c>""</c> = none): the
    /// answer has only the bases whose table list changed since. Null when the module has no such route (an older
    /// module, 404): the caller then asks each base with <see cref="OneCSyncTablesAsync"/>.
    /// </summary>
    public async Task<DeviceConfig?> DeviceConfigAsync(IReadOnlyDictionary<string, string> stamps, CancellationToken ct = default)
    {
        var bases = new JsonObject();
        foreach (var (id, stamp) in stamps) bases[id] = stamp;
        JsonNode? body;
        try
        {
            body = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post,
                new Uri(Env.Root, $"api/sync/v1/devices/{Uri.EscapeDataString(DeviceId.Get())}/config"))
            {
                Content = new StringContent(new JsonObject { ["bases"] = bases }.ToJsonString(), System.Text.Encoding.UTF8, "application/json")
            }, ct);
        }
        catch (CloudException ex) when (ex.Status is 404 or 405) { return null; }
        return ParseDeviceConfig(body);
    }

    /// <summary>The <see cref="DeviceConfigAsync"/> answer. Pure; unit-tested.</summary>
    public static DeviceConfig ParseDeviceConfig(JsonNode? body)
    {
        var changed = new Dictionary<string, BaseConfig>(StringComparer.Ordinal);
        foreach (var (id, v) in body?["bases"] as JsonObject ?? new JsonObject())
        {
            if (v is not JsonObject o || OneCRecord.Str(o["stamp"]) is not { Length: > 0 } stamp) continue;
            var tables = (o["tables"] as JsonArray ?? new JsonArray())
                .Select(t => OneCRecord.Str(t?["table"])).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
            changed[id] = new BaseConfig(stamp, OneCRecord.Str(o["source"]) ?? "", tables);
        }
        var refused = (body?["refused"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(r => OneCRecord.Str(r["oneCId"])).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList();
        return new DeviceConfig(changed, refused, OneCRecord.Str(body?["configStamp"]) ?? "");
    }

    // ---------------- 1C writes: the base's write path ----------------

    /// <summary>
    /// <c>GET /onec-writes/bases/{id}/health?companyId=</c>: the base's write path (<c>relay</c> — live through the
    /// Tauri Connector; <c>native</c> — this app, live or queued), its writer and how fresh its lease is.
    /// </summary>
    public Task<JsonNode?> WriteHealthAsync(string oneCId, string companyId, CancellationToken ct = default) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(Env.ApiBase,
            $"onec-writes/bases/{Uri.EscapeDataString(oneCId)}/health?companyId={Uri.EscapeDataString(companyId)}")), ct);

    /// <summary>
    /// <c>PUT /onec-writes/bases/{id}/write-path</c> (tenant admin): move the base's writes to <paramref name="path"/>
    /// (<c>relay</c> | <c>native</c>). A refusal throws <see cref="CloudException"/>; when AIBA's preflight said no
    /// (409), its <c>Body</c> holds the <c>checks</c> that failed — nothing was switched.
    /// </summary>
    public Task<JsonNode?> SetWritePathAsync(string oneCId, string companyId, string path, string? writer, CancellationToken ct = default)
    {
        if (path is not ("relay" or "native")) throw new ArgumentException("path must be relay or native", nameof(path));
        return SendAsync(() => new HttpRequestMessage(HttpMethod.Put, new Uri(Env.ApiBase, $"onec-writes/bases/{Uri.EscapeDataString(oneCId)}/write-path"))
        {
            Content = JsonContent.Create(new { companyId = int.TryParse(companyId, out int c) ? c : 0, path, writer })
        }, ct);
    }

    /// <summary>The base's write path from a health answer, either spelling (<c>v2</c> / <c>old</c> before the rename).</summary>
    public static string WritePathOf(JsonNode? health) => OneCRecord.Str(health?["writePath"]) switch
    {
        "native" or "v2" => "native",
        _ => "relay"
    };

    /// <summary><c>PATCH /onec/connection/{id} {status}</c> — active | inactive | running.</summary>
    public Task PatchStatusAsync(string oneCId, string status, CancellationToken ct = default) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Patch, new Uri(Env.OneCBase, $"onec/connection/{Uri.EscapeDataString(oneCId)}"))
        {
            Content = JsonContent.Create(new { status })
        }, ct);

    // ---------------- helpers ----------------

    private static async Task<JsonNode?> ReadJson(HttpResponseMessage resp, CancellationToken ct)
    {
        string text = await resp.Content.ReadAsStringAsync(ct);
        if (text.Length == 0) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    /// <summary>The backend answers <c>{errors:[{message}]}</c> or <c>{detail: key}</c> (spec §1).</summary>
    private static CloudException Error(HttpStatusCode status, JsonNode? body)
    {
        string code = "";
        if (body?["errors"] is JsonArray errs && errs.Count > 0) code = OneCRecord.Str(errs[0]?["message"]) ?? "";
        else if (body?["detail"] is { } d) code = d.GetValueKind() == JsonValueKind.String ? d.GetValue<string>() : "";
        return new CloudException((int)status, code, CloudException.Friendly((int)status, code)) { Body = body };
    }

    /// <summary>The <c>sub</c> claim of a JWT, without verifying it (the server does that).</summary>
    public static string? JwtSubject(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;
        string p = parts[1].Replace('-', '+').Replace('_', '/');
        p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
        try
        {
            var n = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(p)));
            return OneCRecord.Str(n?["sub"]);
        }
        catch (Exception e) when (e is FormatException or JsonException) { return null; }
    }

    public void Dispose()
    {
        _http.Dispose();
        _refreshGate.Dispose();
    }
}
