using System.Globalization;
using System.Text.Json.Nodes;
using OneC.EventLog;
using OneC.Sessions;
using OneC.Sync.Abstractions;
using OneC.Sync.Stub;
using OneC.SyncState;
using OneC.Sync.Engine;
using OneC.Sync.Source;
using OneC.Sync.Targets.Rust;

namespace OneC.Supervisor;

/// <summary>
/// <c>run --sync-config f.json</c>: the sync engine inside the Supervisor, controlled through
/// <c>/v1/sync</c>. Targets: the in-memory stub, a backend on a loopback address (the isolated local
/// instance of S12), the S12 dev backend/1c ("dev"), and "next" — the Rust onec module on AIBA Next
/// (development only) with the signed-in user's token (<see cref="NextBackend"/>; "session" = the
/// app's data folder, "cloud" = the environment key, each base's "connectionId" = its Rust connection).
/// <code>
/// { "db": null | "path\\sync.db", "target": "stub" | "next" | "http://127.0.0.1:18041", "secrets": "…json (local target)",
///   "bases": [ { "name": "kansler", "connectionId": "…",
///                "tables": [ { "table": "Catalog_Банки", "name": "Банки", "family": "catalog", "isMovement": false,
///                              "from": "2025-01-01", "refreshEveryMinutes": 60 } ] } ] }
/// A table may name <c>"monthsBack": 3</c> instead of a fixed <c>from</c> (window chosen at its first copy, HistoryWindow),
/// and a base <c>"fullHistory": true</c> (every first copy takes the whole history).
/// </code>
/// </summary>
internal static class SyncMode
{
    /// <summary>The running engine and its state db (null before the first start), for <see cref="ReloadAsync"/>.</summary>
    private static (SyncEngineHost Host, IDisposable Db)? _current;
    /// <summary>Bases the target binding refused (R10) in the last start: base → why. They are not synced.</summary>
    public static System.Collections.Concurrent.ConcurrentDictionary<string, string> Refused { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The device-wide command runner (next target, commands on); survives reloads.</summary>
    private static DeviceCommandRunner? _device;
    private static readonly SemaphoreSlim _reloadGate = new(1, 1);

    /// <summary>
    /// Hot-apply: the same bases and hosts, a new sync config (tables, links, full history, target, commands). The old
    /// engine stops without reporting "stopped" (the bases go on at once), its command runners and state db are
    /// disposed, then the config is started again. Hosts and their 1C sessions are untouched — a change of the bases
    /// themselves (added, removed, credentials, version) still needs a supervisor restart.
    /// </summary>
    public static async Task<SyncEngineHost> ReloadAsync(Supervisor sup, IReadOnlyList<OneCBase> bases, string configPath)
    {
        await _reloadGate.WaitAsync();
        try
        {
            if (_current is { } old)
            {
                await old.Host.StopAsync(reportStopped: false);
                await StopLogsAsync();
                foreach (var c in _commands) await c.DisposeAsync();
                _commands.Clear();
                old.Host.Dispose();
                old.Db.Dispose();
                _current = null;
            }
            return (await StartAsync(sup, bases, configPath)).Host;
        }
        finally { _reloadGate.Release(); }
    }

    /// <summary>
    /// Stops the CURRENT engine (after reloads, not the first one): "stopped" reported for its bases, its command
    /// runners and state db disposed. For the supervisor's shutdown.
    /// </summary>
    public static async Task StopAsync()
    {
        await _reloadGate.WaitAsync();
        try
        {
            if (_device is not null) { await _device.DisposeAsync(); _device = null; }
            await StopLogsAsync();
            if (_current is not { } cur) return;
            await cur.Host.StopAsync();
            foreach (var c in _commands) await c.DisposeAsync();
            _commands.Clear();
            cur.Host.Dispose();
            cur.Db.Dispose();
            _current = null;
        }
        finally { _reloadGate.Release(); }
    }

    public static async Task<(SyncEngineHost Host, IDisposable Db)> StartAsync(Supervisor sup, IReadOnlyList<OneCBase> bases, string configPath)
    {
        var started = await StartCoreAsync(sup, bases, configPath);
        _current = started;
        return started;
    }

    private static async Task<(SyncEngineHost Host, IDisposable Db)> StartCoreAsync(Supervisor sup, IReadOnlyList<OneCBase> bases, string configPath)
    {
        var cfg = JsonNode.Parse(await File.ReadAllTextAsync(configPath))!.AsObject();
        string dbPath = (string?)cfg["db"] ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                                           "AIBA", "Connector", "sync", "sync.db");
        string targetSpec = (string?)cfg["target"] ?? "stub";
        // R10: one backend per base, a change only on an explicit switch, each backend with its own state.
        Refused.Clear();
        var relinked = new List<string>();
        if (targetSpec != "stub")
            foreach (var b in cfg["bases"]!.AsArray().OfType<JsonObject>().ToList())
            {
                string name = (string)b["name"]!;
                // "next" names no host: the environment key does (a connection id is only unique inside one).
                string spec = targetSpec == NextBackend.Spec ? $"{targetSpec}:{(string?)cfg["cloud"]}" : targetSpec;
                DateTimeOffset? linkedAt = (string?)b["linkedAt"] is { } la &&
                    DateTimeOffset.TryParse(la, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var l) ? l : null;
                try
                {
                    string outcome = TargetBinding.Apply(TargetBinding.FileFor(dbPath), name,
                        TargetBinding.Identity(spec, (string?)b["connectionId"] ?? name), dbPath, (bool?)cfg["switch"] == true, DateTimeOffset.UtcNow,
                        linkedAt);
                    Console.Error.WriteLine($"sync: {name} → {targetSpec} ({outcome})");
                    if (outcome.StartsWith(TargetBinding.Relinked, StringComparison.Ordinal)) relinked.Add(name);
                }
                catch (TargetBinding.RefusedException e)
                {
                    // One base the binding refuses is left out, with the reason; the others sync. (It threw out of
                    // Main before: the whole engine crash-looped and no base synced at all.)
                    Console.Error.WriteLine($"sync: {name} is NOT synced: {e.Message}");
                    Refused[name] = e.Message;
                    cfg["bases"]!.AsArray().Remove(b);
                }
            }
        var db = SyncDb.Open(dbPath);
        // Re-linked to another record of the same backend: what this db holds for the base was sent into the old
        // record; forgotten, the base is copied fresh into the new one.
        foreach (var name in relinked) db.Write(tx => tx.ForgetBase(name));
        IBackendSyncTarget target;
        bool keepDevice = false;
        Http = new HttpFaults { Armable = (bool?)cfg["faults"] == true && targetSpec != "stub" };
        RebuildRefusal = null;                                   // a reload may switch target: nothing carried over
        // Every base refused (above): nothing to send anywhere — the engine still runs (edge, status), syncing nothing.
        if (targetSpec != "stub" && cfg["bases"]!.AsArray().Count == 0) targetSpec = "stub";
        if (targetSpec == "stub") target = new StubSyncTarget(StubMode.V2) { KeepJson = false };
        else if (targetSpec == "dev")
        {
            // S12, approved for DEVELOPMENT only: every base must name its own test 1C record.
            if (cfg["bases"]!.AsArray().Count != 1) throw new ArgumentException("sync dev target:exactly one base (one test 1C record) per run");
            var first = cfg["bases"]!.AsArray().OfType<JsonObject>().Select(b => (string?)b["connectionId"]).FirstOrDefault();
            if (first is not { Length: 24 }) throw new ArgumentException("sync dev target:each base needs \"connectionId\" = its test 1C record id on dev");
            // Developer switches that must never reach the shared server.
            if ((bool?)cfg["allowWithOldConnector"] == true) throw new ArgumentException("sync dev target:allowWithOldConnector is refused on the shared dev backend (D-1)");
            var dev = DevBackend.Connect((string?)cfg["session"] ?? throw new ArgumentException("sync dev target:\"session\" (the app's data folder) missing"),
                                         first, Http);
            await DevBackend.GuardAsync(dev.Http, dev.Cloud, first);        // test-owned record, no live connector — or no start
            target = dev.Target;
            RebuildRefusal = (bool?)cfg["allowRebuild"] == true ? null
                : "copying a table again deletes its rows on the shared dev backend: disabled for S12 unless the developer sets allowRebuild";
        }
        else if (targetSpec == NextBackend.Spec)
        {
            // The desktop's real target: every linked base into its own Rust connection on AIBA Next (dev only).
            var ids = cfg["bases"]!.AsArray().OfType<JsonObject>()
                .Select(b => (string?)b["connectionId"] ?? throw new ArgumentException($"sync next target: base {(string?)b["name"]} has no \"connectionId\"")).ToList();
            if (ids.Count == 0) throw new ArgumentException("sync next target: no base");
            if ((bool?)cfg["allowWithOldConnector"] == true) throw new ArgumentException("sync next target: allowWithOldConnector is refused on a shared server (D-1)");
            var connected = NextBackend.Connect((string?)cfg["session"] ?? throw new ArgumentException("sync next target: \"session\" (the app's data folder) missing"),
                                                (string?)cfg["cloud"] ?? throw new ArgumentException("sync next target: \"cloud\" (the environment key) missing"),
                                                ids, Http,
                                                (cfg["allowedHosts"] as JsonArray)?.Select(h => (string?)h ?? "").ToList());
            target = connected.Target;
            // Writes AIBA queued for these bases: ONE device-wide lease for all of them (a 350-base box polled 175
            // times a second with one runner per base), serial per connection, parallel across them; it falls back
            // to per-connection runners against a module without the device route. Off unless the app says so —
            // writes are never implied by sync. Kept alive across reloads: only its connections change.
            if ((bool?)cfg["commands"] == true)
            {
                StartDevice(sup, cfg, connected.Lease, connected.Target.Connection);
                keepDevice = true;
            }
            // Copying a table again deletes its rows on the shared server first: not from the desktop yet.
            RebuildRefusal = "copying a table again deletes its rows on the shared server: not enabled from the desktop yet";
        }
        else if (targetSpec.StartsWith(RustBackend.Scheme, StringComparison.Ordinal))
        {
            // R3: the Rust onec module, local instance only; one Rust connection per base (its connectionId).
            var rust = RustBackend.Connect(targetSpec, (string?)cfg["secrets"] ?? throw new ArgumentException("sync rust target: \"secrets\" missing"),
                cfg["bases"]!.AsArray().OfType<JsonObject>().Select(b => (string?)b["connectionId"]
                    ?? throw new ArgumentException($"sync rust target: base {(string?)b["name"]} needs \"connectionId\" = its Rust connection id")).ToList(), Http);
            target = rust;
            // R9: normal writes from the cloud — off unless this run says so (writes are never implied by sync).
            if ((bool?)cfg["commands"] == true)
            {
                // The same device lease as the desktop, with the local instance's service secret.
                StartDevice(sup, cfg, RustBackend.DeviceLease(targetSpec, (string)cfg["secrets"]!, Http), rust.Connection);
                keepDevice = true;
            }
        }
        else
        {
            if (!new Uri(targetSpec).IsLoopback) throw new ArgumentException("sync target must be \"stub\", \"dev\", \"rust:<loopback URL>\" or a loopback URL (D-2: never production)");
            target = (await LocalBackend.ConnectAsync(targetSpec, (string)cfg["secrets"]!, "sync",
                                                      (string?)cfg["bases"]?[0]?["connectionId"])).Target;
        }

        var readers = LogReaders(cfg);
        var locator = new LogLocator();
        var plans = new List<BasePlan>();
        foreach (var b in cfg["bases"]!.AsArray().OfType<JsonObject>())
        {
            string name = (string)b["name"]!;
            var ob = bases.FirstOrDefault(x => x.Name == name) ?? throw new ArgumentException($"sync: base {name} is not in the base list");
            if (b["tables"] is not JsonArray { Count: > 0 }) { Console.Error.WriteLine($"sync: {name}: no tables planned yet (sync-plan) — not synced"); continue; }
            var (log, why) = LogOf(ob.ConnectionString, locator, readers.Select(r => r.Server).ToHashSet(), (bool?)cfg["readLogsThroughOneC"] == true);
            if (log is null) Console.Error.WriteLine($"sync: {name}: no event log ({why}) — timed passes only");
            plans.Add(new BasePlan(name, ob.IsFile, log, (string?)b["connectionId"] ?? name, Tables(b), (bool?)b["fullHistory"] ?? false));
        }
        Logs = new LogSources(readers.Select(r => (Reader: r, Watched: plans.Where(p => p.LogDir is { } l && RemoteLogAddress.Is(l) && RemoteLogAddress.Parse(l).Server == r.Server).ToList()))
            .Where(x => x.Watched.Count > 0)
            .Select(x => (x.Watched, Reader: CarriersOf(x.Reader, x.Watched.Select(p => p.BaseId).ToList())))
            .Select(x => new RemoteLogSource(x.Reader, x.Watched.Select(p => RemoteLogAddress.Parse(p.LogDir!).Infobase),
            cfg["extension"] is JsonObject e ? new ExtensionFile((string)e["file"]!, (string)e["version"]!) : null,
            (b, op, args, ms, ct) => sup.SendAsync(b, op, args, ms, ct))).ToList());
        foreach (var r in Logs.Remote) r.Start();
        if (Http.Armable)
            db.FaultHook = point =>
            {
                // S12 failure test "restart after upload, before local completion": the target has the
                // rows, the work item is still pending — the process dies right here.
                if (point == "complete" && Interlocked.Exchange(ref _crashOnComplete, 0) == 1)
                {
                    Console.Error.WriteLine("sync: injected crash after upload, before local completion (S12 failure test)");
                    Environment.Exit(97);
                }
            };
        var host = new SyncEngineHost(db, target, new SupervisorReader(sup), plans, MachineBudget.ForThisMachine(cfg["budgets"] as JsonObject).Sync,
                                      new EngineOptions { AllowWithOldConnector = (bool?)cfg["allowWithOldConnector"] ?? false }, Logs, logFiles: Logs)
        {
            LowMemory = MachineBudget.LowMemory,
            RebuildRefusal = RebuildRefusal,
            // Rust only: its status route marks the base online; other targets keep their behaviour.
            ReportStatusEvery = targetSpec.StartsWith(RustBackend.Scheme, StringComparison.Ordinal) || targetSpec == NextBackend.Spec
                ? TimeSpan.FromSeconds(60) : null,
            // Presence tells the truth: a base whose host is down or whose connects fail (breaker open) is unreachable.
            Health = name =>
            {
                var h = sup.BaseHealth(name);
                return (h.HostReady && !h.BreakerOpen, h.LastError);
            }
        };
        // Writes run beside sync: on a file base a write parks new sync reads (two sessions in one dbeng8 cost both).
        foreach (var c in _commands) c.Leases = host.Scheduler.Leases;
        if (!keepDevice && _device is not null) { await _device.DisposeAsync(); _device = null; }   // no longer "next" with commands
        if (_device is not null) _device.Leases = host.Scheduler.Leases;
        host.Start();
        Engine = host;
        return (host, db);
    }

