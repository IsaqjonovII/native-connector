using OneC.SyncState;
using OneC.Sync.Incremental;
using OneC.Sync.Source;

namespace OneC.Sync.Verify;

public sealed record VerifyResult(long Scanned, int Changed, int Gone, int Queued);

/// <summary>
/// The verify pass (§12), shared by Recovery, Fallback and a newly bound organisation: a narrow scan
/// of <c>(Ссылка, ВерсияДанных)</c> in 1C's own order, page by page against the stored versions —
/// new or changed objects become sync items, keys 1C no longer has become deletes. Memory stays
/// one page; each page's stamps and the items it produced commit together, so a crash mid-pass
/// loses nothing (the next pass starts over with a new run id). Only objects that differ cost an
/// upload: after a feed reset this replaces re-sending the whole table.
/// </summary>
public sealed class VerifyRunner(SyncDb db, IOneCReader reader)
{
    public int PageSize { get; init; } = 5000;

    /// <param name="recordedDocuments">Documents whose movements are synced: a changed one needs a recorder sync, not only its row.</param>
    public async Task<VerifyResult> VerifyTableAsync(string baseId, TablePlan t, bool recordedDocuments, CancellationToken ct)
    {
        if (t.Family is not (Families.Catalog or Families.Document))
        {
            // Registers follow their documents; charts and independent registers are refreshed whole.
            if (t.Family is Families.Chart or Families.IndependentInfoRegister)
                db.Write(tx => tx.UpsertWork(new WorkRequest(baseId, t.Table, t.Table, WorkFlags.Refresh, ItemPriority.Verify)));
            return new VerifyResult(0, 0, 0, t.Family is Families.Chart or Families.IndependentInfoRegister ? 1 : 0);
        }
        bool doc = t.Family == Families.Document;
        var changedFlags = doc && recordedDocuments ? WorkFlags.Changed | WorkFlags.Movements : WorkFlags.Changed;
        long run = db.Write(tx => tx.StartRun(baseId, "verify " + t.Table));
        long scanned = 0;
        int changed = 0, queued = 0;
        string? after = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (rows, next) = await reader.VersionPageAsync(baseId, t, after, PageSize, ct);
            scanned += rows.Count;
            db.Write(tx =>
            {
                var diff = tx.MarkSeen(baseId, t.Table, run, rows);
                // A parked document (the copy stepped over it: it cannot be read in time) is already queued on its own;
                // while 1C still has the same version, queueing it again on every pass only repeats the timeout.
                if (doc && diff.Count > 0)
                {
                    var versions = rows.ToDictionary(r => r.Id.ToLowerInvariant(), r => r.Version, StringComparer.Ordinal);
                    diff = diff.Where(k => tx.GetMeta(Snapshot.SnapshotRunner.ParkedKey(baseId, t.Table, k)) is not { } p ||
                                           p[(p.IndexOf('|') + 1)..] != versions.GetValueOrDefault(k.ToLowerInvariant())).ToList();
                }
                foreach (var key in diff) tx.UpsertWork(new WorkRequest(baseId, t.Table, key, changedFlags, ItemPriority.Verify));
                changed += diff.Count;
                queued += diff.Count;
            });
            if (next is null) break;
            after = next;
        }
        // Stored keys the scan did not see. A truncated or rights-limited read looks exactly like a mass deletion
        // ("a truncated read fakes a mass deletion perfectly", old 7f7c437), so nothing is deleted on the scan's
        // word: 1C is asked for exactly these ids. One that is still there is re-read (out of the window, or moved
        // in the scan's order) — its handler decides; one that is gone is deleted, unless more are gone at once
        // than DeleteCap allows: then each waits for the user's approval and nothing is deleted.
        var unseen = new List<string>();
        while (true)
        {
            var missing = db.Read(tx => tx.UnseenKeys(baseId, t.Table, run, 1000));
            if (missing.Count == 0) break;
            // Stamped so the loop moves on; a delete item removes the version when it runs.
            db.Write(tx => { foreach (var key in missing) tx.SetVersion(baseId, t.Table, key, tx.GetVersion(baseId, t.Table, key), run); });
            unseen.AddRange(missing);
        }
        var gone = new List<string>();
        foreach (var chunk in unseen.Chunk(ConfirmChunk))
        {
            ct.ThrowIfCancellationRequested();
            var present = await reader.ExistingAsync(baseId, t, chunk, ct);
            var still = chunk.Where(k => present.Contains(k.ToLowerInvariant())).ToList();
            if (still.Count > 0)
                db.Write(tx => { foreach (var key in still) tx.UpsertWork(new WorkRequest(baseId, t.Table, key, changedFlags, ItemPriority.Verify)); });
            changed += still.Count;
            queued += still.Count;
            gone.AddRange(chunk.Where(k => !present.Contains(k.ToLowerInvariant())));
        }
        int cap = DeleteCap(scanned + unseen.Count);
        if (gone.Count > cap)
        {
            string why = $"{gone.Count} {t.Name} objects gone from 1C at once (more than {cap}): deleted only when you approve";
            db.Write(tx =>
            {
                // A later pass finds them gone again: one approval item per key, not one per pass.
                var waiting = tx.DeadLetters(baseId, DeadLetterCategories.NeedsApproval)
                                .Where(d => d.Table == t.Table).Select(d => d.ObjectKey).ToHashSet(StringComparer.Ordinal);
                foreach (var key in gone.Where(k => !waiting.Contains(k)))
                    tx.AddDeadLetter(new DeadLetter(0, baseId, "verify", t.Table, key, DeadLetterCategories.NeedsApproval, why,
                                                    null, 1, tx.Now, tx.Now, null, null));
            });
        }
        else if (gone.Count > 0)
        {
            db.Write(tx => { foreach (var key in gone) tx.UpsertWork(new WorkRequest(baseId, t.Table, key, WorkFlags.Deleted, ItemPriority.Destructive)); });
            queued += gone.Count;
        }
        db.Write(tx => tx.FinishRun(run, "ok", scanned, 0, 0, $"{changed} changed, {gone.Count} gone{(gone.Count > cap ? " (held for approval)" : "")}"));
        return new VerifyResult(scanned, changed, gone.Count, queued);
    }

    /// <summary>
    /// The quick check of a base with no readable event log (A9): only documents dated from <paramref name="from"/>,
    /// new or changed ones queued — and nothing deleted (a partial scan cannot tell a gone document). New documents
    /// reach the cloud within minutes instead of waiting for their table's turn in the full rotation (25 tables ×
    /// 15 min ≈ 6 h before).
    /// </summary>
    public async Task<int> ScanRecentAsync(string baseId, TablePlan t, DateTime from, bool recordedDocuments, CancellationToken ct)
    {
        if (t.Family != Families.Document) return 0;
        var flags = recordedDocuments ? WorkFlags.Changed | WorkFlags.Movements : WorkFlags.Changed;
        var window = t with { From = t.From is { } f && f > from ? f : from };
        long run = db.Write(tx => tx.StartRun(baseId, "recent " + t.Table));
        int changed = 0;
        long scanned = 0;
        string? after = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (rows, next) = await reader.VersionPageAsync(baseId, window, after, PageSize, ct);
            scanned += rows.Count;
            db.Write(tx =>
            {
                var diff = tx.MarkSeen(baseId, t.Table, run, rows);
                var versions = rows.ToDictionary(r => r.Id.ToLowerInvariant(), r => r.Version, StringComparer.Ordinal);
                foreach (var key in diff.Where(k => tx.GetMeta(Snapshot.SnapshotRunner.ParkedKey(baseId, t.Table, k)) is not { } p ||
                                                    p[(p.IndexOf('|') + 1)..] != versions.GetValueOrDefault(k.ToLowerInvariant())))
                {
                    tx.UpsertWork(new WorkRequest(baseId, t.Table, key, flags, ItemPriority.Verify));
                    changed++;
                }
            });
            if (next is null) break;
            after = next;
        }
        db.Write(tx => tx.FinishRun(run, "ok", scanned, 0, 0, $"{changed} new or changed since {window.From:yyyy-MM-dd}"));
        return changed;
    }

    public static string CountKey(string baseId, string table) => $"fallback_count:{baseId}:{table}";

    /// <summary>A catalog's row count differs from the last check (a cheap COUNT): only then is it worth a full verify.</summary>
    public async Task<bool> CountChangedAsync(string baseId, TablePlan t, CancellationToken ct)
    {
        long n = await reader.CountAsync(baseId, t, ct);
        string now = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        bool changed = db.Read(tx => tx.GetMeta(CountKey(baseId, t.Table))) != now;
        if (changed) db.Write(tx => tx.SetMeta(CountKey(baseId, t.Table), now));
        return changed;
    }

    /// <summary>Ids per existence check (the host's versions-by-id limit).</summary>
    public const int ConfirmChunk = 10_000;

    /// <summary>More confirmed-gone keys than this in one pass need approval: 5 % of the table, at least 20.</summary>
    public static int DeleteCap(long tableKeys) => (int)Math.Max(20, tableKeys / 20);
}
