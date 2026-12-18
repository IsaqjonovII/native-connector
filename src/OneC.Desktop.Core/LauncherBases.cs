using System.Text;

namespace OneC.Desktop.Services;

public enum LauncherKind { File, Server, Web }

/// <summary>
/// One base from the 1C launcher's list. Its kind comes from the Connect line itself; <see cref="Id"/>
/// is the launcher's own <c>ID=</c> (the folder 1C keeps this base's per-user files in).
/// </summary>
public sealed record LauncherBase(string Name, LauncherKind Kind, string FilePath, string Server, string Ref, string Url, string Id = "")
{
    public string Location => Kind switch
    {
        LauncherKind.File => FilePath,
        LauncherKind.Server => $"{Server} / {Ref}",
        _ => Url
    };
}

/// <summary>
/// The 1C bases this Windows user has, read from the 1C launcher's own list
/// <c>%APPDATA%\1C\1CEStart\ibases.v8i</c> — the only source the old Connector used
/// (main.os:19885-20029). The user never types a connection or picks a type: <c>File=</c> is a
/// file base, <c>Srvr=</c> + <c>Ref=</c> a server base, <c>ws=</c> a web base. Read-only.
/// </summary>
public static class LauncherBases
{
    public static string DefaultFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "1C", "1CEStart", "ibases.v8i");

    /// <summary>Every section with a Connect line, in file order; folder groups are skipped.</summary>
    public static List<LauncherBase> Read(string? file = null)
    {
        var list = new List<LauncherBase>();
        string path = file ?? DefaultFile;
        if (!File.Exists(path)) return list;

        string text;
        // Shared read: the 1C launcher may have the file open (the old app copied it on a lock).
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var r = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            text = r.ReadToEnd();

        // A section is read whole (its ID= line comes after Connect=), then turned into a base.
        string? name = null, connect = null, id = null;
        void Flush()
        {
            if (name is { Length: > 0 } && connect is not null)
            {
                var p = BaseStore.ParseConnectionString(connect);
                LauncherBase? b =
                    p.TryGetValue("file", out var f) ? new(name, LauncherKind.File, f, "", "", "", id ?? "") :
                    p.TryGetValue("srvr", out var s) ? new(name, LauncherKind.Server, "", s, p.GetValueOrDefault("ref", ""), "", id ?? "") :
                    p.TryGetValue("ws", out var ws) ? new(name, LauncherKind.Web, "", "", "", ws, id ?? "") :
                    null;
                if (b is not null) list.Add(b);
            }
            name = connect = id = null;
        }
        foreach (var raw in text.Split('\n'))
        {
            string l = raw.Trim();
            if (l.StartsWith('[') && l.EndsWith(']')) { Flush(); name = l[1..^1].Trim(); continue; }
            if (name is null) continue;
            if (l.StartsWith("Connect=", StringComparison.OrdinalIgnoreCase)) connect ??= l["Connect=".Length..];   // one Connect per section
            else if (l.StartsWith("ID=", StringComparison.OrdinalIgnoreCase)) id ??= l["ID=".Length..].Trim();
        }
        Flush();
        return list;
    }

    /// <summary>
    /// The 1C users this Windows user has signed in to <paramref name="b"/> with, as 1C's own login window
    /// remembers them: <c>%APPDATA%\1C\1cv8\&lt;ID&gt;\lognhist.reg</c> (and the LOCALAPPDATA twin). Names
    /// only — 1C keeps no password there. No connection, no login: the list 1C itself offers on this
    /// computer. Empty when the base has no launcher ID or was never opened here.
    /// </summary>
    public static IReadOnlyList<string> RecentUsers(LauncherBase b, string? appData = null, string? localAppData = null)
    {
        if (b.Id.Length == 0 || b.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return Array.Empty<string>();
        var names = new List<string>();
        foreach (var root in new[]
                 {
                     appData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                 })
        {
            string file = Path.Combine(root, "1C", "1cv8", b.Id, "lognhist.reg");
            if (!File.Exists(file)) continue;
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var r = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                names.AddRange(ParseLoginHistory(r.ReadToEnd()));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The user names in a <c>lognhist.reg</c>: 1C's brace format, where the names are the quoted strings
    /// of the list that follows <c>{0,&lt;count&gt;,</c> — e.g. <c>{1,0,"","",0,1,{0,1,{"Бухгалтер"}},"",0,{}}</c>.
    /// Pure; unit-tested.
    /// </summary>
    public static IReadOnlyList<string> ParseLoginHistory(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, @"\{\s*0\s*,\s*(\d+)\s*,\s*\{((?:\s*""(?:[^""]|"""")*""\s*,?)*)\s*\}");
        if (!m.Success) return Array.Empty<string>();
        return System.Text.RegularExpressions.Regex.Matches(m.Groups[2].Value, @"""((?:[^""]|"""")*)""")
            .Select(q => q.Groups[1].Value.Replace("\"\"", "\"").Trim())
            .Where(n => n.Length > 0)
            .ToList();
    }
}
