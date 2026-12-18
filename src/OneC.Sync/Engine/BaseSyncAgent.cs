using OneC.EventLog;
using OneC.Sync.Abstractions;
using OneC.SyncState;
using OneC.Sync.Errors;
using OneC.Sync.Incremental;
using OneC.Sync.Mapping;
using OneC.Sync.Routing;
using OneC.Sync.Scheduling;
using OneC.Sync.Snapshot;
using OneC.Sync.Source;
using OneC.Sync.Upload;
using OneC.Sync.Verify;

namespace OneC.Sync.Engine;

/// <summary>One base's configuration, as the engine runs it.</summary>
/// <param name="LogDir">Its event-log directory; null = no readable feed (Fallback).</param>
/// <param name="FullHistory">The first copy of every table takes its whole history (<see cref="HistoryWindow"/>).</param>
public sealed record BasePlan(string BaseId, bool IsFile, string? LogDir, string ConnectionId, IReadOnlyList<TablePlan> Tables,
                              bool FullHistory = false);

public sealed record EngineOptions
{
    /// <summary>D-1: a developer override for controlled tests only; never a user setting.</summary>
    public bool AllowWithOldConnector { get; init; }
    public TimeSpan PresenceCheckEvery { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>
    /// A base with no readable event log checks this often (recent documents + changed catalogs; the full rotation
    /// keeps its 15 minutes). 4 min, not 5: idle sessions retire after 5, so a 5-min turn paid a cold connect each time.
    /// </summary>
    public TimeSpan FallbackEvery { get; init; } = TimeSpan.FromMinutes(4);
    /// <summary>An event log unreadable this long sends its base to Fallback until it can be read again.</summary>
    public TimeSpan FeedLostAfter { get; init; } = TimeSpan.FromMinutes(3);
    /// <summary>After a read of the log failed, the next try.</summary>
    public TimeSpan LogRetryEvery { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Tables 1C refused to read are tried again this often (a fixed configuration, a right granted).</summary>
    public TimeSpan RefusedRetryEvery { get; init; } = TimeSpan.FromHours(1);
    public SnapshotOptions Snapshot { get; init; } = new();
}

/// <summary>
/// The answer to a <see cref="SyncEngineHost.PullAsync"/>: <see cref="Rows"/> uploaded per table on success, or
/// <see cref="Error"/> — <see cref="Retryable"/> when trying again later can succeed (the target or 1C did not answer).
/// </summary>
public sealed record PullResult(IReadOnlyDictionary<string, long>? Rows, string? Error = null, bool Retryable = false);

/// <summary>A pull waiting for its base's next activation (sync.pull).</summary>
/// <param name="tables">Tables to read again in full; null = the base's normal run.</param>
public sealed class PullRequest(IReadOnlyList<string>? tables)
{
    public IReadOnlyList<string>? Tables { get; } = tables;
    /// <summary>Rows uploaded so far, per table (a read stopped at a page boundary goes on from its checkpoint).</summary>
    internal readonly Dictionary<string, long> Rows = new(StringComparer.Ordinal);
    internal readonly HashSet<string> Started = new(StringComparer.Ordinal);
    internal readonly HashSet<string> Read = new(StringComparer.Ordinal);
    internal readonly TaskCompletionSource<PullResult> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// A base's work while the scheduler keeps it active (§3 mode machine): Snapshot (handshake first,
/// then every table, the feed drained between tables so a long cold read never outlives the log),
/// Incremental (feed → queue → executor), Recovery (verify, then resume the feed), Fallback (one
/// verify turn), Paused (nothing). Every step persists its progress, so being stopped at any page
/// boundary and activated again later continues where it was.
/// </summary>
public sealed class BaseSyncAgent : IBaseAgent
{
    private readonly SyncDb _db;
    private BasePlan _plan;                                  // its history windows decided on the first activation
    private bool _windowsDecided;
    private readonly IBackendSyncTarget _target;
    private readonly IOneCReader _reader;
    private readonly UploadGate _gate;
    private readonly EngineOptions _options;
    private readonly EventLogReader _log;
    private readonly FeedService _feed;
    private readonly TableMap _map;
    private readonly Func<bool> _feedLost;
    private DateTimeOffset _presenceCheckedAt = DateTimeOffset.MinValue;
    private bool _settled;

    /// <param name="log">The log reader (shared by all bases); null = local files.</param>
    /// <param name="feedLost">True once the base's log has been unreadable for <see cref="EngineOptions.FeedLostAfter"/>.</param>
    public BaseSyncAgent(SyncDb db, BasePlan plan, IBackendSyncTarget target, IOneCReader reader, UploadGate gate, EngineOptions options,
                         EventLogReader? log = null, Func<bool>? feedLost = null)
    {
        _db = db; _plan = plan; _target = target; _reader = reader; _gate = gate; _options = options;
        _log = log ?? new EventLogReader();
        _feed = new FeedService(db, _log, new SyncBudgets());
        _map = new TableMap(plan.Tables);
        _feedLost = feedLost ?? (() => false);
    }

    public string? LastError { get; private set; }

    private readonly List<PullRequest> _pulls = new();

    /// <summary>A pull for the next activation (any thread); the scheduler must be told the base is urgent.</summary>
    public void Enqueue(PullRequest p) { lock (_pulls) _pulls.Add(p); }

    /// <summary>Its caller stopped waiting (deadline): no later activation works on it.</summary>
    public void Forget(PullRequest p) { lock (_pulls) _pulls.Remove(p); }

    private void Settle(PullRequest p, PullResult r)
    {
        Forget(p);
        p.Done.TrySetResult(r);
    }

    /// <summary>The snapshot run id a forced table read uses: never the first copy's (1), and below it, so the base's
    /// table status keeps showing the first copy's progress.</summary>
    public const long PullRunId = 0;

    private bool FeedReadable => _plan.LogDir is not null && !_feedLost();

    /// <summary>
    /// The log grew: read it first, and stop right there when it held nothing for the configured tables —
    /// sign-ins, jobs and other tables' changes are most of a busy log, and must not cost a cloud call or
    /// a 1C session. Only after one complete activation (bindings, coverage and names are settled then).
    /// </summary>
    private bool OnlyNoise(BaseActivation a)
    {
        if (!_settled || !a.FeedGrew || !FeedReadable || Mode() != SyncModes.Incremental) return false;
        try { _feed.Drain(_plan.BaseId, _plan.LogDir!, _map, a.Stop); }
        catch (Exception e) when (LogUnavailable(e)) { return false; }                 // the full pass below deals with it
        return Mode() == SyncModes.Incremental && _db.Read(tx => tx.CountDeadLetters(_plan.BaseId)) == 0 &&
               !(new DbDemand(_db).Get(_plan.BaseId, _db.Now) is { } d && d.DueAt <= _db.Now);
    }

    private static bool LogUnavailable(Exception e) => e is IOException or UnauthorizedAccessException;

    public async Task RunAsync(BaseActivation a)
    {
        // Pulls queued before this activation are served by it; a later one waits for the next (its caller urges the base again).
        List<PullRequest> pulls;
        lock (_pulls) pulls = _pulls.ToList();
        Uploader? sent = null;
        PullResult? failed = null;                                 // how this activation ended, for a pull still waiting
        bool finished = false;
        try
        {
            EnsureBase();
            if (pulls.Count == 0 && OnlyNoise(a)) return;
            if (!await PresenceAllowsAsync(a.Stop))
            {
                bool paused = Mode() == SyncModes.Paused;
                failed = new PullResult(null, paused ? ModeReason() : LastError, !paused);
                return;
            }
            if (!_windowsDecided)
            {
                // In the base's own activation, not at engine start: asking 1C can take a while on a file base.
                _plan = await HistoryWindow.ResolveAsync(_db, _reader, _plan, DateTime.Today, a.Stop);
                _windowsDecided = true;
            }
            var caps = await _target.GetCapabilitiesAsync(a.Stop);
            var config = await _target.GetSyncConfigAsync(_plan.ConnectionId, a.Stop);
            var router = new OrgRouter(config);
            if (router.MultiOrg) OrgRouter.Validate(config, _plan.Tables);
            var parts = BuildParts(caps, router);
            sent = parts.Uploader;
            if (pulls.Count > 0 && Mode() == SyncModes.Paused)
                failed = new PullResult(null, "sync of this base is paused: " + ModeReason());
            else await PullTablesAsync(a, caps, router, pulls);
            await CatchUpNewlyBoundAsync(router, a);
            await FlushCoverageAsync(router, a.Stop);
            await SeedShownAsync(a.Stop);

            // Refused tables are due another try: back through the first copy, which skips everything already done.
            _db.Write(tx =>
            {
                if (tx.GetMeta(RefusedRetryKey(_plan.BaseId)) is not { } due || SyncDb.ParseIso(due) > tx.Now ||
                    tx.GetBase(_plan.BaseId) is not { Mode: SyncModes.Incremental or SyncModes.Fallback }) return;
                tx.DeleteMeta(RefusedRetryKey(_plan.BaseId));
                tx.SetMode(_plan.BaseId, SyncModes.Snapshot, "trying again the table(s) 1C refused");
            });
            string mode = Recovery.StartMode(_db, _plan.BaseId, FeedReadable);
            switch (mode)
            {
                case SyncModes.Incremental:
                    SetMode(SyncModes.Incremental, "following the event log");
                    break;
                case SyncModes.Paused:
                    return;
                case SyncModes.Snapshot:
                    await SnapshotAsync(a, parts, router);
                    break;
                case SyncModes.Recovery when FeedReadable:
                {
                    // Out of Fallback now that the log is readable (StartMode): Recovery commits the cursor.
                    _db.Write(tx =>
                    {
                        if (tx.GetBase(_plan.BaseId) is { Mode: SyncModes.Fallback, PausedByUser: false })
                            tx.SetMode(_plan.BaseId, SyncModes.Recovery, "event log readable again: verify pass, then the feed");
                    });
                    // A first copy the reset interrupted goes on with the tables it had not reached:
                    // the verify pass follows catalogs and documents, not registers (found by the S15 test).
                    bool unfinished = _plan.Tables.Any(t => _db.Read(tx => tx.GetMeta(SnapshotDoneKey(_plan.BaseId, t.Table))) is null);
                    await parts.Recovery.RecoverAsync(_plan.BaseId, _plan.Tables, _plan.LogDir!, _log, a.Stop,
                                                      unfinished ? SyncModes.Snapshot : SyncModes.Incremental);
                    break;
                }
                case SyncModes.Recovery or SyncModes.Fallback:
                    SetMode(SyncModes.Fallback, "no readable event log");
                    if (_db.Read(tx => tx.GetMeta(FallbackDueKey(_plan.BaseId))) is not { } due || SyncDb.ParseIso(due) <= _db.Now)
                    {
                        await parts.Recovery.FallbackTurnAsync(_plan.BaseId, _plan.Tables, a.Stop);
                        _db.Write(tx => tx.SetMeta(FallbackDueKey(_plan.BaseId), SyncDb.Iso(tx.Now + _options.FallbackEvery)));
                    }
                    break;
            }
            // A log that cannot be read right now must not hold back work already queued: do that work, and
            // look at the log again shortly (the cursor has not moved, so nothing is lost).
            string? logError = null;
            if (Mode() is SyncModes.Incremental && _plan.LogDir is not null)
                try { _feed.Drain(_plan.BaseId, _plan.LogDir, _map, a.Stop); }
                catch (Exception e) when (LogUnavailable(e)) { logError = "event log: " + e.Message; }
            if (Mode() is SyncModes.Incremental or SyncModes.Fallback)
            {
                new DeadLetterService(_db).RetryDue(_plan.BaseId);
                await parts.Executor.RunAsync(a);
            }
            LastError = logError ?? ParkedSummary();
            _settled = logError is null && Mode() is SyncModes.Incremental;
            _db.Write(tx =>
            {
                tx.DeleteMeta(FailuresKey(_plan.BaseId));
                tx.DeleteMeta(TerminalKey(_plan.BaseId));
                if (logError is null) tx.DeleteMeta(BackoffKey(_plan.BaseId));
                else tx.SetMeta(BackoffKey(_plan.BaseId), SyncDb.Iso(tx.Now + _options.LogRetryEvery));
            });
            finished = true;
        }
        catch (OperationCanceledException) when (a.Stop.IsCancellationRequested) { }
        catch (SyncPausedException p) when (p.Outcome is Outcome.Auth or Outcome.Gone)
        {
            SetMode(SyncModes.Paused, p.Outcome == Outcome.Auth ? "auth: sign in again" : "the cloud connection is being deleted");
            LastError = p.Message;
            failed = new PullResult(null, p.Message);
        }
        catch (RoutingConfigException e)
        {
            SetMode(SyncModes.Paused, "config: " + e.Message);
            LastError = e.Message;
            failed = new PullResult(null, LastError);
        }
        catch (OneCTerminalException e)
        {
            // Wrong 1C version, login or licence: no retry fixes it, so not every few minutes (the old Connector's
            // wrong-version base respawned every 2 s and took the adapter down, 9b4220c). One try per
            // TerminalRetryEvery picks up a fix (1C installed, password changed) without a restart.
            LastError = $"1C refuses this base ({e.Category}): {e.Message}";
            failed = new PullResult(null, LastError);
            _db.Write(tx =>
            {
                tx.SetMeta(BackoffKey(_plan.BaseId), SyncDb.Iso(tx.Now + TerminalRetryEvery));
                tx.SetMeta(TerminalKey(_plan.BaseId), e.Category);
            });
        }
        catch (Exception e)
        {
            // Anything else is transient at base level: the scheduler activates the base again — after
            // a backoff (5 s doubling to 5 min), not on the next 1 s tick: a backend that is down was
            // asked for its config twice a second per base (2026-10-01 review).
            LastError = $"{e.GetType().Name}: {e.Message}";
            failed = new PullResult(null, LastError, Retryable: true);
            _settled = false;
            _db.Write(tx =>
            {
                int n = int.TryParse(tx.GetMeta(FailuresKey(_plan.BaseId)), out int f) ? f + 1 : 1;
                tx.SetMeta(FailuresKey(_plan.BaseId), n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                var wait = TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(n - 1, 6))));
                tx.SetMeta(BackoffKey(_plan.BaseId), SyncDb.Iso(tx.Now + wait));
            });
        }
        finally
        {
            // A whole-base pull counts what this run uploaded; it is answered once a run finished, or failed with it.
            // Stopped (fairness, shutdown): it stays queued and the next activation goes on.
            foreach (var p in pulls.Where(p => p.Tables is null))
                foreach (var (table, n) in sent?.RowsByTable ?? new Dictionary<string, long>())
                    p.Rows[table] = p.Rows.GetValueOrDefault(table) + n;
            foreach (var p in pulls.Where(p => !p.Done.Task.IsCompleted))
                if (failed is not null) Settle(p, failed);
                else if (finished && p.Tables is null) Settle(p, new PullResult(new Dictionary<string, long>(p.Rows, StringComparer.Ordinal)));
        }
    }

    /// <summary>
    /// sync.pull: every table of these pulls is read again in full through the first copy's own reader (its own run
    /// id, so the first copy's checkpoints stay), uploaded as a snapshot uploads it, its versions stored. Stopped or
    /// short of a session: the pull stays queued and the next activation goes on from the checkpoint. A table 1C does
    /// not have or refuses fails that pull (not retried: the same table fails again).
    /// </summary>
    private async Task PullTablesAsync(BaseActivation a, TargetCapabilities caps, IPartitioner router, List<PullRequest> pulls)
    {
        SnapshotRunner? runner = null;
        foreach (var p in pulls.Where(p => p.Tables is not null))
        {
            foreach (var name in p.Tables!)
            {
                if (p.Read.Contains(name)) continue;
                if (_plan.Tables.FirstOrDefault(x => x.Table == name) is not { } t)
                {
                    Settle(p, new PullResult(null, $"{name} is not synced for this base"));
                    break;
                }
                if (p.Started.Add(name)) _db.Write(tx => tx.DeleteSlices(_plan.BaseId, name, PullRunId));
                runner ??= new SnapshotRunner(_db, _reader, new Uploader(_target, _gate), _gate, caps, router, _options.Snapshot);
                SnapshotResult r;
                try { r = await runner.RunTableAsync(a, t, PullRunId); }
                catch (OneCMetadataMissingException e)
                {
                    Settle(p, new PullResult(null, $"{name}: not in this 1C base ({e.Message})"));
                    break;
                }
                catch (OneCTableRefusedException e)
                {
                    Settle(p, new PullResult(null, $"{name}: 1C refuses to read it ({e.Message})"));
                    break;
                }
                p.Rows[name] = p.Rows.GetValueOrDefault(name) + r.RowsAccepted;
                if (r.Outcome != SnapshotOutcome.Complete) return;
                _db.Write(tx => tx.DeleteSlices(_plan.BaseId, name, PullRunId));
                p.Read.Add(name);
            }
            if (!p.Done.Task.IsCompleted && p.Tables!.All(p.Read.Contains))
                Settle(p, new PullResult(new Dictionary<string, long>(p.Rows, StringComparer.Ordinal)));
        }
    }

    private string? ModeReason() => _db.Read(tx => tx.GetBase(_plan.BaseId))?.ModeReason;

    /// <summary>While organisations wait for a binding, the base is activated this often to re-read its bindings.</summary>
    public static readonly TimeSpan UnmappedCheckEvery = TimeSpan.FromMinutes(5);
    public static string UnmappedCheckKey(string baseId) => "unmapped_check_at:" + baseId;

    /// <summary>
    /// §21: rows of an organisation that had no binding were counted, not sent, and kept no version.
    /// Once it is bound, they go out: a verify pass over catalogs and documents (those rows look new to
    /// it) and a fresh copy of every recorded register (its lines are found by period, not by object;
    /// uploads are idempotent) — then the organisation's counter is cleared. Interrupted, it repeats
    /// next activation. (2026-10-01 review: NewlyBound had no caller; the rows were never sent.)
    /// </summary>
    private async Task CatchUpNewlyBoundAsync(OrgRouter router, BaseActivation a)
    {
        var waiting = _db.Read(tx => tx.UnmappedOrgs(_plan.BaseId));
        _db.Write(tx => tx.SetMeta(UnmappedCheckKey(_plan.BaseId), SyncDb.Iso(tx.Now + UnmappedCheckEvery)));
        if (waiting.Count == 0 || !router.MultiOrg) return;
        var newly = OrgRouter.NewlyBound(waiting.Select(w => w.OrgRef), router);
        if (newly.Count == 0) return;
        bool recorded = _plan.Tables.Any(t => Families.IsRecorded(t.Family));
        var verify = new VerifyRunner(_db, _reader);
        foreach (var t in _plan.Tables.Where(t => t.Family is Families.Catalog or Families.Document))
            await verify.VerifyTableAsync(_plan.BaseId, t, recorded && t.IsMovement, a.Stop);
        _db.Write(tx =>
        {
            foreach (var t in _plan.Tables.Where(t => Families.IsRecorded(t.Family) || t.Family == Families.IndependentInfoRegister))
            {
                tx.DeleteMeta(SnapshotDoneKey(_plan.BaseId, t.Table));
                tx.DeleteSlices(_plan.BaseId, t.Table);
            }
            if (_plan.Tables.Any(t => Families.IsRecorded(t.Family) || t.Family == Families.IndependentInfoRegister) &&
                tx.GetBase(_plan.BaseId) is { PausedByUser: false } b && b.Mode is SyncModes.Incremental or SyncModes.Fallback)
                tx.SetMode(_plan.BaseId, SyncModes.Snapshot, "organisation(s) bound: their register rows are copied now");
            foreach (var org in newly) tx.ClearUnmappedOrg(_plan.BaseId, org);
        });
    }

    /// <summary>A base whose last activation failed is not due before this time (<see cref="DbDemand"/>).</summary>
    public static string BackoffKey(string baseId) => "base_backoff_until:" + baseId;

    /// <summary>Why 1C refuses the base (version | auth | license) while it waits for a fix; cleared by the next good run.</summary>
    public static string TerminalKey(string baseId) => "base_terminal:" + baseId;
    public static readonly TimeSpan TerminalRetryEvery = TimeSpan.FromMinutes(30);
    private static string FailuresKey(string baseId) => "base_failures:" + baseId;

    public static string FallbackDueKey(string baseId) => "fallback_due:" + baseId;
    public static string SnapshotDoneKey(string baseId, string table) => $"snapshot_done:{baseId}:{table}";
    public static string MissingTableKey(string baseId, string table) => $"table_missing:{baseId}:{table}";

    /// <summary>A table 1C refused to read, with 1C's words; the base's next try of all of them is <see cref="RefusedRetryKey"/>.</summary>
    public static string RefusedTableKey(string baseId, string table) => $"table_refused:{baseId}:{table}";
    public static string RefusedRetryKey(string baseId) => "refused_retry_at:" + baseId;

    public static string CoveragePendingKey(string baseId, string table) => $"coverage_pending:{baseId}:{table}";

    /// <summary>
    /// Data coverage (RUST_SYNC_CONTRACT §4.9) is load-bearing: avtoprovodka reads a table with NO entry as
    /// "the whole history is here" and treats a miss as absence (sotuv.rs mirror_reach_from_onec) — a
    /// windowed or half-copied table without an entry invites a duplicate document. So for documents and
    /// registers: "loading" (unknown reach) must be stored before the first row goes out, and the final
    /// reach after the snapshot completes. Catalogs and charts are never listed (they load whole).
    /// </summary>
    private static bool Covered(TablePlan t) => t.Family == Families.Document || Families.IsRegister(t.Family);

    private IEnumerable<string> CoveragePartitions(TablePlan t, IPartitioner router) => t.IsMovement ? router.All : new[] { router.Shared };

    /// <summary>
    /// The table's reach once copied — or still "loading" while a document the copy stepped over (parked, A3) is not
    /// in the cloud yet and was parked less than <see cref="ParkedHoldsCoverage"/> ago: coverage that says "complete"
    /// with a hole in it invites a duplicate. After that the reach is reported anyway and the base's status names
    /// the parked documents, so one bad document cannot hold a whole table "loading" forever.
    /// </summary>
    private TableCoverage FinalCoverage(TablePlan t)
    {
        if (FreshParked(t).Count > 0) return TableCoverage.Loading(t.Table);
        return t.From is { } from ? new TableCoverage(t.Table, from, false) : new TableCoverage(t.Table, null, true);
    }

    public static readonly TimeSpan ParkedHoldsCoverage = TimeSpan.FromHours(24);

    /// <summary>Parked documents not in the cloud yet, said in the base's status; null when there are none.</summary>
    private string? ParkedSummary()
    {
        string prefix = $"parked:{_plan.BaseId}:";
        var open = _db.Read(tx => tx.MetaWithPrefix(prefix)
            .Select(m => m.Key[prefix.Length..])
            .Select(rest => (Table: rest[..rest.LastIndexOf(':')], Key: rest[(rest.LastIndexOf(':') + 1)..]))
            .Where(x => tx.GetVersion(_plan.BaseId, x.Table, x.Key) is null).ToList());
        return open.Count == 0 ? null
            : $"{open.Count} document(s) could not be read in time even alone; they are retried on their own: " +
              string.Join(", ", open.Take(5).Select(x => $"{x.Table} {x.Key}")) + (open.Count > 5 ? ", …" : "");
    }

    /// <summary>Parked documents of the table that are still not stored and were parked less than a day ago.</summary>
    private List<string> FreshParked(TablePlan t) => _db.Read(tx =>
        tx.MetaWithPrefix(Snapshot.SnapshotRunner.ParkedPrefix(_plan.BaseId, t.Table))
          .Where(m => tx.GetVersion(_plan.BaseId, t.Table, m.Key[Snapshot.SnapshotRunner.ParkedPrefix(_plan.BaseId, t.Table).Length..]) is null &&
                      tx.Now - SyncDb.ParseIso(m.Value.Split('|')[0]) < ParkedHoldsCoverage)
          .Select(m => m.Key[Snapshot.SnapshotRunner.ParkedPrefix(_plan.BaseId, t.Table).Length..]).ToList());

    private async Task ReportCoverageAsync(TablePlan t, TableCoverage c, IPartitioner router, CancellationToken ct)
    {
        if (_target is not ICoverageTarget cov) return;
        foreach (var p in CoveragePartitions(t, router))
        {
            var r = await cov.ReportCoverageAsync(p, new[] { c }, ct);
            if (!r.Ok) throw new SyncPausedException(r.Outcome == Outcome.Ok ? Outcome.Transient : r.Outcome, $"coverage {p}/{t.Table}: {r.Outcome} {r.Message}", r.HttpStatus);
        }
    }

    public static string CoverageSentKey(string baseId, string table) => $"coverage_sent:{baseId}:{table}";

    private static string Describe(TableCoverage c) => $"{c.Table}|{c.DataFrom:yyyy-MM-dd}|{c.Complete}";

    /// <summary>
    /// Final reaches not yet stored in the target, sent before anything else in an activation: one a failed
    /// report left behind, and — for a copied table — one never sent at all or sent for another window. A
    /// base copied before coverage existed (R10, 2026-10-08: bilim's register, windowed from 2025-08-01, had
    /// no entry and so read as "whole history") gets its entry this way, without copying again.
    /// </summary>
    private async Task FlushCoverageAsync(IPartitioner router, CancellationToken ct)
    {
        foreach (var t in _plan.Tables.Where(Covered))
        {
            var (pending, done, sent) = _db.Read(tx => (tx.GetMeta(CoveragePendingKey(_plan.BaseId, t.Table)),
                                                        tx.GetMeta(SnapshotDoneKey(_plan.BaseId, t.Table)),
                                                        tx.GetMeta(CoverageSentKey(_plan.BaseId, t.Table))));
            var final = FinalCoverage(t);
            if (pending is null && (done is null || sent == Describe(final))) continue;
            await ReportCoverageAsync(t, final, router, ct);
            _db.Write(tx =>
            {
                tx.DeleteMeta(CoveragePendingKey(_plan.BaseId, t.Table));
                tx.SetMeta(CoverageSentKey(_plan.BaseId, t.Table), Describe(final));
            });
        }
    }

    /// <summary>
    /// A catalog copied before renames were followed has no stored names, and an item with none never
    /// triggers a referrer search (it reads as new). So once per such table: read the catalog and store
    /// each item's shown name — only where none is stored, so a rename already waiting in the queue is
    /// still seen as one. Uploads nothing.
    /// </summary>
    private async Task SeedShownAsync(CancellationToken ct)
    {
        foreach (var t in _plan.Tables.Where(t => t.Family == Families.Catalog))
        {
            if (_db.Read(tx => tx.GetMeta(SnapshotDoneKey(_plan.BaseId, t.Table)) is null ||
                               tx.GetMeta(CanonicalMapper.ShownSeededKey(_plan.BaseId, t.Table)) is not null)) continue;
            string? after = null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = await _reader.CatalogPageAsync(_plan.BaseId, t.Name, after, 1000, ct);
                var shown = page.Rows.Select(r => (Key: CanonicalMapper.Key(t, r), Shown: CanonicalMapper.ShownOf(r)))
                                     .Where(x => x.Shown is not null).ToList();
                _db.Write(tx =>
                {
                    foreach (var (key, s) in shown)
                        if (tx.GetMeta(CanonicalMapper.ShownKey(_plan.BaseId, t.Table, key)) is null)
                            tx.SetMeta(CanonicalMapper.ShownKey(_plan.BaseId, t.Table, key), s!);
                });
                if (!page.HasMore || page.NextAfter is null) break;
                after = page.NextAfter;
            }
            _db.Write(tx => tx.SetMeta(CanonicalMapper.ShownSeededKey(_plan.BaseId, t.Table), SyncDb.Iso(tx.Now)));
        }
    }

