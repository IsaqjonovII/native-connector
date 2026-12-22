using System.Globalization;
using System.Text.Json.Nodes;
using OneC.EventLog;
using OneC.Host;
using OneC.Interop;
using OneC.Ipc;
using OneC.Sessions;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// D57 (<c>body.createSpec</c>): a card a write creates gets its folder and its typed attributes. A value with no
/// <c>type</c> takes the attribute's own single type from 1C's metadata; on any other attribute an object is refused,
/// never dropped. A Номенклатура with <c>allowCreate</c> reuses an exact-name card, which is then never reported as
/// created.
/// </summary>
public class CreateSpecTests
{
    private const string Unit = "CatalogRef.ЕдиницыИзмерения";
    private const string Vat = "EnumRef.СтавкиНДС";
    private const string Product = "CatalogRef.Номенклатура";

    [Theory]
    [InlineData("""{"name":"шт"}""", Unit, "Inferred", Unit)]              // typeless: the attribute's own type
    [InlineData("""{"name":"НДС12"}""", Vat, "Inferred", Vat)]
    [InlineData("\"шт\"", Unit, "Inferred", Unit)]                         // a string is the name
    [InlineData("\"НДС12\"", Vat, "Inferred", Vat)]                        // … or the enum value / synonym
    [InlineData("\"  \"", Unit, "Skip", null)]                             // blank: left empty
    [InlineData("""{"type":"CatalogRef.Номенклатура","code":"00000000046"}""", Product, "Typed", Product)]
    [InlineData("""{"type":"CatalogRef.Номенклатура","code":"1"}""", null, "Typed", Product)]   // composite: a typed value is fine
    [InlineData("""{"type":"CatalogRef.Номенклатура","name":"x"}""", Unit, "NotAccepted", Product)]
    [InlineData("""{"type":"Something.Else","name":"x"}""", Unit, "Unsupported", "Something.Else")]
    [InlineData("""{"name":"x"}""", null, "TypeMissing", null)]           // composite / primitive: refused
    [InlineData("\"text\"", null, "Scalar", null)]                         // primitives stay as they are
    [InlineData("true", null, "Scalar", null)]
    [InlineData("12.5", null, "Scalar", null)]
    [InlineData("5", Unit, "Invalid", null)]                               // a number is no unit
    [InlineData("false", Vat, "Invalid", null)]
    [InlineData("[1]", null, "Invalid", null)]
    public void EachValueIsTypedInferredOrRefusedNeverDropped(string json, string? single, string how, string? type) =>
        Assert.Equal((Enum.Parse<RefResolver.CreateSet>(how), type), RefResolver.CreateSetOf(JsonNode.Parse(json)!, single));

    [Theory]
    [InlineData("""{"type":"CatalogRef.Номенклатура","allowCreate":true,"Наименование":"x"}""", true)]
    [InlineData("""{"type":"CatalogRef.БанковскиеСчета","СоздатьЕслиНетоПусто":true}""", true)]
    [InlineData("""{"type":"CatalogRef.Номенклатура","СоздатьНовый":true,"Наименование":"x"}""", false)]
    [InlineData("""{"type":"CatalogRef.Номенклатура","СоздатьНовый":true,"allowCreate":true}""", false)]   // created for sure
    [InlineData("""{"type":"CatalogRef.Номенклатура","allowCreate":false,"Наименование":"x"}""", false)]  // creates nothing
    public void OnlyAnAllowCreateSpecMayReuse(string json, bool onMiss) =>
        Assert.Equal(onMiss, RefResolver.CreatesOnlyOnMiss(JsonNode.Parse(json)!.AsObject()));

    /// <summary>A spot whose card may have been reused (allowCreate) is marked: the read-back never reports it as created.</summary>
    [Fact]
    public void AnAllowCreateSpotIsConditional()
    {
        var body = DocumentWriteBody.Parse(JsonNode.Parse("""
            { "Date": "2026-12-03", "Комментарий": "AIBA_X_1: x",
              "Товары": [
                { "Номенклатура": { "type": "CatalogRef.Номенклатура", "allowCreate": true, "clientKey": "product-line-0", "Наименование": "P" } },
                { "Номенклатура": { "type": "CatalogRef.Номенклатура", "СоздатьНовый": true, "clientKey": "product-line-1", "Наименование": "Q" } } ] }
            """)!.AsObject(), "AIBA_");
        Assert.Equal(new[]
        {
            new RefSpot(Product, "product-line-0", "Номенклатура", "Товары", 0, "P", Conditional: true),
            new RefSpot(Product, "product-line-1", "Номенклатура", "Товары", 1, "Q"),
        }, CreatedRefSpots.Of(body));
    }

