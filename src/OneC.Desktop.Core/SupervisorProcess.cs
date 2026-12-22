using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OneC.Desktop.Services;

public enum SupervisorState { Stopped, Starting, Running, Failed }

/// <summary>
/// Owns the <c>OneC.Supervisor run --bases-stdin --port 0</c> child process. Bases (with
/// credentials) go over its stdin once; its stdout ready line gives the port and token for
/// the HTTP edge. The app never touches 1C itself (DECISIONS D28).
///
/// Lifetime: the supervisor exits when its stdin closes, and hosts exit when the supervisor's
/// pipes close — so if this app dies, the whole stack goes with it. No orphan processes.
/// </summary>
public sealed class SupervisorProcess : IDisposable
{
    private Process? _proc;
    private readonly object _lock = new();

    public SupervisorState State { get; private set; } = SupervisorState.Stopped;
    public string? LastError { get; private set; }
    public int Port { get; private set; }
    public string Token { get; private set; } = "";
    public int? Pid => _proc is { HasExited: false } ? _proc.Id : null;
    public DateTime? StartedUtc { get; private set; }
    public List<(string Name, string Reason)> Unplaceable { get; } = new();
    public EdgeClient? Client { get; private set; }

    public event EventHandler? StateChanged;

    /// <summary>C7: where the engine's stderr goes (rotating, scrubbed); null = only <see cref="LastError"/> is kept.</summary>
    public RotatingLog? EngineLog { get; set; }

    /// <summary>
    /// C1/C2: the engine was refused the shared AIBA session (its refresh got a 400/401). Raised on a worker
    /// thread; the app signs out and tells the user.
    /// </summary>
    public event EventHandler? SessionEnded;

    /// <summary>C9: the cloud asks for this Connector version or newer (null = this build is fine).</summary>
    public string? UpdateRequired { get; private set; }
    public event EventHandler? UpdateRequiredChanged;

    /// <summary>
    /// The lease's config stamp for this device's bases (once after the engine starts, then on each change): AIBA
    /// changed a base's table list when it differs from the one the app last applied. Raised on a worker thread.
    /// </summary>
    public event EventHandler<string>? ConfigStampSeen;