    /// <summary>The logs of this run: local folders and remote clusters (<c>"logReaders"</c>).</summary>
    public static LogSources? Logs { get; private set; }

    private static async Task StopLogsAsync()
    {
        foreach (var r in Logs?.Remote ?? []) await r.DisposeAsync();
        Logs = null;
    }

    /// <summary>
    /// <c>"logReaders": [ { "bases": ["MIRL", "Канслер"], "server": "mg-signum1c", "install": true } ]</c> with
    /// <c>"extension": { "file": "…AIBAConnector.cfe", "version": "0.1.0" }</c>.
    /// </summary>
    internal static List<LogReaderConfig> LogReaders(JsonObject cfg) =>
        (cfg["logReaders"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(r => new LogReaderConfig(
            RemoteLogAddress.ServerKey((string)r["server"]!), r["bases"]!.AsArray().Select(b => (string)b!).ToList(), (bool?)r["install"] == true)).ToList();

    /// <summary>
    /// The carriers a reader can really use: the configured ones that are bases of this run, else the first
    /// two bases it watches (any base of the cluster can carry the extension; two, so one can fail).
    /// </summary>
    internal static LogReaderConfig CarriersOf(LogReaderConfig r, IReadOnlyList<string> watched)
    {
        var usable = r.Carriers.Where(watched.Contains).ToList();
        if (usable.Count == 0)
        {
            usable = watched.Take(2).ToList();
            Console.Error.WriteLine($"sync: log reader {r.Server}: carriers {string.Join(", ", r.Carriers)} are not bases of this run; using {string.Join(", ", usable)}");
        }
        return r with { Carriers = usable };
    }

    /// <summary>
    /// Where a base's log is read from: the local folder when this machine has it, else the remote reader
    /// configured for its cluster. Null with the reason when neither can serve it.
    /// </summary>
    /// <param name="preferRemote">Tests only: read through 1C even when the folder is here.</param>
    internal static (string? Log, string? Why) LogOf(string connectionString, LogLocator locator, IReadOnlySet<string> readers, bool preferRemote = false)
    {
        var remote = RemoteLogAddress.Of(connectionString) is { } a && readers.Contains(a.Server) ? a.ToString() : null;
        if (preferRemote && remote is not null) return (remote, null);
        var (dir, why) = locator.Resolve(connectionString);
        return dir is not null ? (dir, null) : (remote, remote is null ? why : null);
    }

    /// <summary>
    /// A base's tables from sync.json, as the engine must run them:
    ///  - the table name is the backend's (<see cref="BackendTableNames"/>: <c>…Хозрасчетный_RecordType</c>),
    ///    so rows join the old Connector's table instead of starting a second one;
    ///  - movement = the backend's own rule for the family (documents and every register; catalogs and
    ///    charts never): backend/1c files an independent information register as a movement table
    ///    too, and routing must match it (<c>OrgRouter.Validate</c>) — a config saying otherwise is overridden;
    ///  - one plan per table (a table listed twice under both spellings is one table).
    /// </summary>
    internal static List<TablePlan> Tables(JsonObject b) =>
        b["tables"]!.AsArray().OfType<JsonObject>().Select(t =>
        {
            string family = (string)t["family"]!;
            return new TablePlan(BackendTableNames.Of((string)t["table"]!), (string)t["name"]!, family,
                family is not (Families.Catalog or Families.Chart),
                t["from"] is JsonValue f ? DateTime.Parse(f.GetValue<string>(), CultureInfo.InvariantCulture) : null,
                t["refreshEveryMinutes"] is JsonValue m ? TimeSpan.FromMinutes(m.GetValue<double>()) : null,
                t["monthsBack"] is JsonValue mb ? mb.GetValue<int>() : null);
        }).DistinctBy(t => t.Table, StringComparer.Ordinal).ToList();

    /// <summary>The command runners of a Rust or Next target with <c>"commands": true</c> (one per base); empty otherwise.</summary>
    public static IReadOnlyList<CommandRunner> Commands => _commands;
    private static readonly List<CommandRunner> _commands = new();

    /// <summary>The engine of this run (after start).</summary>
    public static SyncEngineHost? Engine { get; private set; }

    /// <summary>
    /// Writes AIBA queued for these bases: ONE device-wide lease for all of them (a 350-base box polled 175 times a
    /// second with one runner per base), serial per connection, parallel across them; it falls back to per-connection
    /// runners against a module without the device route. Kept alive across reloads: only its connections change.
    /// A base a write landed in is synced ahead of routine work (the caller waits for it in AIBA).
    /// </summary>
    private static void StartDevice(Supervisor sup, JsonObject cfg, DeviceLeaseClient lease, Func<string, RustSyncTarget> connection)
    {
        var conns = cfg["bases"]!.AsArray().OfType<JsonObject>()
                       .Select(b => ((string)b["name"]!, (string)b["connectionId"]!)).ToList();
        if (_device is null)
        {
            _device = new DeviceCommandRunner(sup, lease, connection, conns)
            {
                Written = name => Engine?.Scheduler.Urgent(name),
                // The engine of the moment (a reload replaces it); none yet: the pull is answered retry.
                Pull = (name, tables, full, ct) => Engine is { } e ? e.PullAsync(name, tables, full, ct)
                    : throw new InvalidOperationException("the sync engine is not running")
            };
            _device.Start();
        }
        else _device.UpdateConnections(conns, lease, connection);
    }

    /// <summary>The sync target's HTTP calls (timings, sizes) and the S12 fault switches.</summary>
    public static HttpFaults Http { get; private set; } = new();

    private static int _crashOnComplete;

    /// <summary>Set on the shared dev target: why a rebuild (which deletes cloud rows) is refused there.</summary>
    private static string? RebuildRefusal { get; set; }

    /// <summary>Arms "exit at the next work-item completion" (S12 failure test; only with faults enabled).</summary>
    public static void ArmCrashOnComplete()
    {
        if (!Http.Armable) throw new InvalidOperationException("faults are not enabled for this target");
        Interlocked.Exchange(ref _crashOnComplete, 1);
    }
}
