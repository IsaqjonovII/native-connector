using System.Globalization;
using System.Text.Json.Nodes;
using OneC.EventLog;
using OneC.Ipc;
using OneC.Sync.Scheduling;

namespace OneC.Supervisor;

/// <summary>The log cannot be reached right now: the caller keeps its cursor and tries again.</summary>
public sealed class LogUnavailableException(string message) : IOException(message);

/// <param name="Server">The cluster, as <see cref="RemoteLogAddress.ServerKey"/> writes it.</param>
/// <param name="Carriers">Bases of that cluster that hold the extension, in order of preference; the rest are backups.</param>
/// <param name="Install">Put the extension into a carrier that lacks it (or has another version).</param>
public sealed record LogReaderConfig(string Server, IReadOnlyList<string> Carriers, bool Install);

/// <param name="File">The built <c>AIBAConnector.cfe</c>.</param>
public sealed record ExtensionFile(string File, string Version);

/// <summary>
/// The logs of one 1C cluster on another machine, read through the AIBAConnector extension in one of its
/// bases (the carrier). One background call a second gives the size of every watched base's newest segment;
/// an idle base costs nothing more. When a carrier fails the next one takes over; when all fail the logs read
/// as unavailable, cursors stay, and the engine falls back to timed passes until a carrier answers again.
/// One call at a time: more would only open more sessions in the carrier.
/// </summary>
public sealed class RemoteLogSource : IAsyncDisposable
{
    public delegate Task<IpcResponse> Send(string baseName, string op, JsonObject args, int deadlineMs, CancellationToken ct);

    private sealed record Entry(string Guid, string Segment, long Size);
    private sealed class Carrier(string name) { public readonly string Name = name; public DateTime NotBefore; public bool Ready; public string? Error; }

    private readonly LogReaderConfig _config;
    private readonly ExtensionFile? _extension;
    private readonly Send _send;
    private readonly List<Carrier> _carriers;
    private readonly string _names;
    private readonly SemaphoreSlim _one = new(1);
    private readonly CancellationTokenSource _stop = new();
    private volatile Dictionary<string, Entry> _seen = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _seenAt, _listedAt;
    private Task? _loop;
    private long _calls, _failovers;

