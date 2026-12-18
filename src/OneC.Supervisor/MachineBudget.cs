using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using OneC.Sync.Scheduling;

namespace OneC.Supervisor;

/// <summary>
/// How much of this machine the connector may use, from its RAM and cores: 1C sessions cost 50–275 MB each in
/// the host, plus the 1C server's own memory when it runs here too. Two sessions always stay free for
/// interactive work. Every number can be set in sync.json (<c>"budgets"</c>).
/// </summary>
public sealed record MachineBudget(int HostSessions, int HostWorkingSetMb, SyncBudgets Sync)
{
    /// <summary>Below this share of free RAM only changes already seen are synced: no first copies, no timed passes.</summary>
    public const double LowMemoryShare = 0.10;

    public static MachineBudget For(long totalMb, int cores, JsonObject? set = null)
    {
        int Set(string key, int value) => set?[key] is JsonValue v ? v.GetValue<int>() : value;
        int sessions = Math.Max(3, Set("hostSessions", (int)Math.Clamp(totalMb / 2048, 4, 24)));
        int active = Set("activeBases", Math.Clamp(Math.Min(sessions / 2, cores), 2, 12));
        return new MachineBudget(sessions, Set("hostMemoryMb", (int)Math.Clamp(totalMb / 12, 1200, 6000)), new SyncBudgets
        {
            MaxActiveBases = active,
            SyncSessionsGlobal = sessions - 2,
            UploadConcurrency = Math.Clamp(active, 4, 8),
            // A stat of 200 logs costs ~2 ms of CPU; a second is what a user waits for.
            FeedPollActive = TimeSpan.FromMilliseconds(Set("pollMs", 1000)),
            FeedPollIdle = TimeSpan.FromMilliseconds(Set("pollIdleMs", 2000)),
            MaxStatsPerTick = 1000
        });
    }

    public static MachineBudget ForThisMachine(JsonObject? set = null) => For(Memory().TotalMb, Environment.ProcessorCount, set);

    public static bool LowMemory() { var (total, free) = Memory(); return total > 0 && free < total * LowMemoryShare; }

    private static (long TotalMb, long FreeMb) Memory()
    {
        var s = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref s) ? ((long)(s.TotalPhys >> 20), (long)(s.AvailPhys >> 20)) : (0, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }

    [DllImport("kernel32", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus s);
}