    [Fact]
    public void RefsAtCarriesConditional()
    {
        var spots = CreatedRefSpots.Parse(JsonNode.Parse("""[{"field":"Номенклатура","section":"Товары","row":0,"conditional":true},{"field":"Контрагент"}]"""));
        Assert.True(spots[0].Conditional);
        Assert.False(spots[1].Conditional);
        Assert.ThrowsAny<Exception>(() => CreatedRefSpots.Parse(JsonNode.Parse("""[{"field":"Контрагент","conditional":"yes"}]""")));
    }

    private const string G0 = "b3cae9a8-eeae-11f1-b4f2-b42e998ffa17";
    private const string G1 = "b3cae9a8-eeae-11f1-b4f2-b42e998ffa18";

    private static DocumentCreated Answer(CreatedRef[] created, ResolvedRef[] resolved, bool incomplete = false) =>
        new("ПоступлениеТоваровУслуг", null, G0, "К0000000001", new DateTime(2026, 12, 3), Posted: true, Created: true,
            Idempotent: false, Array.Empty<WriteDiagnostic>(), 1)
        { CreatedRefs = created, ResolvedRefs = resolved, CreatedRefsIncomplete = incomplete };

    /// <summary>D59: a reused card is in <c>resolvedRefs</c> as reused and nowhere in <c>createdRefs</c>.</summary>
    [Fact]
    public void AReusedCardIsResolvedAndNeverCreated()
    {
        var a = Operations.CreateAnswer(Answer(new[] { new CreatedRef(Product, "product-line-1", G1, "New") },
                                               new[] { new ResolvedRef(Product, "product-line-0", G0, ResolvedRef.Reused, "Old") }))!;
        Assert.Equal($$"""[{"clientKey":"product-line-0","type":"{{Product}}","ref":"{{G0}}","resolution":"reused","name":"Old"}]""",
                     a["resolvedRefs"]!.ToJsonString(IpcJson.Options));
        Assert.Equal($$"""[{"type":"{{Product}}","clientKey":"product-line-1","ref":"{{G1}}","name":"New"}]""",
                     a["createdRefs"]!.ToJsonString(IpcJson.Options));
    }

    /// <summary>D59: a write that only created reports no <c>resolvedRefs</c> at all (omitted, as an empty <c>createdRefs</c> is).</summary>
    [Fact]
    public void ACreatedCardIsOnlyInCreatedRefs()
    {
        var a = Operations.CreateAnswer(Answer(new[] { new CreatedRef(Product, "product-line-0", G1, "New") }, Array.Empty<ResolvedRef>()))!.AsObject();
        Assert.False(a.ContainsKey("resolvedRefs"));
        Assert.Equal(G1, a["createdRefs"]![0]!["ref"]!.GetValue<string>());
        var none = Operations.CreateAnswer(Answer(Array.Empty<CreatedRef>(), Array.Empty<ResolvedRef>()))!.AsObject();
        Assert.False(none.ContainsKey("resolvedRefs") || none.ContainsKey("createdRefs"));
    }

