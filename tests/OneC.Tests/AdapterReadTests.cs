using System.Text.Json.Nodes;
using OneC.Host;
using OneC.Ipc;
using OneC.Supervisor;
using Xunit;

namespace OneC.Tests;

/// <summary>The cloud's adapter_read QUERY on a native base: reply shape and the select-only guard.</summary>
public class AdapterReadTests
{
    [Theory]
    [InlineData("ВЫБРАТЬ 1", true)]
    [InlineData("  выбрать Т.Ссылка ИЗ Справочник.Х КАК Т", true)]
    [InlineData("select 1", true)]
    [InlineData("// note\n// more\nВЫБРАТЬ 1", true)]
    [InlineData("ВЫБРАТЬРАЗЛИЧНЫЕ 1", false)]
    [InlineData("УНИЧТОЖИТЬ Т", false)]
    [InlineData("// only a comment", false)]
    [InlineData("", false)]
    public void Only_a_select_is_run(string text, bool ok) => Assert.Equal(ok, QueryService.IsSelect(text));

    [Theory]
    [InlineData("302345678", true)]
    [InlineData(" 30234567812345 ", true)]
    [InlineData("30234567", false)]
    [InlineData("3023456789", false)]
    [InlineData("30234567\" ИЛИ 1=1", false)]
    [InlineData("３０２３４５６７８", false)]   // full-width digits are not ASCII digits
    public void Only_a_9_or_14_digit_inn_reaches_the_regulated_vat_query(string inn, bool ok)
    {
        if (ok) Assert.Equal(inn.Trim(), VatRegulated.CheckInn(inn));
        else Assert.Throws<ArgumentException>(() => VatRegulated.CheckInn(inn));
    }

    [Fact]
    public void The_regulated_vat_query_is_the_old_adapters_for_the_months_last_day()
    {
        var q = VatRegulated.QueryText("302345678", 2024, 2);
        Assert.Contains("Организация.ИНН = \"302345678\"", q);
        Assert.Contains("ДатаОкончания МЕЖДУ ДАТАВРЕМЯ(2024,2,29,0,0,0) И ДАТАВРЕМЯ(2024,2,29,23,59,59)", q);
        Assert.Contains("НаименованиеОтчета = \"Расчет НДС\" И ИсточникОтчета = \"РегламентированныйОтчетНДС\"", q);
        Assert.Throws<ArgumentException>(() => VatRegulated.QueryText("302345678", 2024, 13));
    }

