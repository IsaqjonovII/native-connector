using System.Diagnostics;
using OneC.Desktop.Services;
using Xunit;

namespace OneC.Tests;

public class DesktopCoreUnitTests
{
    [Theory]
    [InlineData("kontr", "Контрагенты")]
    [InlineData("КОНТР", "Контрагенты")]
    [InlineData("xozraschet", "Хозрасчетный")]
    [InlineData("hozraschyotniy", "Хозрасчетный")]
    [InlineData("realizaciya", "РеализацияТоваровУслуг")]
    [InlineData("realizatsiya tovarov", "РеализацияТоваровУслуг")]
    [InlineData("postuplenie na raschetniy", "ПоступлениеНаРасчетныйСчет")]
    [InlineData("nomenklatura", "Номенклатура")]
    [InlineData("schet faktura", "СчетФактураВыданный")]
    [InlineData("jurnal", "ЖурналОпераций")]
    [InlineData("zhurnal", "ЖурналОпераций")]
    [InlineData("yoqilgi", "Ёқилғи")]
    public void TranslitFindsCyrillicFromLatin(string query, string name) => Assert.True(Translit.Score(query, name) > 0);

    [Theory]
    [InlineData("kontr", "Номенклатура")]
    [InlineData("realizaciya uslug sklad", "РеализацияТоваровУслуг")]
    public void TranslitDoesNotMatchOtherNames(string query, string name) => Assert.Equal(0, Translit.Score(query, name));

    [Fact]
    public void TranslitRanksNameStartAboveSynonymContains()
    {
        int start = Translit.Score("bank", "БанковскиеСчета", "Счета в банках");
        int synonymOnly = Translit.Score("bank", "СчетаОрганизаций", "Счета в банках");
        Assert.True(start > synonymOnly && synonymOnly > 0, $"{start} vs {synonymOnly}");
    }

    [Fact]
    public void ConnectionStringRoundTripsQuotesAndCyrillic()
    {
        var b = new StoredBase
        {
            Kind = BaseKind.Server, Server = "WIN-11-2070", Ref = "KAN",
            User = "Эркин Ибрагимов"
        };
        string cs = b.ConnectionString("pa\"ss;word");
        var p = BaseStore.ParseConnectionString(cs);
        Assert.Equal("WIN-11-2070", p["srvr"]);
        Assert.Equal("KAN", p["ref"]);
        Assert.Equal("Эркин Ибрагимов", p["usr"]);
        Assert.Equal("pa\"ss;word", p["pwd"]);
    }

    [Fact]
    public void FileBaseConnectionString()
    {
        var b = new StoredBase { Kind = BaseKind.File, FilePath = @"D:\1C\bilim", User = "u" };
        var p = BaseStore.ParseConnectionString(b.ConnectionString(""));
        Assert.Equal(@"D:\1C\bilim", p["file"]);
        Assert.False(p.ContainsKey("srvr"));
    }

