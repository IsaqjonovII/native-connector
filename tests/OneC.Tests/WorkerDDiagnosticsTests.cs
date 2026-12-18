using System.Text.Json.Nodes;
using OneC.Host;
using OneC.Interop;
using OneC.Ipc;
using OneC.Sessions;
using OneC.Supervisor;
using Xunit;

namespace OneC.Tests;

/// <summary>D5: a version that does not parse makes its base Unplaceable with a reason, never a throw for every base.</summary>
public class HostPlanVersionTests
{
    private static readonly List<PlatformInstall> Installs = new() { new("8.3.27.1859", "x64", @"C:\x\8.3.27.1859\bin\comcntr.dll") };

    [Theory]
    [InlineData("")]
    [InlineData("8.3.x")]
    public void UnparsableVersion_IsUnplaceableNotAThrow(string version)
    {
        var good = new OneCBase { Name = "kan", ConnectionString = "Srvr=\"s\";Ref=\"kan\";", PlatformVersion = "8.3.27.1859" };
        var bad = new OneCBase { Name = "imported", ConnectionString = "File=\"D:\\imp\";", PlatformVersion = version };
        var (hosts, unplaceable) = HostPlan.Build(new[] { good, bad }, Installs);
        Assert.Equal("kan", Assert.Single(Assert.Single(hosts).Bases).Name);   // the neighbour still runs
        var (b, why) = Assert.Single(unplaceable);
        Assert.Equal("imported", b.Name);
        Assert.Contains("not a version", why);
    }

    [Fact]
    public void SupervisorStart_SurvivesAnUnparsableVersion()
    {
        using var s = new OneC.Supervisor.Supervisor(new SupervisorOptions
        {
            HostExe = typeof(HostPlanVersionTests).Assembly.Location, MonitorInterval = TimeSpan.FromHours(1)
        });
        s.Start(new[] { new OneCBase { Name = "imported", ConnectionString = "File=\"D:\\imp\";", PlatformVersion = "" } },
                Array.Empty<PlatformInstall>());
        var h = s.BaseHealth("imported");                                       // D7 for an unplaced base
        Assert.False(h.HostReady);
        Assert.Contains("not a version", h.LastError);
    }
}

/// <summary>D4: a host-fatal answer drains and recycles the host — at most once per host per 5 min.</summary>
public class HostFatalRecycleTests
{
    private static HostAssignment Assignment() => new(new PlatformInstall("8.3.27.1859", "x64", @"C:\x\comcntr.dll"),
        new List<OneCBase> { new() { Name = "kan", ConnectionString = "Srvr=\"s\";Ref=\"kan\";" } });

    private static OneC.Supervisor.Supervisor New() => new(new SupervisorOptions
    {
        HostExe = typeof(HostFatalRecycleTests).Assembly.Location, MonitorInterval = TimeSpan.FromHours(1)
    });

    [Fact]
    public void PolicyAllowsOneRecyclePerWindow()
    {
        var p = new HostFatalPolicy(TimeSpan.FromMinutes(5));
        var t = new DateTime(2026, 10, 23, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(p.TryTake("8.3.27-x64", t));
        Assert.False(p.TryTake("8.3.27-x64", t.AddMinutes(4)));
        Assert.Equal(1, p.Suppressed("8.3.27-x64"));
        Assert.True(p.TryTake("8.3.18-x64", t.AddMinutes(4)));                // another host is its own budget
        Assert.True(p.TryTake("8.3.27-x64", t.AddMinutes(5)));
    }

    [Fact]
    public async Task HostFatal_DrainsTheHost_NewRequestsAreBusy()
    {
        using var s = New();
        using var h = new HostProcess(Assignment());
        Assert.True(s.NoteHostFatal(h, "TYPE_E_CANTLOADLIBRARY"));
        Assert.True(h.Draining);
        var r = await h.SendAsync(Ops.Stats);
        Assert.Equal(Layers.Busy, r.Error!.Layer);                             // started:false, never a Transport retry storm
        Assert.True(r.Error.Retryable);
        Assert.Contains(s.Events, e => e.What.Contains("host-fatal: draining"));
    }

    [Fact]
    public void SecondHostFatalWithinTheWindow_DoesNotRecycleAgain()
    {
        using var s = New();
        using var first = new HostProcess(Assignment());
        using var second = new HostProcess(Assignment());                      // the replacement, same key
        Assert.True(s.NoteHostFatal(first, "TYPE_E_CANTLOADLIBRARY"));
        Assert.False(s.NoteHostFatal(second, "TYPE_E_CANTLOADLIBRARY"));
        Assert.False(second.Draining);
        Assert.Contains(s.Events, e => e.What.Contains("not recycling"));
    }
}

/// <summary>D7: the per-base health the engine reads (A7).</summary>
public class BaseHealthTests
{
    [Fact]
    public void BreakerOpensAtTheThreshold()
    {
        var stats = JsonNode.Parse("""{ "pools": [ { "baseName": "KAN", "connectFailuresInARow": 3 }, { "baseName": "bilim", "connectFailuresInARow": 0 } ] }""")!.AsObject();
        var kan = OneC.Supervisor.Supervisor.FromStats(stats, "kan");
        Assert.True(kan.HostReady);
        Assert.Equal(3, kan.ConnectFailuresInARow);
        Assert.True(kan.BreakerOpen);
        Assert.Contains("3 connect failure", kan.LastError);
        var bilim = OneC.Supervisor.Supervisor.FromStats(stats, "bilim");
        Assert.Equal(new BaseHealth(true, 0, false, null), bilim);
    }

