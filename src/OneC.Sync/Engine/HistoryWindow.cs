using System.Globalization;
using OneC.Sync.Source;
using OneC.SyncState;

namespace OneC.Sync.Engine;

/// <summary>
/// How much history a table's first copy takes, for tables configured with <see cref="TablePlan.MonthsBack"/>
/// (documents and periodic registers; catalogs and charts always copy whole):
///  - the whole history when the user asked for it (<see cref="BasePlan.FullHistory"/>: the app's setting or the base's);
///  - else the whole history when the base is small — fewer than <see cref="SmallBase"/> rows in all its synced tables;
///  - else the last N months counted back from the newest date in 1C, from the 1st of that month. Not from today:
///    a copy of a base whose data stops in 2025 still gets its last 3 months, not nothing.
/// The choice is made once per table and kept in the sync state, so a restart, a growing base or a later change of
/// the setting never moves the window of a table that is already copied (the setting is about the FIRST copy).
/// </summary>
public static class HistoryWindow
{
    public const long SmallBase = 100_000;

    public static string Key(string baseId, string table) => $"window_from:{baseId}:{table}";

    /// <summary>The plan with each open window decided (from the saved choice, or now, and then saved).</summary>
    public static async Task<BasePlan> ResolveAsync(SyncDb db, IOneCReader reader, BasePlan plan, DateTime today, CancellationToken ct)
    {
        var open = plan.Tables.Where(t => t.MonthsBack is not null && t.From is null).ToList();
        if (open.Count == 0) return plan;
        var saved = db.Read(tx => open.ToDictionary(t => t.Table, t => tx.GetMeta(Key(plan.BaseId, t.Table))));

        bool whole = plan.FullHistory;
        if (!whole && saved.Values.Any(v => v is null))
            whole = await RowsBelowAsync(reader, plan, SmallBase, ct);

        var from = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
        foreach (var t in open)
        {
            if (saved[t.Table] is { } s)
            {
                from[t.Table] = s.Length == 0 ? null : DateTime.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                continue;
            }
            DateTime? f = null;
            if (!whole)
            {
                // Before tomorrow: future-dated rows (Kanstik has 2084 ones) must not push the window past today.
                DateTime newest;
                try { newest = await reader.LatestDateAsync(plan.BaseId, t, today.Date.AddDays(1), ct) ?? today.Date; }
                catch (OneCMetadataMissingException) { newest = today.Date; }
                var back = newest.AddMonths(-t.MonthsBack!.Value);
                f = new DateTime(back.Year, back.Month, 1);
            }
            from[t.Table] = f;
            db.Write(tx => tx.SetMeta(Key(plan.BaseId, t.Table), f?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""));
        }
        return plan with { Tables = plan.Tables.Select(t => from.TryGetValue(t.Table, out var f) ? t with { From = f } : t).ToList() };
    }

    /// <summary>True when all the base's synced tables together hold fewer than <paramref name="limit"/> rows (stops counting at the limit).</summary>
    private static async Task<bool> RowsBelowAsync(IOneCReader reader, BasePlan plan, long limit, CancellationToken ct)
    {
        long total = 0;
        foreach (var t in plan.Tables)
        {
            try { total += await reader.CountAsync(plan.BaseId, t with { From = null }, ct); }
            catch (OneCMetadataMissingException) { }                // a table this base does not have holds nothing
            if (total >= limit) return false;
        }
        return true;
    }
}
