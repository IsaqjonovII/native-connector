using System.Text.Json.Nodes;
using OneC.Host;
using OneC.Interop;
using OneC.Ipc;
using OneC.Sessions;
using Xunit;

namespace OneC.Tests;

/// <summary>The ВидОперации a trade document's rows call for: BP 3.0 names first, the 1.3 «…Комиссия» kind after.</summary>
public class OperationCandidatesTests
{
    [Theory]
    [InlineData("ПоступлениеТоваровУслуг", 2, 0, "Товары|ПокупкаКомиссия")]
    [InlineData("ПоступлениеТоваровУслуг", 0, 1, "Услуги|ПокупкаКомиссия")]
    [InlineData("ПоступлениеТоваровУслуг", 1, 1, "ПокупкаКомиссия")]
    [InlineData("РеализацияТоваровУслуг", 3, 0, "Товары|ПродажаКомиссия")]
    [InlineData("РеализацияТоваровУслуг", 1, 2, "ПродажаКомиссия")]
    [InlineData("ПоступлениеТоваровУслуг", 0, 0, "")]
    public void RowsPickTheKindInOrder(string doc, int goods, int services, string expected) =>
        Assert.Equal(expected, string.Join("|", DocumentWriter.OperationCandidates(doc, goods, services)));
}

/// <summary><c>_fitText</c>: only the named fields are cut, to the field's length, and the cut is said.</summary>
public class FitTextTests
{
    private static readonly FieldType Str10 = new(Array.Empty<string>(), true, 10, false, false, false, false);

    private static DocumentWriteBody Parse(string fit) =>
        DocumentWriteBody.Parse(JsonNode.Parse("""{ "Date": "2026-12-03", "Комментарий": "AIBA_X_1: x", "_fitText": """ + fit + " }")!.AsObject(), "AIBA_");

    [Fact]
    public void TheNamedFieldsAreRead() =>
        Assert.Equal(new[] { "НомерВходящегоДокумента" }, Parse("""["НомерВходящегоДокумента"]""").FitText);

    [Theory]
    [InlineData("[]")]
    [InlineData("\"НомерВходящегоДокумента\"")]
    [InlineData("[\"A\", \"A\"]")]
    [InlineData("[1]")]
    [InlineData("[\"Bad name\"]")]
    public void AnythingElseIsRefused(string fit) => Assert.Throws<WriteRejected>(() => Parse(fit));

    /// <summary>GPT order 6: never the marker's field, the number, or a header field the duplicate guard compares.</summary>
    [Theory]
    [InlineData("""["Комментарий"]""", null)]
    [InlineData("""["Номер"]""", null)]
    [InlineData("""["НомерВходящегоДокумента"]""", """{"any":[["Дата:day","?НомерВходящегоДокумента"]]}""")]
    [InlineData("""["НомерВходящегоДокумента"]""", """{"any":[["Дата:day|НомерВходящегоДокумента"]]}""")]
    public void AnIdentifyingFieldIsNeverCut(string fit, string? guard)
    {
        var json = """{ "Date": "2026-12-03", "Комментарий": "AIBA_X_1: x", "_fitText": """ + fit
                   + (guard is null ? "" : """, "_duplicateGuard": """ + guard) + " }";
        var e = Assert.Throws<WriteRejected>(() => DocumentWriteBody.Parse(JsonNode.Parse(json)!.AsObject(), "AIBA_"));
        Assert.Contains("identifies", e.Message);
    }

    [Fact]
    public void AFieldTheGuardDoesNotCompareMayBeCut() =>
        Assert.Equal(new[] { "НомерВходящегоДокумента" },
            DocumentWriteBody.Parse(JsonNode.Parse("""{ "Date": "2026-12-03", "Комментарий": "AIBA_X_1: x", "_fitText": ["НомерВходящегоДокумента"], "_duplicateGuard": {"any":[["Дата:day","СуммаДокумента"]]} }""")!.AsObject(), "AIBA_").FitText);

    [Fact]
    public void ANamedFieldIsCutAndSaid()
    {
        var d = new List<WriteDiagnostic>();
        Assert.Equal("S000000061", DocumentWriter.Convert("НомерВходящегоДокумента", Str10, JsonValue.Create("S00000006161")!, null, null!, d, fit: true));
        Assert.Contains(d, x => x.Code == "value_fitted" && x.Level == WriteDiagnostic.Info && x.Message!.Contains("S00000006161"));
    }

    [Fact]
    public void AnUnnamedFieldIsStillRefused()
    {
        var d = new List<WriteDiagnostic>();
        DocumentWriter.Convert("НомерВходящегоДокумента", Str10, JsonValue.Create("S00000006161")!, null, null!, d);
        Assert.Contains(d, x => x.Code == "value_too_long");
    }

    [Fact]
    public void AValueThatFitsIsKept()
    {
        var d = new List<WriteDiagnostic>();
        Assert.Equal("6282", DocumentWriter.Convert("НомерВходящегоДокумента", Str10, JsonValue.Create("6282")!, null, null!, d, fit: true));
        Assert.Empty(d);
    }
}

/// <summary>The create body parser (D38): the old keys, refused early when the old code would build a broken document.</summary>
public class DocumentWriteBodyTests
{
    private const string Prefix = "AIBA_";

    private static DocumentWriteBody Parse(string json) => DocumentWriteBody.Parse(JsonNode.Parse(json)!.AsObject(), Prefix);

