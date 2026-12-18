using OneC.EventLog;
using OneC.Sync.Abstractions;
using OneC.SyncState;
using OneC.Sync.Errors;
using OneC.Sync.Scheduling;
using OneC.Sync.Source;
using OneC.Sync.Upload;

namespace OneC.Sync.Engine;

public sealed record BaseSyncStatus(string BaseId, string Mode, string? Reason, long PendingWork, int DeadLetters, bool Warning,
                                    string? Cursor, DateTimeOffset? LastEventAt, IReadOnlyList<(string OrgRef, string Table, long Rows)> UnmappedOrgs,
                                    string? LastError, bool Active)
{
    /// <summary>Configured tables 1C does not have (§22 missing config): table → reason.</summary>
    public IReadOnlyDictionary<string, string> MissingTables { get; init; } = new Dictionary<string, string>();
    /// <summary>Tables whose first snapshot is complete, of the configured ones.</summary>
    public int TablesDone { get; init; }
    public int TablesTotal { get; init; }
}

/// <summary>
/// One configured table, for the base's sync screen. <see cref="State"/>: missing (not in this 1C), refused
/// (1C cannot read it, its words in <see cref="Missing"/>; tried again every hour),
/// waiting (first copy not started), copying (first copy running), synced.
/// </summary>
/// <param name="History">How far back the table goes: <c>all</c>, a date (<c>2025-10-01</c>), or null while not decided yet
/// (<see cref="HistoryWindow"/>; catalogs and charts are always <c>all</c>).</param>
public sealed record TableSyncStatus(string Table, string Family, string State, string? Missing,
                                     long Rows, long CopiedSoFar, long Pending, int Failed, DateTimeOffset? LastSentAt,
                                     string? History = null);

/// <summary>
/// The sync engine as the Supervisor runs it: one <see cref="SyncDb"/>, one global scheduler, one
/// agent per configured base, and the control surface the edge exposes (§24, S13) — status,
/// pause/resume, dead-letter retry/approve/dismiss, per-table rebuild (D-3, confirmed per table).
/// </summary>
public sealed class SyncEngineHost : IDisposable
{
    private readonly SyncDb _db;
    private readonly Dictionary<string, BaseSyncAgent> _agents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BasePlan> _plans = new(StringComparer.Ordinal);
    private readonly IBackendSyncTarget _target;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public SyncEngineHost(SyncDb db, IBackendSyncTarget target, IOneCReader reader, IEnumerable<BasePlan> bases,
                          SyncBudgets? budgets = null, EngineOptions? options = null, IFeedStat? stat = null, Func<DateTimeOffset>? clock = null,
                          ILogFiles? logFiles = null)
    {
        _db = db;
        _target = target;
        var b = budgets ?? new SyncBudgets();
        var gate = new UploadGate(b);
        var o = options ?? new EngineOptions();
        var now = clock ?? (() => DateTimeOffset.UtcNow);
        var log = new EventLogReader(logFiles);
        bool FeedLost(string id) => Scheduler.FeedUnreadableSince(id) is { } since && now() - since >= o.FeedLostAfter;
        foreach (var p in bases)
        {
            _plans[p.BaseId] = p;
            _agents[p.BaseId] = new BaseSyncAgent(db, p, target, reader, gate, o, log, () => FeedLost(p.BaseId));
        }
        Scheduler = new SyncScheduler(b, stat ?? new FileFeedStat(), new DbDemand(db, FeedLost), id => _agents[id], now);
        foreach (var p in _plans.Values) Scheduler.AddBase(p.BaseId, p.IsFile, p.LogDir);
        db.Write(tx => tx.ReleaseAllLeases());                                  // left by a process that died (S15)
        db.Write(tx => tx.PruneRuns(TimeSpan.FromDays(30)));                    // run history is bounded (it had no caller, 2026-10-01 review)
        // A table added to the plan of a base already past its first copy: copy that table first.
        // The feed cursor stays where it is (Handshake keeps it), so no change of the others is lost.
        db.Write(tx =>
        {
            foreach (var p in _plans.Values)
            {
                if (tx.GetBase(p.BaseId) is not { Mode: SyncModes.Incremental or SyncModes.Fallback }) continue;
                var added = p.Tables.Where(t => tx.GetMeta(BaseSyncAgent.SnapshotDoneKey(p.BaseId, t.Table)) is null).Select(t => t.Name).ToList();
                if (added.Count > 0) tx.SetMode(p.BaseId, SyncModes.Snapshot, "first copy of added table(s): " + string.Join(", ", added));
            }
        });
        // Lost state (§13): every base goes through Recovery, never "start from the tail".
        if (db.RecoveryRequired is not null)
            db.Write(tx =>
            {
                foreach (var p in _plans.Values)
                    tx.UpsertBase(new SyncBaseRow(p.BaseId, "target", p.ConnectionId, null, SyncModes.Recovery, "state lost: " + db.QuarantinedTo, false,
                                                  string.Join(",", p.Tables.Select(t => t.Table)), tx.Now));
                tx.DeleteMeta("recovery_required");
            });
    }

