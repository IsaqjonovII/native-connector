using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using OneC.Sync.Targets.Rust;

namespace OneC.Supervisor;

/// <summary>
/// M3 LIVE dispatch: a persistent WebSocket on which AIBA rings this device the moment one of its connections has a
/// queued command (<c>{"t":"wake","oneCId":"1"}</c>). The ring carries no command: the device answers it with its
/// ordinary lease (<see cref="DeviceCommandRunner.Wake"/>), so the ledger's lease, token, ack and expiry stay the
/// only way work arrives, and the 2 s poll stays the fallback whenever the socket is down.
/// <para>Dials <c>ws/sync/devices/{id}/socket</c> (the BFF; an edge upgrades only under <c>/ws/</c>), then the
/// module's own <c>api/sync/v1/devices/{id}/socket</c>. Neither answering (404) means an AIBA without a doorbell: it
/// stays quiet and asks again in 10 minutes. Every (re)connect rings once, for anything queued while it was down.</para>
/// </summary>
public sealed class Doorbell(Uri root, IRustCredential credential, string deviceId, string installId,
                             Func<IReadOnlyList<string>> connections, Action ring) : IAsyncDisposable
{
    public static readonly string[] Paths = ["ws/sync/devices/{0}/socket", "api/sync/v1/devices/{0}/socket"];
    private static readonly TimeSpan NoDoorbellRetry = TimeSpan.FromMinutes(10);

    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _session;
    private Task? _loop;
    private int _path = -1;

    /// <summary>"connected", "connecting", "not offered", "stopped". For the status page and tests.</summary>
    public string State { get; private set; } = "stopped";
    public long Rings => Interlocked.Read(ref _rings);
    private long _rings;

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    /// <summary>The served connections changed: the open socket is closed and a new one names the new set.</summary>
    public void Reconnect()
    {
        try { _session?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>The socket URI for one of <see cref="Paths"/>. Pure.</summary>
    public static Uri SocketUri(Uri root, string pathFormat, string deviceId, IEnumerable<string> connections)
    {
        var http = new Uri(root, string.Format(pathFormat, Uri.EscapeDataString(deviceId)) +
                                 "?connections=" + Uri.EscapeDataString(string.Join(",", connections)));
        var b = new UriBuilder(http) { Scheme = http.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" };
        return b.Uri;
    }

    /// <summary>Is this text frame a ring? <c>wake</c> and <c>hello</c> both are. Pure.</summary>
    public static bool IsRing(string text)
    {
        try { return JsonNode.Parse(text)?["t"]?.GetValue<string>() is "wake" or "hello"; }
        catch (Exception) { return false; }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.Zero;
        while (!ct.IsCancellationRequested)
        {
            var conns = connections();
            if (conns.Count == 0) { await Pause(TimeSpan.FromSeconds(5), ct); continue; }
            State = "connecting";
            var (ws, status) = await ConnectAsync(conns, ct);
            if (ws is null)
            {
                if (status == HttpStatusCode.NotFound)
                {
                    State = "not offered";
                    Console.Error.WriteLine("doorbell: AIBA offers no device socket — leasing on the poll only");
                    await Pause(NoDoorbellRetry, ct);
                    continue;
                }
                backoff = Backoff(backoff);
                State = "connecting";
                await Pause(backoff, ct);
                continue;
            }
            State = "connected";
            var opened = DateTime.UtcNow;
            using (ws)
            {
                _session = CancellationTokenSource.CreateLinkedTokenSource(ct);
                try { await ReadAsync(ws, _session.Token); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (OperationCanceledException) { /* Reconnect(): the connection set changed */ }
                catch (Exception e) { Console.Error.WriteLine($"doorbell: {e.Message}"); }
                finally
                {
                    _session.Dispose();
                    _session = null;
                    State = "connecting";
                }
                if (ws.State == WebSocketState.Open)
                    try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch { }
            }
            // A socket the far side closed at once (a proxy whose module is down accepts, then closes) is a failed
            // dial, not a session: back off instead of spinning. A real session resets the backoff.
            if (DateTime.UtcNow - opened < ShortSession)
            {
                backoff = Backoff(backoff);
                await Pause(backoff, ct);
            }
            else backoff = TimeSpan.Zero;
        }
        State = "stopped";
    }

    private static readonly TimeSpan ShortSession = TimeSpan.FromSeconds(5);

    /// <summary>1 s, 2 s … 15 s: a doorbell is cheap to redial and the poll covers the gap. Pure.</summary>
    public static TimeSpan Backoff(TimeSpan last) =>
        last <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(Math.Min(15, last.TotalSeconds * 2));

    private async Task<(ClientWebSocket? Ws, HttpStatusCode? Status)> ConnectAsync(IReadOnlyList<string> conns, CancellationToken ct)
    {
        HttpStatusCode? last = null;
        int from = _path >= 0 ? _path : 0, to = _path >= 0 ? _path : Paths.Length - 1;
        for (int i = from; i <= to; i++)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var ws = new ClientWebSocket();
                ws.Options.CollectHttpResponseDetails = true;
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(30);
                ws.Options.SetRequestHeader("X-Install-Id", installId);
                // The credential writes its own header (Bearer, or the service secret on a local module).
                using (var probe = new HttpRequestMessage())
                {
                    credential.Apply(probe, await credential.GetAsync(ct));
                    foreach (var h in probe.Headers) ws.Options.SetRequestHeader(h.Key, string.Join(",", h.Value));
                }
                try
                {
                    using var dial = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    dial.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(SocketUri(root, Paths[i], deviceId, conns), dial.Token);
                    _path = i;
                    return (ws, ws.HttpStatusCode);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    last = ws.HttpStatusCode;
                    ws.Dispose();
                    if (last == HttpStatusCode.Unauthorized && attempt == 0 && await credential.RefreshAsync(ct)) continue;
                    if (last != HttpStatusCode.NotFound)
                        Console.Error.WriteLine($"doorbell: {(last is { } s ? (int)s + " " : "")}{e.Message}");
                    break;
                }
            }
            if (last != HttpStatusCode.NotFound) return (null, last);
        }
        _path = -1;
        return (null, last);
    }

    private async Task ReadAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[4096];
        var text = new StringBuilder();
        while (ws.State == WebSocketState.Open)
        {
            var r = await ws.ReceiveAsync(buf, ct);
            if (r.MessageType == WebSocketMessageType.Close) return;
            if (r.MessageType != WebSocketMessageType.Text) continue;
            text.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
            if (text.Length > 64 * 1024) { text.Clear(); continue; }
            if (!r.EndOfMessage) continue;
            if (IsRing(text.ToString()))
            {
                Interlocked.Increment(ref _rings);
                ring();
            }
            text.Clear();
        }
    }

    private static async Task Pause(TimeSpan t, CancellationToken ct)
    {
        try { await Task.Delay(t, ct); } catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop is not null) try { await _loop; } catch { }
        _stop.Dispose();
    }
}