    [Fact]
    public void OldKeysAreRead()
    {
        var b = Parse("""
            { "Date": "2026-09-24T10:30:00.000Z", "Номер": "A-1", "Комментарий": "AIBA_ODOO_7_ab12cd34: Bill 7",
              "_idempotencyMarker": "AIBA_ODOO_7_ab12cd34",
              "Контрагент": { "type": "CatalogRef.Контрагенты", "ИНН": "301234567" },
              "СуммаДокумента": 100.5, "Пусто": null,
              "tabularSections": { "Товары": [ { "LineNumber": 1, "Количество": 2 } ] },
              "Услуги": [ { "Сумма": 5 } ] }
            """);
        Assert.Equal(new DateTime(2026, 9, 24, 10, 30, 0), b.Date);
        Assert.Equal("A-1", b.Number);
        Assert.Equal("AIBA_ODOO_7_ab12cd34", b.IdempotencyMarker);
        Assert.Equal(new[] { "Контрагент", "СуммаДокумента" }, b.Header.Select(h => h.Key));   // null = not given
        Assert.Equal(new[] { "Товары", "Услуги" }, b.Tabular.Select(t => t.Key));
    }

    [Theory]
    [InlineData("2026-09-24", 2026, 9, 24, 0, 0)]
    [InlineData("2026-09-24T07:05:09", 2026, 9, 24, 7, 5)]
    [InlineData("2026-09-24 07:05:09", 2026, 9, 24, 7, 5)]
    [InlineData("2026-09-24T07:05:09.123+05:00", 2026, 9, 24, 7, 5)]
    public void DatesByPosition(string s, int y, int mo, int d, int h, int mi)
        => Assert.Equal(new DateTime(y, mo, d, h, mi, s.Length >= 19 ? 9 : 0), DocumentWriteBody.ParseDate(s));

    [Theory]
    [InlineData("24.09.2026")]
    [InlineData("2026-13-01")]
    [InlineData("2026-09")]
    [InlineData("")]
    public void BadDatesAreNotDates(string s) => Assert.Null(DocumentWriteBody.ParseDate(s));