    /// <summary>D59: each identity attribute — classifier code, barcode, Услуга, unit — refuses on a real difference; an
    /// empty value on either side never conflicts.</summary>
    [Theory]
    // classifier code / barcode: text, trimmed, case-insensitive
    [InlineData("\"04811001001000000\"", "text:01011001001000000", "04811001001000000", "01011001001000000")]
    [InlineData("\"04811001001000000\"", "text:04811001001000000", null, null)]
    [InlineData("\" 04811001001000000 \"", "text:04811001001000000", null, null)]
    [InlineData("\"\"", "text:04811001001000000", null, null)]                       // the line gives none
    [InlineData("\"04811001001000000\"", "text:", null, null)]                       // the card has none
    [InlineData("\"04811001001000000\"", "none", null, null)]
    [InlineData("\"4780015870019\"", "text:4780015870020", "4780015870019", "4780015870020")]
    [InlineData("4780015870019", "text:4780015870019", null, null)]                 // a number is its text
    // Услуга: a boolean, compared as one
    [InlineData("true", "flag:false", "true", "false")]
    [InlineData("false", "flag:true", "false", "true")]
    [InlineData("false", "flag:false", null, null)]
    [InlineData("\"true\"", "flag:false", "true", "false")]
    [InlineData("\"maybe\"", "flag:false", null, null)]
    // the unit: by the line's id, else its code, else its name
    [InlineData("""{"type":"CatalogRef.КлассификаторЕдиницИзмерения","Код":"796","Наименование":"шт"}""", "ref", null, null)]
    [InlineData("""{"type":"CatalogRef.КлассификаторЕдиницИзмерения","Код":"166","Наименование":"кг"}""", "ref", "166", "шт (Код 796)")]
    [InlineData("""{"Код":"0796"}""", "ref", null, null)]                           // a numeric code is a number
    [InlineData("""{"name":"кг"}""", "ref", "кг", "шт")]
    [InlineData("""{"name":"ШТ"}""", "ref", null, null)]
    [InlineData("\"кг\"", "ref", "кг", "шт")]
    [InlineData("\"шт\"", "ref", null, null)]
    [InlineData("\"  \"", "ref", null, null)]
    [InlineData($$"""{"id":"{{G0}}"}""", "ref", null, null)]
    [InlineData($$"""{"id":"{{G1}}"}""", "ref", G1, $"шт ({G0})")]
    [InlineData("""{"type":"CatalogRef.КлассификаторЕдиницИзмерения"}""", "ref", null, null)]   // no key: nothing to compare
    [InlineData("""{"name":"кг"}""", "none", null, null)]                           // the card has no unit
    public void AnIdentityAttributeConflictsOnlyOnARealDifference(string asked, string card, string? line, string? cardShown)
    {
        var value = card switch
        {
            "none" => new CardValue(),
            "ref" => new CardValue(RefId: G0, RefName: "шт", RefCode: "796"),
            _ when card.StartsWith("flag:") => new CardValue(Flag: bool.Parse(card[5..])),
            _ => new CardValue(Text: card[5..])
        };
        (string, string)? expected = line is null ? null : (line, cardShown!);
        Assert.Equal(expected, RefResolver.IdentityConflict(JsonNode.Parse(asked)!, value));
    }

    [Fact]
    public void TheIdentityAttributesAreTheClassifierBarcodeServiceAndUnit()
    {
        foreach (var a in new[] { "КодИзКлассификатора", "Штрихкод", "Услуга", "БазоваяЕдиницаИзмерения", "ЕдиницаИзмерения" })
            Assert.Contains(a, RefResolver.IdentityAttributes);
        Assert.DoesNotContain("Артикул", RefResolver.IdentityAttributes);           // a SKU, not the item's identity
    }

    /// <summary>D59: the refusal is an ERROR (the write is refused, its transaction rolled back) naming the card, its
    /// code, the attribute and both values.</summary>
    [Fact]
    public void AMismatchRefusesWithTheCardTheAttributeAndBothValues()
    {
        var d = RefResolver.IdentityMismatch("Товары[0].Номенклатура.КодИзКлассификатора", "Справочник.Номенклатура", "Ручка синяя",
                                             "00-00001234", "КодИзКлассификатора", "01011001001000000", "04811001001000000");
        Assert.Equal("catalog_identity_mismatch", d.Code);
        Assert.Equal(WriteDiagnostic.Error, d.Level);
        Assert.Equal("Товары[0].Номенклатура.КодИзКлассификатора", d.Field);
        foreach (var part in new[] { "'Ручка синяя'", "(Код 00-00001234)", "КодИзКлассификатора is '01011001001000000'", "the line's is '04811001001000000'" })
            Assert.Contains(part, d.Message);
        Assert.DoesNotContain("(Код", RefResolver.IdentityMismatch("f", "Справочник.Номенклатура", "x", null, "Услуга", "false", "true").Message);
    }

