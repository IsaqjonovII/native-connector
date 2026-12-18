namespace OneC.EventLog;

/// <summary>Part of one log file: what was read and how long the file was at that moment.</summary>
public readonly record struct LogChunk(byte[] Bytes, long Length);

/// <summary>
/// Where the bytes of a base's event log come from. <see cref="EventLogReader"/> holds every rule about
/// cursors, resets and rollbacks; a source only lists and reads, so a log on this disk and a log read
/// through 1C on another machine behave the same.
/// </summary>
public interface ILogFiles
{
    /// <summary>The names of the <c>.lgp</c> files, oldest first. Throws <see cref="IOException"/> when the log cannot be reached.</summary>
    IReadOnlyList<string> Segments(string log);

    /// <summary>Up to <paramref name="count"/> bytes from <paramref name="offset"/> (fewer, or none, at the end or at the source's own cap).</summary>
    LogChunk Read(string log, string file, long offset, int count);
}

/// <summary>Files on this machine; the log's address is its directory.</summary>
public sealed class LocalLogFiles : ILogFiles
{
    public static readonly LocalLogFiles Instance = new();

    public IReadOnlyList<string> Segments(string log) =>
        Directory.EnumerateFiles(log, "*.lgp").Select(Path.GetFileName).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToList();

    public LogChunk Read(string log, string file, long offset, int count)
    {
        using var fs = new FileStream(Path.Combine(log, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = fs.Length;
        int want = (int)Math.Clamp(length - offset, 0, count);
        if (want == 0) return new LogChunk(Array.Empty<byte>(), length);
        var buf = new byte[want];
        fs.Seek(offset, SeekOrigin.Begin);
        int read = fs.ReadAtLeast(buf, want, throwOnEndOfStream: false);
        return new LogChunk(read == want ? buf : buf[..read], length);
    }
}

/// <summary>
/// The address of a log read through 1C: <c>onec:&lt;server&gt;:&lt;cluster port&gt;/&lt;infobase name&gt;</c>. It names a
/// base, never a path — the 1C side finds the folder itself and serves nothing else. The name, not the GUID: a
/// base registered again keeps its address, and its new log shows as a reset.
/// </summary>
public sealed record RemoteLogAddress(string Server, string Infobase)
{
    private const string Prefix = "onec:";

    public override string ToString() => $"{Prefix}{Server}/{Infobase}";

    public static bool Is(string log) => log.StartsWith(Prefix, StringComparison.Ordinal);

    public static RemoteLogAddress Parse(string log)
    {
        int slash = log.IndexOf('/');
        return Is(log) && slash > Prefix.Length && slash < log.Length - 1
            ? new RemoteLogAddress(log[Prefix.Length..slash], log[(slash + 1)..])
            : throw new ArgumentException($"'{log}' is not a remote log address");
    }

    /// <summary>The address of a server base, or null for a file base: its server name and cluster port, lower-cased.</summary>
    public static RemoteLogAddress? Of(string connectionString)
    {
        var kv = LogLocator.ConnectionString(connectionString);
        if (!kv.TryGetValue("srvr", out var host) || !kv.TryGetValue("ref", out var name) || host.Trim().Length == 0 || name.Length == 0) return null;
        return new RemoteLogAddress(ServerKey(host), name);
    }

    /// <summary><c>HOST</c>, <c>host:1541</c> → <c>host:1541</c>.</summary>
    public static string ServerKey(string srvr)
    {
        string h = srvr.Trim().ToLowerInvariant();
        int port = LogLocator.ClusterPort(h);
        return (h.EndsWith(":" + port, StringComparison.Ordinal) ? h[..^(port.ToString().Length + 1)] : h) + ":" + port;
    }
}
