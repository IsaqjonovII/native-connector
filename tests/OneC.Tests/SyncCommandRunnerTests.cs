using System.Text.Json.Nodes;
using OneC.Ipc;
using OneC.Supervisor;
using Xunit;

namespace OneC.Tests;

/// <summary>R9: which host operation a cloud command becomes, and which outcomes are reported vs left for a retry.</summary>
public sealed class SyncCommandRunnerTests
{
    [Theory]
    [InlineData("document.create", Ops.Create, "docType,body,post")]
    [InlineData("document.update", Ops.Update, "docType,ref,fields,post,autoUnpost,expected,expectedVersion")]
    [InlineData("document.post", Ops.Post, "docType,ref")]
    [InlineData("document.unpost", Ops.Unpost, "docType,ref")]
    [InlineData("document.markDeleted", Ops.MarkDeleted, "docType,ref")]
    [InlineData("catalog.create", Ops.CatalogCreate, "catalog,body")]
    [InlineData("catalog.update", Ops.CatalogUpdate, "catalog,ref,expected,set")]
    public void EveryNormalPrimitiveMapsToItsHostOperationAndOnlyItsArguments(string kind, string op, string keys)
    {
        var all = new JsonObject
        {
            ["docType"] = "D", ["catalog"] = "C", ["ref"] = "r", ["body"] = new JsonObject(), ["fields"] = new JsonObject(), ["post"] = true,
            ["autoUnpost"] = true, ["expected"] = new JsonObject(), ["expectedVersion"] = "AAA=", ["set"] = new JsonObject(),
            ["exchange"] = true, ["hard"] = true
        };
        var m = CommandRunner.Map(kind, all);
        Assert.NotNull(m);
        Assert.Equal(op, m.Value.Op);
        Assert.Equal(keys.Split(',').Order(), m.Value.Args.Select(kv => kv.Key).Order());   // never exchange, never hard
    }

    [Theory]
    [InlineData("document.delete")]
    [InlineData("catalog.delete")]
    [InlineData("procedure.call")]
    [InlineData("")]
    public void AnythingElseIsNotRun(string kind) => Assert.Null(CommandRunner.Map(kind, new JsonObject { ["docType"] = "D", ["ref"] = "r" }));

    [Fact]
    public void OnlyAnAnswerTheCallerCanActOnIsReported()
    {
        Assert.True(CommandRunner.Retryable(IpcError.Of(Layers.Transport, "pipe broke")));
        Assert.True(CommandRunner.Retryable(IpcError.Of(Layers.Timeout, "deadline")));
        Assert.True(CommandRunner.Retryable(IpcError.Of(Layers.Busy, "gate full")));
        Assert.True(CommandRunner.Retryable(IpcError.Of(Layers.Runtime, "lock conflict") with { Retryable = true }));
        Assert.True(CommandRunner.Retryable(IpcError.Of(Layers.Host, "host died") with { HostFatal = true }));
        Assert.False(CommandRunner.Retryable(IpcError.Of(Layers.Validation, "bad body")));
        Assert.False(CommandRunner.Retryable(IpcError.Of(Layers.Host, "not AIBA's", kind: ErrorKinds.Forbidden)));
        Assert.False(CommandRunner.Retryable(IpcError.Of(Layers.Runtime, "1C refused the posting")));
    }

    /// <summary>Write v2 D6: the generic reads become existing host reads, with the host's argument names.</summary>
    [Theory]
    [InlineData("document.get", Ops.Document, "document,id")]
    [InlineData("document.findByMarker", Ops.FindMarker, "docType,marker")]
    [InlineData("catalog.get", Ops.Catalog, "catalog,id")]
    [InlineData("catalog.list", Ops.Catalog, "after,catalog,limit")]
    [InlineData("chart", Ops.Chart, "chart")]
    [InlineData("tables", Ops.Tables, "")]
    [InlineData("test", Ops.Test, "")]
    public void TheGenericReadsMapToHostReads(string kind, string op, string keys)
    {
        var p = new JsonObject { ["docType"] = "D", ["catalog"] = "C", ["ref"] = "r", ["marker"] = "AIBA_BANK_7KQ2M3ABCD", ["name"] = "Хозрасчетный",
                                 ["limit"] = 10, ["after"] = "a", ["body"] = new JsonObject() };
        var m = CommandRunner.Map(kind, p);
        Assert.NotNull(m);
        Assert.Equal(op, m.Value.Op);
        Assert.Equal(keys.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(), m.Value.Args.Select(kv => kv.Key).Order());
    }

