using Microsoft.UI.Xaml;
using OneC.Desktop.Services;

namespace OneC.Desktop;

/// <summary>
/// App-wide services. Deliberately small: a base store, the supervisor child process, and
/// the window. Screens talk to 1C only through <see cref="SupervisorProcess.Client"/>.
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// The app's data folder: %LOCALAPPDATA%\AIBA\Connector, or AIBA_CONNECTOR_DATA (development:
    /// a scripted or second copy that must not touch the real session, links and bases).
    /// </summary>
    public static string DataDir { get; } = Environment.GetEnvironmentVariable("AIBA_CONNECTOR_DATA") is { Length: > 0 } d
        ? d : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIBA", "Connector");

    public static BaseStore Bases { get; } = new(Path.Combine(DataDir, "bases.json"));
    public static SupervisorProcess Supervisor { get; } = new();
    public static MainWindow? Window { get; private set; }

    // AIBA cloud account (specs/2026-09-30-auth-and-cloud-link.md). Production by default.
    public static OneC.Cloud.SessionStore CloudStore { get; } = new(DataDir);
    public static OneC.Cloud.LinkStore Links { get; } = new(DataDir);
    private static readonly string Device = OneC.Cloud.DeviceId.Get();
    public static OneC.Cloud.CloudClient Cloud { get; private set; } = NewCloud(CloudStore.LoadEnvKey());
    /// <summary>Signed in, signed out, or switched environment.</summary>
    public static event EventHandler? CloudChanged;

    private static OneC.Cloud.CloudClient NewCloud(string envKey)
    {
        var c = new OneC.Cloud.CloudClient(OneC.Cloud.CloudEnvironment.Find(CloudStore.Dir, envKey), CloudStore, Device);
        c.SignedOut += (_, _) => RaiseCloudChanged();
        c.SessionEnded += (_, _) => Notifier.Notify(NoticeKind.Warning, "Signed out of AIBA",
            "Your AIBA session ended. Sign in again so the bases keep reaching the cloud.");
        return c;
    }

    /// <summary>Environment change = a different cloud: the session ends (as in the old Connector).</summary>
    public static void SwitchCloud(string envKey)
    {
        if (envKey == Cloud.Env.Key) return;
        Cloud.SignOut();
        Cloud.Dispose();
        CloudStore.SaveEnvKey(envKey);
        Cloud = NewCloud(envKey);
        RaiseCloudChanged();
    }

    public static void RaiseCloudChanged() =>
        Window?.DispatcherQueue.TryEnqueue(async () =>
        {
            CloudChanged?.Invoke(null, EventArgs.Empty);
            // Signed in or out: linked bases start or stop syncing into AIBA (WriteSyncConfig).
            _ = RestartSupervisorAsync();
            await LoadCompaniesAsync();
        });

    /// <summary>The account's companies (header picker) and the chosen one; empty when signed out.</summary>
    public static IReadOnlyList<OneC.Cloud.CloudCompany> Companies { get; private set; } = Array.Empty<OneC.Cloud.CloudCompany>();
    public static OneC.Cloud.CloudCompany? SelectedCompany { get; private set; }
    public static string? CompaniesError { get; private set; }
    public static event EventHandler? CompaniesChanged;

    /// <summary>Reloads the company list. Keeps the chosen company if still listed, else the account's
    /// default, else the first — the old Connector's rule (connector src/providers/seed.tsx:94-103).</summary>
    public static async Task LoadCompaniesAsync()
    {
        CompaniesError = null;
        if (Cloud.Session is not { } s)
        {
            Companies = Array.Empty<OneC.Cloud.CloudCompany>();
            SelectedCompany = null;
        }
        else
        {
            try
            {
                Companies = await Cloud.CompaniesAsync();
                string? saved = CloudStore.LoadCompany(s.Env, s.UserId);
                SelectedCompany = Companies.FirstOrDefault(c => c.Id == saved)
                                  ?? Companies.FirstOrDefault(c => c.IsDefault) ?? Companies.FirstOrDefault();
            }
            catch (Exception ex) when (ex is OneC.Cloud.CloudException or HttpRequestException or TaskCanceledException)
            {
                CompaniesError = ex is OneC.Cloud.CloudException ce ? ce.Message : "The AIBA cloud is not reachable.";
            }
        }
        CompaniesChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void SelectCompany(OneC.Cloud.CloudCompany c)
    {
        if (Cloud.Session is not { } s || SelectedCompany?.Id == c.Id) return;
        SelectedCompany = c;
        CloudStore.SaveCompany(s.Env, s.UserId, c.Id);
        CompaniesChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Hidden developer switch (Ctrl+Shift+D, as in the old Connector): Production ↔
    /// Development, plus the local stub when cloud.json exists. Switching signs out.</summary>
    public static void CycleCloudEnvironment()
    {
        var envs = OneC.Cloud.CloudEnvironment.Available(CloudStore.Dir);
        int i = envs.ToList().FindIndex(e => e.Key == Cloud.Env.Key);
        SwitchCloud(envs[(i + 1) % envs.Count].Key);
    }

    /// <summary>The signed-in user's links in the current environment.</summary>
    public static IReadOnlyList<OneC.Cloud.CloudLink> MyLinks() =>
        Cloud.Session is { } s ? Links.For(s.Env, s.UserId) : Array.Empty<OneC.Cloud.CloudLink>();

    /// <summary>The header theme switcher's choice: "light", "dark" or "system" (follow Windows). Kept in ui.json.</summary>
    public static string ThemeChoice { get; private set; } = LoadTheme();
    private static string UiFile => Path.Combine(DataDir, "ui.json");

    private static string LoadTheme()
    {
        try
        {
            string? t = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(UiFile))?["theme"]?.GetValue<string>();
            return t is "light" or "dark" ? t : "system";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                      or InvalidOperationException) { return "system"; }
    }

    public static void SaveTheme(string theme)
    {
        ThemeChoice = theme;
        SaveUi("theme", theme);
    }

    private static string? LoadUi(string key)
    {
        try { return System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(UiFile))?[key]?.ToString(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                      or InvalidOperationException) { return null; }
    }

    /// <summary>One key of ui.json; the others are kept.</summary>
    // One writer at a time: two saves at once (a toggle and the tray hint) each read the file, set their key and wrote
    // it back — the later write carried the other's old value, and a switched-off setting came back on.
    private static readonly object UiLock = new();

    private static void SaveUi(string key, string value)
    {
        lock (UiLock)
            try
            {
                Directory.CreateDirectory(DataDir);
                System.Text.Json.Nodes.JsonObject ui;
                try { ui = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(UiFile)) as System.Text.Json.Nodes.JsonObject ?? new(); }
                catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { ui = new(); }
                ui[key] = value;
                File.WriteAllText(UiFile, ui.ToJsonString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("ui.json: " + ex.Message); }
    }

    /// <summary>
    /// «Full history on the first copy», for every base (Settings) or one base (its sync screen); either one on
    /// means that base's first copy takes all its history. Off: the engine decides per base — everything for a
    /// base under 100 000 rows, else the last 3 months of 1C's own data (HistoryWindow). Kept in ui.json.
    /// </summary>
    public static bool FullHistoryAll
    {
        get => LoadUi("fullHistory") == "true";
        set => SaveUi("fullHistory", value ? "true" : "false");
    }

    public static bool FullHistoryFor(string baseName) => LoadUi("fullHistory:" + baseName) == "true";

    public static void SetFullHistoryFor(string baseName, bool on) => SaveUi("fullHistory:" + baseName, on ? "true" : "false");

    /// <summary>
    /// Per base, the tables the user added to sync (sync-tables.json in the data folder).
    /// </summary>
    private static string SyncTablesFile => Path.Combine(DataDir, "sync-tables.json");

    private static System.Text.Json.Nodes.JsonObject? ParseSyncTables(string text) =>
        System.Text.Json.Nodes.JsonNode.Parse(text) as System.Text.Json.Nodes.JsonObject
        ?? throw new System.Text.Json.JsonException("sync-tables.json is not a JSON object");

    /// <summary>
    /// Documents and registers written by documents get the engine's history window (<c>monthsBack</c>), never a
    /// fixed date: a date counted from today missed everything of a base whose data stops earlier. A saved
    /// <c>from</c> was always that automatic date (nothing lets the user set one), so it is replaced.
    /// </summary>
    private static System.Text.Json.Nodes.JsonArray Windowed(System.Text.Json.Nodes.JsonArray tables)
    {
        foreach (var t in tables.OfType<System.Text.Json.Nodes.JsonObject>())
            if ((string?)t["family"] is "document" or "reg_accounting" or "reg_accumulation" or "reg_info_recorded")
            {
                t.Remove("from");
                t["monthsBack"] = 3;
            }
        return tables;
    }

    /// <summary>The tables the engine copies for a base: the user's choice (Add table), else the default set.</summary>
    public static System.Text.Json.Nodes.JsonArray SyncTables(string baseName)
    {
        var loaded = OneC.Cloud.SafeJsonFile.Load(SyncTablesFile, ParseSyncTables);
        if (loaded.Error is not null) Log("sync-tables.json: " + loaded.Error);
        if (loaded.Value?[baseName] is System.Text.Json.Nodes.JsonArray chosen)
            return Windowed((System.Text.Json.Nodes.JsonArray)chosen.DeepClone());
        return Windowed(DefaultSyncTables());
    }

    /// <summary>
    /// Adds tables (entries of the host's table list) to a base's sync and restarts the engine with
    /// them: each new table gets its first copy, the others go on from where they were.
    /// </summary>
    public static async Task AddSyncTablesAsync(string baseName, IEnumerable<System.Text.Json.Nodes.JsonObject> entries)
    {
        SaveTableChanges(new() { [baseName] = (entries.ToList(), new List<string>()) });
        await ApplySyncChangeAsync();
    }

    /// <summary>
    /// Adds and removes tables of several bases in ONE write of sync-tables.json (the caller then applies it once —
    /// one engine reload for any number of bases, not one per base). Each base's other tables are kept.
    /// </summary>
    private static void SaveTableChanges(Dictionary<string, (List<System.Text.Json.Nodes.JsonObject> Add, List<string> Remove)> changes)
    {
        // C6: a damaged sync-tables.json is kept as .corrupt (the last good copy is used) — never read as "no
        // choices" and written over, which would drop every other base's table list.
        var loaded = OneC.Cloud.SafeJsonFile.Load(SyncTablesFile, ParseSyncTables);
        if (loaded.Error is not null) Log("sync-tables.json: " + loaded.Error);
        if (!loaded.CanSave) throw new InvalidOperationException(loaded.Error);
        var all = loaded.Value ?? new();
        foreach (var (baseName, (add, remove)) in changes)
        {
            var tables = SyncTables(baseName);
            var gone = remove.ToHashSet(StringComparer.Ordinal);
            foreach (var t in tables.Where(t => gone.Contains((string?)t!["table"] ?? "")).ToList()) tables.Remove(t);
            var have = tables.Select(t => (string?)t!["table"]).ToHashSet(StringComparer.Ordinal);
            foreach (var e in add)
            {
                string table = (string)e["table"]!, family = (string)e["family"]!;
                if (!have.Add(table)) continue;
                var t = new System.Text.Json.Nodes.JsonObject
                {
                    ["table"] = table, ["name"] = (string)e["name"]!, ["family"] = family, ["isMovement"] = e["isMovement"]?.GetValue<bool>() ?? false
                };
                // Documents and registers written by documents: the history window (Windowed) is set when the list is read.
                // A register written on its own is compared hourly (D-6: tuned per table from measurements).
                if (family == "reg_info_independent") t["refreshEveryMinutes"] = 60;
                tables.Add(t);
            }
            all[baseName] = tables;
        }
        OneC.Cloud.SafeJsonFile.Save(SyncTablesFile, all.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }), t => OneC.Cloud.SafeJsonFile.Parses(t, ParseSyncTables));
    }

    // ---------------- AIBA's table lists: versioned, fetched at start and when AIBA changes one ----------------
    //
    // ui.json keeps, per base, AIBA's list as last applied (aibaTables:<base>) and its stamp (aibaStamp:<base>), and the
    // device stamp of the last full apply (aibaConfigStamp). At engine start the app asks AIBA once which bases changed
    // (POST /devices/{id}/config with the stamps); after that only when the lease's config stamp differs from the saved
    // one — a change on the server reaches this app within one lease (~2 s), with no polling of the lists.

    private static readonly SemaphoreSlim ConfigGate = new(1, 1);
    private static volatile bool _configAgain;
    private static int _configFailures, _configRetryPending;

    /// <summary>
    /// Brings every linked base's tables in line with AIBA's list: asks which bases changed, looks up the new names in
    /// 1C (at most 4 bases at once), then writes all changes in ONE save and applies them with ONE engine reload. A
    /// table AIBA dropped is removed; a table the user added here by hand is kept. One run at a time: a request during a
    /// run makes it run once more after.
    /// </summary>
    public static async Task SyncAibaConfigAsync(string why)
    {
        if (!await ConfigGate.WaitAsync(0))
        {
            _configAgain = true;
            return;
        }
        try
        {
            do
            {
                _configAgain = false;
                await SyncAibaConfigOnceAsync(why);
                why = "changed during the last check";
            } while (_configAgain);
        }
        finally { ConfigGate.Release(); }
    }

    private static async Task SyncAibaConfigOnceAsync(string why)
    {
        if (SyncTarget != "next" || Supervisor.State != SupervisorState.Running || Supervisor.Client is not { } client) return;
        if (SyncTablesDamaged()) return;
        var linked = Bases.Bases
            .Select(b => (Base: b.Name, Link: MyLinks().FirstOrDefault(l => l.BaseName.Equals(b.Name, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Link is not null).GroupBy(x => x.Link!.OneCId).Select(g => g.First()).ToList();
        if (linked.Count == 0) return;
        var baseOf = linked.ToDictionary(x => x.Link!.OneCId, x => x.Base, StringComparer.Ordinal);

        // Which bases changed, and their new lists. A module without the config route (404): each base is asked, as before.
        var changed = new Dictionary<string, (List<string> Names, string? Stamp)>(StringComparer.Ordinal);
        string? deviceStamp = null;
        try
        {
            var cfg = await Cloud.DeviceConfigAsync(linked.ToDictionary(x => x.Link!.OneCId, x => LoadUi("aibaStamp:" + x.Base) ?? "", StringComparer.Ordinal));
            if (cfg is not null)
            {
                deviceStamp = cfg.ConfigStamp;
                foreach (var (id, c) in cfg.Changed)
                    if (baseOf.TryGetValue(id, out var b)) changed[b] = (c.Tables, c.Stamp);
            }
            else
                foreach (var (b, link) in linked)
                    changed[b] = (await Cloud.OneCSyncTablesAsync(link!.OneCId), null);
        }
        catch (Exception ex)
        {
            ConfigFailed($"tables from AIBA ({why}): {ex.Message}");
            return;
        }
        if (changed.Count == 0)
        {
            if (deviceStamp is { Length: > 0 }) SaveUi("aibaConfigStamp", deviceStamp);
            Interlocked.Exchange(ref _configFailures, 0);
            return;
        }

        // Per changed base: what to look up in 1C and add, what AIBA dropped.
        var changes = new Dictionary<string, (List<System.Text.Json.Nodes.JsonObject> Add, List<string> Remove)>();
        var done = new List<(string Base, string Seen, string? Stamp)>();
        bool failed = false;
        using var lanes = new SemaphoreSlim(4);
        await Task.WhenAll(changed.Select(async kv =>
        {
            var (baseName, (raw, stamp)) = (kv.Key, kv.Value);
            await lanes.WaitAsync();
            try
            {
                var names = AibaTables.Normalize(raw);
                string seen = string.Join('\n', names);
                string? before = LoadUi("aibaTables:" + baseName);
                var have = SyncTables(baseName).Select(t => (string?)t!["table"] ?? "").ToList();
                var (ask, remove) = AibaTables.Diff(names, before?.Split('\n', StringSplitOptions.RemoveEmptyEntries), have);
                var details = new List<System.Text.Json.Nodes.JsonObject>();
                foreach (var chunk in ask.Chunk(10))             // keeps the engine's URL short (Cyrillic escapes 6x)
                    details.AddRange((await client.OneCTableDetails(baseName, chunk)).OfType<System.Text.Json.Nodes.JsonObject>()
                                         .Where(d => d["family"] is not null).Select(d => (System.Text.Json.Nodes.JsonObject)d.DeepClone()));
                Log($"sync tables from AIBA for {baseName} ({why}): {names.Count} listed, {ask.Count} new, {details.Count} found in 1C, {remove.Count} dropped");
                lock (changes)
                {
                    if (details.Count > 0 || remove.Count > 0) changes[baseName] = (details, remove);
                    done.Add((baseName, seen, stamp));
                }
            }
            catch (Exception ex)
            {
                // This base keeps its old stamp, so the next check asks for it again; the others go on.
                Log($"sync tables from AIBA for {baseName}: {ex.Message}");
                failed = true;
            }
            finally { lanes.Release(); }
        }));

        if (changes.Count > 0)
        {
            try { SaveTableChanges(changes); }
            catch (Exception ex)
            {
                ConfigFailed("sync-tables.json: " + ex.Message);
                return;
            }
            await ApplySyncChangeAsync();
        }
        foreach (var (b, seen, stamp) in done)
        {
            SaveUi("aibaTables:" + b, seen);
            if (stamp is not null) SaveUi("aibaStamp:" + b, stamp);
        }
        if (failed)
        {
            ConfigFailed("some bases' tables could not be read from 1C");
            return;
        }
        if (deviceStamp is { Length: > 0 }) SaveUi("aibaConfigStamp", deviceStamp);
        Interlocked.Exchange(ref _configFailures, 0);
    }

    /// <summary>A failed check is tried again after 1, 5, then every 15 minutes (one retry waiting at a time).</summary>
    private static void ConfigFailed(string message)
    {
        var wait = AibaTables.RetryAfter(Interlocked.Increment(ref _configFailures));
        Log($"{message} — tried again in {wait.TotalMinutes:0} min");
        if (Interlocked.Exchange(ref _configRetryPending, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(wait);
            Interlocked.Exchange(ref _configRetryPending, 0);
            await SyncAibaConfigAsync("retry");
        });
    }

    private static System.Text.Json.Nodes.JsonArray DefaultSyncTables() =>
        new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["table"] = "Catalog_Контрагенты", ["name"] = "Контрагенты", ["family"] = "catalog", ["isMovement"] = false },
            new System.Text.Json.Nodes.JsonObject { ["table"] = "Catalog_Номенклатура", ["name"] = "Номенклатура", ["family"] = "catalog", ["isMovement"] = false },
            new System.Text.Json.Nodes.JsonObject { ["table"] = "Document_ПоступлениеТоваровУслуг", ["name"] = "ПоступлениеТоваровУслуг", ["family"] = "document", ["isMovement"] = true },
            new System.Text.Json.Nodes.JsonObject { ["table"] = "Document_РеализацияТоваровУслуг", ["name"] = "РеализацияТоваровУслуг", ["family"] = "document", ["isMovement"] = true },
            new System.Text.Json.Nodes.JsonObject
            {
                ["table"] = "AccountingRegister_Хозрасчетный", ["name"] = "Хозрасчетный", ["family"] = "reg_accounting", ["isMovement"] = true
            });

    /// <summary>
    /// The sync config. Signed in to AIBA Next with bases linked to its 1C records: those bases sync
    /// into AIBA (the tenant's onec module, as the signed-in user; each base into its record), with
    /// their own sync state per environment, and run the 1C writes AIBA queued for them. Otherwise every base syncs to the local test target, as
    /// before. Each base's tables come along (tables a base does not have are skipped by the engine).
    /// Rewritten on every start, so the pre-rename <c>sync2.json</c> holds nothing worth moving.
    /// </summary>
    private static string WriteSyncConfig()
    {
        var linked = Cloud.Env.IsNext && Cloud.SignedIn
            ? Bases.Bases.Select(b => (Base: b, Link: MyLinks().FirstOrDefault(l => l.BaseName.Equals(b.Name, StringComparison.OrdinalIgnoreCase))))
                         .Where(x => x.Link is not null).ToList()
            : new();
        var cfg = linked.Count > 0
            ? new System.Text.Json.Nodes.JsonObject
            {
                ["db"] = Path.Combine(DataDir, "sync", Cloud.Env.Key + ".db"),
                ["target"] = "next",
                ["cloud"] = Cloud.Env.Key,
                ["session"] = DataDir,
                // Writes AIBA queued for a linked base run here (the module accepts them only from the service).
                ["commands"] = true,
                ["bases"] = new System.Text.Json.Nodes.JsonArray(linked.Select(x => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                {
                    ["name"] = x.Base.Name, ["connectionId"] = x.Link!.OneCId, ["tables"] = SyncTables(x.Base.Name),
                    ["fullHistory"] = FullHistoryAll || FullHistoryFor(x.Base.Name),
                    // When the user linked the base to this record: a link newer than the engine's binding is the
                    // user's own move to another record (R10 then copies the base fresh instead of refusing it).
                    ["linkedAt"] = x.Link!.LinkedUtc.ToString("o")
                }).ToArray())
            }
            : new System.Text.Json.Nodes.JsonObject
            {
                ["db"] = Path.Combine(DataDir, "sync", "sync.db"),
                ["target"] = "stub",
                ["bases"] = new System.Text.Json.Nodes.JsonArray(Bases.Bases.Select(b => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                {
                    ["name"] = b.Name, ["connectionId"] = b.Name, ["tables"] = SyncTables(b.Name),
                    ["fullHistory"] = FullHistoryAll || FullHistoryFor(b.Name)
                }).ToArray())
            };
        SyncTarget = (string)cfg["target"]!;
        string path = Path.Combine(DataDir, "sync.json");
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(path, cfg.ToJsonString());
        try { File.Delete(Path.Combine(DataDir, "sync2.json")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return path;
    }

    /// <summary>Command-line options used by screenshots and tests: --page, --theme, --import.</summary>
    public static string? Arg(string name)
    {
        var a = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(a, "--" + name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    public App()
    {
        InitializeComponent();
        DesktopLog.Write = Log;
        Supervisor.EngineLog = new RotatingLog(Path.Combine(DataDir, "engine.log"));     // C7
        UnhandledException += (_, e) =>
        {
            // Keep the window alive and leave a trace instead of vanishing.
            e.Handled = true;
            Log("unhandled: " + e.Exception);
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Which build a support log came from (tools/publish.ps1 stamps -p:Version).
        Log("start " + (System.Reflection.Assembly.GetExecutingAssembly()
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "unversioned"));
        // One copy per data folder: a second start (a click on the shortcut while the app sits in the
        // notification area, or the Run entry at sign-in) only brings the running copy forward. Two
        // copies would run two engines against the same bases. A dev copy with its own
        // AIBA_CONNECTOR_DATA is a different folder and still runs alongside.
        string key = "AIBA.Connector." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(DataDir.ToUpperInvariant())))[..16];
        _single = new Mutex(true, @"Local\" + key, out bool first);
        if (!first)
        {
            if (EventWaitHandle.TryOpenExisting(@"Local\" + key + ".show", out var other)) { other.Set(); other.Dispose(); }
            Log("already running: brought the running copy forward");
            // Application.Exit() before any window exists leaves the process running: end it outright.
            Environment.Exit(0);
        }
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + key + ".show");
        ThreadPool.RegisterWaitForSingleObject(_showRequest,
            (_, _) => Window?.DispatcherQueue.TryEnqueue(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        if (Arg("import") is string import && File.Exists(import))
            Bases.ImportConnectionStrings(import);

        Notifier.Start();
        // The engine dying on its own (not a restart, not Quit) is worth a notice.
        var lastState = Supervisor.State;
        Supervisor.StateChanged += (_, _) =>
        {
            var now = Supervisor.State;
            // C4: the engine restarts itself with a backoff; only giving up (a crash loop) is an error to act on.
            if (now == SupervisorState.Failed && lastState != SupervisorState.Failed && !Quitting)
                _ = Task.Run(async () =>
                {
                    await Task.Delay(200);                         // the restart decision follows the Failed state
                    if (Supervisor.GaveUp)
                        Notifier.Notify(NoticeKind.Error, "Sync stopped",
                            "The 1C engine stopped 5 times in 10 minutes and is left off: " + Supervisor.LastError + ". Open AIBA Connector and click Restart.", "resources");
                    else if (Supervisor.RestartIn is { } d)
                        Notifier.Notify(NoticeKind.Warning, "Sync restarting",
                            $"The 1C engine stopped ({Supervisor.LastError}). It starts again in {Math.Max(1, (int)d.TotalSeconds)} s.", "resources");
                    else
                        Notifier.Notify(NoticeKind.Error, "Sync stopped", "The 1C engine stopped: " + Supervisor.LastError, "resources");
                });
            lastState = now;
        };

        // C1/C2: the engine was refused the shared AIBA session (it never retries a refused token). Sign out here
        // too, with the notice — even while the app sits in the notification area and makes no cloud call itself.
        // AIBA changed a base's table list (the lease's config stamp is not the one last applied): fetch only those.
        Supervisor.ConfigStampSeen += (_, stamp) =>
        {
            if (stamp != LoadUi("aibaConfigStamp")) _ = SyncAibaConfigAsync("AIBA changed the list");
        };

        Supervisor.SessionEnded += (_, _) => Window?.DispatcherQueue.TryEnqueue(() =>
        {
            Log("the engine says AIBA ended the session");
            Cloud.EndSession();
        });

        Window = new MainWindow();
        // C6: a damaged or unreadable list is said, not silently replaced by an empty one.
        foreach (var problem in new[] { Bases.LoadError, Links.LoadError }.OfType<string>())
            Notifier.Notify(NoticeKind.Warning, "AIBA Connector data", problem);
        // A window that was hidden to the notification area and shown again does not end the app
        // when it finally closes (measured): end it explicitly, after MainWindow's own Closed
        // handlers (registered in its constructor) have stopped the engine.
        Window.Closed += (_, _) => Exit();
        Tray = new TrayIcon(WinRT.Interop.WindowNative.GetWindowHandle(Window), IconPath, "AIBA Connector", ShowWindow, Quit);
        // The Run entry is one per Windows user and belongs to the installed app: a development copy with its own
        // data folder never repoints it at itself.
        bool devCopy = Environment.GetEnvironmentVariable("AIBA_CONNECTOR_DATA") is { Length: > 0 };
        if (!devCopy) StartupAndPower.RepairStartEntry();
        // C5: on at the first run (the Settings toggle still turns it off, for good).
        try
        {
            var (enable, remember) = AutostartDefault.Decide(LoadUi(AutostartDefault.Key) is not null, devCopy, StartupAndPower.StartsWithWindows);
            if (enable) StartupAndPower.SetStartsWithWindows(true);
            if (remember)
            {
                SaveUi(AutostartDefault.Key, "true");
                Log("first run: Start with Windows is on");
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { Log("autostart: " + ex.Message); }
        StartupAndPower.KeepAwake(KeepAwake);
        // Started by the Run entry at sign-in: stay in the notification area, sync runs anyway.
        if (Environment.GetCommandLineArgs().Contains(StartupAndPower.BackgroundArg))
        {
            Window.HideSplash();
            Log("started in the background");
        }
        else
        {
            Window.Activate();
            Window.PlaySplash();
        }
        // Screenshot/test switch, like --page and --theme: one sample in-app toast per kind.
        if (Arg("demo-toasts") is not null)
            foreach (var k in new[] { NoticeKind.Error, NoticeKind.Warning, NoticeKind.Success })
                Window.ShowToast(k, k + " sample", "This is how AIBA Connector tells you about " + k.ToString().ToLowerInvariant() + " events.");
        // A base linked or unlinked on AIBA Next starts or stops syncing into it.
        Links.Changed += (_, _) =>
        {
            if (Cloud.Env.IsNext) Window?.DispatcherQueue.TryEnqueue(() => _ = RestartSupervisorAsync());
        };
        _ = RestartSupervisorAsync();
        _ = LoadCompaniesAsync();                       // restored session → header company picker
    }

    private static Mutex? _single;
    private static EventWaitHandle? _showRequest;

    /// <summary>The logo, next to the exe (window caption and notification area).</summary>
    public static string IconPath => Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");

    internal static TrayIcon? Tray { get; private set; }

    /// <summary>True once the user chose Quit: closing the window then really ends the app.</summary>
    public static bool Quitting { get; private set; }

    /// <summary>Closing the window keeps the app (and sync) running in the notification area. Default on.</summary>
    public static bool RunInBackground
    {
        get => LoadUi("background") != "false";
        set => SaveUi("background", value ? "true" : "false");
    }

    /// <summary>Windows notifications for sync problems while the window is not in front. Default on.</summary>
    public static bool NotificationsOn
    {
        get => LoadUi("notifications") != "false";
        set => SaveUi("notifications", value ? "true" : "false");
    }

    /// <summary>Windows does not go to sleep while the app runs. Default off.</summary>
    public static bool KeepAwake
    {
        get => LoadUi("keepAwake") == "true";
        set { SaveUi("keepAwake", value ? "true" : "false"); StartupAndPower.KeepAwake(value); }
    }

    /// <summary>Shown once, the first time closing the window hides it instead of quitting.</summary>
    public static void HiddenToTray()
    {
        if (LoadUi("trayHintShown") == "true") return;
        SaveUi("trayHintShown", "true");
        // A Windows notification when Windows allows them, else the old tray balloon.
        if (NotificationsOn && Notifier.WindowsBlocks() is null)
            Notifier.Notify(NoticeKind.Info, "AIBA Connector is still running", "Sync goes on. Open it or quit from its icon in the notification area.");
        else
            Tray?.Notify("AIBA Connector is still running", "Sync goes on. Open it or quit from this icon.");
    }

    public static void ShowWindow()
    {
        if (Window is null) return;
        Window.AppWindow.Show();
        Window.Activate();
    }

    /// <summary>Ends the app: the window's Closed handlers stop the engine and report the bases offline.</summary>
    public static void Quit()
    {
        Quitting = true;
        Tray?.Dispose();
        Tray = null;
        Window?.Close();
    }

    /// <summary>
    /// (Re)starts the supervisor with the current base list. Called after any edit, sign-in, sign-out
    /// and link change. Sync always runs for the connected bases (user 2026-10-03, D50): into AIBA Next
    /// for linked bases while signed in there, else to the local test target (<see cref="WriteSyncConfig"/>).
    /// </summary>
    /// <remarks>
    /// C8: "restart" here means "apply": nothing when nothing changed, an in-place reload of the sync engine when only
    /// its config changed (tables, links, full history, sign-in/out), and a real restart only when the bases payload
    /// (bases, credentials, versions) changed — a restart kills every host and any write in flight.
    /// </remarks>
    public static async Task RestartSupervisorAsync()
    {
        var done = await Supervisor.ApplyAsync(Bases.SupervisorPayload(), Bases.Bases.Count > 0 ? WriteSyncConfig() : null);
        if (done != SupervisorProcess.ApplyKind.Nothing) Log("engine: " + done.ToString().ToLowerInvariant());
        // A (re)started engine: one check with AIBA for changed table lists. A reload only applied what this app
        // already decided — nothing to ask.
        if (done == SupervisorProcess.ApplyKind.Restart) _ = SyncAibaConfigAsync("engine start");
    }

    /// <summary>A sync-only change (tables added): applied in place when the engine can (C8).</summary>
    private static Task ApplySyncChangeAsync() => RestartSupervisorAsync();

    /// <summary>The "Restart engine" link: a real restart, whatever changed.</summary>
    public static async Task ForceRestartSupervisorAsync()
    {
        await Supervisor.StartAsync(Bases.SupervisorPayload(), default, Bases.Bases.Count > 0 ? WriteSyncConfig() : null);
        _ = SyncAibaConfigAsync("engine restart");
    }

    /// <summary>A damaged or unreadable sync-tables.json: AIBA's list is never adopted over it.</summary>
    private static bool SyncTablesDamaged() => OneC.Cloud.SafeJsonFile.Load(SyncTablesFile, ParseSyncTables).Error is not null;

    /// <summary>Where the running sync sends rows: "next" (AIBA) or "stub" (the local test target).</summary>
    public static string SyncTarget { get; private set; } = "stub";

    /// <summary>C7: app.log rotates at 10 MB to app.log.old (20 MB at most) and is scrubbed of passwords and tokens.</summary>
    private static RotatingLog? _appLog;     // lazy: static initializers above may log before this line runs

    public static void Log(string line) => (_appLog ??= new RotatingLog(Path.Combine(DataDir, "app.log"))).Write(line);

    /// <summary>C7 "Save logs for support": a zip of the logs and non-secret settings; returns its path.</summary>
    public static string SaveSupportLogs()
    {
        string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!Directory.Exists(dir)) dir = DataDir;
        string zip = Path.Combine(dir, $"AIBA-Connector-logs-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var files = SupportBundle.Create(DataDir, zip);
        Log($"support logs saved: {zip} ({string.Join(", ", files)})");
        return zip;
    }
}