    /// <summary>D59: a marker read-back reports a conditional spot's verified card as recovered — never created — and an
    /// unconditional one as created; an unverified card is neither.</summary>
    [Theory]
    [InlineData(true, "P", "P", null, "recovered")]
    [InlineData(false, "P", "P", "created", null)]
    [InlineData(true, "P", "Q", null, null)]                    // another card at that row
    [InlineData(false, "P", "Q", null, null)]
    public void ARecoveredSpotIsResolvedNeverCreated(bool conditional, string asked, string actual, string? created, string? resolution)
    {
        var spot = new RefSpot(Product, "product-line-0", "Номенклатура", "Товары", 0, asked, conditional);
        var (c, r) = CreatedRefSpots.Report(spot, Product, G0, actual);
        Assert.Equal(created is not null, c is not null);
        Assert.Equal(resolution, r?.Resolution);
        if (r is not null) Assert.Equal(new ResolvedRef(Product, "product-line-0", G0, ResolvedRef.Recovered, actual), r);
        if (c is not null) Assert.Equal(new CreatedRef(Product, "product-line-0", G0, actual), c);
    }

    /// <summary>D59: a settle probe's answer carries the recovered card in <c>resolvedRefs</c>, says the created list may
    /// be partial, and has no <c>createdRefs</c> for it.</summary>
    [Fact]
    public void ASettleAnswerCarriesRecoveredRefs()
    {
        var a = Operations.MarkerAnswer(Answer(Array.Empty<CreatedRef>(),
                                               new[] { new ResolvedRef(Product, "product-line-0", G0, ResolvedRef.Recovered, "P") }, incomplete: true), null)!.AsObject();
        Assert.False(a.ContainsKey("createdRefs"));
        Assert.True(a["createdRefsIncomplete"]!.GetValue<bool>());
        Assert.Equal("recovered", a["resolvedRefs"]![0]!["resolution"]!.GetValue<string>());
        Assert.Equal("product-line-0", a["resolvedRefs"]![0]!["clientKey"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Srvr=\"WIN-11-2070\";Ref=\"KAN\";Usr=\"u\";", true)]
    [InlineData("Srvr=\"WIN-11-2070\";Ref=\"signum\";", true)]
    [InlineData("Srvr=\"WIN-11-2070\";Ref=\"Kanstik\";", false)]
    [InlineData("Srvr=\"OTHER\";Ref=\"KAN\";", false)]
    [InlineData("File=\"D:\\1C\\KAN\";", false)]
    public void TheLiveTestWritesOnlyToTheProdClones(string cs, bool writable) =>
        Assert.Equal(writable, CreateSpecLiveTests.Writable(new OneCBase { Name = "b", ConnectionString = cs }));
}

/// <summary>
/// D57 live, ONLY on the prod clones on WIN-11-2070 (KAN, signum; writes allowed there) — never a file base. Every card is
/// made inside a 1C transaction that is rolled back, and named <c>AIBA_REWRITE_E2E_CS_…</c> in case one ever survives.
/// </summary>
[Collection("onec-live")]
public class CreateSpecLiveTests
{
    private static readonly string Run = "AIBA_REWRITE_E2E_CS_" + DateTime.Now.ToString("MMddHHmmss", CultureInfo.InvariantCulture);
    private static readonly FieldType ProductField = new(new[] { "CatalogRef.Номенклатура" }, false, 0, false, false, false, false);

    private readonly LiveFixture _f;
    private readonly Xunit.Abstractions.ITestOutputHelper _out;

    public CreateSpecLiveTests(LiveFixture f, Xunit.Abstractions.ITestOutputHelper output)
    {
        _f = f;
        _out = output;
    }

    internal static bool Writable(OneCBase b)
    {
        if (b.IsFile) return false;
        var cs = LogLocator.ConnectionString(b.ConnectionString);
        return cs.GetValueOrDefault("srvr") is { } s && s.Equals("WIN-11-2070", StringComparison.OrdinalIgnoreCase)
            && cs.GetValueOrDefault("ref") is { } r && (r.Equals("KAN", StringComparison.OrdinalIgnoreCase) || r.Equals("signum", StringComparison.OrdinalIgnoreCase));
    }

    private OneCBase? Base => _f.Available ? _f.Bases.FirstOrDefault(Writable) : null;