    [Theory]
    [InlineData("""{ "Комментарий": "AIBA_X_1: x" }""", "'Date' is required")]
    [InlineData("""{ "Date": "24.09.2026", "Комментарий": "AIBA_X_1: x" }""", "not a date")]
    [InlineData("""{ "Date": "2026-09-24" }""", "must start with an AIBA marker")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "accountant's own" }""", "must start with an AIBA marker")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "_idempotencyMarker": "AIBA_X_2" }""", "must contain 'AIBA_X_2:'")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X 1: x", "_idempotencyMarker": "AIBA_X 1" }""", "no spaces, no colon")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "_monthlyUpsert": {} }""", "not supported")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "tabularSections": [] }""", "must be an object")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "Товары": [ 1 ] }""", "every row must be an object")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "Товары": [], "tabularSections": { "Товары": [] } }""", "given twice")]
    public void BrokenBodiesAreRefusedBeforeAnyCall(string json, string message)
    {
        var e = Assert.Throws<WriteRejected>(() => Parse(json));
        Assert.False(e.Unprocessable);                 // 400, not 422
        Assert.Contains(message, e.Message);
    }

    [Theory]
    [InlineData("Error running processor - 'ОбработкаПроведения' Attempt to transfer from client to server a mutable value of 1-th parameter of method ПроведениеРеализацииПакетДокументов()", true)]
    [InlineData("Ошибка при вызове процедуры: Попытка передачи с клиента на сервер изменяемого значения", true)]
    [InlineData("Не заполнено поле Счет учета", false)]
    public void TheKnownConfigurationBlockerIsRecognised(string text, bool known)
        => Assert.Equal(known, DocumentWriter.KnownBlocker(text)?.Code == "posting_blocked_by_configuration");

    /// <summary>Write v2 D4: a directive this build does not know is refused, never dropped in silence (it was a warning).</summary>
    [Theory]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "_whatever": 1 }""", "'_whatever' is not supported")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "_autofill": "off" }""", "'_autofill' must be true or false")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "_strict": 1 }""", "'_strict' must be true or false")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "_fillFromBasis": { "docType": "Р", "ref": "x" } }""", "_fillFromBasis")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "_fillFromBasis": { "docType": "Р; Удалить()", "ref": "5bb83281-5dff-11f0-bc58-00155de37007" } }""", "docType")]
    [InlineData("""{ "Date": "2026-09-24", "Комментарий": "AIBA_X_1: x", "_postCreateMethod": "Удалить" }""", "not supported")]
    public void UnknownOrMalformedDirectivesAreRefused(string json, string message)
    {
        var e = Assert.Throws<WriteRejected>(() => Parse(json));
        Assert.Contains(message, e.Message);
    }

    [Fact]
    public void TheV2DirectivesAreRead()
    {
        var b = Parse("""
            { "Date": "2026-10-14", "Комментарий": "To'lov №45 AIBA_BANK_7KQ2M3ABCD", "_idempotencyMarker": "AIBA_BANK_7KQ2M3ABCD",
              "_autofill": false, "_strict": true,
              "_fillFromBasis": { "docType": "РеализацияТоваровУслуг", "ref": "5BB83281-5DFF-11F0-BC58-00155DE37007" } }
            """);
        Assert.False(b.Autofill);
        Assert.True(b.Strict);
        Assert.Equal(new FillBasis("РеализацияТоваровУслуг", "5bb83281-5dff-11f0-bc58-00155de37007"), b.FillFromBasis);
        Assert.Equal("AIBA_BANK_7KQ2M3ABCD", b.IdempotencyMarker);
        var plain = Parse("""{ "Date": "2026-10-14", "Комментарий": "AIBA_X_1: x" }""");
        Assert.True(plain.Autofill);
        Assert.False(plain.Strict);
        Assert.Null(plain.FillFromBasis);
    }

    /// <summary>P0 business duplicate: the module's rule is parsed strictly; nothing it does not say is guessed.</summary>
    [Fact]
    public void ADuplicateGuardIsReadAndAMalformedOneIsRefused()
    {
        const string head = """{ "Date": "2026-12-02", "Комментарий": "AIBA_X_1: x", "_duplicateGuard": """;
        var g = Parse(head + """{ "any": [ ["Дата:day|ДатаВходящегоДокумента", "СуммаДокумента", "НомерВходящегоДокумента"], """
                           + """["СуммаДокумента:near", "РасшифровкаПлатежа.ДоговорКонтрагента", "НомерВходящегоДокумента:empty", "?ДоговорКонтрагента"] ] } }""").DuplicateGuard!;
        Assert.Equal(2, g.Any.Count);
        Assert.Equal(("Дата", (string?)null, GuardMode.Day), (g.Any[0][0].Field, g.Any[0][0].Column, g.Any[0][0].Mode));
        Assert.Equal(new[] { "ДатаВходящегоДокумента" }, g.Any[0][0].Alternatives);
        Assert.Equal(("РасшифровкаПлатежа", "ДоговорКонтрагента", GuardMode.Equal), (g.Any[1][1].Field, g.Any[1][1].Column, g.Any[1][1].Mode));
        Assert.False(g.Any[1][1].Optional);
        Assert.Equal(("ДоговорКонтрагента", true), (g.Any[1][3].Field, g.Any[1][3].Optional));
        Assert.Equal("Дата:day|ДатаВходящегоДокумента + СуммаДокумента + НомерВходящегоДокумента OR "
                     + "СуммаДокумента:near + РасшифровкаПлатежа.ДоговорКонтрагента + НомерВходящегоДокумента:empty + ?ДоговорКонтрагента", g.ToString());
        foreach (var bad in new[] { "null", "{}", """{ "any": [] }""", """{ "any": [[]] }""", """{ "any": [["a b"]] }""",
                                    """{ "any": [["Сумма:week"]] }""", """{ "any": [["Сумма|Дата"]] }""", """{ "any": [["Т.Колонка:day"]] }""",
                                    """{ "any": [[1]] }""", """{ "any": [["A"]], "other": 1 }""", """{ "any": [["A"],["A"],["A"],["A"],["A"]] }""",
                                    """{ "any": [["?"]] }""", """{ "any": [["??A"]] }""", """{ "any": [["A?"]] }""",
                                    """{ "any": [["A"]], "allow": [] }""", """{ "any": [["A"]], "allow": ["not-a-guid"] }""",
                                    """{ "any": [["A"]], "allow": ["00000000-0000-0000-0000-000000000000"] }""",
                                    """{ "any": [["A"]], "allow": "5bb83281-5dff-11f0-bc58-00155de37007" }""",
                                    """{ "allow": ["5bb83281-5dff-11f0-bc58-00155de37007"] }""",
                                    """{ "any": [["A"]], "allow": [""" + string.Join(",", Enumerable.Range(0, 11).Select(i => $"\"5bb83281-5dff-11f0-bc58-00155de370{i:00}\"")) + "] }" })
            Assert.Throws<WriteRejected>(() => Parse(head + bad + " }"));
        Assert.Empty(g.Allow);

        // allow: the documents an accountant confirmed this write is separate from (lower-case, once each).
        var a = Parse(head + """{ "any": [["Дата:day"]], "allow": ["5BB83281-5DFF-11F0-BC58-00155DE37007", "5bb83281-5dff-11f0-bc58-00155de37007", "6cc83281-5dff-11f0-bc58-00155de37007"] } }""").DuplicateGuard!;
        Assert.Equal(new[] { "5bb83281-5dff-11f0-bc58-00155de37007", "6cc83281-5dff-11f0-bc58-00155de37007" }, a.Allow);
        // They do not use up the 3 documents a refusal names.
        var q = DocumentWriter.GuardQuery("X", a, _ => new DocumentWriter.GuardValue.One(new DateTime(2026, 12, 2)), (_, _) => GDate);
        Assert.StartsWith("ВЫБРАТЬ ПЕРВЫЕ 5 Д.Ссылка КАК r,", q.Text);
    }

    private static readonly FieldType GStr = new(Array.Empty<string>(), true, 30, false, false, false, false),
                                      GNum = new(Array.Empty<string>(), false, 0, true, false, false, false),
                                      GDate = new(Array.Empty<string>(), false, 0, false, true, false, false),
                                      GRef = new(new[] { "CatalogRef.Контрагенты" }, false, 0, false, false, false, false);

    /// <summary>A 1.3 ПлатежноеПоручениеВходящее: no header contract, the contract on the rows.</summary>
    private static FieldType? GuardTypeOf(string f, string? c) => (f, c) switch
    {
        ("Дата", null) or ("ДатаВходящегоДокумента", null) => GDate,
        ("СуммаДокумента", null) => GNum, ("НомерВходящегоДокумента", null) => GStr,
        ("Контрагент", null) or ("ВидОперации", null) => GRef,
        ("РасшифровкаПлатежа", "ДоговорКонтрагента") => GRef,
        _ => null
    };

    private static DuplicateGuard Guard(string any) =>
        Parse("""{ "Date": "2026-12-02", "Комментарий": "AIBA_X_1: x", "_duplicateGuard": { "any": """ + any + " } }").DuplicateGuard!;

    /// <summary>GPT round 2, P0: every term is asked; the parameters are this write's own values; an explicitly optional
    /// term is left out only when this configuration lacks the field; rows that disagree (a split payment) match on any.</summary>
    [Fact]
    public void ADuplicateGuardAsksEveryTermOfEveryClause()
    {
        var g = Guard("""[ ["Дата:day|ДатаВходящегоДокумента", "СуммаДокумента", "НомерВходящегоДокумента", "ВидОперации"], """
                      + """["Дата:day", "СуммаДокумента:near", "?ДоговорКонтрагента", "РасшифровкаПлатежа.ДоговорКонтрагента", "НомерВходящегоДокумента:empty"] ]""");
        var day = new DateTime(2026, 12, 2, 15, 30, 0);
        DocumentWriter.GuardValue Ours(GuardTerm t) => t.ToString() switch
        {
            "Дата:day|ДатаВходящегоДокумента" or "Дата:day" => new DocumentWriter.GuardValue.One(day),
            "СуммаДокумента" or "СуммаДокумента:near" => new DocumentWriter.GuardValue.One(2301m),
            "НомерВходящегоДокумента" => new DocumentWriter.GuardValue.One("15"),
            "ВидОперации" => new DocumentWriter.GuardValue.One("op-enum"),
            "РасшифровкаПлатежа.ДоговорКонтрагента" => new DocumentWriter.GuardValue.AnyOf(new object[] { "contract-a", "contract-b" }),
            _ => throw new InvalidOperationException($"'{t}' is not this configuration's: never asked")
        };
        var q = DocumentWriter.GuardQuery("ПоступлениеНаРасчетныйСчет", g, Ours, GuardTypeOf);
        Assert.Empty(q.Unavailable);
        Assert.Equal(0, q.Unmatchable);
        Assert.StartsWith("ВЫБРАТЬ ПЕРВЫЕ 3 Д.Ссылка КАК r, Д.Номер КАК n, Д.Дата КАК d, Д.Проведен КАК p ИЗ Документ.ПоступлениеНаРасчетныйСчет КАК Д ГДЕ НЕ Д.ПометкаУдаления И ((", q.Text);
        Assert.Contains("(Д.Дата >= &g0_0a И Д.Дата < &g0_0b ИЛИ Д.ДатаВходящегоДокумента >= &g0_0a И Д.ДатаВходящегоДокумента < &g0_0b)", q.Text);
        Assert.Contains("Д.СуммаДокумента = &g0_1", q.Text);
        Assert.Contains("Д.НомерВходящегоДокумента = &g0_2", q.Text);
        Assert.Contains("Д.ВидОперации = &g0_3", q.Text);
        Assert.Contains("Д.СуммаДокумента МЕЖДУ &g1_1a И &g1_1b", q.Text);
        Assert.Contains("Д.Ссылка В (ВЫБРАТЬ Т.Ссылка ИЗ Документ.ПоступлениеНаРасчетныйСчет.РасшифровкаПлатежа КАК Т ГДЕ "
                        + "(Т.ДоговорКонтрагента = &g1_3_0 ИЛИ Т.ДоговорКонтрагента = &g1_3_1))", q.Text);
        Assert.Contains("Д.НомерВходящегоДокумента = \"\"", q.Text);
        Assert.DoesNotContain("Д.ДоговорКонтрагента", q.Text);         // optional, and a 1.3 incoming payment has none
        Assert.Equal(1, q.Text!.Split(" ИЛИ ((Д.Дата").Length - 1);      // two clauses
        var ps = q.Parameters.ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal(new DateTime(2026, 12, 2), ps["g0_0a"]);
        Assert.Equal(new DateTime(2026, 12, 3), ps["g0_0b"]);
        Assert.Equal("op-enum", ps["g0_3"]);
        Assert.Equal(2298.70m, ps["g1_1a"]);                            // max(1, 0.1 % in whole tiyin) either side
        Assert.Equal(2303.30m, ps["g1_1b"]);
        Assert.Equal(("contract-a", "contract-b"), (ps["g1_3_0"], ps["g1_3_1"]));
        Assert.Equal("Дата:day|ДатаВходящегоДокумента + СуммаДокумента + НомерВходящегоДокумента + ВидОперации OR "
                     + "Дата:day + СуммаДокумента:near + РасшифровкаПлатежа.ДоговорКонтрагента + НомерВходящегоДокумента:empty", q.Asked);

        // The same optional term where the configuration HAS the field: required like any other.
        FieldType? WithHeaderContract(string f, string? c) => (f, c) == ("ДоговорКонтрагента", null) ? GRef : GuardTypeOf(f, c);
        var r = DocumentWriter.GuardQuery("X", Guard("""[["Дата:day", "?ДоговорКонтрагента"]]"""),
                                          t => t.Field == "Дата" ? new DocumentWriter.GuardValue.One(day) : DocumentWriter.GuardValue.None,
                                          WithHeaderContract);
        Assert.Null(r.Text);
        Assert.Equal(new[] { "?ДоговорКонтрагента: this write has no value for it" }, r.Unavailable);
    }

    /// <summary>GPT round 2, P0: a term that cannot be asked is never dropped — that would widen the clause, or with every
    /// term gone skip the check. Its clause is unavailable (the write is refused, duplicate_check_unavailable), while the
    /// other clauses are still asked: a duplicate they find is the more useful answer.</summary>
    [Fact]
    public void ADuplicateGuardTermThatCannotBeAskedMakesTheCheckUnavailable()
    {
        var day = new DocumentWriter.GuardValue.One(new DateTime(2026, 12, 2));
        DocumentWriter.GuardValue Ours(GuardTerm t) => t.Field switch
        {
            "Дата" => day,
            "СуммаДокумента" => new DocumentWriter.GuardValue.One(100m),
            "ВидОперации" => new DocumentWriter.GuardValue.Failed("enum value 'НетТакой' not found"),
            _ => DocumentWriter.GuardValue.None                          // no Вх.номер, no Контрагент on this write
        };
        var q = DocumentWriter.GuardQuery("ПоступлениеНаРасчетныйСчет",
            Guard("""[ ["Дата:day", "СуммаДокумента", "НомерВходящегоДокумента"], ["Дата:day", "СуммаДокумента:near"], """
                  + """["Дата:day", "НетТакого"], ["Контрагент", "ВидОперации"] ]"""), Ours, GuardTypeOf);
        Assert.Equal(new[]
        {
            "НомерВходящегоДокумента: this write has no value for it",
            "НетТакого: ПоступлениеНаРасчетныйСчет has no such field",
            "Контрагент: this write has no value for it"                // the first reason of a clause is said
        }, q.Unavailable);
        Assert.Equal("Дата:day + СуммаДокумента:near", q.Asked);       // the askable clause is still asked
        Assert.DoesNotContain("g0_", q.Text);                           // an unavailable clause sends no parameter either
        Assert.All(q.Parameters, p => Assert.StartsWith("g1_", p.Name));

        // A clause whose every term is optional and absent here has nothing to ask: unavailable, never "every document".
        var none = DocumentWriter.GuardQuery("X", Guard("""[["?НетТакого"]]"""), Ours, GuardTypeOf);
        Assert.Null(none.Text);
        Assert.Equal(new[] { "clause 1: no term exists in this configuration" }, none.Unavailable);
        // ':day' on a number: the term does not fit, the clause is unavailable.
        Assert.Equal(new[] { "СуммаДокумента:day: ':day' does not fit this write's value" },
                     DocumentWriter.GuardQuery("X", Guard("""[["СуммаДокумента:day"]]"""), Ours, GuardTypeOf).Unavailable);
    }

    /// <summary>GPT round 2, P1: the guard runs before any reference is created. A reference 1C does not hold yet cannot be
    /// on an existing document, so its clause cannot match (counted, not refused) — even when another term is unaskable.</summary>
    [Fact]
    public void ADuplicateGuardClauseWithAReferenceNotYetIn1CCannotMatch()
    {
        DocumentWriter.GuardValue Ours(GuardTerm t) => t.Field switch
        {
            "Дата" => new DocumentWriter.GuardValue.One(new DateTime(2026, 12, 2)),
            "Контрагент" => DocumentWriter.GuardValue.New,
            "РасшифровкаПлатежа" => DocumentWriter.GuardValue.New,
            _ => DocumentWriter.GuardValue.None
        };
        var q = DocumentWriter.GuardQuery("ПоступлениеНаРасчетныйСчет",
            Guard("""[ ["Дата:day", "Контрагент"], ["НомерВходящегоДокумента", "РасшифровкаПлатежа.ДоговорКонтрагента"] ]"""), Ours, GuardTypeOf);
        Assert.Null(q.Text);
        Assert.Empty(q.Unavailable);
        Assert.Equal(2, q.Unmatchable);
        Assert.Empty(q.Parameters);
    }

    /// <summary>P1 sales parity: <c>verify</c> names the sections 1C's fill keeps and the columns the payload proves.</summary>
    [Fact]
    public void FillFromBasisVerifyIsReadAndAMalformedOneIsRefused()
    {
        const string head = """{ "Date": "2026-10-14", "Комментарий": "AIBA_X_1: x", "_fillFromBasis": { "docType": "ЗаказПокупателя", "ref": "5bb83281-5dff-11f0-bc58-00155de37007" """;
        var b = Parse(head + """, "verify": { "Товары": ["Номенклатура", "Количество", "Сумма"] } } }""");
        Assert.Equal(new[] { "Номенклатура", "Количество", "Сумма" }, b.FillFromBasis!.Verify["Товары"]);
        foreach (var bad in new[] { "null", "{}", """{ "Товары": [] }""", """{ "Товары": ["a b"] }""", """["Товары"]""", """{ "Товары": [1] }""" })
            Assert.Throws<WriteRejected>(() => Parse(head + ", \"verify\": " + bad + " } }"));
        Assert.Throws<WriteRejected>(() => Parse(head + """, "other": 1 } }"""));
    }

    /// <summary>Non-number columns are the key, number columns are summed per key: a fill that joins or splits rows of
    /// one item matches, a changed item, quantity or sum does not.</summary>
    [Fact]
    public void AForeignRateIsNeverMadeUpAndTheRegulatedOneIsOne()
    {
        // Regulated (UZS): nothing positive set → 1; the payload's own value is the payload's.
        Assert.Equal(DocumentWriter.RateAction.FillOne, DocumentWriter.RateVerdict(true, givenByPayload: false, positive: false));
        Assert.Equal(DocumentWriter.RateAction.Keep, DocumentWriter.RateVerdict(true, givenByPayload: true, positive: false));
        Assert.Equal(DocumentWriter.RateAction.Keep, DocumentWriter.RateVerdict(true, givenByPayload: false, positive: true));
        // Foreign (USD): a positive rate from the payload or the basis stays; none → missing, never 1.
        Assert.Equal(DocumentWriter.RateAction.Keep, DocumentWriter.RateVerdict(false, givenByPayload: true, positive: true));
        Assert.Equal(DocumentWriter.RateAction.Keep, DocumentWriter.RateVerdict(false, givenByPayload: false, positive: true));
        Assert.Equal(DocumentWriter.RateAction.Missing, DocumentWriter.RateVerdict(false, givenByPayload: false, positive: false));
        Assert.Equal(DocumentWriter.RateAction.Missing, DocumentWriter.RateVerdict(false, givenByPayload: true, positive: false));

        Assert.True(DocumentWriter.PositiveRate(12650.5m));
        Assert.True(DocumentWriter.PositiveRate(1d));
        Assert.True(DocumentWriter.PositiveRate(100));
        Assert.False(DocumentWriter.PositiveRate(0m));
        Assert.False(DocumentWriter.PositiveRate(-1d));
        Assert.False(DocumentWriter.PositiveRate(null));
        Assert.False(DocumentWriter.PositiveRate("12650"));
        Assert.False(DocumentWriter.PositiveRate(true));
    }

    [Fact]
    public void BasisRowsAreComparedByItemTotals()
    {
        string[] cols = { "Номенклатура", "Количество", "Сумма" };
        var numbers = new HashSet<string> { "Количество", "Сумма" };
        SortedDictionary<string, SortedDictionary<string, decimal>> Totals(params (string Item, decimal Qty, object Sum)[] rows) =>
            DocumentWriter.BasisTotals(null, cols, numbers,
                rows.Select(r => (Func<string, object?>)(c => c switch { "Номенклатура" => r.Item, "Количество" => r.Qty, _ => r.Sum })));

        var sent = Totals(("a", 2m, 10.50m), ("a", 1m, 5.25m), ("b", 3m, 9m));
        Assert.Empty(DocumentWriter.BasisDiff(sent, Totals(("b", 3m, 9.0), ("a", 3m, 15.75))));      // joined, reordered, double
        Assert.Empty(DocumentWriter.BasisDiff(sent, Totals(("a", 1m, 5.25m), ("b", 3m, 9m), ("a", 2m, 10.5m))));
        Assert.Single(DocumentWriter.BasisDiff(sent, Totals(("a", 3m, 15.75m), ("b", 2m, 6m))));        // quantity changed
        Assert.Single(DocumentWriter.BasisDiff(sent, Totals(("a", 3m, 15.75m))));                      // a row gone
        var extra = DocumentWriter.BasisDiff(sent, Totals(("a", 3m, 15.75m), ("b", 3m, 9m), ("c", 1m, 1m)));
        Assert.Contains("payload: none", Assert.Single(extra));                                        // a row nobody sent
        Assert.Equal("", DocumentWriter.BasisCell(null, DBNull.Value));
        Assert.Equal("1.5", DocumentWriter.BasisCell(null, 1.500m));
        Assert.Equal("x", DocumentWriter.BasisCell(null, " x "));
    }

    /// <summary>A base unit is read once per item per operation, a miss included — 200 rows of one item, one query.</summary>
    [Fact]
    public void ABaseUnitIsReadOncePerItemAndAMissIsKept()
    {
        var cache = new Dictionary<string, object?>();
        int reads = 0;
        object? Read(object? v) { reads++; return v; }
        for (int i = 0; i < 200; i++) Assert.Equal("шт", RefResolver.Memoized(cache, "item-a", () => Read("шт")));
        for (int i = 0; i < 3; i++) Assert.Null(RefResolver.Memoized(cache, "item-b", () => Read(null)));
        Assert.Equal("кг", RefResolver.Memoized(cache, "item-c", () => Read("кг")));
        Assert.Equal(3, reads);
    }

    /// <summary>Write v2 D1: the module's token may sit anywhere in the comment, as a whole word.</summary>
    [Theory]
    [InlineData("To'lov №45 AIBA_BANK_7KQ2M3ABCD", true)]
    [InlineData("AIBA_BANK_7KQ2M3ABCD: To'lov", true)]
    [InlineData("Sotuv [AIBA_SOTUV] AIBA_BANK_7KQ2M3ABCD", true)]
    [InlineData("To'lov AIBA_BANK_7KQ2M3ABCDX", false)]
    [InlineData("To'lov XAIBA_BANK_7KQ2M3ABCD", false)]
    [InlineData("To'lov", false)]
    public void ATokenMarkerMustBeAWholeWordOfTheComment(string comment, bool ok)
    {
        string json = new JsonObject { ["Date"] = "2026-10-14", ["Комментарий"] = comment, ["_idempotencyMarker"] = "AIBA_BANK_7KQ2M3ABCD" }.ToJsonString();
        if (ok) Assert.Equal("AIBA_BANK_7KQ2M3ABCD", Parse(json).IdempotencyMarker);
        else Assert.Throws<WriteRejected>(() => Parse(json));
    }

    [Fact]
    public void OwnershipIsThePrefixOrAToken()
    {
        Assert.True(Markers.IsOwnedComment("AIBA_X_1: x", Prefix));
        Assert.True(Markers.IsOwnedComment("To'lov AIBA_BANK_7KQ2M3ABCD", Prefix));
        Assert.True(Markers.IsOwnedComment("Sotuv [AIBA_SOTUV] AIBA_SOTUV_ABCDEFGHIJS2", Prefix));
        Assert.False(Markers.IsOwnedComment("accountant's own", Prefix));
        Assert.False(Markers.IsOwnedComment("note AIBA_BANK_short", Prefix));             // not a token shape
        Assert.False(Markers.IsOwnedComment("Сторно AIBA_BANK_123456: x", Prefix));        // an old-style id, not the module's shape
        Assert.False(Markers.IsOwnedComment("x AIBA_BANK_ABCDEFGH19", Prefix));            // 1, 9 are not base32
        Assert.False(Markers.IsOwnedComment("xAIBA_BANK_7KQ2M3ABCD", Prefix));
        Assert.False(Markers.IsOwnedComment(null, Prefix));
        Assert.True(Markers.IsToken("AIBA_BANK_7KQ2M3ABCDS1"));
        Assert.False(Markers.IsToken("AIBA_BANK_7KQ2M3ABCDS10"));
        Assert.False(Markers.IsToken("AIBA_X_1"));
        Assert.True(Markers.ContainsToken("a AIBA_BANK_7KQ2M3ABCD1 AIBA_BANK_7KQ2M3ABCD", "AIBA_BANK_7KQ2M3ABCD"));
    }
}

/// <summary>
/// The corrected write path (D38) against the local copies only — never a client's base (user
/// rule 2026-09-24). Every document is <c>AIBA_REWRITE_DW_&lt;run&gt;</c> and deleted afterwards.
/// Drafts on the server base (posting is blocked on KAN by its configuration), posting on the file base.
/// </summary>
[Collection("onec-live")]
public class DocumentWriteLiveTests
{
    private const string Doc = "ПоступлениеТоваровУслуг";
    private static readonly string Run = "AIBA_REWRITE_DW_" + DateTime.Now.ToString("MMddHHmmss");

    private readonly LiveFixture _f;
    public DocumentWriteLiveTests(LiveFixture f) => _f = f;

    private SessionManager M => _f.Manager!;
    private WriteService W => new(M, "AIBA_REWRITE_");
    private DocumentWriter Writer => new(W);

    /// <summary>An existing document of <paramref name="doc"/> as an old-style body, AIBA-marked.</summary>
    private JsonObject BodyFrom(string baseName, string doc, string tag, bool posted = false)
    {
        var body = M.Use(baseName, ctx =>
        {
            var src = WriteParityScenario.Sources(ctx, doc, 1, posted);
            Assert.NotEmpty(src);
            return WritePayload.FromRef(ctx, doc, src[0]);
        });
        body[DocumentWriteBody.CommentField] = $"{Run}_{tag}: test";
        return body;
    }

    private void Cleanup(string baseName, string doc)
    {
        var w = W;
        foreach (var id in w.FindOwned(baseName, doc, Run)) w.Delete(baseName, doc, id);
        Assert.Empty(w.FindOwned(baseName, doc, Run));
    }

    [Fact]
    public void AnOldStyleBodyRoundTripsIntoAnIdenticalDraft()
    {
        if (!_f.Available || _f.Server is null) return;
        string b = _f.Server.Name;
        try
        {
            var body = BodyFrom(b, Doc, "RT");
            var c = Writer.Create(b, Doc, body, post: false);
            Assert.True(c.Created);
            Assert.False(c.Posted);
            var written = M.Use(b, ctx => WritePayload.FromRef(ctx, Doc, c.Id));
            var expected = (JsonObject)body.DeepClone();
            expected.Remove(DocumentWriteBody.CommentField);             // the copy's own marker
            Assert.Empty(WritePayload.Diff(expected, written));
        }
        finally { Cleanup(b, Doc); }
    }

    /// <summary>
    /// A retry with the same marker returns the first document; once that one is marked for
    /// deletion it no longer counts and a new one is written (the old lookup reused it, Q5).
    /// </summary>
    [Fact]
    public void RetriesAreIdempotentAndDeletionMarkedDocumentsDoNotCount()
    {
        if (!_f.Available || _f.Server is null) return;
        string b = _f.Server.Name;
        try
        {
            var body = BodyFrom(b, Doc, "IDEM");
            string marker = Run + "_IDEM";
            body["_idempotencyMarker"] = marker;

            var first = Writer.Create(b, Doc, (JsonObject)body.DeepClone(), post: false);
            var retry = Writer.Create(b, Doc, (JsonObject)body.DeepClone(), post: false);
            Assert.True(first.Created);
            Assert.True(retry.Idempotent);
            Assert.False(retry.Created);
            Assert.Equal(first.Id, retry.Id);

            W.MarkForDeletion(b, Doc, first.Id);
            var third = Writer.Create(b, Doc, (JsonObject)body.DeepClone(), post: false);
            Assert.True(third.Created);
            Assert.NotEqual(first.Id, third.Id);
        }
        finally { Cleanup(b, Doc); }
    }

    /// <summary>Nothing is written when a reference does not resolve; every failure is listed.</summary>
    [Fact]
    public void UnresolvedReferencesRefuseTheDocumentAndWriteNothing()
    {
        if (!_f.Available || _f.Server is null) return;
        string b = _f.Server.Name;
        var body = new JsonObject
        {
            ["Date"] = DateTime.Today.ToString("yyyy-MM-dd"),
            ["Комментарий"] = $"{Run}_UNRES: test",
            ["Контрагент"] = new JsonObject { ["type"] = "CatalogRef.Контрагенты", ["ИНН"] = "000000001" },
            ["Склад"] = new JsonObject { ["type"] = "CatalogRef.Номенклатура", ["Наименование"] = "x" }
        };
        var e = Assert.Throws<WriteRejected>(() => Writer.Create(b, Doc, body, post: false));
        Assert.True(e.Unprocessable);
        Assert.Contains(e.Diagnostics, d => d.Code == "unresolved_reference" && d.Field == "Контрагент");
        Assert.Contains(e.Diagnostics, d => d.Code == "reference_type_not_accepted" && d.Field == "Склад");
        Assert.Empty(W.FindOwned(b, Doc, Run + "_UNRES"));
    }

    [Fact]
    public void ATooLongStringIsRefusedNotCut()
    {
        if (!_f.Available || _f.Server is null) return;
        string b = _f.Server.Name;
        var schema = M.Use(b, ctx => WriteSchemas.Get(ctx, Doc));
        var limited = schema.Attributes.First(a => a.Value.String && a.Value.StringLength is > 0 and < 200 && !a.Value.HasRefs);
        var body = new JsonObject
        {
            ["Date"] = DateTime.Today.ToString("yyyy-MM-dd"),
            ["Комментарий"] = $"{Run}_LONG: test",
            [limited.Key] = new string('x', limited.Value.StringLength + 1)
        };
        var e = Assert.Throws<WriteRejected>(() => Writer.Create(b, Doc, body, post: false));
        Assert.Contains(e.Diagnostics, d => d.Code == "value_too_long" && d.Field == limited.Key);
        Assert.Empty(W.FindOwned(b, Doc, Run + "_LONG"));
    }

    /// <summary>
    /// Update: references by the same rules, AIBA documents only, no tabular sections; a posted
    /// document changes only with autoUnpost.
    /// </summary>
    [Fact]
    public void UpdateChangesAnOwnedDraftAndRefusesWhatItMustNot()
    {
        if (!_f.Available || _f.Server is null) return;
        string b = _f.Server.Name;
        try
        {
            var c = Writer.Create(b, Doc, BodyFrom(b, Doc, "UPD"), post: false);
            var schema = M.Use(b, ctx => WriteSchemas.Get(ctx, Doc));
            var text = schema.Attributes.Where(a => a.Value.String && !a.Value.HasRefs && a.Key != "Комментарий" && a.Value.StringLength is 0 or >= 10)
                             .OrderBy(a => a.Key == "НомерВходящегоДокумента" ? 0 : 1).First();
            var u = Writer.Update(b, Doc, c.Id, new JsonObject { [text.Key] = "AIBA-UPD" }, post: null, autoUnpost: false);
            Assert.False(u.Posted);
            var after = M.Use(b, ctx => WritePayload.FromRef(ctx, Doc, c.Id));
            Assert.Equal("AIBA-UPD", after[text.Key]?.GetValue<string>());

            Assert.Throws<WriteRejected>(() => Writer.Update(b, Doc, c.Id,
                new JsonObject { ["tabularSections"] = new JsonObject() }, null, false));
            Assert.Throws<WriteRejected>(() => Writer.Update(b, Doc, c.Id,
                new JsonObject { ["Комментарий"] = "lost the marker" }, null, false));
        }
        finally { Cleanup(b, Doc); }
    }

    /// <summary>On the file base (where posting works): create posted, change it with autoUnpost, unpost, post.</summary>
    [Fact]
    public void FileBaseCreatePostedThenUpdateUnpostAndPost()
    {
        if (!_f.Available || _f.File is null) return;
        string b = _f.File.Name;
        try
        {
            var c = Writer.Create(b, Doc, BodyFrom(b, Doc, "POST", posted: true), post: true);
            Assert.True(c.Posted);

            var e = Assert.Throws<WriteRejected>(() => Writer.Update(b, Doc, c.Id, new JsonObject(), null, autoUnpost: false));
            Assert.Contains(e.Diagnostics, d => d.Code == "requires_unpost");
            var u = Writer.Update(b, Doc, c.Id, new JsonObject(), post: null, autoUnpost: true);
            Assert.True(u.Posted);                              // changed and posted again in one write

            W.Unpost(b, Doc, c.Id);
            Assert.False(M.Use(b, ctx => Posted(ctx, c.Id)));
            W.Post(b, Doc, c.Id);
            Assert.True(M.Use(b, ctx => Posted(ctx, c.Id)));
        }
        finally { Cleanup(b, Doc); }
    }

    [Fact]
    public void ExchangeModeIsRefusedThroughTheOperation()
    {
        if (!_f.Available || _f.Server is null) return;
        var ops = new Operations(M, "AIBA_REWRITE_");
        var r = ops.Execute(new IpcRequest
        {
            Id = 1, Op = Ops.Create, Base = _f.Server.Name,
            Args = new JsonObject
            {
                ["docType"] = Doc, ["exchange"] = true,
                ["body"] = new JsonObject { ["Date"] = "2026-09-24", ["Комментарий"] = $"{Run}_EXCH: x" }
            }
        }, CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Equal(Layers.Validation, r.Error!.Layer);
        Assert.Empty(W.FindOwned(_f.Server.Name, Doc, Run + "_EXCH"));
    }

    /// <summary>The write routes through supervisor → pipe → host, with the old flags and the new error shape.</summary>
    [Fact]
    public async Task WriteRoutesSpeakTheOldContractThroughTheEdge()
    {
        if (!_f.Available || _f.Server is null) return;
        string b = _f.Server.Name;
        var body = BodyFrom(b, Doc, "EDGE");
        body["_idempotencyMarker"] = Run + "_EDGE";

        using var s = new OneC.Supervisor.Supervisor(new OneC.Supervisor.SupervisorOptions
        {
            HostExe = Path.Combine(AppContext.BaseDirectory, "OneC.Host.exe"), RecycleIdleAboveMb = 0,
            MonitorInterval = TimeSpan.FromHours(1)
        });
        s.Start(new[] { _f.Server });
        await using var edge = new OneC.Supervisor.EdgeServer(s, 0);
        await edge.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{edge.Port}") };
        http.DefaultRequestHeaders.Add("X-AIBA-Token", edge.Token);
        string root = $"/v1/bases/{Uri.EscapeDataString(b)}/documents/{Uri.EscapeDataString(Doc)}";
        try
        {
            var created = await http.PostAsync(root + "?post=false", Json(body));
            Assert.Equal(201, (int)created.StatusCode);
            var c = await Read(created);
            string id = c["id"]!.GetValue<string>();
            Assert.True(c["created"]!.GetValue<bool>());

            var again = await Read(await http.PostAsync(root + "?post=false", Json(body)));
            Assert.True(again["idempotent"]!.GetValue<bool>());
            Assert.Equal(id, again["id"]!.GetValue<string>());

            var put = await http.PutAsync($"{root}/{id}", Json(new JsonObject()));
            Assert.Equal(200, (int)put.StatusCode);
            Assert.True((await Read(put))["updated"]!.GetValue<bool>());

            var mark = await Read(await http.DeleteAsync($"{root}/{id}"));
            Assert.True(mark["marked"]!.GetValue<bool>());
            var del = await http.DeleteAsync($"{root}/{id}?hard=true");
            Assert.True((await Read(del))["deleted"]!.GetValue<bool>());
            Assert.Equal(404, (int)(await http.DeleteAsync($"{root}/{id}?hard=true")).StatusCode);

            var bad = (JsonObject)body.DeepClone();
            bad.Remove("_idempotencyMarker");
            bad["Контрагент"] = new JsonObject { ["type"] = "CatalogRef.Контрагенты", ["ИНН"] = "000000001" };
            var refused = await http.PostAsync(root + "?post=false", Json(bad));
            Assert.Equal(422, (int)refused.StatusCode);
            var err = (await Read(refused))["error"]!;
            Assert.Equal("unprocessable", err["kind"]!.GetValue<string>());
            Assert.Contains(err["data"]!["fillDiagnostics"]!.AsArray(), d => d!["code"]!.GetValue<string>() == "unresolved_reference");

            Assert.Equal(400, (int)(await http.PostAsync(root + "?exchange=true", Json(body))).StatusCode);
        }
        finally { Cleanup(b, Doc); }
    }

    private static StringContent Json(JsonNode n) => new(n.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonObject> Read(HttpResponseMessage r) =>
        JsonNode.Parse(await r.Content.ReadAsStringAsync())!.AsObject();

    private static bool Posted(SessionContext ctx, string id)
    {
        using var scope = new ComScope();
        var r = QueryKitRef(ctx, scope, id);
        return Dispatch.GetBool(r, "Проведен", ctx.Error);
    }

    private static object QueryKitRef(SessionContext ctx, ComScope scope, string id)
    {
        var docs = scope.Track(Dispatch.Get(ctx.Connection, "Документы", ctx.Error), "Документы");
        var mgr = scope.Track(Dispatch.Get(docs, Doc, ctx.Error), Doc);
        var uuid = scope.Track(Dispatch.Call(ctx.Connection, "NewObject", ctx.Error, "УникальныйИдентификатор", id), "UUID");
        return scope.Track(Dispatch.Call(mgr, "ПолучитьСсылку", ctx.Error, uuid), "Ссылка");
    }
}
