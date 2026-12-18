using System.Text;
using System.Xml.Linq;

namespace OneC.Desktop.Services;

/// <summary>
/// The 1C users of a base, before anyone signs in — the list 1C's own login window shows.
/// <para>
/// 1C serves it without a login over HTTP: <c>GET &lt;publication&gt;/e1cib/users</c> answers the users marked
/// «Показывать в списке выбора», one per line (UTF-8, BOM, CRLF) — the request 1C's web client makes when its
/// user list opens (verified on 8.3.27, juicy_garden, 2026-10-21). A web base has that URL in the launcher; a
/// server base has it when the same base is published on this computer's web server (IIS:
/// <c>inetpub\wwwroot\&lt;name&gt;\default.vrd</c>, whose <c>ib</c> names the server base). A server base with no
/// publication has no such door: 1C's own client asks over its private TCP protocol, and the COM connector
/// (agent / working-process admin included) has no call for it.
/// </para>
/// Names only; nothing here signs in or sends a password.
/// </summary>
public static class OneCUsers
{
    public sealed record Publication(string Url, string Server, string Ref);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>The users 1C offers for <paramref name="b"/>: its web list when there is one, else empty.</summary>
    public static async Task<IReadOnlyList<string>> FromServerAsync(LauncherBase b, CancellationToken ct = default)
    {
        string? url = b.Kind == LauncherKind.Web ? b.Url
            : b.Kind == LauncherKind.Server ? For(b, LocalPublications())?.Url
            : null;
        if (url is null) return Array.Empty<string>();
        try
        {
            using var r = await Http.GetAsync(url.TrimEnd('/') + "/e1cib/users", ct);
            if (!r.IsSuccessStatusCode) return Array.Empty<string>();
            return ParseUsers(Encoding.UTF8.GetString(await r.Content.ReadAsByteArrayAsync(ct)));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException) { return Array.Empty<string>(); }
    }

    /// <summary>The body of <c>e1cib/users</c>: one name per line. Pure; unit-tested.</summary>
    public static IReadOnlyList<string> ParseUsers(string body) =>
        body.TrimStart('\uFEFF').Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().ToList();

    /// <summary>The 1C publications of this computer's IIS default site (folder name, <c>default.vrd</c>).</summary>
    public static IReadOnlyList<Publication> LocalPublications(string? wwwroot = null)
    {
        var list = new List<Publication>();
        string root = wwwroot ?? Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "inetpub", "wwwroot");
        if (!Directory.Exists(root)) return list;
        foreach (var dir in Directory.GetDirectories(root))
        {
            string vrd = Path.Combine(dir, "default.vrd");
            if (!File.Exists(vrd)) continue;
            try { if (ParseVrd(File.ReadAllText(vrd), "http://localhost") is { } p) list.Add(p); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
        }
        return list;
    }

    /// <summary>A <c>default.vrd</c> → its URL on <paramref name="host"/> and the server base it serves. Pure; unit-tested.</summary>
    public static Publication? ParseVrd(string xml, string host)
    {
        var point = XDocument.Parse(xml).Root;
        string? path = point?.Attribute("base")?.Value, ib = point?.Attribute("ib")?.Value;
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(ib)) return null;
        var p = BaseStore.ParseConnectionString(ib);
        if (!p.TryGetValue("srvr", out var srvr) || !p.TryGetValue("ref", out var rf)) return null;   // a file base's publication
        return new Publication(host.TrimEnd('/') + "/" + path.Trim('/'), srvr, rf);
    }

    /// <summary>The publication of the server base <paramref name="b"/>, if any (same cluster address and base). Pure.</summary>
    public static Publication? For(LauncherBase b, IEnumerable<Publication> pubs) =>
        pubs.FirstOrDefault(p => p.Ref.Equals(b.Ref, StringComparison.OrdinalIgnoreCase) && SameCluster(p.Server, b.Server));

    /// <summary><c>win-11-2070:2541</c> = <c>WIN-11-2070:2541</c> = <c>localhost:2541</c> on that machine; no port = 1541.</summary>
    public static bool SameCluster(string a, string b) => Norm(a) == Norm(b);

    private static string Norm(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (s.StartsWith("tcp://")) s = s[6..];
        string host = s, port = "1541";
        int colon = s.LastIndexOf(':');
        if (colon > 0) { host = s[..colon]; port = s[(colon + 1)..]; }
        if (host is "localhost" or "127.0.0.1" or "." || host == Environment.MachineName.ToLowerInvariant()) host = "this-machine";
        return host + ":" + port;
    }
}