    [Fact]
    public void AV2ErrorSaysWhenTheWriteCertainlyDidNotStart()
    {
        Assert.False((bool?)CommandRunner.V2Error(IpcError.Of(Layers.Busy, "gate full"))!["started"]);
        // A timeout, a broken pipe, a dead host may have left the request inside 1C.
        Assert.True((bool?)CommandRunner.V2Error(IpcError.Of(Layers.Timeout, "deadline"))!["started"]);
        Assert.True((bool?)CommandRunner.V2Error(IpcError.Of(Layers.Transport, "pipe"))!["started"]);
        Assert.True((bool?)CommandRunner.V2Error(IpcError.Of(Layers.Host, "died") with { HostFatal = true })!["started"]);
        Assert.Null(CommandRunner.V2Error(IpcError.Of(Layers.Validation, "bad body"))!["started"]);     // a refusal: not a retry
        Assert.Equal("Transport", (string?)CommandRunner.V2Error(IpcError.Of(Layers.Transport, "pipe"))!["layer"]);
    }

    [Fact]
    public void AMetadataRefreshReconcilesOnlyWhatItRead()
    {
        var snap = JsonNode.Parse("""
            { "documents": [ { "name": "ПлатежноеПоручениеИсходящее" } ],
              "enums": [ { "enumName": "ВидыОперацийППИсходящее", "name": "Оплата" } ],
              "missing": [ "document:ОтчетОРозничныхПродажах", "enum:СтавкиНДС" ] }
            """)!.AsObject();
        var read = CommandRunner.ReadNamespaces(snap, new[] { "Хозрасчетный" });
        Assert.True(CommandRunner.InReadScope("manifest", read));
        Assert.True(CommandRunner.InReadScope("schema:ПлатежноеПоручениеИсходящее", read));
        Assert.True(CommandRunner.InReadScope("schema:ОтчетОРозничныхПродажах", read));         // asked for and gone from the base
        Assert.True(CommandRunner.InReadScope("enum:ВидыОперацийППИсходящее.Старое", read));
        Assert.True(CommandRunner.InReadScope("enum:СтавкиНДС.НДС12", read));
        Assert.True(CommandRunner.InReadScope("chart:Хозрасчетный:5110", read));
        Assert.False(CommandRunner.InReadScope("schema:РеализацияТоваровУслуг", read));        // not read this time: kept
        Assert.False(CommandRunner.InReadScope("enum:ВидыОперацийППИсходящееX.A", read));
        Assert.False(CommandRunner.InReadScope("chart:Налоговый:1", read));
        Assert.False(CommandRunner.InReadScope("5bb83281-5dff-11f0-bc58-00155de37007", read));  // the old Connector's rows
    }

    /// <summary>GPT A: a catalog's write schema rides the refresh as <c>schema:catalog:&lt;name&gt;</c>, with the
    /// configuration revision it was read at; one gone from the base is reconciled away, one not asked is kept.</summary>
    [Fact]
    public void ACatalogSchemaIsAMetadataRowOfItsOwnKey()
    {
        var snap = JsonNode.Parse("""
            { "configurationVersion": "1.3.17.05",
              "catalogs": [ { "name": "ДоговорыКонтрагентов", "synonym": "Договоры", "hasCode": true, "hasOwner": true,
                              "attributes": [ { "name": "Владелец", "dataType": "AnyRef" }, { "name": "ВалютаВзаиморасчетов", "dataType": "CatalogRef.Валюты" } ],
                              "tabularSections": [] } ],
              "missing": [ "catalog:Нет" ] }
            """)!.AsObject();
        var schemas = CommandRunner.MetadataRows(snap, [], DateTimeOffset.UnixEpoch, "kan").Single(t => t.Table == CommandRunner.SchemaTable).Rows;
        var row = Assert.Single(schemas).Value;
        Assert.Equal("schema:catalog:ДоговорыКонтрагентов", Assert.Single(schemas).Key);
        Assert.Equal("1.3.17.05", (string?)row["configurationVersion"]);
        Assert.True((bool)row["schema"]!["hasOwner"]!);
        Assert.Null(row["documentName"]);                                                        // never read as a document:
        Assert.Null(row["schema"]!["name"]);                                                     // readers fall back to schema.name
        Assert.Equal("CatalogRef.Валюты", (string?)row["schema"]!["attributes"]![1]!["dataType"]);
        var read = CommandRunner.ReadNamespaces(snap, []);
        Assert.True(CommandRunner.InReadScope("schema:catalog:ДоговорыКонтрагентов", read));
        Assert.True(CommandRunner.InReadScope("schema:catalog:Нет", read));                    // asked for and gone
        Assert.False(CommandRunner.InReadScope("schema:catalog:БанковскиеСчета", read));       // not asked: kept
    }

