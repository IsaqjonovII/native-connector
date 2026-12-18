using Microsoft.Data.Sqlite;
using OneC.Sync.Source;
using OneC.Sync.Verify;
using OneC.SyncState;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// A verify pass never deletes on its scan's word (old 7f7c437: "a truncated read fakes a mass deletion perfectly"):
/// keys it did not see are checked in 1C by id, and more confirmed-gone keys than the cap wait for approval.
/// </summary>
public sealed class VerifyDeleteSafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aiba-verify-").FullName;
    private readonly FakeOneC _onec = new();
    private static readonly TablePlan Doc = new("Document_Doc", "Doc", Families.Document, true);

    public VerifyDeleteSafetyTests()
    {
        _onec.Tables["Doc"] = Enumerable.Range(1, 100).Select(i => FakeOneC.DocumentRow(i, new DateTime(2026, 9, 1).AddHours(i))).ToList();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>A db that already holds every document at its current version (as after a first copy).</summary>
    private SyncDb Synced()
    {
        var db = SyncDb.Open(Path.Combine(_dir, "sync.db"));
        db.Write(tx => { foreach (var r in _onec.Tables["Doc"]) tx.SetVersion("b", Doc.Table, (string)r["id"]!, (string?)r["dataVersion"]); });
        return db;
    }

    private static List<WorkItem> Work(SyncDb db) => db.Read(tx => tx.PeekWork("b", 1000));

    [Fact]
    public async Task AFewGoneObjectsAreDeleted()
    {
        using var db = Synced();
        _onec.Tables["Doc"].RemoveRange(0, 3);
        var r = await new VerifyRunner(db, _onec).VerifyTableAsync("b", Doc, false, default);
        Assert.Equal(3, r.Gone);
        Assert.Equal(3, Work(db).Count(w => w.Flags.HasFlag(WorkFlags.Deleted)));
        Assert.Empty(db.Read(tx => tx.DeadLetters("b")));
    }

    [Fact]
    public async Task AnObjectTheScanMissedButOneCHasIsReReadNotDeleted()
    {
        using var db = Synced();
        var hidden = (string)_onec.Tables["Doc"][7]["id"]!;
        _onec.HiddenFromScan.Add(hidden);
        await new VerifyRunner(db, _onec).VerifyTableAsync("b", Doc, false, default);
        var item = Assert.Single(Work(db));
        Assert.Equal(hidden, item.ObjectKey);
        Assert.False(item.Flags.HasFlag(WorkFlags.Deleted));
        Assert.True(item.Flags.HasFlag(WorkFlags.Changed));
    }

    [Fact]
    public void ForgettingABaseLeavesTheOthersAlone()
    {
        using var db = Synced();
        db.Write(tx =>
        {
            tx.SetVersion("bb", Doc.Table, "k1", "v");
            tx.SetMeta("snapshot_done:b:" + Doc.Table, "x");
            tx.SetMeta("snapshot_done:bb:" + Doc.Table, "x");
            tx.SetMeta("base_backoff_until:b", "x");
        });
        db.Write(tx => tx.ForgetBase("b"));
        Assert.Null(db.Read(tx => tx.GetVersion("b", Doc.Table, (string)_onec.Tables["Doc"][0]["id"]!)));
        Assert.Null(db.Read(tx => tx.GetMeta("snapshot_done:b:" + Doc.Table)));
        Assert.Null(db.Read(tx => tx.GetMeta("base_backoff_until:b")));
        Assert.Equal("v", db.Read(tx => tx.GetVersion("bb", Doc.Table, "k1")));                  // "bb" is another base
        Assert.Equal("x", db.Read(tx => tx.GetMeta("snapshot_done:bb:" + Doc.Table)));
    }

    [Fact]
    public async Task AMassDisappearanceWaitsForApprovalAndDeletesNothing()
    {
        using var db = Synced();
        _onec.Tables["Doc"].RemoveRange(0, 50);                                  // cap for 100 keys: max(20, 5) = 20
        var verify = new VerifyRunner(db, _onec);
        await verify.VerifyTableAsync("b", Doc, false, default);
        Assert.DoesNotContain(Work(db), w => w.Flags.HasFlag(WorkFlags.Deleted));
        Assert.Equal(50, db.Read(tx => tx.DeadLetters("b", DeadLetterCategories.NeedsApproval)).Count);
        // Found gone again by the next pass: still one approval item per object.
        await verify.VerifyTableAsync("b", Doc, false, default);
        Assert.Equal(50, db.Read(tx => tx.DeadLetters("b", DeadLetterCategories.NeedsApproval)).Count);
    }
}