    /// <summary>One stdout line after <c>ready</c>: an AppSignals event, or anything else (ignored). Public for tests.</summary>
    public void OnSignalLine(string line)
    {
        if (!line.StartsWith('{')) return;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("event", out var ev)) return;
            switch (ev.GetString())
            {
                case "session_ended":
                    SessionEnded?.Invoke(this, EventArgs.Empty);
                    break;
                case "update_required":
                    string? min = r.TryGetProperty("min", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    if (min == UpdateRequired) return;
                    UpdateRequired = min;
                    UpdateRequiredChanged?.Invoke(this, EventArgs.Empty);
                    break;
                case "config_stamp":
                    if (r.TryGetProperty("stamp", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } stamp)
                        ConfigStampSeen?.Invoke(this, stamp);
                    break;
            }
        }
        catch (JsonException) { }
    }

    public string? RuntimeDir { get; }

    public SupervisorProcess() => RuntimeDir = FindRuntime();

    /// <summary>
    /// Where OneC.Supervisor.exe and OneC.Host.exe live. AIBA_ONEC_RUNTIME wins; otherwise the
    /// app's own "runtime" folder; otherwise (development) the Release outputs in the repo.
    /// </summary>
    private static string? FindRuntime()
    {
        string? env = Environment.GetEnvironmentVariable("AIBA_ONEC_RUNTIME");
        if (env is not null && File.Exists(Path.Combine(env, "OneC.Supervisor.exe"))) return env;

        string local = Path.Combine(AppContext.BaseDirectory, "runtime");
        if (File.Exists(Path.Combine(local, "OneC.Supervisor.exe"))) return local;

        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string sup = Path.Combine(d.FullName, "src", "OneC.Supervisor", "bin", "Release", "net9.0");
            if (File.Exists(Path.Combine(sup, "OneC.Supervisor.exe"))) return sup;
        }
        return null;
    }

    private string? HostExe()
    {
        if (RuntimeDir is null) return null;
        string sibling = Path.Combine(RuntimeDir, "OneC.Host.exe");
        if (File.Exists(sibling)) return sibling;
        // Development layout: src/OneC.Supervisor/bin/Release/net9.0 → src/OneC.Host/bin/Release/net9.0
        string dev = Path.GetFullPath(Path.Combine(RuntimeDir, "..", "..", "..", "..", "OneC.Host", "bin", "Release", "net9.0", "OneC.Host.exe"));
        return File.Exists(dev) ? dev : null;
    }

    /// <summary>
    /// Checks a connection before it is saved: a one-shot <c>OneC.Host probe</c> child (connect
    /// once, read the configuration, exit), like the old adapter's --test-connections. The
    /// connection string, password included, goes over stdin only. Returns the host's answer
    /// line: {ok, configuration, synonym, configurationVersion, platformVersion} or {ok:false, code, message}.
    /// </summary>
    /// <remarks>
    /// C10: a probe is never killed. A file base can stall in dbeng8 for 10–45 min, and a killed connect is the
    /// 1C exit-zombie path; when <paramref name="ct"/> fires, the caller stops waiting but the child runs to its own
    /// end. Until it ends there is one check per base: the same login again joins it, a different one is refused
    /// (two processes on one file base slow both 200–800×).
    /// </remarks>
    public Task<JsonElement> ProbeAsync(string name, string connectionString, string platformVersion, CancellationToken ct)
    {
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(connectionString + "\n" + platformVersion)));
        Task<JsonElement> answer;
        lock (_probes)
        {
            if (_probes.TryGetValue(name, out var running) && !running.Answer.IsCompleted)
            {
                if (running.Key == key) return running.Answer.WaitAsync(ct);
                throw new InvalidOperationException(
                    $"The previous check of “{name}” is still waiting for 1C ({(int)(DateTime.UtcNow - running.Started).TotalSeconds} s so far). " +
                    "It is not stopped by force, which could damage the base: try again when it ends.");
            }
            answer = (ProbeRunner ?? RunProbeAsync)(name, connectionString, platformVersion);
            _probes[name] = (key, answer, DateTime.UtcNow);
        }
        return answer.WaitAsync(ct);
    }

    /// <summary>Is a check of this base still running (a timed-out one keeps running to its end)?</summary>
    public bool ProbeRunning(string name)
    {
        lock (_probes) return _probes.TryGetValue(name, out var p) && !p.Answer.IsCompleted;
    }

    private readonly Dictionary<string, (string Key, Task<JsonElement> Answer, DateTime Started)> _probes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tests only: stands in for the OneC.Host probe child (name, connection string, version).</summary>
    public Func<string, string, string, Task<JsonElement>>? ProbeRunner { get; init; }

    /// <summary>
    /// C10: the check of a base the running engine already hosts, with the login it already uses: the host's own
    /// <c>test</c> op on its open session — no second process attached to the base. Same answer shape as
    /// <see cref="ProbeAsync"/>. When the engine does not host the base (or does not answer), the one-shot probe.
    /// </summary>
    public async Task<JsonElement> CheckAsync(string name, string connectionString, string platformVersion, bool sameLoginAsHosted,
                                              CancellationToken ct)
    {
        if (sameLoginAsHosted && Client is { } client && State == SupervisorState.Running)
        {
            try
            {
                bool hosted = (await client.Bases(ct)).OfType<System.Text.Json.Nodes.JsonObject>()
                    .Any(b => string.Equals((string?)b["name"], name, StringComparison.OrdinalIgnoreCase) && b["host"] is not null);
                if (hosted) return HostTestAnswer(await client.Test(name, ct), null);
            }
            catch (EdgeException e) { return HostTestAnswer(null, e); }
            catch (HttpRequestException) { }                    // the engine is restarting: probe on our own
        }
        return await ProbeAsync(name, connectionString, platformVersion, ct);
    }

    /// <summary>The host's <c>test</c> answer (or its error) as the probe's line. Pure; unit-tested.</summary>
    public static JsonElement HostTestAnswer(System.Text.Json.Nodes.JsonObject? ok, EdgeException? error)
    {
        var o = new System.Text.Json.Nodes.JsonObject();
        if (ok is not null)
        {
            o["ok"] = true;
            foreach (var k in new[] { "configuration", "synonym", "configurationVersion", "platformVersion" })
                o[k] = ok[k]?.DeepClone();
        }
        else
        {
            o["ok"] = false;
            o["code"] = error?.Category ?? "unknown";
            o["message"] = error?.Message ?? "the engine did not answer";
        }
        return JsonDocument.Parse(o.ToJsonString()).RootElement.Clone();
    }

    private async Task<JsonElement> RunProbeAsync(string name, string connectionString, string platformVersion)
    {
        string hostExe = HostExe() ?? throw new InvalidOperationException("OneC.Host.exe not found.");
        var psi = new ProcessStartInfo(hostExe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("probe");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("the 1C check did not start");
        var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
        await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
        {
            Name = name, ConnectionString = connectionString, PlatformVersion = platformVersion
        }));
        p.StandardInput.Close();
        // Read to the end, however long 1C takes: the caller's timeout only stops the waiting (C10).
        string? line;
        while ((line = await p.StandardOutput.ReadLineAsync()) is not null)
            if (line.StartsWith('{'))
            {
                var answer = JsonDocument.Parse(line).RootElement.Clone();
                _ = p.WaitForExitAsync();
                return answer;
            }
        string err = (await stderr).Trim();
        throw new InvalidOperationException("The 1C check ended without an answer" + (err.Length > 0 ? ": " + err : "."));
    }

    // One (re)start at a time: sign-in, a link change and a base edit can each ask for one within the same second.
    private readonly SemaphoreSlim _startGate = new(1, 1);

    /// <param name="syncConfig">Sync (preview, behind a setting that is off by default until S15): its config file.</param>
    public async Task StartAsync(string basesPayload, CancellationToken ct = default, string? syncConfig = null)
    {
        Restarts.Reset();                                       // asked for: a later crash starts the backoff over
        await StartGatedAsync(basesPayload, ct, syncConfig);
    }

    private async Task StartGatedAsync(string basesPayload, CancellationToken ct, string? syncConfig)
    {
        await _startGate.WaitAsync(ct);
        try
        {
            Interlocked.Increment(ref _generation);
            _lastPayload = basesPayload;
            _lastSyncConfig = syncConfig;
            _startedPayloadHash = Hash(basesPayload);
            _appliedSyncHash = syncConfig is null ? null : Hash(syncConfig + "\n" + ReadOrEmpty(syncConfig));
            RestartIn = null;
            GaveUp = false;
            await StartCoreAsync(basesPayload, ct, syncConfig);
        }
        finally { _startGate.Release(); }
    }

    // ---------------- C8: hot-apply instead of a restart ----------------

    public enum ApplyKind { Nothing, Reload, Restart }

    /// <summary>
    /// C8: what a settings change needs. A restart kills every host (and any write in flight, and a file base stalled
    /// in dbeng8) and cold-connects every base again, so it is kept for what the hosts themselves hold: the bases
    /// payload (bases, credentials, versions) or whether sync runs at all. A sync-only change (tables, links, full
    /// history, sign-in/out) reloads the engine in place; no change at all does nothing. Pure; unit-tested.
    /// </summary>
    public static ApplyKind Decide(bool running, string? startedPayloadHash, string payloadHash,
                                   string? appliedSyncHash, string? syncHash)
    {
        if (!running || startedPayloadHash != payloadHash) return ApplyKind.Restart;
        if ((appliedSyncHash is null) != (syncHash is null)) return ApplyKind.Restart;   // sync turned on/off: a new --sync-config
        return appliedSyncHash == syncHash ? ApplyKind.Nothing : ApplyKind.Reload;
    }

    public static string Hash(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private string? _startedPayloadHash, _appliedSyncHash;

    /// <summary>
    /// C8: brings the engine in line with the current bases and sync config with the least disruption — nothing,
    /// a reload through the edge, or a full restart (also when the reload fails or the engine has no such route).
    /// Returns what was done.
    /// </summary>
    public async Task<ApplyKind> ApplyAsync(string basesPayload, string? syncConfig, CancellationToken ct = default)
    {
        string payloadHash = Hash(basesPayload);
        string? syncHash = syncConfig is null ? null : Hash(syncConfig + "\n" + ReadOrEmpty(syncConfig));
        await _startGate.WaitAsync(ct);
        try
        {
            var kind = Decide(State == SupervisorState.Running && Client is not null, _startedPayloadHash, payloadHash, _appliedSyncHash, syncHash);
            if (kind == ApplyKind.Nothing) return kind;
            if (kind == ApplyKind.Reload)
            {
                try
                {
                    await Client!.SyncReload(ct);
                    _appliedSyncHash = syncHash;
                    DesktopLog.Write("engine: sync settings applied in place (no restart)");
                    return kind;
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    // A slow reload is not a refused one: the engine is alive and most likely applying it. A restart here
                    // would kill every 1C host and any write in flight. The hash stays unapplied, so the next apply
                    // asks for the reload again.
                    DesktopLog.Write("engine: reload timed out — kept running, it is asked again on the next change");
                    return ApplyKind.Nothing;
                }
                catch (Exception e) when (e is EdgeException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
                {
                    DesktopLog.Write("engine: reload refused (" + e.Message + "), restarting instead");
                }
            }
        }
        finally { _startGate.Release(); }
        await StartAsync(basesPayload, ct, syncConfig);
        return ApplyKind.Restart;
    }

    private static string ReadOrEmpty(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    // ---------------- C4: auto-restart with backoff ----------------

    /// <summary>C4: the backoff and crash-loop cap for restarts nobody asked for.</summary>
    public RestartPolicy Restarts { get; } = new();

    /// <summary>Start the engine again by itself when it dies (default on).</summary>
    public bool AutoRestart { get; set; } = true;

    /// <summary>Set while an automatic restart is waiting; null otherwise (and after giving up: see <see cref="GaveUp"/>).</summary>
    public TimeSpan? RestartIn { get; private set; }

    /// <summary>True when the engine crashed too often (5 in 10 min) and is left stopped until a manual Restart.</summary>
    public bool GaveUp { get; private set; }

    private int _generation, _scheduledFor = -1;
    private string? _lastPayload, _lastSyncConfig;

    /// <summary>The engine died on its own (exit, or ended before ready): schedule a restart through the policy.</summary>
    private void ScheduleRestart(DateTime? startedUtc)
    {
        if (!AutoRestart || _lastPayload is not { } payload) return;
        int gen = Volatile.Read(ref _generation);
        if (Interlocked.Exchange(ref _scheduledFor, gen) == gen) return;      // the exit and the stdout EOF both report one death
        var delay = Restarts.Next(DateTime.UtcNow, startedUtc);
        GaveUp = delay is null;
        RestartIn = delay;
        if (delay is not { } d)
        {
            DesktopLog.Write("engine: crashed 5 times in 10 minutes — not restarting it again until Restart is clicked");
            return;
        }
        DesktopLog.Write($"engine: stopped on its own ({LastError}); starting it again in {d.TotalSeconds:0} s");
        string? sync = _lastSyncConfig;
        _ = Task.Run(async () =>
        {
            await Task.Delay(d);
            // A start or stop asked for meanwhile wins: never restart over it.
            if (Volatile.Read(ref _generation) != gen || State != SupervisorState.Failed) return;
            await StartGatedAsync(payload, default, sync);
        });
    }

    private async Task StartCoreAsync(string basesPayload, CancellationToken ct, string? syncConfig)
    {
        // Awaited, not blocking: the old engine can take seconds to close its 1C connections, and a restart is
        // usually asked for from the UI thread (sign-in) — a synchronous wait froze the window for 2-5 s.
        await StopAsync();
        Set(SupervisorState.Starting, null);

        string? hostExe = HostExe();
        if (RuntimeDir is null || hostExe is null)
        {
            Set(SupervisorState.Failed, "OneC.Supervisor.exe / OneC.Host.exe not found. Set AIBA_ONEC_RUNTIME " +
                                        "or build src/OneC.Supervisor and src/OneC.Host in Release.");
            return;
        }

        var psi = new ProcessStartInfo(Path.Combine(RuntimeDir, "OneC.Supervisor.exe"))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in new[] { "run", "--bases-stdin", "--port", "0", "--host", hostExe }) psi.ArgumentList.Add(a);
        if (syncConfig is not null) { psi.ArgumentList.Add("--sync-config"); psi.ArgumentList.Add(syncConfig); }

        Process p;
        try { p = Process.Start(psi) ?? throw new InvalidOperationException("process did not start"); }
        catch (Exception ex) { Set(SupervisorState.Failed, "could not start the supervisor: " + ex.Message); return; }

        lock (_lock) _proc = p;
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) =>
        {
            var was = State;
            if (was == SupervisorState.Running || was == SupervisorState.Starting)
            {
                Set(SupervisorState.Failed, $"supervisor exited (code {SafeExit(p)})");
                ScheduleRestart(was == SupervisorState.Running ? StartedUtc : null);
            }
        };
        _ = Task.Run(async () =>
        {
            string? l;
            while ((l = await p.StandardError.ReadLineAsync()) is not null)
            {
                LastError = l;
                EngineLog?.Write(l);                             // C7: every line, not just the last one
            }
        });

        await p.StandardInput.WriteLineAsync(basesPayload);
        await p.StandardInput.FlushAsync();
        // stdin stays open: closing it is how the supervisor is told to stop.

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            while (true)
            {
                string? line = await p.StandardOutput.ReadLineAsync(timeout.Token);
                if (line is null)
                {
                    Set(SupervisorState.Failed, "supervisor ended before it was ready: " + LastError);
                    ScheduleRestart(null);
                    return;
                }
                if (!line.StartsWith('{')) continue;
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                if (r.TryGetProperty("event", out var ev) && ev.GetString() == "ready")
                {
                    Port = r.GetProperty("port").GetInt32();
                    Token = r.GetProperty("token").GetString() ?? "";
                    Unplaceable.Clear();
                    if (r.TryGetProperty("unplaceable", out var up))
                        foreach (var u in up.EnumerateArray())
                            Unplaceable.Add((u.GetProperty("name").GetString() ?? "", u.GetProperty("reason").GetString() ?? ""));
                    Client?.Dispose();
                    Client = new EdgeClient(Port, Token);
                    StartedUtc = DateTime.UtcNow;
                    Set(SupervisorState.Running, null);
                    // Keep draining stdout so the child never blocks on a full pipe; its later lines are
                    // events for the app (OneC.Supervisor AppSignals).
                    _ = Task.Run(async () =>
                    {
                        string? l;
                        while ((l = await p.StandardOutput.ReadLineAsync()) is not null) OnSignalLine(l);
                    });
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Set(SupervisorState.Failed, "supervisor did not report ready within 90 s");
            Kill(p);
            if (!ct.IsCancellationRequested) ScheduleRestart(null);
        }
    }

    public void Stop()
    {
        Process? p;
        lock (_lock) { p = _proc; _proc = null; }
        Client?.Dispose();
        Client = null;
        if (p is null) { if (State != SupervisorState.Stopped) Set(SupervisorState.Stopped, null); return; }
        State = SupervisorState.Stopped;                      // Exited handler must not flag a failure
        try { p.StandardInput.Close(); } catch { }
        if (!p.WaitForExit(10_000)) Kill(p);
        p.Dispose();
        Set(SupervisorState.Stopped, null);
    }

    /// <summary><see cref="Stop"/> without blocking the caller's thread while the engine exits (up to 10 s, then killed).</summary>
    public async Task StopAsync()
    {
        Process? p;
        lock (_lock) { p = _proc; _proc = null; }
        Client?.Dispose();
        Client = null;
        if (p is null) { if (State != SupervisorState.Stopped) Set(SupervisorState.Stopped, null); return; }
        State = SupervisorState.Stopped;                      // Exited handler must not flag a failure
        try { p.StandardInput.Close(); } catch { }
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { Kill(p); }
        }
        p.Dispose();
        Set(SupervisorState.Stopped, null);
    }

    private static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }

    private static int? SafeExit(Process p) { try { return p.ExitCode; } catch { return null; } }

    private void Set(SupervisorState s, string? error)
    {
        State = s;
        if (error is not null) LastError = error;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => Stop();
}