    [Fact]
    public void ACreatedCardGetsItsFolderAndTypedAttributes()
    {
        if (Base is not { } b) return;
        _f.Manager!.Use(b.Name, ctx =>
        {
            QueryKit.Release(Dispatch.Call(ctx.Connection, "НачатьТранзакцию", ctx.Error));
            try { _out.WriteLine($"{b.Name}: {CreateAndCheck(ctx)}"); }
            finally
            {
                if (Dispatch.Call(ctx.Connection, "ТранзакцияАктивна", ctx.Error) is true)
                    QueryKit.Release(Dispatch.Call(ctx.Connection, "ОтменитьТранзакцию", ctx.Error));
            }
            return 0;
        });
        Assert.Equal(0m, _f.Manager!.Use(b.Name, ctx =>
        {
            using var s = new ComScope();
            return Convert.ToDecimal(One(ctx, s, "ВЫБРАТЬ КОЛИЧЕСТВО(*) КАК v ИЗ Справочник.Номенклатура КАК Т ГДЕ Т.Наименование ПОДОБНО &p", ("p", Run + "%")));
        }));
    }

    /// <returns>What the check used in this base.</returns>
    private static string CreateAndCheck(SessionContext ctx)
    {
        using var scope = new ComScope();
        var md = scope.Track(Dispatch.Get(ctx.Connection, "Метаданные", ctx.Error), "Метаданные");
        var fields = WriteSchemas.Fields(ctx, scope, MetadataShapes.Find(ctx, scope, md, "Справочники", "Номенклатура", "catalog"));
        string unitAttr = new[] { "БазоваяЕдиницаИзмерения", "ЕдиницаИзмерения" }
            .First(a => fields.GetValueOrDefault(a)?.SingleRef?.StartsWith("CatalogRef.", StringComparison.Ordinal) == true);
        string unitCatalog = fields[unitAttr].SingleRef!["CatalogRef.".Length..];
        string vatEnum = fields["СтавкаНДС"].SingleRef!["EnumRef.".Length..];
        string text = fields.First(a => a.Value is { String: true, HasRefs: false, Number: false, Date: false, Boolean: false }).Key;

        // What this base holds: a folder with a code no other folder has, a unit with a name no other unit has, a VAT rate.
        string folder = Convert.ToString(One(ctx, scope,
            "ВЫБРАТЬ ПЕРВЫЕ 1 Т.Код КАК v ИЗ Справочник.Номенклатура КАК Т ГДЕ Т.ЭтоГруппа И НЕ Т.ПометкаУдаления " +
            "СГРУППИРОВАТЬ ПО Т.Код ИМЕЮЩИЕ КОЛИЧЕСТВО(Т.Ссылка) = 1 УПОРЯДОЧИТЬ ПО Т.Код"), CultureInfo.InvariantCulture)!.Trim();
        string unit = ((string)One(ctx, scope,
            $"ВЫБРАТЬ ПЕРВЫЕ 1 Т.Наименование КАК v ИЗ Справочник.{unitCatalog} КАК Т ГДЕ НЕ Т.ПометкаУдаления" +
            (CatalogSchemas.Get(ctx, unitCatalog).HasFolders ? " И НЕ Т.ЭтоГруппа" : "") +
            " СГРУППИРОВАТЬ ПО Т.Наименование ИМЕЮЩИЕ КОЛИЧЕСТВО(Т.Ссылка) = 1 УПОРЯДОЧИТЬ ПО Т.Наименование")!).Trim();
        var vats = scope.Track(Dispatch.Get(MetadataShapes.Find(ctx, scope, md, "Перечисления", vatEnum, "enum"), "ЗначенияПеречисления", ctx.Error), "ЗначенияПеречисления");
        var vatNames = Enumerable.Range(0, Dispatch.CallInt(vats, "Количество", ctx.Error))
            .Select(i => Dispatch.GetString(scope.Track(Dispatch.Call(vats, "Получить", ctx.Error, i), "ЗначениеПеречисления"), "Имя", ctx.Error)!).ToList();
        string vat = vatNames.Contains("НДС12") ? "НДС12" : vatNames[0];

        var diagnostics = new List<WriteDiagnostic>();
        var resolver = new RefResolver(ctx, scope, diagnostics) { PinnedIdsFinal = true };
        object? Resolve(string json) => resolver.Resolve("Номенклатура", ProductField, JsonNode.Parse(json)!, null);
        static string J(string s) => System.Text.Json.JsonSerializer.Serialize(s);

        // 1. Typed folder by code, typeless unit and VAT rate (objects).
        var a = Resolve($$"""
            { "СоздатьНовый": true, "clientKey": "product-line-0", "Наименование": {{J(Run + "_A")}},
              "Родитель": { "type": "CatalogRef.Номенклатура", "code": {{J(folder)}} },
              {{J(unitAttr)}}: { "name": {{J(unit)}} }, "СтавкаНДС": { "name": {{J(vat)}} } }
            """);
        Assert.True(a is not null, string.Join("; ", diagnostics.Select(d => $"{d.Code} {d.Field}: {d.Message}")));
        Check(ctx, scope, a!, folder, unitAttr, unit, vatEnum, vat);

        // 2. Typeless folder, plain-string unit and VAT rate; allowCreate with no such card yet: created.
        string bName = Run + "_B";
        string bSpec = $$"""
            { "allowCreate": true, "clientKey": "product-line-1", "Наименование": {{J(bName)}},
              "Родитель": { "code": {{J(folder)}} }, {{J(unitAttr)}}: {{J(unit)}}, "СтавкаНДС": {{J(vat)}} }
            """;
        var created = Resolve(bSpec);
        Assert.True(created is not null, string.Join("; ", diagnostics.Select(d => $"{d.Code} {d.Field}: {d.Message}")));
        Check(ctx, scope, created!, folder, unitAttr, unit, vatEnum, vat);
        Assert.Equal(new[] { Run + "_A", bName }, resolver.Created.Select(c => c.Name));

        // 3. The same allowCreate again (a second queued receipt for the same new item): the exact-name card is reused,
        //    and it is not a created card.
        var reused = Resolve(bSpec);
        Assert.NotNull(reused);
        string bGuid = OneCValue.RefGuid(created!, ctx)!;
        Assert.Equal(bGuid, OneCValue.RefGuid(reused!, ctx));
        Assert.Equal(2, resolver.Created.Count);
        // D59: reported as reused (its unit agreed with the card's), never as created.
        Assert.Equal(new[] { new ResolvedRef("CatalogRef.Номенклатура", "product-line-1", bGuid, ResolvedRef.Reused, bName) }, resolver.Resolved);

        // 3b. D59: the same name with a contradicting identity attribute is refused, not reused (and nothing is made).
        string? flag = fields.ContainsKey("Услуга") ? "Услуга" : null;
        if (flag is not null)
        {
            var mismatch = Resolve(bSpec.TrimEnd().TrimEnd('}') + $$""", "Услуга": true }""");
            Assert.Null(mismatch);
            Assert.Contains(diagnostics, d => d.Code == "catalog_identity_mismatch" && d.Field == "Номенклатура.Услуга");
            Assert.Single(resolver.Resolved);
            Assert.Equal(2, resolver.Created.Count);
        }

        // 4. A typeless object on a primitive attribute is refused, never dropped, and nothing is made.
        Assert.Null(Resolve($$"""{ "СоздатьНовый": true, "Наименование": {{J(Run + "_C")}}, {{J(text)}}: { "name": "x" } }"""));
        Assert.Contains(diagnostics, d => d.Code == "reference_type_missing" && d.Field == "Номенклатура." + text);
        Assert.Equal(2, resolver.Created.Count);

        // 5. A folder is found only among folders: an element's code is no parent.
        string element = Convert.ToString(One(ctx, scope,
            "ВЫБРАТЬ ПЕРВЫЕ 1 Т.Код КАК v ИЗ Справочник.Номенклатура КАК Т ГДЕ НЕ Т.ЭтоГруппа И НЕ Т.ПометкаУдаления И Т.Ссылка <> &a",
            ("a", created!)), CultureInfo.InvariantCulture)!.Trim();
        Assert.Null(Resolve($$"""{ "СоздатьНовый": true, "Наименование": {{J(Run + "_D")}}, "Родитель": { "code": {{J(element)}} } }"""));
        Assert.Contains(diagnostics, d => d.Code == "unresolved_reference" && d.Field == "Номенклатура.Родитель");
        Assert.Equal(2, resolver.Created.Count);
        return $"folder {folder}, {unitAttr} '{unit}', СтавкаНДС {vat}, refused on {text}, element {element}, identity on {flag ?? "(no Услуга)"}; " +
               $"created {string.Join(", ", resolver.Created.Select(c => c.Ref))}, reused {bGuid}";
    }