    [Fact]
    public void LauncherListGivesEachBaseItsKindFromTheConnectLine()
    {
        string file = Path.Combine(Path.GetTempPath(), "aiba-v8i-" + Guid.NewGuid().ToString("N") + ".v8i");
        try
        {
            // The 1C launcher writes UTF-8 with a BOM, CRLF, and folder groups without Connect.
            File.WriteAllText(file,
                "[бус бизнес]\r\nConnect=File=\"D:\\1C\\бус бизнес !\";\r\nID=1\r\nVersion=8.3\r\n" +
                "[Group]\r\nFolder=/\r\n" +
                "[KAN]\r\nConnect=Srvr=\"WIN-11-2070\";Ref=\"KAN\";\r\n" +
                "[IMKON-WEB]\r\nConnect=ws=\"http://127.0.0.1:9970/IMKON\";\r\n",
                new System.Text.UTF8Encoding(true));
            var list = LauncherBases.Read(file);
            Assert.Equal(new[] { "бус бизнес", "KAN", "IMKON-WEB" }, list.Select(b => b.Name));
            Assert.Equal((LauncherKind.File, @"D:\1C\бус бизнес !"), (list[0].Kind, list[0].FilePath));
            Assert.Equal((LauncherKind.Server, "WIN-11-2070", "KAN"), (list[1].Kind, list[1].Server, list[1].Ref));
            Assert.Equal((LauncherKind.Web, "http://127.0.0.1:9970/IMKON"), (list[2].Kind, list[2].Url));
            Assert.Empty(LauncherBases.Read(file + ".missing"));
            Assert.Equal(new[] { "1", "", "" }, list.Select(b => b.Id));                // ID= comes after Connect=
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void A1cWebPublicationGivesTheUserListBeforeALogin()
    {
        // GET /juicy/e1cib/users on 8.3.27, as served (UTF-8 BOM, CRLF, trailing newline).
        Assert.Equal(new[] { "Бухгалтер", "Главный бухгалтер Алишер", "ГлавныйБ" },
            OneCUsers.ParseUsers("\uFEFFБухгалтер\r\nГлавный бухгалтер Алишер\r\nГлавныйБ\r\n"));
        Assert.Empty(OneCUsers.ParseUsers(""));

        // inetpub\wwwroot\juicy\default.vrd as 1C's webinst wrote it.
        const string vrd = "\uFEFF<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<point xmlns=\"http://v8.1c.ru/8.2/virtual-resource-system\" " +
                           "base=\"/juicy\" ib=\"Srvr=win-11-2070:2541;Ref=juicy_garden;\">\r\n<ws pointEnableCommon=\"true\"/>\r\n</point>";
        var pub = OneCUsers.ParseVrd(vrd.TrimStart('\uFEFF'), "http://localhost")!;
        Assert.Equal(("http://localhost/juicy", "win-11-2070:2541", "juicy_garden"), (pub.Url, pub.Server, pub.Ref));
        Assert.Null(OneCUsers.ParseVrd("<point base=\"/f\" ib=\"File=&quot;D:\\1C\\f&quot;;\"/>", "http://localhost"));   // a file base

        var juicy = new LauncherBase("juicy_garden", LauncherKind.Server, "", "WIN-11-2070:2541", "JUICY_GARDEN", "");
        Assert.Equal(pub, OneCUsers.For(juicy, new[] { pub }));
        Assert.Null(OneCUsers.For(juicy with { Server = "win-11-2070" }, new[] { pub }));                            // port 1541 ≠ 2541
        Assert.Null(OneCUsers.For(juicy with { Ref = "kan" }, new[] { pub }));
        Assert.True(OneCUsers.SameCluster("localhost:2541", Environment.MachineName + ":2541"));
        Assert.True(OneCUsers.SameCluster("srv", "SRV:1541"));
    }

    [Fact]
    public void A1cLoginHistoryGivesTheUsersWithoutALogin()
    {
        // As 1C 8.3.27 wrote it for juicy_garden (UTF-8 BOM, CRLF).
        const string one = "﻿{1,0,\"\",\"\",0,1,\r\n{0,1,\r\n{\"Главный бухгалтер Алишер\"}\r\n},\"\",0,\r\n{}\r\n}";
        Assert.Equal(new[] { "Главный бухгалтер Алишер" }, LauncherBases.ParseLoginHistory(one));
        Assert.Equal(new[] { "Admin", "Кассир \"1\"" },
            LauncherBases.ParseLoginHistory("{1,0,\"\",\"\",0,1,{0,2,{\"Admin\",\"Кассир \"\"1\"\"\"}},\"\",0,{}}"));
        Assert.Empty(LauncherBases.ParseLoginHistory("{1,0,\"\",\"\",0,1,{0,0,{}},\"\",0,{}}"));
        Assert.Empty(LauncherBases.ParseLoginHistory("garbage"));

        string root = Path.Combine(Path.GetTempPath(), "aiba-1cv8-" + Guid.NewGuid().ToString("N"));
        try
        {
            var b = new LauncherBase("juicy_garden", LauncherKind.Server, "", "win-11-2070:2541", "juicy_garden", "", "992fad84");
            Directory.CreateDirectory(Path.Combine(root, "1C", "1cv8", b.Id));
            File.WriteAllText(Path.Combine(root, "1C", "1cv8", b.Id, "lognhist.reg"), one, new System.Text.UTF8Encoding(false));
            Assert.Equal(new[] { "Главный бухгалтер Алишер" }, LauncherBases.RecentUsers(b, root, root + "-none"));
            Assert.Empty(LauncherBases.RecentUsers(b with { Id = "" }, root, root));
            Assert.Empty(LauncherBases.RecentUsers(b with { Id = "..\\x" }, root, root));   // never a path out of 1cv8
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void PasswordsAreProtectedNotStoredInClear()
    {
        string enc = BaseStore.Protect("hunter2");
        Assert.DoesNotContain("hunter2", enc);
        Assert.Equal("hunter2", BaseStore.Unprotect(enc));
    }

    [Fact]
    public void StoreSavesSortedAndReloadsWithoutClearPasswords()
    {
        string dir = Path.Combine(Path.GetTempPath(), "aiba-store-" + Guid.NewGuid().ToString("N"));
        try
        {
            var s = new BaseStore(Path.Combine(dir, "bases.json"));
            s.Upsert(new StoredBase { Name = "zeta", Kind = BaseKind.File, FilePath = "D:\\z", PasswordProtected = BaseStore.Protect("secret-z") });
            s.Upsert(new StoredBase { Name = "alpha", Kind = BaseKind.File, FilePath = "D:\\a", PasswordProtected = BaseStore.Protect("secret-a") });

            string onDisk = File.ReadAllText(s.FilePath);
            Assert.DoesNotContain("secret-", onDisk);

            var again = new BaseStore(s.FilePath);
            Assert.Equal(new[] { "alpha", "zeta" }, again.Bases.Select(b => b.Name));
            Assert.Contains("secret-a", again.SupervisorPayload());     // decrypted only in memory

            again.Remove("alpha");
            Assert.Equal(new[] { "zeta" }, new BaseStore(s.FilePath).Bases.Select(b => b.Name));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void UndecryptablePasswordDoesNotBreakThePayload()
    {
        string dir = Path.Combine(Path.GetTempPath(), "aiba-store-" + Guid.NewGuid().ToString("N"));
        try
        {
            var s = new BaseStore(Path.Combine(dir, "bases.json"));
            s.Upsert(new StoredBase { Name = "copied", Kind = BaseKind.File, FilePath = "D:\\c",
                                      PasswordProtected = Convert.ToBase64String(new byte[64]) });
            Assert.Contains("\"copied\"", s.SupervisorPayload());        // no exception, empty password
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData("{(1, 165)}: Field not found \"ПолноеНаименование\" ВЫБРАТЬ ПЕРВЫЕ 100 Наименование КАК v0",
                "Field not found \"ПолноеНаименование\"")]
    [InlineData("Failed to post: \"Реализация товаров и услуг\"!", "Failed to post: \"Реализация товаров и услуг\"!")]
    [InlineData("{(1, 1)}: Expression expected \"SELECT\" <<?>>x SELECT y", "Expression expected \"SELECT\" <<?>>x")]
    public void QueryEchoIsTrimmedFromOneCErrors(string raw, string expected)
        => Assert.Equal(expected, EdgeException.WithoutQueryEcho(raw));
}

/// <summary>
/// The desktop app's engine path without the UI: launch OneC.Supervisor exactly as the app
/// does (bases over stdin, port 0), talk to the edge, stop, and prove nothing is left running.
/// </summary>
[Collection("onec-live")]
public class DesktopEngineLiveTests
{
    private readonly LiveFixture _f;
    public DesktopEngineLiveTests(LiveFixture f) => _f = f;

    [Fact]
    public async Task AppLaunchPathStartsTheEngineServesReadsAndCleansUp()
    {
        if (!_f.Available) return;
        string path = Environment.GetEnvironmentVariable("ONEC_TEST_BASES")!;
        string dir = Path.Combine(Path.GetTempPath(), "aiba-store-" + Guid.NewGuid().ToString("N"));
        using var sup = new SupervisorProcess();
        try
        {
            var store = new BaseStore(Path.Combine(dir, "bases.json"));
            Assert.Equal(_f.Bases.Count, store.ImportConnectionStrings(path));

            var sw = Stopwatch.StartNew();
            await sup.StartAsync(store.SupervisorPayload());
            Assert.True(sup.State == SupervisorState.Running, $"state {sup.State}: {sup.LastError}");
            Assert.True(sup.Port > 0);
            int supervisorPid = sup.Pid!.Value;

            var client = sup.Client!;
            var hosts = await client.Hosts();
            Assert.NotEmpty(hosts);

            string baseName = (_f.Server ?? _f.File!).Name;
            var r = await client.Read(baseName, "Справочник.Номенклатура", new[] { "Наименование" }, 5, "text");
            Assert.NotEmpty(r["rows"]!.AsArray());

            // Connection test = connect + metadata probe (old adapter parity, main.os:2048).
            var t = await client.Test(baseName);
            Assert.False(string.IsNullOrWhiteSpace(t["configuration"]?.GetValue<string>()));
            Assert.False(string.IsNullOrWhiteSpace(t["platformVersion"]?.GetValue<string>()));

            var err = await Assert.ThrowsAsync<EdgeException>(() =>
                client.Read(baseName, "Документ.НетТакогоДокумента", new[] { "Ссылка" }, 1, "text"));
            Assert.Equal("Runtime", err.Layer);
            Assert.StartsWith("1C reported an error: Table not found", err.Friendly);

            var activity = await client.Activity(10);
            Assert.True(activity.Count >= 2);

            var hostPids = hosts.Select(h => h!["pid"]!.GetValue<int>()).ToList();
            sup.Stop();
            Assert.Equal(SupervisorState.Stopped, sup.State);
            Thread.Sleep(1000);
            Assert.Throws<ArgumentException>(() => Process.GetProcessById(supervisorPid));
            foreach (var pid in hostPids) Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
