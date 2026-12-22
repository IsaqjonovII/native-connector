namespace OneC.Desktop.Services;

/// <summary>
/// C4: when the engine (OneC.Supervisor) dies on its own, the app starts it again — a tray app nobody looks at must
/// heal itself (the old Connector: 1 s Rust watchdog + 15 s UI health check). Backoff 1 s, 2 s, 4 s … 60 s; at most
/// <see cref="MaxPerWindow"/> restarts in <see cref="Window"/>, then it stops trying (a crash loop also kills every
/// host each time) and the user's Restart is the way back. A run that stayed up for <see cref="StableAfter"/> resets
/// the backoff. Pure (the clock is passed in); unit-tested.
/// </summary>
public sealed class RestartPolicy
{
    public int MaxPerWindow { get; init; } = 5;
    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan First { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan Max { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan StableAfter { get; init; } = TimeSpan.FromMinutes(10);

    private readonly List<DateTime> _restarts = new();
    private int _inARow;

    /// <summary>The engine died at <paramref name="nowUtc"/> after running since <paramref name="startedUtc"/>:
    /// how long to wait before starting it again, or null = give up (crash loop).</summary>
    public TimeSpan? Next(DateTime nowUtc, DateTime? startedUtc)
    {
        lock (_restarts)
        {
            if (startedUtc is { } s && nowUtc - s >= StableAfter) _inARow = 0;
            _restarts.RemoveAll(t => nowUtc - t >= Window);
            if (_restarts.Count >= MaxPerWindow) return null;
            _restarts.Add(nowUtc);
            double ms = First.TotalMilliseconds * Math.Pow(2, Math.Min(_inARow, 16));
            _inARow++;
            return TimeSpan.FromMilliseconds(Math.Min(ms, Max.TotalMilliseconds));
        }
    }

    /// <summary>A start the user (or the app) asked for: the next crash starts the backoff over.</summary>
    public void Reset()
    {
        lock (_restarts)
        {
            _restarts.Clear();
            _inARow = 0;
        }
    }
}