    private static void Check(SessionContext ctx, ComScope scope, object card, string folder, string unitAttr, string unit, string vatEnum, string vat)
    {
        var q = QueryKit.NewQuery(ctx, scope,
            $"ВЫБРАТЬ Т.Родитель.Код КАК pc, Т.Родитель.ЭтоГруппа КАК pg, Т.{unitAttr}.Наименование КАК un, " +
            $"ВЫБОР КОГДА Т.СтавкаНДС = ЗНАЧЕНИЕ(Перечисление.{vatEnum}.{vat}) ТОГДА ИСТИНА ИНАЧЕ ЛОЖЬ КОНЕЦ КАК vat " +
            "ИЗ Справочник.Номенклатура КАК Т ГДЕ Т.Ссылка = &r");
        QueryKit.SetParameter(ctx, q, "r", card);
        var cur = QueryKit.Execute(ctx, scope, q);
        Assert.True(cur.CallBool("Следующий", ctx.Error));
        Assert.Equal(folder, Convert.ToString(cur.Get("pc", ctx.Error), CultureInfo.InvariantCulture)!.Trim());
        Assert.True(Convert.ToBoolean(cur.Get("pg", ctx.Error)));
        Assert.Equal(unit, ((string)cur.Get("un", ctx.Error)!).Trim());
        Assert.True(Convert.ToBoolean(cur.Get("vat", ctx.Error)));
    }

