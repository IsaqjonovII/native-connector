using System.Text.Json;

namespace OneC.Cloud;

/// <summary>
/// Which AIBA cloud the app talks to. <see cref="IsNext"/> = AIBA Next (aiba-next BFF + its Rust
/// modules): login, companies and 1C records there, and sync into the tenant's onec module. The
/// default is Development on AIBA Next (user 2026-10-13: "for now we only work with dev-next").
/// The legacy clouds stay reachable with Ctrl+Shift+D, as in the old Connector
/// (connector src/stores/app.ts:15,48). A "custom" one comes from
/// <c>%LOCALAPPDATA%\AIBA\Connector\cloud.json</c> — used for the local stub.
/// Base URIs end with '/' so relative paths append instead of replacing the last segment.
/// </summary>
public sealed record CloudEnvironment(string Key, string Label, Uri ApiBase, Uri OneCBase, bool IsNext = false)
{
    public static readonly CloudEnvironment Prod =
        new("prod", "Production", new Uri("https://api.aiba.group/api/v1/"), new Uri("https://1c.aiba.group/api/v2/"));

    public static readonly CloudEnvironment Dev =
        new("dev", "Development", new Uri("https://api-dev.aiba.uz/api/v1/"), new Uri("https://aiba-1c-dev.aiba.uz/api/v2/"));

    /// <summary>
    /// AIBA Next, development (dev-next.aiba.uz): <c>/api/v2/auth/*</c> and <c>/api/v2/companies/</c> on the
    /// BFF; 1C records through its <c>/api/v2/1c/*</c> pipe to the tenant's onec module; sync through its
    /// <c>/api/sync/v1/*</c> pipe (<see cref="Root"/>).
    /// </summary>
    public static readonly CloudEnvironment DevNext =
        new("dev-next", "Development (next)", new Uri("https://dev-next.aiba.uz/api/v2/"), new Uri("https://dev-next.aiba.uz/api/v2/1c/"), IsNext: true);

    /// <summary>The host root (<c>https://dev-next.aiba.uz/</c>) — where the sync API lives on AIBA Next.</summary>
    public Uri Root => new(ApiBase.GetLeftPart(UriPartial.Authority) + "/");

    /// <summary>Development (next), the legacy Production and Development, and the custom one when <c>cloud.json</c> exists and is valid.</summary>
    public static IReadOnlyList<CloudEnvironment> Available(string settingsDir)
    {
        var list = new List<CloudEnvironment> { DevNext, Prod, Dev };
        if (Custom(settingsDir) is { } c) list.Add(c);
        return list;
    }

    public static CloudEnvironment Find(string settingsDir, string? key) =>
        Available(settingsDir).FirstOrDefault(e => e.Key == key) ?? DevNext;

    /// <summary>
    /// <c>{ "label": "...", "apiBase": "...", "oneCBase": "...", "next": true }</c>. Plain http only on loopback.
    /// <c>"next": true</c> = a local AIBA Next stack (its BFF on this machine), signed in and synced like dev-next.
    /// </summary>
    public static CloudEnvironment? Custom(string settingsDir)
    {
        string path = Path.Combine(settingsDir, "cloud.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            var api = Slash(r.GetProperty("apiBase").GetString()!);
            var onec = Slash(r.GetProperty("oneCBase").GetString()!);
            if (!Allowed(api) || !Allowed(onec)) return null;
            string label = r.TryGetProperty("label", out var l) ? l.GetString() ?? "Custom" : "Custom";
            bool next = r.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.True;
            return new CloudEnvironment("custom", label, api, onec, IsNext: next);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or UriFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Tokens only ever travel over TLS, except to this machine (the stub).</summary>
    public static bool Allowed(Uri u) => u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback);

    private static Uri Slash(string s) => new(s.EndsWith('/') ? s : s + "/");
}