    [Theory]
    [InlineData("1.0.0", "1.1.0", true)]
    [InlineData("1.1.0", "1.1.0", false)]
    [InlineData("1.2.0-rc1", "1.1.0", false)]
    [InlineData("0.0.0", "", false)]
    public void AnOlderBuildIsToldToUpdate(string have, string min, bool older) => Assert.Equal(older, CommandRunner.Older(have, min));

    [Fact]
    public void TheCapabilitiesAreTheContractsAndOnlyThose()
        => Assert.Equal(new[] { "adapter.read.v1", "body.autofill", "body.createSpec", "body.createdRefs", "body.duplicateGuard", "body.duplicateGuard.rows", "body.fillFromBasis", "body.fillFromBasis.verify", "body.fitText", "body.resolvedRefs", "body.strict", "command.v2",
                                "document.validate", "metadata.catalogs", "metadata.refresh", "read.v1", "sync.pull.v1", "write.v2" },
                        CommandRunner.Capabilities.Order(StringComparer.Ordinal));

    [Fact]
    public void MetadataRowsHaveStableKeysAndTheReadersShapes()
    {
        var snap = JsonNode.Parse("""
            { "configurationVersion": "3.0.1", "configuration": "БухгалтерияДляУзбекистана",
              "documents": [ { "name": "ПлатежноеПоручениеИсходящее", "synonym": "ПП", "attributes": [ { "name": "ВидОперации", "dataType": "EnumRef.ВидыОперацийППИсходящее" } ],
                               "tabularSections": [ { "name": "Расшифровка", "columns": [ { "name": "Сумма", "dataType": "Number" } ] } ] } ],
              "enums": [ { "enumName": "ВидыОперацийППИсходящее", "name": "ОплатаПоставщику", "synonym": "Оплата", "order": 0 } ], "missing": [] }
            """)!.AsObject();
        var chart = new[] { new JsonObject { ["Код"] = "5110", ["chart"] = "Хозрасчетный" }, new JsonObject { ["Код"] = "5110", ["chart"] = "Хозрасчетный" } };
        var t = CommandRunner.MetadataRows(snap, chart, new DateTimeOffset(2026, 10, 14, 0, 0, 0, TimeSpan.Zero), "bilim").ToDictionary(x => x.Table, x => x.Rows);
        Assert.Equal("manifest", Assert.Single(t["Meta1C_Write_Manifest"]).Key);
        Assert.Equal("3.0.1", (string?)t["Meta1C_Write_Manifest"][0].Value["configurationVersion"]);
        var schema = Assert.Single(t["Meta1C_Write_Schema"]);
        Assert.Equal("schema:ПлатежноеПоручениеИсходящее", schema.Key);
        Assert.Equal("ПлатежноеПоручениеИсходящее", (string?)schema.Value["documentName"]);
        Assert.Equal("EnumRef.ВидыОперацийППИсходящее", (string?)schema.Value["schema"]!["attributes"]![0]!["dataType"]);
        Assert.Equal("Сумма", (string?)schema.Value["schema"]!["tabularSections"]![0]!["columns"]![0]!["name"]);
        Assert.Equal("enum:ВидыОперацийППИсходящее.ОплатаПоставщику", Assert.Single(t["Meta1C_Write_Enum"]).Key);
        Assert.Equal("chart:Хозрасчетный:5110", Assert.Single(t["Meta1C_Write_Chart"]).Key);      // a code seen twice is one row
    }

    [Fact]
    public void OnlyListedAibaHostsAreSyncedWith()
    {
        var hosts = NextBackend.AllowedHosts(new[] { " NEXT.aiba.uz ", "" });
        Assert.Equal(new[] { "dev-next.aiba.uz", "next.aiba.uz" }, hosts);
        Assert.True(NextBackend.Allowed(new Uri("https://dev-next.aiba.uz/"), NextBackend.AllowedHosts(null)));
        Assert.False(NextBackend.Allowed(new Uri("https://next.aiba.uz/"), NextBackend.AllowedHosts(null)));     // production needs the config
        Assert.False(NextBackend.Allowed(new Uri("http://dev-next.aiba.uz/"), hosts));                          // never plain http
        Assert.False(NextBackend.Allowed(new Uri("https://evil.example/"), hosts));
        Assert.True(NextBackend.Allowed(new Uri("http://127.0.0.1:18031/"), NextBackend.AllowedHosts(null)));    // a local AIBA Next stack
        Assert.False(NextBackend.Allowed(new Uri("http://192.168.0.102:18031/"), NextBackend.AllowedHosts(null))); // plain http off this machine
    }
}
