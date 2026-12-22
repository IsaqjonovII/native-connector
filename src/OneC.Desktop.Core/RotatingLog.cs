using System.IO.Compression;
using System.Text.RegularExpressions;

namespace OneC.Desktop.Services;

/// <summary>
/// C7: a log file that never grows without limit (old Connector logging.rs: 10 MB → <c>.log.old</c>, 20 MB in all).
/// Past <see cref="MaxBytes"/> the file becomes <c>&lt;name&gt;.old</c> (the previous .old is dropped) and a new one
/// starts. Every line is scrubbed of passwords and tokens first (<see cref="Scrub"/>). Thread-safe; never throws.
/// </summary>
public sealed class RotatingLog(string path, long maxBytes = 10 * 1024 * 1024)
{
    private readonly object _gate = new();

    public string Path { get; } = path;
    public long MaxBytes { get; } = maxBytes;

    public void Write(string line)
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
                var fi = new FileInfo(Path);
                if (fi.Exists && fi.Length >= MaxBytes) File.Move(Path, Path + ".old", overwrite: true);
                File.AppendAllText(Path, $"{DateTime.Now:s} {Scrub(line)}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static readonly Regex[] Secrets =
    {
        new(@"(?i)(Pwd\s*=\s*)(""(?:[^""]|"""")*""|[^;""]*)", RegexOptions.Compiled),                 // 1C connection string
        new(@"(?i)(""?(?:password|pwd|refresh_token|access_token|token)""?\s*[:=]\s*)(""[^""]*""|[^\s,;}]+)", RegexOptions.Compiled),
        new(@"(?i)(Bearer\s+)([A-Za-z0-9\-_\.=]+)", RegexOptions.Compiled),
        new(@"(?i)(X-AIBA-Token:\s*)(\S+)", RegexOptions.Compiled),
    };

    /// <summary>Passwords, tokens and bearer values replaced by <c>***</c>. Pure; unit-tested.</summary>
    public static string Scrub(string line)
    {
        foreach (var r in Secrets) line = r.Replace(line, m => m.Groups[1].Value + "***");
        return line;
    }
}

/// <summary>
/// C7 "Save logs for support": the app's and the engine's logs (current + .old) and the non-secret settings in one
/// zip. An ALLOWLIST of files (old Connector 1.3.36 shipped config.local.json): never bases.json (protected
/// passwords), session.json (tokens), links or the sync state db. Every text file is scrubbed again on the way in.
/// </summary>
public static class SupportBundle
{
    public static readonly IReadOnlyList<string> Files = new[]
    {
        "app.log", "app.log.old", "engine.log", "engine.log.old", "sync.json", "sync-tables.json", "ui.json", "cloud-settings.json"
    };

    /// <returns>The files that went in.</returns>
    public static IReadOnlyList<string> Create(string dataDir, string zipPath)
    {
        var added = new List<string>();
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var name in Files)
        {
            string src = Path.Combine(dataDir, name);
            if (!File.Exists(src)) continue;
            string text;
            try
            {
                using var fs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs);
                text = sr.ReadToEnd();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var w = new StreamWriter(entry.Open()))
                foreach (var line in text.Split('\n')) w.Write(RotatingLog.Scrub(line.TrimEnd('\r')) + "\n");
            added.Add(name);
        }
        var info = zip.CreateEntry("about.txt");
        using (var w = new StreamWriter(info.Open()))
            w.Write($"AIBA Connector support bundle\ncreated {DateTime.Now:s}\nmachine {Environment.MachineName}\nwindows {Environment.OSVersion}\nfiles {string.Join(", ", added)}\n");
        return added;
    }
}
