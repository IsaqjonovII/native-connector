namespace OneC.Supervisor;

/// <summary>
/// D4: at most one host-fatal recycle per host key per <see cref="Window"/>. A recycle restarts every base
/// of that 1C version, so one flapping base must not keep restarting its neighbours (critique-2 D4).
/// </summary>
internal sealed class HostFatalPolicy(TimeSpan window)
{
    private readonly Dictionary<string, DateTime> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _suppressed = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan Window { get; } = window;

    /// <summary>True when a recycle of <paramref name="key"/> may start now (and books it).</summary>
    public bool TryTake(string key, DateTime nowUtc)
    {
        lock (_last)
        {
            if (_last.TryGetValue(key, out var at) && nowUtc - at < Window)
            {
                _suppressed[key] = _suppressed.GetValueOrDefault(key) + 1;
                return false;
            }
            _last[key] = nowUtc;
            _suppressed[key] = 0;
            return true;
        }
    }

    /// <summary>How many host-fatal reports were suppressed since the last recycle of <paramref name="key"/>.</summary>
    public int Suppressed(string key)
    {
        lock (_last) return _suppressed.GetValueOrDefault(key);
    }
}