    public RemoteLogSource(LogReaderConfig config, IEnumerable<string> infobases, ExtensionFile? extension, Send send)
    {
        if (config.Carriers.Count == 0) throw new ArgumentException($"log reader of {config.Server}: no carrier base");
        _config = config; _extension = extension; _send = send;
        _carriers = config.Carriers.Select(c => new Carrier(c)).ToList();
        _names = string.Join('\n', infobases.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>A full look at the folders (new segment, new or re-registered base); between them only known files are measured.</summary>
    public TimeSpan ListEvery { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>A carrier that failed is not asked again for this long while another one works.</summary>
    public TimeSpan CarrierPause { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Sizes older than this say nothing: the logs count as unreadable.</summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromSeconds(15);

    public string Server => _config.Server;
    public string? Active { get; private set; }
    public string? LastError { get; private set; }
    public long Calls => Interlocked.Read(ref _calls);
    public long Failovers => Interlocked.Read(ref _failovers);
    public IReadOnlyList<(string Base, bool Ready, string? Error)> Carriers => _carriers.Select(c => (c.Name, c.Ready, c.Error)).ToList();

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await LookAsync(ct); LastError = null; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { LastError = e.Message; _listedAt = default; }
            try { await Task.Delay(Every, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One look: the folders when due, otherwise the sizes of the segments already known.</summary>
    public async Task LookAsync(CancellationToken ct)
    {
        var known = _seen;
        if (known.Count == 0 || DateTime.UtcNow - _listedAt >= ListEvery)
        {
            var fresh = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in Lines(await CallAsync("Журналы", ct, _names)))
                if (line.Split('\t') is [var guid, var name, { Length: > 0 } segment, var size]) fresh[name] = new Entry(guid, segment, Number(size));
            _seen = fresh;
            _listedAt = DateTime.UtcNow;
        }
        else
        {
            var order = known.ToList();
            var sizes = Lines(await CallAsync("Размеры", ct, string.Join('\n', order.Select(e => $"{e.Value.Guid}|{e.Value.Segment}"))));
            if (sizes.Length != order.Count) throw new LogUnavailableException($"{order.Count} sizes asked, {sizes.Length} returned");
            _seen = order.Zip(sizes).ToDictionary(z => z.First.Key, z => z.First.Value with { Size = Number(z.Second) }, StringComparer.OrdinalIgnoreCase);
        }
        _seenAt = DateTime.UtcNow;
    }

    public LogStat? Stat(string infobase) =>
        DateTime.UtcNow - _seenAt <= StaleAfter && _seen.TryGetValue(infobase, out var e) && e.Size >= 0 ? new LogStat(e.Segment, e.Size, default) : null;

    public IReadOnlyList<string> Segments(string infobase) =>
        Lines(Call("Сегменты", Guid(infobase))).Order(StringComparer.OrdinalIgnoreCase).ToList();

    public LogChunk Read(string infobase, string file, long offset, int count)
    {
        string answer = Call("Прочитать", Guid(infobase), file, offset, count);
        int bar = answer.IndexOf('|');
        if (bar < 1) throw new LogUnavailableException("unexpected answer of the log reader");
        return new LogChunk(Convert.FromBase64String(answer[(bar + 1)..]), Number(answer[..bar]));
    }

    private string Guid(string infobase) =>
        _seen.TryGetValue(infobase, out var e) ? e.Guid : throw new LogUnavailableException($"{infobase} is not known on {Server}: {LastError ?? "not listed"}");

    private string Call(string function, params object[] args) => CallAsync(function, _stop.Token, args).GetAwaiter().GetResult();

    private async Task<string> CallAsync(string function, CancellationToken ct, params object[] args)
    {
        await _one.WaitAsync(ct);
        try
        {
            var now = DateTime.UtcNow;
            // The preferred carrier first; one that failed lately only when no other is left to ask.
            foreach (var c in _carriers.OrderBy(c => c.NotBefore > now))
            {
                var r = await TryAsync(c, function, args, ct);
                if (r is null) continue;
                if (Active != c.Name) { if (Active is not null) Interlocked.Increment(ref _failovers); Active = c.Name; }
                return r;
            }
            throw new LogUnavailableException($"no carrier of {Server} answers: " + string.Join("; ", _carriers.Select(c => $"{c.Name}: {c.Error}")));
        }
        finally { _one.Release(); }
    }

    /// <summary>The answer, or null when this carrier cannot serve now (it then pauses).</summary>
    private async Task<string?> TryAsync(Carrier c, string function, object[] args, CancellationToken ct)
    {
        if (!c.Ready && _config.Install && _extension is { } x)
        {
            var i = await _send(c.Name, Ops.Extension, new JsonObject { ["file"] = x.File, ["version"] = x.Version }, 120_000, ct);
            if (!i.Ok) { Pause(c, "extension: " + i.Error!.Message); return null; }
        }
        Interlocked.Increment(ref _calls);
        var r = await _send(c.Name, Ops.Logs, new JsonObject
        {
            ["function"] = function,
            ["args"] = new JsonArray(args.Select(a => (JsonNode)(a switch { string s => s, int n => n, long n => n, _ => throw new ArgumentException("log argument") })).ToArray())
        }, 60_000, ct);
        if (r.Ok) { c.Ready = true; c.Error = null; c.NotBefore = default; return r.Result?["text"]?.GetValue<string>() ?? ""; }
        Pause(c, r.Error!.Message);
        return null;
    }

    private void Pause(Carrier c, string error) { c.Ready = false; c.Error = error; c.NotBefore = DateTime.UtcNow + CarrierPause; }

    private static string[] Lines(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static long Number(string s) => long.Parse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop is not null) await _loop;
        _stop.Dispose();
    }
}

/// <summary>Every log the engine follows, wherever it is: local folders and the bases of remote clusters.</summary>
public sealed class LogSources(IReadOnlyList<RemoteLogSource> remote) : ILogFiles, IFeedStat
{
    private readonly FileFeedStat _local = new();

    public IReadOnlyList<RemoteLogSource> Remote => remote;

    public IReadOnlyList<string> Segments(string log) =>
        RemoteLogAddress.Is(log) ? Source(log, out var b).Segments(b) : LocalLogFiles.Instance.Segments(log);

    public LogChunk Read(string log, string file, long offset, int count) =>
        RemoteLogAddress.Is(log) ? Source(log, out var b).Read(b, file, offset, count) : LocalLogFiles.Instance.Read(log, file, offset, count);

    public LogStat? Stat(string log) => RemoteLogAddress.Is(log) ? Source(log, out var b).Stat(b) : _local.Stat(log);

    private RemoteLogSource Source(string log, out string infobase)
    {
        var a = RemoteLogAddress.Parse(log);
        infobase = a.Infobase;
        return remote.FirstOrDefault(r => r.Server == a.Server) ?? throw new LogUnavailableException($"no log reader is configured for {a.Server}");
    }
}