    /// <summary>A settle read-back (read only): a conditional spot is never reported — the card there may be one the write
    /// reused — and the answer says it is partial; the same spot unconditional is reported.</summary>
    [Fact]
    public void AConditionalSpotIsNeverReportedAsCreated()
    {
        if (Base is not { } b) return;
        _f.Manager!.Use(b.Name, ctx =>
        {
            using var scope = new ComScope();
            var doc = One(ctx, scope,
                "ВЫБРАТЬ ПЕРВЫЕ 1 Т.Ссылка КАК v ИЗ Документ.ПоступлениеТоваровУслуг.Товары КАК Т " +
                "ГДЕ Т.НомерСтроки = 1 И Т.Номенклатура ССЫЛКА Справочник.Номенклатура И Т.Номенклатура <> ЗНАЧЕНИЕ(Справочник.Номенклатура.ПустаяСсылка)");
            string guid = OneCValue.RefGuid(scope.Track(doc!, "doc"), ctx)!;
            var conditional = CreatedRefSpots.Read(ctx, scope, "ПоступлениеТоваровУслуг", guid,
                new[] { new RefSpot("CatalogRef.Номенклатура", "product-line-0", "Номенклатура", "Товары", 0, null, Conditional: true) });
            Assert.Empty(conditional.Refs);
            Assert.False(conditional.Complete);
            var plain = CreatedRefSpots.Read(ctx, scope, "ПоступлениеТоваровУслуг", guid,
                new[] { new RefSpot("CatalogRef.Номенклатура", "product-line-0", "Номенклатура", "Товары", 0) });
            Assert.Single(plain.Refs);
            Assert.True(plain.Complete);
            Assert.Empty(plain.Resolved);
            // D59: the conditional spot's card comes back as recovered, the same card the plain read gives.
            var recovered = Assert.Single(conditional.Resolved);
            Assert.Equal((ResolvedRef.Recovered, plain.Refs[0].Ref, "product-line-0"), (recovered.Resolution, recovered.Ref, recovered.ClientKey));
            _out.WriteLine($"{b.Name}: ПоступлениеТоваровУслуг {guid} row 1: conditional → recovered {recovered.Ref} (partial), plain → {plain.Refs[0].Ref}");
            return 0;
        });
    }

    private static object? One(SessionContext ctx, ComScope scope, string text, params (string Name, object Value)[] args)
    {
        var q = QueryKit.NewQuery(ctx, scope, text);
        foreach (var (n, v) in args) QueryKit.SetParameter(ctx, q, n, v);
        var cur = QueryKit.Execute(ctx, scope, q);
        Assert.True(cur.CallBool("Следующий", ctx.Error), "no row: " + text);
        return cur.Get("v", ctx.Error);
    }
}