    private async Task SnapshotAsync(BaseActivation a, Parts parts, IPartitioner router)
    {
        if (_plan.LogDir is not null) _feed.Handshake(_plan.BaseId, _plan.LogDir);
        // Reference data first (documents refer to it), then documents, then registers.
        foreach (var t in _plan.Tables.OrderBy(t => t.Family switch { Families.Catalog or Families.Chart => 0, Families.Document => 1, _ => 2 }))
        {
            if (Mode() != SyncModes.Snapshot) return;                              // paused (or recovering) meanwhile: stop after this table
            if (_db.Read(tx => tx.GetMeta(SnapshotDoneKey(_plan.BaseId, t.Table))) is not null) continue;
            if (_db.Read(tx => tx.GetMeta(RefusedTableKey(_plan.BaseId, t.Table)) is not null &&
                               tx.GetMeta(RefusedRetryKey(_plan.BaseId)) is { } due && SyncDb.ParseIso(due) > tx.Now)) continue;
            // Stored before the first row: a half-copied table must never read as "whole history".
            if (Covered(t)) await ReportCoverageAsync(t, TableCoverage.Loading(t.Table), router, a.Stop);
            SnapshotResult r;
            try { r = await parts.Snapshot.RunTableAsync(a, t, 1); }
            catch (OneCMetadataMissingException e)
            {
                // §22 missing config: this table is off, with a visible reason; the others go on.
                _db.Write(tx =>
                {
                    tx.SetMeta(MissingTableKey(_plan.BaseId, t.Table), e.Message);
                    tx.SetMeta(SnapshotDoneKey(_plan.BaseId, t.Table), SyncDb.Iso(tx.Now));
                    // Its "loading" entry is replaced on the next activation (a table 1C does not have holds nothing to miss).
                    if (Covered(t)) tx.SetMeta(CoveragePendingKey(_plan.BaseId, t.Table), SyncDb.Iso(tx.Now));
                });
                continue;
            }
            catch (OneCTableRefusedException e)
            {
                // One table 1C cannot read must not keep the other forty from following changes. Its coverage
                // stays "loading", so nobody takes its absence for "not in 1C"; it is tried again later.
                _db.Write(tx =>
                {
                    tx.SetMeta(RefusedTableKey(_plan.BaseId, t.Table), e.Message);
                    tx.SetMeta(RefusedRetryKey(_plan.BaseId), SyncDb.Iso(tx.Now + _options.RefusedRetryEvery));
                });
                continue;
            }
            if (r.Outcome != SnapshotOutcome.Complete) return;                     // stopped or no session: resume next activation
            _db.Write(tx =>
            {
                tx.DeleteMeta(RefusedTableKey(_plan.BaseId, t.Table));
                tx.SetMeta(SnapshotDoneKey(_plan.BaseId, t.Table), SyncDb.Iso(tx.Now));
                if (t.Family == Families.Catalog) tx.SetMeta(CanonicalMapper.ShownSeededKey(_plan.BaseId, t.Table), SyncDb.Iso(tx.Now));
                if (Covered(t)) tx.SetMeta(CoveragePendingKey(_plan.BaseId, t.Table), SyncDb.Iso(tx.Now));
            });
            if (Covered(t))
            {
                var reach = FinalCoverage(t);                                      // reads the db: never inside a write
                await ReportCoverageAsync(t, reach, router, a.Stop);   // a failure leaves it pending: next activation sends it
                _db.Write(tx =>
                {
                    tx.DeleteMeta(CoveragePendingKey(_plan.BaseId, t.Table));
                    tx.SetMeta(CoverageSentKey(_plan.BaseId, t.Table), Describe(reach));
                });
            }
            // §11: drain the feed between tables so the cursor keeps up with the log during a long first sync.
            if (_plan.LogDir is not null) _feed.Drain(_plan.BaseId, _plan.LogDir, _map, a.Stop);
            // A reset or restore seen by that drain: Recovery takes over (its verify pass also covers
            // the tables not copied yet); never overwrite it with "snapshot complete".
            if (Mode() == SyncModes.Recovery) return;
        }
        // Only from Snapshot, and only when every table really is copied: a Pause or a table rebuild
        // made while this activation ran must not be overwritten (2026-10-01 review).
        // With no readable event log there is no feed to follow: the base goes on in Fallback (timed
        // verify passes). As "Incremental" it waited for log events that never come and was never
        // activated again (found by FallbackEndsOnceTheLogIsReadable, 2026-10-01).
        _db.Write(tx =>
        {
            if (tx.GetBase(_plan.BaseId) is { Mode: SyncModes.Snapshot } &&
                _plan.Tables.All(x => tx.GetMeta(SnapshotDoneKey(_plan.BaseId, x.Table)) is not null || tx.GetMeta(RefusedTableKey(_plan.BaseId, x.Table)) is not null))
                tx.SetMode(_plan.BaseId, _plan.LogDir is null ? SyncModes.Fallback : SyncModes.Incremental,
                           _plan.LogDir is null ? "snapshot complete; no readable event log" : "snapshot complete");
        });
    }

