using System.Collections.Concurrent;

namespace OneC.Sessions;

/// <summary>
/// Dev-only fault injection (D55): makes the next calls for a base hang on their session thread, the way a 1C call
/// that never returns does — the thread is busy and nothing can interrupt it. Off unless the host runs with
/// <c>AIBA_HOST_FAULTS=1</c>; a release build never sets it.
/// </summary>
public static class HostFaults
{
    public static bool Enabled { get; } = Environment.GetEnvironmentVariable("AIBA_HOST_FAULTS") == "1";

    private static readonly ConcurrentDictionary<string, (int Ms, int Left)> Hangs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The next <paramref name="count"/> calls for <paramref name="baseName"/> hang <paramref name="ms"/> each.</summary>
    public static void ArmHang(string baseName, int ms, int count)
    {
        if (!Enabled) throw new InvalidOperationException("host faults are off (AIBA_HOST_FAULTS=1)");
        if (count <= 0 || ms <= 0) Hangs.TryRemove(baseName, out _);
        else Hangs[baseName] = (ms, count);
    }

    /// <summary>How long this call must hang, or 0. Counts the call down.</summary>
    internal static int TakeHang(string baseName) => Take(Hangs, baseName);

    private static readonly ConcurrentDictionary<string, (int Ms, int Left)> WriteHangs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> WriteFails = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The next <paramref name="count"/> document writes of <paramref name="baseName"/> hang <paramref name="ms"/> INSIDE
    /// the write — after it started, just before 1C's <c>Записать</c> — then write (a call that lands late), or, with
    /// <paramref name="fail"/>, are refused (a call that never lands). The resolve-not-landed proof (GPT P0, 2026-12-03).
    /// </summary>
    public static void ArmWriteHang(string baseName, int ms, int count, bool fail)
    {
        if (!Enabled) throw new InvalidOperationException("host faults are off (AIBA_HOST_FAULTS=1)");
        if (count <= 0 || ms <= 0) WriteHangs.TryRemove(baseName, out _);
        else { WriteHangs[baseName] = (ms, count); WriteFails[baseName] = fail; }
    }

    /// <summary>How long this write must hang (0 = none) and whether it fails after. Counts the write down.</summary>
    public static (int Ms, bool Fail) TakeWriteHang(string baseName) =>
        Take(WriteHangs, baseName) is var ms and > 0 ? (ms, WriteFails.TryGetValue(baseName, out bool f) && f) : (0, false);

    private static int Take(ConcurrentDictionary<string, (int Ms, int Left)> hangs, string baseName)
    {
        if (!Enabled) return 0;
        while (hangs.TryGetValue(baseName, out var h))
        {
            var next = h.Left <= 1 ? default : (h.Ms, h.Left - 1);
            bool swapped = next == default ? hangs.TryRemove(new KeyValuePair<string, (int, int)>(baseName, h))
                                           : hangs.TryUpdate(baseName, next, h);
            if (swapped) return h.Ms;
        }
        return 0;
    }
}
