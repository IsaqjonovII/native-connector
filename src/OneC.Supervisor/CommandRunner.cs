using System.Text.Json;
using System.Text.Json.Nodes;
using OneC.Ipc;
using OneC.Sync.Abstractions;
using OneC.Sync.Targets.Rust;

namespace OneC.Supervisor;

/// <summary>
/// R9 (PYTHON_TO_RUST_MIGRATION_PLAN): normal writes the cloud stored as commands on the Rust module
/// (RUST_SYNC_CONTRACT §9), pulled — the Supervisor opens nothing inbound (D41) — and run through this
/// Supervisor's own OneC.Host, with exactly the host's write operations: create, update, post, unpost,
/// mark for deletion. The host keeps its own guards (AIBA ownership marker, no exchange mode, D18/D38).
/// One command at a time, oldest first, so a create and the post that follows it run in order.
/// <para>Outcome: a host answer, or an error the caller can act on (validation, refusal, a 1C error that
/// is not retryable), is reported as succeeded / failed with 1C's own message. A transport failure, a
/// timeout or a retryable 1C error is NOT reported: the lease runs out and the command is handed out
/// again (every operation here is safe to repeat: create finds its own marker, the rest are states).
/// The change itself reaches the cloud through Sync, never from this result.</para>
/// <para>Write v2 (1c-arch WRITE_V2_CONTRACT.md): the lease names this Connector's
/// <see cref="Capabilities"/>, machine and build, so the module hands a v2 step only to a Connector that
/// runs it. A v2 step's EVERY outcome is reported — a retryable one as <c>retry</c> with its layer — so the
/// module can tell a write that never started from one that may have landed; the module, not this
/// Connector, decides whether it runs again. The generic reads (<c>document.get</c>, <c>findByMarker</c>,
/// catalog, chart, tables, test) and <c>metadata.refresh</c> run here too: the module builds documents,
/// the Connector only executes and reads.</para>
/// </summary>
public sealed class CommandRunner(Supervisor sup, RustSyncTarget target, string baseName) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0);
    private Task? _loop;

    /// <summary>What this build runs (WRITE_V2_CONTRACT.md §2). Never announce one that is not implemented.</summary>
    public static readonly IReadOnlyList<string> Capabilities =
        new[] { "write.v2", "body.autofill", "body.fillFromBasis", "body.strict", "read.v1", "metadata.refresh" };

    /// <summary>This Connector build, as the module's health card shows it.</summary>
    public static string AppVersion { get; } =
        (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(CommandRunner).Assembly)
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion?.Split('+')[0]
        ?? "0.0.0";

    /// <summary>
    /// D53: polling is this phase's transport only. The command model (id, payload, state, result,
    /// idempotency, lease, retry) lives on the backend and does not depend on it: a future push channel
    /// calls <see cref="Wake"/> (lease now instead of after the interval) — or hands a leased command to
    /// <see cref="ExecuteAsync"/> — and nothing else changes.
    /// </summary>
    public void Wake() => _wake.Release();

    public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(2);
    public int LeaseSeconds { get; init; } = 300;
    public int DeadlineMs { get; init; } = 240_000;
    public long Ran => Interlocked.Read(ref _ran);
    private long _ran;

    /// <summary>The module asks for a newer Connector than this one (the lease answer's <c>minConnectorVersion</c>).</summary>
    public string? UpdateRequired { get; private set; }

    public RustSyncTarget.ConnectorIdentity Identity { get; init; } = new(Capabilities, Environment.MachineName, AppVersion);

    public void Start() => _loop = Task.Run(() => LoopAsync(_stop.Token));

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var leased = await target.LeaseCommandsAsync(1, LeaseSeconds, ct, Identity);
                CheckVersion(target.MinConnectorVersion);
                foreach (var c in leased) await ExecuteAsync(c, ct);
                if (leased.Count > 0) continue;                                  // more may be waiting
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { Console.Error.WriteLine($"commands: {e.Message}"); }
            try { await _wake.WaitAsync(Every, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private void CheckVersion(string? min)
    {
        string? need = min is not null && Older(AppVersion, min) ? min : null;
        if (need is not null && need != UpdateRequired)
            Console.Error.WriteLine($"commands: the cloud asks for Connector {need} or newer; this is {AppVersion} — update the app");
        UpdateRequired = need;
    }

    /// <summary><paramref name="have"/> &lt; <paramref name="min"/> by numeric version parts (pre-release tags ignored).</summary>
    public static bool Older(string have, string min) =>
        Version.TryParse(have.Split('-', '+')[0], out var h) && Version.TryParse(min.Split('-', '+')[0], out var m) && h < m;

    /// <summary>The host operation and its arguments for a command; null = not a command this Connector runs.</summary>
    public static (string Op, JsonObject Args)? Map(string kind, JsonObject p)
    {
        JsonObject Args(params string[] keys)
        {
            var a = new JsonObject();
            foreach (var k in keys)
                if (p[k] is { } v) a[k] = v.DeepClone();
            return a;
        }
        JsonObject Renamed(params (string From, string To)[] keys)
        {
            var a = new JsonObject();
            foreach (var (from, to) in keys)
                if (p[from] is { } v) a[to] = v.DeepClone();
            return a;
        }
        return kind switch
        {
            "document.create" => (Ops.Create, Args("docType", "body", "post")),
            "document.update" => (Ops.Update, Args("docType", "ref", "fields", "post", "autoUnpost", "expected", "expectedVersion")),
            "document.post" => (Ops.Post, Args("docType", "ref")),
            "document.unpost" => (Ops.Unpost, Args("docType", "ref")),
            "document.markDeleted" => (Ops.MarkDeleted, Args("docType", "ref")),
            "catalog.create" => (Ops.CatalogCreate, Args("catalog", "body")),
            "catalog.update" => (Ops.CatalogUpdate, Args("catalog", "ref", "expected", "set")),
            // Write v2 generic reads (capability read.v1): each is an existing host read.
            "document.get" => (Ops.Document, Renamed(("docType", "document"), ("ref", "id"))),
            "document.findByMarker" => (Ops.FindMarker, Args("docType", "marker")),
            "catalog.get" => (Ops.Catalog, Renamed(("catalog", "catalog"), ("ref", "id"))),
            "catalog.list" => (Ops.Catalog, Args("catalog", "limit", "after")),
            "chart" => (Ops.Chart, Renamed(("name", "chart"))),
            "tables" => (Ops.Tables, new JsonObject()),
            "test" => (Ops.Test, new JsonObject()),
            _ => null
        };
    }

    /// <summary>Repeating later can succeed (the lease will hand it out again) — not an answer to report.</summary>
    public static bool Retryable(IpcError e) =>
        e.Retryable || e.HostFatal || e.Layer is Layers.Transport or Layers.Busy or Layers.Timeout or Layers.Cancelled;

    /// <summary>
    /// The error a v2 report carries: the host's error plus <c>started</c>. False only when the host
    /// certainly did not begin the write (its gate, or another write of the same marker, kept it out:
    /// <c>Busy</c>). Every other retryable outcome — a timeout, a pipe that broke, a host that died or
    /// stopped answering — may have left the request inside 1C, so it says <c>true</c> and the module
    /// marks a create <c>uncertain</c> instead of running it again (QA 2026-10-14).
    /// </summary>
    public static JsonNode? V2Error(IpcError e)
    {
        var node = JsonSerializer.SerializeToNode(e, IpcJson.Options)!.AsObject();
        if (Retryable(e)) node["started"] = e.Layer != Layers.Busy;
        return node;
    }

    /// <summary>Runs one leased command through the host and reports its outcome — whatever delivered it.</summary>
    public async Task ExecuteAsync(RustSyncTarget.LeasedCommand c, CancellationToken ct)
    {
        Interlocked.Increment(ref _ran);
        bool v2 = c.WriteId is not null;
        if (c.Kind == "metadata.refresh")
        {
            await RefreshMetadataAsync(c, ct);
            return;
        }
        if (Map(c.Kind, c.Payload) is not { } call)
        {
            await target.ReportCommandAsync(c, false, null,
                new JsonObject { ["layer"] = Layers.Validation, ["code"] = "capability_missing", ["message"] = $"this Connector does not run {c.Kind}" }, ct);
            return;
        }
        var resp = await sup.SendAsync(baseName, call.Op, call.Args, DeadlineMs, ct);
        if (!resp.Ok && Retryable(resp.Error!))
        {
            Console.Error.WriteLine($"command {c.CommandId} {c.Kind} attempt {c.Attempt}: {resp.Error!.Layer} {resp.Error.Message} — left for a retry");
            if (v2)
            {
                // The module decides: re-queue with a backoff, or `uncertain` for a create that may have landed.
                var rr = await target.ReportCommandAsync(c, "retry", null, V2Error(resp.Error), ct);
                if (!rr.Ok) Console.Error.WriteLine($"command {c.CommandId}: retry report {rr.Outcome} {rr.Message}");
            }
            return;
        }
        var error = resp.Ok ? null : v2 ? V2Error(resp.Error!) : JsonSerializer.SerializeToNode(resp.Error, IpcJson.Options);
        var r = await target.ReportCommandAsync(c, resp.Ok, resp.Result, error, ct);
        if (!r.Ok) Console.Error.WriteLine($"command {c.CommandId}: report {r.Outcome} {r.Message}");
    }

    // ---------------- metadata.refresh (WRITE_V2_CONTRACT.md §9) ----------------

    internal const string ManifestTable = "Meta1C_Write_Manifest";
    internal const string SchemaTable = "Meta1C_Write_Schema";
    internal const string EnumTable = "Meta1C_Write_Enum";
    internal const string ChartTable = "Meta1C_Write_Chart";

    /// <summary>
    /// A snapshot of the write metadata as <c>META1C_WRITE_*</c> rows with stable keys, into the command's
    /// partition; after a full snapshot the keys it did not send are deleted, so a removed attribute or enum
    /// member never lingers. Reported succeeded with the counts, or failed / retry like any v2 step.
    /// </summary>
    private async Task RefreshMetadataAsync(RustSyncTarget.LeasedCommand c, CancellationToken ct)
    {
        var args = new JsonObject();
        if (c.Payload["docTypes"] is JsonArray d) args["docTypes"] = d.DeepClone();
        if (c.Payload["enums"] is JsonArray e) args["enums"] = e.DeepClone();
        var resp = await sup.SendAsync(baseName, Ops.WriteMetadata, args, DeadlineMs, ct);
        if (!resp.Ok)
        {
            await target.ReportCommandAsync(c, Retryable(resp.Error!) ? "retry" : "failed", null, V2Error(resp.Error!), ct);
            return;
        }
        var snap = resp.Result!.AsObject();
        var charts = new List<JsonObject>();
        foreach (var chart in (c.Payload["charts"] as JsonArray)?.Select(n => (string)n!) ?? new[] { "Хозрасчетный" })
            for (int offset = 0; ; offset += 1000)
            {
                var page = await sup.SendAsync(baseName, Ops.Chart, new JsonObject { ["chart"] = chart, ["limit"] = 1000, ["offset"] = offset }, DeadlineMs, ct);
                if (!page.Ok)
                {
                    await target.ReportCommandAsync(c, Retryable(page.Error!) ? "retry" : "failed", null, V2Error(page.Error!), ct);
                    return;
                }
                foreach (var row in (page.Result!["rows"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var r = (JsonObject)row.DeepClone();
                    r["chart"] = chart;
                    charts.Add(r);
                }
                if (page.Result!["hasMore"]?.GetValue<bool>() != true) break;
            }
        var tables = MetadataRows(snap, charts, DateTimeOffset.UtcNow, baseName);
        var read = ReadNamespaces(snap, charts.Select(r => (string?)r["chart"] ?? "").Concat(
            (c.Payload["charts"] as JsonArray)?.Select(n => (string?)n ?? "") ?? new[] { "Хозрасчетный" }));
        int sent = 0, deleted = 0, rejected = 0;
        try
        {
            foreach (var (table, rows) in tables)
            {
                // The attempt is part of every batch id: a retried refresh re-sends rows with a new
                // generatedAt, and a reused id with another body is refused (batch_id_reused).
                var up = await target.UploadRowsAsync(new UploadBatch($"meta:{c.CommandId}:{c.Attempt}:{table}", c.Partition, table,
                    rows.Select(r => new SyncRow(r.Key, null, System.Text.Encoding.UTF8.GetBytes(r.Value.ToJsonString()))).ToList()), ct);
                if (!up.Ok)
                {
                    await target.ReportCommandAsync(c, "retry", null, new JsonObject { ["layer"] = Layers.Transport, ["message"] = $"upload {table}: {up.Outcome}" }, ct);
                    return;
                }
                sent += rows.Count;
                rejected += up.Rejected.Count;
                // Reconcile only what this refresh actually read: the schemas of the documents it asked for,
                // the members of the enums it read, the accounts of the charts it read. Rows of anything else
                // (an earlier partial refresh, another chart, the old Connector's dump) are left alone.
                var live = rows.Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
                var stale = new List<string>();
                await foreach (var s in target.ReadRowsAsync(c.Partition, table, keysOnly: true, ct: ct))
                    if (!live.Contains(s.Key) && InReadScope(s.Key, read)) stale.Add(s.Key);
                if (stale.Count == 0) continue;
                var del = await target.DeleteRowsAsync(new DeleteBatch($"meta-del:{c.CommandId}:{c.Attempt}:{table}", c.Partition, table, stale, "metadata snapshot"), ct);
                if (!del.Ok)
                {
                    await target.ReportCommandAsync(c, "retry", null, new JsonObject { ["layer"] = Layers.Transport, ["message"] = $"reconcile {table}: {del.Outcome}" }, ct);
                    return;
                }
                deleted += del.Deleted;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A read of the stored keys that failed must still answer: the module re-queues the refresh.
            await target.ReportCommandAsync(c, "retry", null, new JsonObject { ["layer"] = Layers.Transport, ["message"] = ex.Message }, ct);
            return;
        }
        if (rejected > 0)
        {
            // The module refused rows (a partition that takes no reference data, a bad key): the snapshot
            // is incomplete, so it is not a success the module may build documents from.
            await target.ReportCommandAsync(c, false, null, new JsonObject
            {
                ["layer"] = Layers.Validation, ["code"] = "rows_rejected",
                ["message"] = $"the cloud refused {rejected} of {sent} metadata row(s)"
            }, ct);
            return;
        }
        await target.ReportCommandAsync(c, true, new JsonObject
        {
            ["configurationVersion"] = snap["configurationVersion"]?.DeepClone(),
            ["rows"] = sent, ["deleted"] = deleted, ["missing"] = snap["missing"]?.DeepClone()
        }, null, ct);
    }

    /// <summary>The key prefixes this refresh read: <c>manifest</c>, <c>schema:&lt;Doc&gt;</c>, <c>enum:&lt;Enum&gt;.</c>, <c>chart:&lt;Chart&gt;:</c>.</summary>
    public static HashSet<string> ReadNamespaces(JsonObject snap, IEnumerable<string> charts)
    {
        var read = new HashSet<string>(StringComparer.Ordinal) { "manifest" };
        foreach (var d in (snap["documents"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            read.Add("schema:" + (string?)d["name"]);
        foreach (var e in (snap["enums"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            read.Add($"enum:{(string?)e["enumName"]}.");
        foreach (var m in (snap["missing"] as JsonArray ?? new JsonArray()).Select(n => (string?)n ?? ""))
        {
            if (m.StartsWith("document:", StringComparison.Ordinal)) read.Add("schema:" + m["document:".Length..]);
            else if (m.StartsWith("enum:", StringComparison.Ordinal)) read.Add($"enum:{m["enum:".Length..]}.");
        }
        foreach (var ch in charts.Where(x => x.Length > 0)) read.Add($"chart:{ch}:");
        return read;
    }

    /// <summary>Was <paramref name="key"/> inside what this refresh read (so its absence means it is gone)? Pure.</summary>
    public static bool InReadScope(string key, HashSet<string> read) =>
        read.Contains(key) || read.Any(p => p.EndsWith('.') || p.EndsWith(':') ? key.StartsWith(p, StringComparison.Ordinal) : false);

    /// <summary>The rows of each metadata table, keyed for reconcile (contract §9). Pure; unit-tested.</summary>
    public static List<(string Table, List<KeyValuePair<string, JsonObject>> Rows)> MetadataRows(
        JsonObject snap, IReadOnlyList<JsonObject> chartRows, DateTimeOffset now, string adapterDbName)
    {
        var manifest = new List<KeyValuePair<string, JsonObject>>
        {
            new("manifest", new JsonObject
            {
                ["generatedAt"] = now.ToString("O"), ["adapterDbName"] = adapterDbName,
                ["configurationVersion"] = snap["configurationVersion"]?.DeepClone(), ["configuration"] = snap["configuration"]?.DeepClone(),
                ["source"] = "connector-v2"
            })
        };
        var schemas = new List<KeyValuePair<string, JsonObject>>();
        foreach (var doc in (snap["documents"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            string name = (string)doc["name"]!;
            schemas.Add(new("schema:" + name, new JsonObject
            {
                ["documentName"] = name,
                ["schema"] = new JsonObject
                {
                    ["name"] = name, ["synonym"] = doc["synonym"]?.DeepClone(),
                    ["attributes"] = doc["attributes"]?.DeepClone(), ["tabularSections"] = new JsonArray(
                        (doc["tabularSections"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(t => (JsonNode)new JsonObject
                        {
                            ["name"] = t["name"]?.DeepClone(), ["columns"] = t["columns"]?.DeepClone()
                        }).ToArray())
                }
            }));
        }
        var enums = (snap["enums"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(e => new KeyValuePair<string, JsonObject>($"enum:{(string)e["enumName"]!}.{(string)e["name"]!}", new JsonObject
            {
                ["enumName"] = e["enumName"]?.DeepClone(), ["name"] = e["name"]?.DeepClone(),
                ["synonym"] = e["synonym"]?.DeepClone(), ["order"] = e["order"]?.DeepClone()
            })).ToList();
        // A code seen twice keeps the live, postable row: a deletion-marked duplicate must not push out the
        // account the module's reader needs.
        static int Rank(JsonObject r) =>
            (r["ПометкаУдаления"]?.GetValueKind() == System.Text.Json.JsonValueKind.True ? 2 : 0) +
            (r["ЗапретитьИспользоватьВПроводках"]?.GetValueKind() == System.Text.Json.JsonValueKind.True ? 1 : 0);
        var chart = chartRows
            .Where(r => r["Код"] is not null || r["code"] is not null)
            .OrderBy(Rank)
            .Select(r => new KeyValuePair<string, JsonObject>($"chart:{(string?)r["chart"]}:{(string?)(r["Код"] ?? r["code"])}", r))
            .DistinctBy(r => r.Key, StringComparer.Ordinal).ToList();
        return new()
        {
            (ManifestTable, manifest), (SchemaTable, schemas), (EnumTable, enums), (ChartTable, chart)
        };
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        _stop.Dispose();
        _wake.Dispose();
    }
}