    [Fact]
    public void A_regulated_vat_number_is_written_as_the_old_adapter_wrote_it()
    {
        // KAN clone, April 2026, appendix 7 row 113: COM gave the double one ulp below …233.73; oscript wrote «.73».
        double fromCom = BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(1768272233.73) - 1);
        Assert.NotEqual(1768272233.73, fromCom);
        Assert.Equal("1768272233.73", IpcJson.ToNode(LegacyValue.OscriptNumber(fromCom))!.ToJsonString());
        Assert.Equal(212192668.05m, LegacyValue.OscriptNumber(212192668.05));
        Assert.Equal("x", LegacyValue.OscriptNumber("x"));
        Assert.Null(LegacyValue.OscriptNumber(null));
        Assert.Equal(7L, LegacyValue.OscriptNumber(7L));
    }

    [Fact]
    public void Sync_verify_compares_numbers_at_the_digits_a_1C_number_has()
    {
        // C1: the verify printed 1C's double `1777641415.6499999` against the stored `.65` as a content difference.
        Assert.Equal(SyncVerify.Norm(JsonValue.Create(1777641415.65m)), SyncVerify.Norm(JsonNode.Parse("1777641415.6499999")));
        Assert.Equal(SyncVerify.Norm(JsonNode.Parse("1532.20")), SyncVerify.Norm(JsonNode.Parse("1532.2")));
        Assert.NotEqual(SyncVerify.Norm(JsonNode.Parse("1777641415.64")), SyncVerify.Norm(JsonNode.Parse("1777641415.65")));
    }

    [Fact]
    public void A_regulated_vat_answer_is_the_old_report_vat_reply()
    {
        var data = new JsonObject { ["found"] = false, ["error"] = "regulated_vat_report_not_found" };
        var ok = CommandRunner.VatRegulatedReply(IpcResponse.Success(1, new JsonObject { ["data"] = data }, 5));
        Assert.Equal(200, (int)ok["status"]!);
        Assert.True((bool)ok["body"]!["success"]!);
        Assert.Equal("regulated_vat_report_not_found", (string)ok["body"]!["data"]!["error"]!);
        var bad = CommandRunner.VatRegulatedReply(IpcResponse.Failure(1, IpcError.Of(Layers.Validation, "org_inn must be a 9- or 14-digit number"), 1));
        Assert.True((bool)bad["ok"]!);
        Assert.Equal(400, (int)bad["status"]!);
        Assert.False((bool)bad["body"]!["success"]!);
    }

    [Fact]
    public void A_query_1C_refused_is_answered_and_a_lost_one_retried()
    {
        // Bench 2026-12-18: «Field not found» on the canary came back Runtime + retryable and the read was retried to death.
        var refused = new IpcError { Layer = Layers.Runtime, Message = "{(1, 5374)}: Field not found \"AibaFailCheck\"", Retryable = true };
        Assert.True(CommandRunner.Retryable(refused), "a write keeps its own rule");
        Assert.False(CommandRunner.ReadRetryable(refused));
        Assert.True(CommandRunner.ReadRetryable(new IpcError { Layer = Layers.Transport, Message = "pipe" }));
        Assert.True(CommandRunner.ReadRetryable(new IpcError { Layer = Layers.Busy, Message = "busy" }));
        Assert.True(CommandRunner.ReadRetryable(new IpcError { Layer = Layers.Runtime, Message = "host died", HostFatal = true }));
    }

    [Fact]
    public void Rows_come_back_in_the_old_adapter_shape()
    {
        var rows = new JsonArray(new JsonObject { ["m"] = "AIBA_SENTINEL", ["Счет"] = "20208000105290030001" });
        var r = CommandRunner.AdapterReadReply(IpcResponse.Success(1, new JsonObject { ["rows"] = rows }, 5));
        Assert.True((bool)r["ok"]!);
        Assert.Equal(200, (int)r["status"]!);
        Assert.True((bool)r["body"]!["success"]!);
        Assert.Equal("20208000105290030001", (string?)r["body"]!["data"]![0]!["Счет"]);
    }

    [Fact]
    public void A_failed_query_is_an_error_never_an_empty_success()
    {
        var r = CommandRunner.AdapterReadReply(IpcResponse.Failure(1, IpcError.Of(Layers.Runtime, "Поле не найдено"), 5));
        Assert.True((bool)r["ok"]!);
        Assert.False((bool)r["body"]!["success"]!);
        Assert.Equal("Поле не найдено", (string?)r["body"]!["error"]);
        Assert.Null(r["body"]!["data"]);
    }

    [Fact]
    public void A_refused_request_did_not_run()
    {
        var r = CommandRunner.AdapterReadReply(IpcResponse.Failure(1, IpcError.Of(Layers.Validation, "'query' must start with ВЫБРАТЬ or SELECT"), 1));
        Assert.False((bool)r["ok"]!);
        Assert.Equal("validation", (string?)r["error_code"]);
    }

    [Fact]
    public void An_answer_too_big_for_the_result_route_is_refused()
    {
        var rows = new JsonArray();
        var cell = new string('x', 1024);
        for (int i = 0; i < 8 * 1024; i++) rows.Add(new JsonObject { ["v"] = cell });
        var r = CommandRunner.AdapterReadReply(IpcResponse.Success(1, new JsonObject { ["rows"] = rows }, 5));
        Assert.False((bool)r["ok"]!);
        Assert.Equal("too_large", (string?)r["error_code"]);
    }

    [Fact]
    public void Core_catalog_rows_ride_the_metadata_snapshot_and_reconcile_by_catalog()
    {
        var rows = new List<JsonObject>
        {
            new() { ["id"] = "c-860", ["code"] = "860", ["name"] = "сум.", ["catalogName"] = "Валюты" },
            new() { ["id"] = "c-860", ["code"] = "860", ["name"] = "сум.", ["catalogName"] = "Валюты" },
            new() { ["code"] = "x", ["catalogName"] = "Валюты" }
        };
        var tables = CommandRunner.MetadataRows(new JsonObject(), [], DateTimeOffset.UnixEpoch, "b", rows);
        var core = tables.Single(t => t.Table == "Meta1C_Write_CatalogCore").Rows;
        Assert.Equal("catalog:Валюты:c-860", Assert.Single(core).Key);
        var read = CommandRunner.ReadNamespaces(new JsonObject(), [], ["Валюты"]);
        Assert.True(CommandRunner.InReadScope("catalog:Валюты:gone", read));
        Assert.False(CommandRunner.InReadScope("catalog:Склады:kept", read));
    }

    [Fact]
    public void The_build_announces_adapter_read() =>
        Assert.Contains(CommandRunner.AdapterReadCapability, CommandRunner.Capabilities);

    // ---------------- GET (NATIVE-GET-PARITY.md) ----------------

    private static JsonObject Get(string path, params (string K, string V)[] ps) => new()
    {
        ["method"] = "GET", ["path"] = path,
        ["params"] = new JsonArray(ps.Select(p => (JsonNode)new JsonArray(p.K, p.V)).ToArray())
    };

    [Fact]
    public void A_catalog_list_maps_onto_the_catalog_read_with_the_old_routers_params()
    {
        var g = CommandRunner.ParseAdapterGet(Get("catalogs/ДоговорыКонтрагентов",
            ("_ownerInn", "301234567"), ("fields", "Номер,Дата"), ("limit", "1000"), ("syncOrder", "asc"), ("t", "x")));
        Assert.Equal(("catalogs", "ДоговорыКонтрагентов", Ops.Catalog), (g.Route, g.Name, g.Op));
        var a = g.Args!;
        Assert.Equal("ДоговорыКонтрагентов", (string?)a["catalog"]);
        Assert.Equal(1000, (int)a["limit"]!);
        Assert.Equal(0, (int)a["offset"]!);
        Assert.Equal(new[] { "Номер", "Дата" }, a["fields"]!.AsArray().Select(n => (string)n!));
        // Service words (and, as the old СтрНайти did, their substrings) are not filters.
        var filter = Assert.Single(a["filters"]!.AsObject());
        Assert.Equal(("_ownerInn", "301234567"), (filter.Key, (string?)filter.Value));
        Assert.False((bool)a["skipTotal"]!);
        Assert.Null(a["tabular"]);
    }

    [Fact]
    public void Catalog_fields_dash_is_every_attribute_without_tabular_and_keyset_passes_after()
    {
        var a = CommandRunner.ParseAdapterGet(Get("/catalogs/Контрагенты", ("limit", "500"), ("after", LegacyValue.EmptyGuid),
                                                  ("fields", "-"), ("skipTotal", "true"))).Args!;
        Assert.Null(a["fields"]);
        Assert.False((bool)a["tabular"]!);
        Assert.Equal(LegacyValue.EmptyGuid, (string?)a["after"]);
        Assert.True((bool)a["skipTotal"]!);
        Assert.Null(a["filters"]);
    }

    [Fact]
    public void The_canary_key_becomes_a_filter_and_its_1C_failure_a_500()
    {
        var g = CommandRunner.ParseAdapterGet(Get("catalogs/ДоговорыКонтрагентов", ("AibaFailCheck", "1"), ("limit", "1")));
        Assert.Equal("1", (string?)g.Args!["filters"]!["AibaFailCheck"]);
        var r = CommandRunner.AdapterGetReply(g, IpcResponse.Failure(1, IpcError.Of(Layers.Runtime, "Поле не найдено \"AibaFailCheck\""), 5));
        Assert.True((bool)r["ok"]!);
        Assert.Equal(500, (int)r["status"]!);
        Assert.False((bool)r["body"]!["success"]!);
        Assert.Contains("AibaFailCheck", (string)r["body"]!["error"]!);
    }

    [Fact]
    public void An_unknown_catalog_is_a_404_CATALOG_NOT_FOUND()
    {
        var g = CommandRunner.ParseAdapterGet(Get("catalogs/НетТакого", ("limit", "1"), ("after", LegacyValue.EmptyGuid)));
        var miss = IpcError.Of(Layers.Host, "catalog 'НетТакого' not found", kind: ErrorKinds.NotFound) with { NotFoundScope = "metadata" };
        var r = CommandRunner.AdapterGetReply(g, IpcResponse.Failure(1, miss, 5));
        Assert.Equal(404, (int)r["status"]!);
        Assert.Equal("CATALOG_NOT_FOUND", (string?)r["body"]!["code"]);
        Assert.Equal("Справочник не найден: НетТакого", (string?)r["body"]!["error"]);
    }

    [Fact]
    public void A_catalog_list_answer_has_data_and_total_count()
    {
        var g = CommandRunner.ParseAdapterGet(Get("catalogs/Валюты"));
        var rows = new JsonArray(new JsonObject { ["id"] = "c-860", ["name"] = "сум." });
        var r = CommandRunner.AdapterGetReply(g, IpcResponse.Success(1, new JsonObject { ["rows"] = rows, ["totalCount"] = -1, ["sessionId"] = 3 }, 5));
        Assert.Equal(200, (int)r["status"]!);
        Assert.True((bool)r["body"]!["success"]!);
        Assert.Equal("c-860", (string?)r["body"]!["data"]![0]!["id"]);
        Assert.Equal(-1, (int)r["body"]!["total_count"]!);
        Assert.Null(r["body"]!["sessionId"]);
    }

    [Fact]
    public void A_single_element_is_read_without_sections_and_a_miss_is_data_error()
    {
        string id = Guid.NewGuid().ToString();
        var g = CommandRunner.ParseAdapterGet(Get($"catalogs/Номенклатура/{id}", ("refs", "objects")));
        Assert.Equal(("catalog", Ops.Catalog), (g.Route, g.Op));
        Assert.Equal(id, (string?)g.Args!["id"]);
        Assert.False((bool)g.Args["tabular"]!);

        var gone = IpcError.Of(Layers.Host, "not found", kind: ErrorKinds.NotFound) with { NotFoundScope = "object" };
        var r = CommandRunner.AdapterGetReply(g, IpcResponse.Failure(1, gone, 5));
        Assert.Equal(200, (int)r["status"]!);
        Assert.True((bool)r["body"]!["success"]!);
        Assert.Equal(CommandRunner.ElementNotFound, (string?)r["body"]!["data"]!["error"]);

        var row = CommandRunner.AdapterGetReply(g, IpcResponse.Success(1, new JsonObject { ["row"] = new JsonObject { ["id"] = id, ["isFolder"] = false } }, 5));
        Assert.Equal(id, (string?)row["body"]!["data"]!["id"]);

        // Not a GUID: the old route found nothing — answered without 1C.
        var bad = CommandRunner.ParseAdapterGet(Get("documents/РеализацияТоваровУслуг/not-a-guid"));
        Assert.Null(bad.Op);
        Assert.Equal(CommandRunner.ElementNotFound, (string?)bad.Reply!["body"]!["data"]!["error"]);
    }

    [Fact]
    public void A_single_document_of_an_unknown_type_says_so_in_data()
    {
        var g = CommandRunner.ParseAdapterGet(Get($"documents/НетТакого/{Guid.NewGuid()}", ("tabular", "false")));
        Assert.Equal(("document", Ops.Document), (g.Route, g.Op));
        Assert.Null(g.Args!["tabular"]);                                         // the single route reads every section
        var miss = IpcError.Of(Layers.Host, "x", kind: ErrorKinds.NotFound) with { NotFoundScope = "metadata" };
        var r = CommandRunner.AdapterGetReply(g, IpcResponse.Failure(1, miss, 5));
        Assert.Equal("Документ не найден: НетТакого", (string?)r["body"]!["data"]!["error"]);
    }

    [Fact]
    public void A_document_list_maps_window_refs_filters_and_skips_the_count_when_filtered()
    {
        string org = """{"ref":"5bb8f0a2-0000-0000-0000-000000000001","type":"CatalogRef.Организации"}""";
        var g = CommandRunner.ParseAdapterGet(Get("documents/ЗаказПокупателя",
            ("refs", "objects"), ("limit", "200"), ("offset", "200"), ("skipTotal", "1"), ("from", "2026-01-01T00:00:00"),
            ("to", "not a date"), ("posted", "true"), ("Организация", org), ("syncOrder", "ASC"), ("tabular", "0"), ("fields", "-")));
        Assert.Equal(("documents", Ops.Document), (g.Route, g.Op));
        var a = g.Args!;
        Assert.Equal("objects", (string?)a["refs"]);
        Assert.Equal(200, (int)a["offset"]!);
        Assert.Equal("2026-01-01T00:00:00", (string?)a["from"]);
        Assert.Null(a["to"]);                                                    // unreadable: ignored, as before
        Assert.Equal("asc", (string?)a["order"]);
        Assert.False((bool)a["tabular"]!);
        Assert.Null(a["fields"]);                                                // fields=- read every attribute
        Assert.Equal(org, (string?)a["filters"]!["Организация"]);
        Assert.Equal("true", (string?)a["filters"]!["posted"]);
        Assert.True((bool)a["skipTotal"]!);

        var plain = CommandRunner.ParseAdapterGet(Get("documents/ПоступлениеТоваровУслуг", ("from", "2026-01-01"))).Args!;
        Assert.False((bool)plain["skipTotal"]!);                                 // unfiltered: counted
        Assert.True((bool)plain["tabular"]!);
        Assert.Equal("desc", (string?)plain["order"]);
        Assert.Null(plain["refs"]);
    }

    [Fact]
    public void A_document_list_answer_carries_the_date_cursor_and_an_unknown_type_lists_nothing()
    {
        var g = CommandRunner.ParseAdapterGet(Get("documents/РеализацияТоваровУслуг"));
        var r = CommandRunner.AdapterGetReply(g, IpcResponse.Success(1, new JsonObject
        {
            ["rows"] = new JsonArray(new JsonObject { ["id"] = "d1" }), ["totalCount"] = 7,
            ["nextCursorDate"] = "2026-01-02T00:00:00", ["nextCursorSkip"] = 1
        }, 5));
        Assert.Equal(7, (int)r["body"]!["total_count"]!);
        Assert.Equal("2026-01-02T00:00:00", (string?)r["body"]!["next_cursor_date"]);
        Assert.Equal(1, (int)r["body"]!["next_cursor_skip"]!);

        var miss = IpcError.Of(Layers.Host, "x", kind: ErrorKinds.NotFound) with { NotFoundScope = "metadata" };
        var none = CommandRunner.AdapterGetReply(g, IpcResponse.Failure(1, miss, 5));
        Assert.Equal(200, (int)none["status"]!);
        Assert.Empty(none["body"]!["data"]!.AsArray());
        Assert.Equal(0, (int)none["body"]!["total_count"]!);
    }

    [Theory]
    [InlineData("schema/documents/ПоступлениеТоваровУслуг", "document", "ПоступлениеТоваровУслуг")]
    [InlineData("schema/catalogs/Контрагенты", "catalog", "Контрагенты")]
    [InlineData("enums/СтавкиНДС", "enum", "СтавкиНДС")]
    public void Schema_and_enum_routes_read_the_adapter_schema(string path, string kind, string name)
    {
        var g = CommandRunner.ParseAdapterGet(Get(path));
        Assert.Equal(("schema", Ops.AdapterSchema), (g.Route, g.Op));
        Assert.Equal(kind, (string?)g.Args!["kind"]);
        Assert.Equal(name, (string?)g.Args["name"]);
        var data = new JsonArray(new JsonObject { ["name"] = "НДС12", ["synonym"] = "12%" });
        var r = CommandRunner.AdapterGetReply(g, IpcResponse.Success(1, new JsonObject { ["data"] = data }, 5));
        Assert.Equal("12%", (string?)r["body"]!["data"]![0]!["synonym"]);
    }

    [Theory]
    [InlineData("metadata", "unsupported")]
    [InlineData("calcTypes/ОсновныеНачисления", "unsupported")]
    [InlineData("catalogs", "unsupported")]
    [InlineData("schema/registers/info/Курсы", "unsupported")]
    [InlineData("documents/Х/batch", "unsupported")]
    [InlineData("registers/info/Курсы", "validation")]
    [InlineData("catalogs/../documents", "validation")]
    [InlineData("catalogs/%2E%2E/x", "validation")]
    public void Other_get_shapes_are_refused_never_guessed(string path, string code)
    {
        var g = CommandRunner.ParseAdapterGet(Get(path));
        Assert.Null(g.Op);
        Assert.False((bool)g.Reply!["ok"]!);
        Assert.Equal(code, (string?)g.Reply["error_code"]);
    }

    [Fact]
    public void A_bad_number_is_a_500_like_the_old_router()
    {
        var g = CommandRunner.ParseAdapterGet(Get("catalogs/Валюты", ("limit", "abc")));
        Assert.Equal(500, (int)g.Reply!["status"]!);
        Assert.False((bool)g.Reply["body"]!["success"]!);
    }

    [Fact]
    public void A_get_answer_too_big_for_the_result_route_is_refused()
    {
        var g = CommandRunner.ParseAdapterGet(Get("catalogs/Номенклатура"));
        var rows = new JsonArray();
        var cell = new string('x', 1024);
        for (int i = 0; i < 8 * 1024; i++) rows.Add(new JsonObject { ["v"] = cell });
        var r = CommandRunner.AdapterGetReply(g, IpcResponse.Success(1, new JsonObject { ["rows"] = rows, ["totalCount"] = 1 }, 5));
        Assert.Equal("too_large", (string?)r["error_code"]);
    }

    // ---------------- the host pieces GET needs (pure) ----------------

    [Fact]
    public void Document_ref_and_enum_list_filters_become_typed_terms()
    {
        var schema = new DocumentSchema("ЗаказПокупателя", true, "Организация",
            new[] { AttributeShape.Primitive("Организация"), AttributeShape.Primitive("ВидОперации"), AttributeShape.Primitive("ДоговорКонтрагента") },
            Array.Empty<TabularShape>());
        var f = DocumentFilters.Parse(new Dictionary<string, object?>
        {
            ["Организация"] = """{"ref":"5BB8F0A2-0000-0000-0000-000000000001","type":"CatalogRef.Организации"}""",
            ["ВидОперации"] = """{"enum":"EnumRef.ВидыОперацийЗаказов","in":["Обычный",""]}""",
            ["ДоговорКонтрагента"] = """{"ref":"5bb8f0a2-0000-0000-0000-000000000002","type":"CatalogRef.ДоговорыКонтрагентов"}"""
        }, schema);
        Assert.Equal("Организация = &f0 И ВидОперации В (&f1) И ДоговорКонтрагента = &f2", f.Where);
        Assert.Equal(new RefFilter("Справочники", "Организации", "5BB8F0A2-0000-0000-0000-000000000001"), f.Terms[0].Value);
        var e = Assert.IsType<EnumFilter>(f.Terms[1].Value);
        Assert.Equal("ВидыОперацийЗаказов", e.Enum);
        Assert.Equal(new[] { "Обычный", "" }, e.Values);
        Assert.False(f.HasPostFilter);                                            // a reference, not the contract-number post-filter

        Assert.Throws<ArgumentException>(() => DocumentFilters.Parse(new Dictionary<string, object?>
            { ["Организация"] = """{"ref":"x","type":"CatalogRef.Организации"}""" }, schema));
        Assert.Throws<ArgumentException>(() => DocumentFilters.Parse(new Dictionary<string, object?>
            { ["Организация"] = """{"ref":"5bb8f0a2-0000-0000-0000-000000000001","type":"EnumRef.X"}""" }, schema));
        Assert.Throws<ArgumentException>(() => DocumentFilters.Parse(new Dictionary<string, object?>
            { ["ВидОперации"] = """{"enum":"X","in":"Обычный"}""" }, schema));
    }

    [Fact]
    public void Catalog_refs_filter_is_a_reference_list_of_the_catalog()
    {
        var terms = CatalogReadService.FilterTerms(new Dictionary<string, object?>
        {
            ["_refs"] = "5BB8F0A2-0000-0000-0000-000000000001, 09b0aa00-0000-0000-0000-000000000002,", ["ИНН"] = "1"
        }, "Контрагенты");
        Assert.Equal("Ссылка В (&f0)", terms[0].Term);
        var r = Assert.IsType<RefFilter>(terms[0].Value);
        Assert.Equal(("Справочники", "Контрагенты"), (r.Managers, r.Name));
        Assert.Equal(new[] { "5bb8f0a2-0000-0000-0000-000000000001", "09b0aa00-0000-0000-0000-000000000002" }, r.List);
        Assert.Equal("ИНН = &f1", terms[1].Term);
        Assert.Throws<ArgumentException>(() => CatalogReadService.FilterTerms(new Dictionary<string, object?> { ["_refs"] = "nope" }, "Контрагенты"));
    }

    [Theory]
    [InlineData("Справочник.Валюты", "CatalogRef.Валюты")]
    [InlineData("Документ.РеализацияТоваровУслуг", "DocumentRef.РеализацияТоваровУслуг")]
    [InlineData("ПланСчетов.Хозрасчетный", "ChartOfAccountsRef.Хозрасчетный")]
    [InlineData("Перечисление.СтавкиНДС", null)]
    [InlineData(null, null)]
    public void Ref_objects_take_a_single_types_xml_name_from_its_shape(string? full, string? xml) =>
        Assert.Equal(xml, LegacyValue.XmlRefType(full));

    [Fact]
    public void Schema_types_join_like_the_old_adapter()
    {
        Assert.Equal("variant", AdapterSchema.JoinTypes([]));
        Assert.Equal("CatalogRef.Контрагенты | string", AdapterSchema.JoinTypes(["CatalogRef.Контрагенты", "string"]));
    }
}
