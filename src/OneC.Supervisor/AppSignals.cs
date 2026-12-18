using System.Text.Json;

namespace OneC.Supervisor;

/// <summary>
/// One-line JSON events on stdout for the app that launched this Supervisor (after the <c>ready</c> line; the
/// app keeps reading stdout). Today: <c>session_ended</c> (C1/C2: AIBA refused the shared session — the app signs
/// out and tells the user, even while it sits hidden in the tray) and <c>update_required</c> (C9: the module asks
/// for a newer Connector). Each is written once per change, never per poll.
/// </summary>
public static class AppSignals
{
    private static readonly object Gate = new();
    private static string? _lastUpdate;
    private static int _sessionEnded;

    /// <summary>Where the lines go; tests swap it.</summary>
    public static TextWriter Out { get; set; } = Console.Out;

    public static void SessionEnded()
    {
        if (Interlocked.Exchange(ref _sessionEnded, 1) == 1) return;
        Write(new { @event = "session_ended" });
    }

    /// <param name="min">The module's floor, or null when this build is new enough again.</param>
    public static void UpdateRequired(string? min, string have)
    {
        lock (Gate)
        {
            if (min == _lastUpdate) return;
            _lastUpdate = min;
        }
        Write(new { @event = "update_required", min, have });
    }

    private static string? _lastStamp;

    /// <summary>
    /// <c>config_stamp</c>: the lease's <c>configStamp</c> — written when it differs from the last one written (so once
    /// after the engine starts, then only when AIBA changed a base's table list). The app compares it with the stamp
    /// it last applied and asks for the changed bases.
    /// </summary>
    public static void ConfigStamp(string stamp)
    {
        lock (Gate)
        {
            if (stamp == _lastStamp) return;
            _lastStamp = stamp;
        }
        Write(new { @event = "config_stamp", stamp });
    }

    /// <summary>A new sign-in (a reload with a fresh session) may end again later.</summary>
    public static void Reset()
    {
        Interlocked.Exchange(ref _sessionEnded, 0);
        lock (Gate) { _lastUpdate = null; _lastStamp = null; }
    }

    private static void Write(object e)
    {
        lock (Gate)
        {
            Out.WriteLine(JsonSerializer.Serialize(e));
            Out.Flush();
        }
    }
}
