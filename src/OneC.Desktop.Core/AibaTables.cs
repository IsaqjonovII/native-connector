namespace OneC.Desktop.Services;

/// <summary>
/// What a change to AIBA's table list for one base means for that base's local list (sync-tables.json). Pure;
/// unit-tested. Tables the user added here by hand are never removed: only a table that came from AIBA's previous
/// list and is gone from the new one is.
/// </summary>
public static class AibaTables
{
    /// <summary>AIBA's names as the engine knows them: the old adapter's <c>_RecordType</c> register suffix dropped,
    /// de-duplicated, sorted (so the same list always saves the same way).</summary>
    public static List<string> Normalize(IEnumerable<string> names) =>
        names.Select(t => t.Trim())
             .Where(t => t.Length > 0)
             .Select(t => t.EndsWith("_RecordType", StringComparison.Ordinal) ? t[..^"_RecordType".Length] : t)
             .Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();

    /// <param name="aiba">AIBA's new list (normalized).</param>
    /// <param name="seenBefore">AIBA's list as this base last applied it; null = never applied.</param>
    /// <param name="have">The base's local list now.</param>
    /// <returns><c>Ask</c>: names to look up in 1C and add (new to both the local list and AIBA's previous list — a
    /// name AIBA listed before and this 1C did not have is not asked again). <c>Remove</c>: local tables that were in
    /// AIBA's previous list and are not in the new one.</returns>
    public static (List<string> Ask, List<string> Remove) Diff(IReadOnlyList<string> aiba, IReadOnlyCollection<string>? seenBefore,
                                                                IReadOnlyCollection<string> have)
    {
        var known = new HashSet<string>(seenBefore ?? Array.Empty<string>(), StringComparer.Ordinal);
        var haveSet = new HashSet<string>(have, StringComparer.Ordinal);
        var now = new HashSet<string>(aiba, StringComparer.Ordinal);
        var ask = aiba.Where(n => !haveSet.Contains(n) && !known.Contains(n)).ToList();
        var remove = known.Where(n => !now.Contains(n) && haveSet.Contains(n)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        return (ask, remove);
    }

    /// <summary>Waits between failed config checks: 1, 5, then 15 minutes.</summary>
    public static TimeSpan RetryAfter(int failures) => failures switch
    {
        <= 1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(5),
        _ => TimeSpan.FromMinutes(15)
    };
}
