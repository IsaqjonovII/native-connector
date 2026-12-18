using System.Collections.Concurrent;
using OneC.Sync.Abstractions;

namespace OneC.Sync.Targets.Rust;

/// <summary>
/// Several Rust connections behind one engine: the desktop syncs every linked base at once, and the
/// Rust API is per connection (<c>/api/sync/v1/connections/{id}/…</c>). Calls that name a connection go
/// to its <see cref="RustSyncTarget"/>; calls that name a partition go to the connection the partition
/// belongs to, learnt from that connection's config (its own partition plus its organisation bindings).
/// The engine reads a connection's config before it writes to it.
/// </summary>
public sealed class RustConnectionsTarget : IBackendSyncTarget, ICoverageTarget, IStatusBatchTarget
{
    /// <summary>Every connection's heartbeat in one call, sent by the first connection's client (one module, one token).</summary>
    public Task<TargetResult?> ReportStatusesAsync(IReadOnlyList<BaseStatus> all, CancellationToken ct) =>
        _byConnection.Values.First().ReportStatusesAsync(all, ct);

    private readonly IReadOnlyDictionary<string, RustSyncTarget> _byConnection;
    private readonly ConcurrentDictionary<string, RustSyncTarget> _byPartition = new(StringComparer.Ordinal);

    public RustConnectionsTarget(IEnumerable<RustSyncTarget> connections)
    {
        _byConnection = connections.ToDictionary(t => t.ConnectionId, StringComparer.Ordinal);
        if (_byConnection.Count == 0) throw new ArgumentException("at least one Rust connection");
        foreach (var (id, t) in _byConnection) _byPartition[id] = t;      // a connection's own partition is its id
    }

    public string Kind => "rust";

    public Task<TargetCapabilities> GetCapabilitiesAsync(CancellationToken ct) => _byConnection.Values.First().GetCapabilitiesAsync(ct);

    public async Task<SyncConfig> GetSyncConfigAsync(string connectionId, CancellationToken ct)
    {
        var t = Connection(connectionId);
        var cfg = await t.GetSyncConfigAsync(connectionId, ct);
        foreach (var p in cfg.Partitions.Select(p => p.PartitionId).Append(cfg.SharedPartitionId))
            _byPartition[p] = t;
        return cfg;
    }

    public Task<UploadResult> UploadRowsAsync(UploadBatch batch, CancellationToken ct) =>
        Partition(batch.PartitionId) is { } t ? t.UploadRowsAsync(batch, ct)
            : Task.FromResult(UploadResult.Failed(Outcome.Transient, null, Unknown(batch.PartitionId)));

    public Task<DeleteResult> DeleteRowsAsync(DeleteBatch batch, CancellationToken ct) =>
        Partition(batch.PartitionId) is { } t ? t.DeleteRowsAsync(batch, ct)
            : Task.FromResult(new DeleteResult(Outcome.Transient, 0, null, Unknown(batch.PartitionId)));

    public Task<ReconcileResult> ReconcileRecorderAsync(RecorderReconcile reconcile, CancellationToken ct) =>
        Partition(reconcile.PartitionId) is { } t ? t.ReconcileRecorderAsync(reconcile, ct)
            : Task.FromResult(new ReconcileResult(Outcome.Transient, 0, null, Unknown(reconcile.PartitionId)));

    /// <summary>A recorder's partitions are all of one connection (its document's organisation routing).</summary>
    public Task<RecorderSyncResult> SyncRecorderAtomicAsync(RecorderSync sync, CancellationToken ct)
    {
        string? p = sync.DocumentPartition ?? sync.Partitions.FirstOrDefault();
        return p is not null && Partition(p) is { } t ? t.SyncRecorderAtomicAsync(sync, ct)
            : Task.FromResult(new RecorderSyncResult(Outcome.Transient, false, 0, 0, null, Unknown(p ?? "(none)")));
    }

    public Task<TargetResult> ReportStatusAsync(BaseStatus status, CancellationToken ct) => Connection(status.ConnectionId).ReportStatusAsync(status, ct);

    public Task<Presence> GetPresenceAsync(string connectionId, CancellationToken ct) => Connection(connectionId).GetPresenceAsync(connectionId, ct);

    public Task<DeleteResult> PurgeTableAsync(string partitionId, string table, CancellationToken ct) =>
        Partition(partitionId) is { } t ? t.PurgeTableAsync(partitionId, table, ct)
            : Task.FromResult(new DeleteResult(Outcome.Transient, 0, null, Unknown(partitionId)));

    public Task<TargetResult> ReportCoverageAsync(string partitionId, IReadOnlyList<TableCoverage> tables, CancellationToken ct) =>
        Partition(partitionId) is { } t ? t.ReportCoverageAsync(partitionId, tables, ct)
            : Task.FromResult(new TargetResult(Outcome.Transient, null, Unknown(partitionId)));

    public RustSyncTarget Connection(string id) =>
        _byConnection.TryGetValue(id, out var t) ? t : throw new ArgumentException($"rust target: connection {id} is not one of this run's");

    private RustSyncTarget? Partition(string id) => _byPartition.TryGetValue(id, out var t) ? t : null;

    private static string Unknown(string partition) => $"partition {partition} is not known yet (its connection's config was not read)";
}