    private async Task<bool> PresenceAllowsAsync(CancellationToken ct)
    {
        if (_options.AllowWithOldConnector || _db.Now - _presenceCheckedAt < _options.PresenceCheckEvery) return true;
        var p = await _target.GetPresenceAsync(_plan.ConnectionId, ct);
        if (p.OtherConnectorOnline is null)
        {
            // Unknown (the backend did not answer, or answered without the field): not proof that no
            // old Connector serves the base. Skip this activation and ask again next time — never
            // cached as "allowed" (D-1; 2026-10-01 review).
            LastError = "old Connector presence unknown: " + p.Detail;
            return false;
        }
        _presenceCheckedAt = _db.Now;
        if (p.OtherConnectorOnline != true) return true;
        SetMode(SyncModes.Paused, "old Connector serves this base (D-1): " + p.Detail);
        return false;
    }

    private sealed record Parts(SnapshotRunner Snapshot, WorkExecutor Executor, Recovery Recovery, Uploader Uploader);

    private Parts BuildParts(TargetCapabilities caps, IPartitioner router)
    {
        var tables = _plan.Tables.ToDictionary(t => t.Table, StringComparer.Ordinal);
        var up = new Uploader(_target, _gate);
        var deletes = new DeleteObjectHandler(_db, _target, tables, router);
        var recorder = new SyncRecorderHandler(_db, _reader, _target, up, caps, tables, router, deletes);
        deletes.ClearMovements = recorder.ClearAsync;
        var executor = new WorkExecutor(_db, new Dictionary<string, IWorkHandler>
        {
            [WorkKinds.SyncObject] = new SyncObjectHandler(_db, _reader, up, tables, router, deletes),
            [WorkKinds.DeleteObject] = deletes,
            [WorkKinds.SyncRecorder] = recorder,
            [WorkKinds.RefreshRegister] = new RefreshRegisterHandler(_db, _reader, _target, up, tables, router),
            [WorkKinds.FollowRename] = new FollowRenameHandler(_reader, tables),
            [WorkKinds.ApprovedDelete] = new ApprovedDeleteHandler(_db, _target, tables, router, recorder.ClearAsync)
        });
        return new Parts(new SnapshotRunner(_db, _reader, up, _gate, caps, router, _options.Snapshot), executor,
                         new Recovery(_db, new VerifyRunner(_db, _reader)), up);
    }