    [Fact]
    public void HostSentErrorAndBreakerWin()
    {
        var stats = JsonNode.Parse("""{ "pools": [ { "baseName": "kan", "connectFailuresInARow": 1, "breakerOpen": false, "lastConnectError": "Неправильное имя пользователя" } ] }""")!.AsObject();
        var h = OneC.Supervisor.Supervisor.FromStats(stats, "kan");
        Assert.False(h.BreakerOpen);
        Assert.Equal("Неправильное имя пользователя", h.LastError);
    }

    [Fact]
    public void NeverRentedBaseIsHealthy()
        => Assert.Equal(new BaseHealth(true, 0, false, null), OneC.Supervisor.Supervisor.FromStats(JsonNode.Parse("""{ "pools": [] }""")!.AsObject(), "kan"));
}

/// <summary>D2: "no folders" is cached only after a control query without ЭтоГруппа succeeds.</summary>
public class FolderProbeTests
{
    private static OneCException Runtime(string m) => new(m) { Layer = OneCLayer.Runtime };

    [Fact]
    public void ProbeOk_HasFolders() => Assert.True(CatalogSchemas.DecideFolders(() => { }, () => throw new Xunit.Sdk.XunitException("control not needed")));

    [Fact]
    public void ProbeFails_ControlOk_NoFolders()
        => Assert.False(CatalogSchemas.DecideFolders(() => throw Runtime("Поле не найдено ЭтоГруппа"), () => { }));

    [Fact]
    public void TransientFailure_Propagates_NothingCached()
        => Assert.Throws<OneCException>(() => CatalogSchemas.DecideFolders(
            () => throw Runtime("Конфликт блокировок при выполнении транзакции"),
            () => throw Runtime("Конфликт блокировок при выполнении транзакции")));
}

/// <summary>D6: the «Внешнее соединение» scan (pure part).</summary>
public class ExternalConnectionScanTests
{
    [Theory]
    [InlineData("ОбщийМодуль.ПроведениеСервер.ОбработкаПроведения", "ПроведениеСервер")]
    [InlineData("CommonModule.Docs.OnPost", "Docs")]
    [InlineData("Docs.OnPost", "Docs")]
    [InlineData("", null)]
    public void HandlerModuleName(string handler, string? module) => Assert.Equal(module, ExternalConnectionScan.HandlerModule(handler));

    [Fact]
    public void ServerCallWithoutExternalConnection_NeedsFix()
    {
        var modules = new Dictionary<string, (bool, bool)>
        {
            ["ПривилегированныйМодульВызовСервера"] = (true, false),   // KAN 2026-07-16
            ["ПроведениеСервер"] = (false, true),
            ["НеПодписка"] = (true, false)                            // no subscription uses it: not reported
        };
        var r = ExternalConnectionScan.Evaluate(modules, new[]
        {
            ("ПроведениеРеализации", "ОбщийМодуль.ПривилегированныйМодульВызовСервера.ПроведениеРеализацииПакетДокументов"),
            ("ПередЗаписью", "ОбщийМодуль.ПроведениеСервер.ПередЗаписью"),
            ("Сломанная", "ОбщийМодуль.НетТакого.Метод")
        }, 3);
        Assert.Equal("needs_fix", r.Status);
        var m = Assert.Single(r.Modules);
        Assert.Equal("ПривилегированныйМодульВызовСервера", m.Name);
        Assert.Equal(new[] { "ПроведениеРеализации" }, m.Subscriptions);
        Assert.Equal(3, r.SubscriptionCount);
        Assert.Equal(2, r.HandlerModules);
        Assert.Single(r.UnknownHandlers);
        Assert.NotNull(r.Fix);
        Assert.NotNull(IpcJson.ToNode(r));                                       // JSON-able for the op
    }

    [Fact]
    public void AllFlagsRight_IsOk()
    {
        var r = ExternalConnectionScan.Evaluate(new Dictionary<string, (bool, bool)> { ["М"] = (true, true) },
                                                new[] { ("П", "ОбщийМодуль.М.Х") }, 1);
        Assert.Equal("ok", r.Status);
        Assert.Empty(r.Modules);
        Assert.Null(r.Fix);
    }
}

/// <summary>W4: a catalog Записать refusal is explained like a posting refusal.</summary>
public class CatalogWriteRefusalTests
{
    [Fact]
    public void MutableValueOnCatalogWrite_IsExplained()
    {
        var e = new OneCException("Ошибка при вызове метода контекста (Записать): Недопустимое значение. Передача изменяемого значения с клиента на сервер")
        { Layer = OneCLayer.Runtime };
        var failed = DocumentWriter.ItemRefusal(e, "Номенклатура", "", new List<WriteDiagnostic>());
        Assert.Equal("Справочник.Номенклатура", failed.Document);
        Assert.Contains(failed.Diagnostics, d => d.Code == "catalog_write_blocked_by_configuration" && d.Message!.Contains("Внешнее соединение"));
        Assert.Contains(failed.Diagnostics, d => d.Code == "catalog_write_failed");
    }

    [Fact]
    public void OtherCatalogRefusal_KeepsOneCsText()
    {
        var e = new OneCException("Не заполнено поле Наименование") { Layer = OneCLayer.Runtime };
        var failed = DocumentWriter.ItemRefusal(e, "Номенклатура", "Поле «Наименование» не заполнено", new List<WriteDiagnostic>());
        Assert.DoesNotContain(failed.Diagnostics, d => d.Code.EndsWith("blocked_by_configuration"));
        Assert.Contains("[1С] Поле «Наименование» не заполнено", failed.Message);
    }

    [Fact]
    public void DocumentPostingBlocker_Unchanged()
        => Assert.Equal("posting_blocked_by_configuration", DocumentWriter.KnownBlocker("mutable value")!.Code);
}