    public SyncScheduler Scheduler { get; }
    public SyncDb Db => _db;
    /// <summary>The machine is short of RAM: only changes already seen are synced meanwhile.</summary>
    public Func<bool>? LowMemory { init => Scheduler.LowMemory = value; }

    /// <summary>
    /// Non-null: every base tells the backend this often that this Connector serves it ("active"), and
    /// "stopped" on a clean stop. The old Connector's hub socket did this; without it the cloud shows a
    /// base the new Connector serves as offline and never picks it (consumer audit, 2026-10-08). The
    /// backend demotes a base whose reports stop (Rust ticker T1: 180 s), so this must be well below that.
    /// </summary>
    public TimeSpan? ReportStatusEvery { get; init; }
    private Task? _heartbeat;

    public void Start(TimeSpan? tick = null)
    {
        _loop ??= Scheduler.RunAsync(tick ?? TimeSpan.FromSeconds(1), _stop.Token);
        if (ReportStatusEvery is { } every) _heartbeat ??= HeartbeatAsync(every, _stop.Token);
    }

    private async Task HeartbeatAsync(TimeSpan every, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await ReportStatusAsync("active", ct);
            try { await Task.Delay(every, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// The base as 1C sees it, for presence (the old Connector's "lazy mode lies": every base reported active, wrong
    /// password and all — the cloud then routed writes to bases that could not connect). Null: healthy. The supervisor
    /// fills it from its hosts (host up, connect failures, breaker); null when no one does.
    /// </summary>
    public Func<string, (bool Reachable, string? Error)>? Health { get; init; }

    /// <summary>The state to report for a base: why 1C refuses it (version / auth), unreachable, or active.</summary>
    private (string State, string? Error) StateOf(BasePlan p)
    {
        string? error = _agents[p.BaseId].LastError;
        string? terminal = _db.Read(tx => tx.GetMeta(BaseSyncAgent.TerminalKey(p.BaseId)));
        if (terminal is "version") return ("paused_version", error);
        if (terminal is "auth") return ("paused_auth", error);
        if (terminal is "license") return ("unreachable", error);
        if (Health?.Invoke(p.BaseId) is { Reachable: false } h) return ("unreachable", h.Error ?? error);
        return ("active", error);
    }

    /// <summary>Bases per status call (the module's own cap is 1000).</summary>
    public const int StatusBatchMax = 500;

    /// <summary>False once the target said it has no batch route: one call per base from then on.</summary>
    private bool _statusBatch = true;

    private async Task ReportStatusAsync(string state, CancellationToken ct)
    {
        // One call for every base when the target takes it (200 bases sent 200 calls a minute).
        if (_statusBatch && _target is IStatusBatchTarget batch)
        {
            try
            {
                var all = _plans.Values.Select(p =>
                {
                    var (s, error) = state == "active" ? StateOf(p) : (state, _agents[p.BaseId].LastError);
                    return new BaseStatus(p.ConnectionId, s, null, null, error);
                }).ToList();
                foreach (var chunk in all.Chunk(StatusBatchMax))
                {
                    var r = await batch.ReportStatusesAsync(chunk, ct);
                    if (r is null) { _statusBatch = false; break; }
                    if (!r.Ok) Console.Error.WriteLine($"status batch: {r.Outcome} {r.Message}");
                }
                if (_statusBatch) return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { Console.Error.WriteLine($"status batch: {e.Message}"); return; }
        }
        // In parallel (16 at a time): one by one, 350 bases took 30 s+ per round (old d4886ad), and the backend
        // demotes a base after 180 s without a report.
        try
        {
            await Parallel.ForEachAsync(_plans.Values, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct }, async (p, c) =>
            {
                try
                {
                    var (s, error) = state == "active" ? StateOf(p) : (state, _agents[p.BaseId].LastError);
                    var r = await _target.ReportStatusAsync(new BaseStatus(p.ConnectionId, s, null, null, error), c);
                    if (!r.Ok) Console.Error.WriteLine($"status {p.BaseId}: {r.Outcome} {r.Message}");
                }
                catch (OperationCanceledException) when (c.IsCancellationRequested) { }
                catch (Exception e) { Console.Error.WriteLine($"status {p.BaseId}: {e.Message}"); }
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <param name="reportStopped">False for a reload (hot-apply): the bases go on at once under the new engine, so
    /// telling the backend "stopped" would flip every base offline for nothing.</param>
    public async Task StopAsync(bool reportStopped = true)
    {
        _stop.Cancel();
        if (_loop is not null) await _loop;
        if (_heartbeat is not null)
        {
            await _heartbeat;
            if (!reportStopped) return;
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ReportStatusAsync("stopped", quick.Token);                       // offline now, not after the backend's timeout
        }
    }

    // ---------------- status ----------------

    public IReadOnlyList<BaseSyncStatus> Status()
    {
        var active = Scheduler.ActiveBases.ToHashSet(StringComparer.Ordinal);
        return _plans.Keys.Order(StringComparer.Ordinal).Select(id => _db.Read(tx =>
        {
            var b = tx.GetBase(id);
            var c = tx.GetCursor(id);
            int dl = tx.CountDeadLetters(id);
            var tables = _plans[id].Tables;
            return new BaseSyncStatus(id, b?.Mode ?? SyncModes.Unconfigured, b?.ModeReason, tx.CountWork(id), dl, dl > DeadLetterService.WarningThreshold,
                                      c?.Cursor, c?.LastEventAt, tx.UnmappedOrgs(id), _agents[id].LastError, active.Contains(id))
            {
                MissingTables = tables.Select(t => (t.Table, Why: tx.GetMeta(BaseSyncAgent.MissingTableKey(id, t.Table))))
                                      .Where(x => x.Why is not null).ToDictionary(x => x.Table, x => x.Why!),
                TablesDone = tables.Count(t => tx.GetMeta(BaseSyncAgent.SnapshotDoneKey(id, t.Table)) is not null),
                TablesTotal = tables.Count
            };
        })).ToList();
    }

    public IReadOnlyList<DeadLetter> DeadLetters(string baseId) => _db.Read(tx => tx.DeadLetters(baseId));

    /// <summary>Every configured table of a base with its counts, in the plan's order.</summary>
    public IReadOnlyList<TableSyncStatus> TableStatus(string baseId)
    {
        if (!_plans.TryGetValue(baseId, out var plan)) return Array.Empty<TableSyncStatus>();
        return _db.Read(tx =>
        {
            var stats = tx.TableStats(baseId);
            return plan.Tables.Select(t =>
            {
                var s = stats.GetValueOrDefault(t.Table);
                string? missing = tx.GetMeta(BaseSyncAgent.MissingTableKey(baseId, t.Table));
                bool done = tx.GetMeta(BaseSyncAgent.SnapshotDoneKey(baseId, t.Table)) is not null;
                string? refused = done ? null : tx.GetMeta(BaseSyncAgent.RefusedTableKey(baseId, t.Table));
                string state = missing is not null ? "missing" : done ? "synced" : refused is not null ? "refused" : s?.SnapshotStarted == true ? "copying" : "waiting";
                missing ??= refused;
                // Movements sent with their recorder are not counted per row: their first copy's count stands in.
                long rows = s is null ? 0 : s.Rows > 0 ? s.Rows : s.SnapshotRows;
                string? history = t.From is { } f ? f.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                                : t.MonthsBack is null ? "all"
                                : tx.GetMeta(HistoryWindow.Key(baseId, t.Table)) is { } w ? (w.Length == 0 ? "all" : w) : null;
                return new TableSyncStatus(t.Table, t.Family, state, missing, rows, s?.SnapshotRows ?? 0,
                                           s?.Pending ?? 0, s?.Failed ?? 0, s?.LastSentAt, history);
            }).ToList();
        });
    }

    /// <summary>The configured table names of a base (the UI's rebuild choices).</summary>
    public IReadOnlyList<string> Tables(string baseId) => _plans.TryGetValue(baseId, out var p) ? p.Tables.Select(t => t.Table).ToList() : Array.Empty<string>();

    // ---------------- control ----------------

    public bool Pause(string baseId) => SetMode(baseId, SyncModes.Paused, "paused by the user", pausedByUser: true);

    /// <summary>Back to where it was going: a base that never finished its snapshot resumes it; otherwise Incremental.</summary>
    public bool Resume(string baseId)
    {
        var plan = _plans.GetValueOrDefault(baseId);
        if (plan is null) return false;
        bool snapshotDone = plan.Tables.All(t => _db.Read(tx => tx.GetMeta(BaseSyncAgent.SnapshotDoneKey(baseId, t.Table))) is not null);
        return SetMode(baseId, snapshotDone ? SyncModes.Incremental : SyncModes.Snapshot, "resumed by the user", pausedByUser: false);
    }

    public bool Retry(long deadLetter) => new DeadLetterService(_db).Retry(deadLetter);
    public bool Approve(long deadLetter) => new DeadLetterService(_db).Approve(deadLetter);
    public bool Dismiss(long deadLetter, string who) => new DeadLetterService(_db).Dismiss(deadLetter, who);

    /// <summary>
    /// D-3: rebuild one table, only with the user's explicit confirmation for that table. The cloud's
    /// rows go first where the target can purge; then the table is read again from scratch. On a
    /// target without a purge (v2) the answer says so and nothing is changed — the old rows would stay
    /// next to the new ones.
    /// </summary>
    /// <summary>Non-null: rebuilds are refused on this target, with this reason (the shared dev backend, S12).</summary>
    public string? RebuildRefusal { get; init; }

    public async Task<(bool Done, string Message)> RebuildAsync(string baseId, string table, bool confirmed, CancellationToken ct)
    {
        if (RebuildRefusal is { } no) return (false, no);
        if (!confirmed) return (false, "a rebuild deletes the table's rows in the cloud: confirm this table explicitly");
        var plan = _plans.GetValueOrDefault(baseId);
        var t = plan?.Tables.FirstOrDefault(x => x.Table == table);
        if (plan is null || t is null) return (false, $"{baseId}/{table} is not configured");
        var config = await _target.GetSyncConfigAsync(plan.ConnectionId, ct);
        var partitions = config.Partitions.Select(p => p.PartitionId).Append(config.SharedPartitionId).Distinct().ToList();
        foreach (var p in partitions)
        {
            var r = await _target.PurgeTableAsync(p, table, ct);
            if (!r.Ok) return (false, $"not rebuilt: {r.Message}");
        }
        _db.Write(tx =>
        {
            tx.DeleteMeta(BaseSyncAgent.SnapshotDoneKey(baseId, table));
            tx.DeleteSlices(baseId, table);
            if (tx.GetBase(baseId) is not null) tx.SetMode(baseId, SyncModes.Snapshot, $"rebuild of {table} (confirmed)");
        });
        return (true, $"{table}: cloud rows removed from {partitions.Count} partition(s); the table is read again");
    }

    /// <summary>How often a waiting pull urges its base again (a run that stopped short or found no free session).</summary>
    public TimeSpan PullUrgeEvery { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// sync.pull (AIBA's «Sinxronlash»): the base syncs NOW on an urgent slot — never a second run beside one already
    /// going: a running activation is waited for, then the next one serves the pull. <paramref name="tables"/> (the
    /// mirror's table names) are read again in full and uploaded; <paramref name="full"/> without tables does that for
    /// every table; neither = the base's normal run, answered once it finished. Rows uploaded per table on success.
    /// Cancelling <paramref name="ct"/> (the caller's deadline) or stopping the engine throws
    /// <see cref="OperationCanceledException"/> and drops the pull.
    /// </summary>
    public async Task<PullResult> PullAsync(string baseId, IReadOnlyList<string>? tables, bool full, CancellationToken ct)
    {
        if (!_plans.TryGetValue(baseId, out var plan)) return new PullResult(null, $"base {baseId} is not synced by this Connector");
        List<string>? read = null;
        if (tables is not null)
        {
            read = tables.Select(BackendTableNames.Of).Distinct(StringComparer.Ordinal).ToList();
            var unknown = read.Where(t => plan.Tables.All(x => x.Table != t)).ToList();
            if (unknown.Count > 0) return new PullResult(null, $"not synced for base {baseId}: {string.Join(", ", unknown)}");
        }
        else if (full) read = plan.Tables.Select(t => t.Table).ToList();
        var agent = _agents[baseId];
        var pull = new PullRequest(read);
        agent.Enqueue(pull);
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            while (true)
            {
                Scheduler.Urgent(baseId);
                await Task.WhenAny(pull.Done.Task, Task.Delay(PullUrgeEvery, wait.Token));
                if (pull.Done.Task.IsCompleted) return await pull.Done.Task;
                wait.Token.ThrowIfCancellationRequested();
            }
        }
        finally { agent.Forget(pull); }
    }

    private bool SetMode(string baseId, string mode, string reason, bool pausedByUser)
    {
        if (!_plans.ContainsKey(baseId)) return false;
        return _db.Write(tx =>
        {
            var b = tx.GetBase(baseId);
            if (b is null) return false;
            tx.UpsertBase(b with { Mode = mode, ModeReason = reason, PausedByUser = pausedByUser });
            return true;
        });
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