    private void EnsureBase()
    {
        if (_db.Read(tx => tx.GetBase(_plan.BaseId)) is not null) return;
        _db.Write(tx => tx.UpsertBase(new SyncBaseRow(_plan.BaseId, "target", _plan.ConnectionId, null, SyncModes.Snapshot, "new base", false,
                                                      string.Join(",", _plan.Tables.Select(t => t.Table)), tx.Now)));
    }

    private string Mode() => _db.Read(tx => tx.GetBase(_plan.BaseId))?.Mode ?? SyncModes.Unconfigured;

    /// <summary>The agent's own mode changes never undo the user's Pause (only Resume does).</summary>
    private void SetMode(string mode, string reason) => _db.Write(tx =>
    {
        if (tx.GetBase(_plan.BaseId) is { } b && !(b.PausedByUser && mode != SyncModes.Paused) && (b.Mode != mode || b.ModeReason != reason))
            tx.SetMode(_plan.BaseId, mode, reason);
    });
}

/// <summary>The scheduler's view of a base's durable state (§14): what is due, and how urgent.</summary>
/// <param name="feedLost">The base's log has been unreadable too long: it needs Fallback's timed passes now.</param>
public sealed class DbDemand(SyncDb db, Func<string, bool>? feedLost = null) : IBaseDemand
{
    public BaseDemand? Get(string baseId, DateTimeOffset now)
    {
        var b = db.Read(tx => tx.GetBase(baseId));
        if (b?.Mode == SyncModes.Paused) return null;
        // After a failed activation: nothing is due before the backoff ends.
        var backoff = db.Read(tx => tx.GetMeta(BaseSyncAgent.BackoffKey(baseId))) is { } s0 ? SyncDb.ParseIso(s0) : (DateTimeOffset?)null;
        if (backoff is { } until && until > now)
            return new BaseDemand(b?.Mode == SyncModes.Recovery ? SyncPriority.Recovery : SyncPriority.Snapshot, until);
        switch (b?.Mode)
        {
            case null or SyncModes.Snapshot: return new BaseDemand(SyncPriority.Snapshot, now);
            case SyncModes.Recovery: return new BaseDemand(SyncPriority.Recovery, now);
        }
        if (b!.Mode == SyncModes.Incremental && feedLost?.Invoke(baseId) == true) return new BaseDemand(SyncPriority.Fallback, now);
        var next = db.Read(tx => tx.NextWorkAt(baseId));
        if (b!.Mode == SyncModes.Fallback)
        {
            var due = db.Read(tx => tx.GetMeta(BaseSyncAgent.FallbackDueKey(baseId))) is { } s ? SyncDb.ParseIso(s) : now;
            var at = next is { } n && n < due ? n : due;
            return new BaseDemand(SyncPriority.Fallback, at);
        }
        // Organisations waiting for a binding: activate now and then to re-read the bindings (§21).
        if (db.Read(tx => tx.UnmappedOrgs(baseId).Count > 0))
        {
            var check = db.Read(tx => tx.GetMeta(BaseSyncAgent.UnmappedCheckKey(baseId))) is { } c ? SyncDb.ParseIso(c) : now;
            if (next is null || check < next) next = check;
        }
        if (db.Read(tx => tx.GetMeta(BaseSyncAgent.RefusedRetryKey(baseId))) is { } again && SyncDb.ParseIso(again) is var at2 && (next is null || at2 < next)) next = at2;
        if (next is null) return null;
        int top = db.Read(tx => tx.PeekWork(baseId, 1)).FirstOrDefault()?.Priority ?? ItemPriority.Document;
        return new BaseDemand(top == ItemPriority.Destructive ? SyncPriority.Destructive : SyncPriority.Incremental, next.Value);
    }
}
