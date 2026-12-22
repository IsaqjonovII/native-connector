using Microsoft.Data.Sqlite;
using OneC.Sync.Engine;
using OneC.Sync.Source;
using OneC.SyncState;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// The first copy's history (HistoryWindow): all of a small base, the last N months of 1C's own data for a big
/// one, all when the user asked, and a choice that never moves once made.
/// </summary>
public sealed class HistoryWindowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aiba-window-").FullName;
    private readonly FakeOneC _onec = new();
    private static readonly TablePlan Cat = new("Catalog_Cat", "Cat", Families.Catalog, false);
    private static readonly TablePlan Doc = new("Document_Doc", "Doc", Families.Document, true, MonthsBack: 3);
    private static readonly TablePlan Acc = new("AccountingRegister_Acc", "Acc", Families.AccountingRegister, true, MonthsBack: 3);
    private static readonly DateTime Today = new(2026, 10, 23);

    public HistoryWindowTests()
    {
        _onec.Tables["Cat"] = Enumerable.Range(1, 10).Select(FakeOneC.CatalogRow).ToList();
        // The base's data stops in May 2025 — long before "today" — plus one future-dated row (Kanstik's 2084 kind).
        _onec.Tables["Doc"] = Enumerable.Range(1, 20).Select(i => FakeOneC.DocumentRow(i, new DateTime(2024, 1, 1).AddDays(i * 25))).ToList();
        _onec.Tables["Doc"].Add(FakeOneC.DocumentRow(99, new DateTime(2084, 8, 14)));
        _onec.Tables["Acc"] = Enumerable.Range(1, 20).Select(i => FakeOneC.MovementRow(i, 1, new DateTime(2024, 1, 1).AddDays(i * 25))).ToList();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private SyncDb Db() => SyncDb.Open(Path.Combine(_dir, "sync.db"));

    private static BasePlan Plan(bool full = false) => new("b", false, null, "conn", new[] { Cat, Doc, Acc }, full);

    private static DateTime? From(BasePlan p, TablePlan t) => p.Tables.Single(x => x.Table == t.Table).From;

    [Fact]
    public async Task Small_base_copies_all_history()
    {
        using var db = Db();
        var p = await HistoryWindow.ResolveAsync(db, _onec, Plan(), Today, default);
        Assert.Null(From(p, Doc));
        Assert.Null(From(p, Acc));
        Assert.Null(From(p, Cat));
    }

    [Fact]
    public async Task Big_base_counts_back_from_its_newest_date_not_today()
    {
        _onec.Tables["Cat"] = Enumerable.Range(1, (int)HistoryWindow.SmallBase).Select(FakeOneC.CatalogRow).ToList();
        using var db = Db();
        var p = await HistoryWindow.ResolveAsync(db, _onec, Plan(), Today, default);
        // Newest document before tomorrow: 2024-01-01 + 500 days = 2025-05-15 (the 2084 row is left out); 3 months back, from the 1st.
        Assert.Equal(new DateTime(2025, 2, 1), From(p, Doc));
        Assert.Equal(new DateTime(2025, 2, 1), From(p, Acc));
        Assert.Null(From(p, Cat));                                          // lists always whole
    }

    [Fact]
    public async Task Full_history_setting_wins_over_size()
    {
        _onec.Tables["Cat"] = Enumerable.Range(1, (int)HistoryWindow.SmallBase).Select(FakeOneC.CatalogRow).ToList();
        using var db = Db();
        var p = await HistoryWindow.ResolveAsync(db, _onec, Plan(full: true), Today, default);
        Assert.Null(From(p, Doc));
        Assert.Null(From(p, Acc));
    }

    [Fact]
    public async Task Choice_is_kept_when_the_base_grows_or_the_setting_changes()
    {
        using var db = Db();
        await HistoryWindow.ResolveAsync(db, _onec, Plan(), Today, default);                 // small: all history, saved
        _onec.Tables["Cat"] = Enumerable.Range(1, (int)HistoryWindow.SmallBase).Select(FakeOneC.CatalogRow).ToList();
        var p = await HistoryWindow.ResolveAsync(db, _onec, Plan(), Today.AddMonths(5), default);
        Assert.Null(From(p, Doc));

        using var db2 = SyncDb.Open(Path.Combine(_dir, "other.db"));
        var big = await HistoryWindow.ResolveAsync(db2, _onec, Plan(), Today, default);      // big: a window, saved
        var again = await HistoryWindow.ResolveAsync(db2, _onec, Plan(full: true), Today, default);
        Assert.Equal(From(big, Doc), From(again, Doc));
    }
}
