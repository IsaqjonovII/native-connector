using System.Text.Json.Nodes;
using OneC.Host;
using Xunit;
using GV = OneC.Host.DocumentWriter.GuardValue;

namespace OneC.Tests;

/// <summary>
/// D66, <c>_duplicateGuard.rows</c>: a monthly АвансовыйОтчет aggregates many cheques, and each cheque is matched as a tuple
/// (number, date, supplier) against ONE row of an existing report — never number and date collected into separate sets,
/// which made a report with our number on one row and our date on another a false business_duplicate.
/// </summary>
public class DuplicateGuardRowsTests
{
    private static readonly FieldType Str = new(Array.Empty<string>(), true, 30, false, false, false, false),
                                      Date = new(Array.Empty<string>(), false, 0, false, true, false, false),
                                      Ref = new(new[] { "CatalogRef.Контрагенты" }, false, 0, false, false, false, false),
                                      Num = new(Array.Empty<string>(), false, 0, true, false, false, false);

    private static readonly IReadOnlyDictionary<string, FieldType> ChequeColumns =
        new Dictionary<string, FieldType> { ["НомерЧека"] = Str, ["ДатаЧека"] = Date, ["Поставщик"] = Ref };

    private const string Cheques = """[ { "header": ["Организация"], "sections": { "Товары": ["НомерЧека", "ДатаЧека", "?Поставщик"], "Прочее": ["НомерЧека", "ДатаЧека", "?Поставщик"] } } ]""";

    private static readonly DateTime Nov5 = new(2026, 11, 5, 14, 20, 0), Nov20 = new(2026, 11, 20);

    private static DocumentWriteBody Body(string guard) =>
        DocumentWriteBody.Parse(JsonNode.Parse("""{ "Date": "2026-12-03", "Комментарий": "AIBA_X_1: x", "_duplicateGuard": """ + guard + " }")!.AsObject(), "AIBA_");

    private static DuplicateGuard Guard(string rows = Cheques) => Body("""{ "rows": """ + rows + " }").DuplicateGuard!;

    private static FieldType? HeaderTypeOf(string f, string? c) => (f, c) switch
    {
        ("Организация", null) => Ref, ("Дата", null) => Date, ("СуммаДокумента", null) => Num,
        _ => null
    };

    private static GV Ours(GuardTerm t) => t.Field switch
    {
        "Организация" => V("org"),
        "Дата" => V(new DateTime(2026, 12, 3)),
        "СуммаДокумента" => V(500m),
        _ => GV.None
    };

    private static GV V(object v) => new GV.One(v);

    private static GV[] Row(object? number, object? date, object? supplier) =>
        new[] { number, date, supplier }.Select(x => x as GV ?? (x is null ? GV.None : V(x))).ToArray();

    private static DocumentWriter.GuardRowsSource Source(Dictionary<string, GV[][]> filled,
                                                          Func<string, IReadOnlyDictionary<string, FieldType>?>? sectionOf = null) =>
        new(sectionOf ?? (s => s is "Товары" or "Прочее" ? ChequeColumns : null),
            (_, s) => filled.TryGetValue(s, out var rows) ? rows : null);

    private static DocumentWriter.GuardPlan Plan(Dictionary<string, GV[][]> filled, DuplicateGuard? guard = null,
                                                 Func<string, IReadOnlyDictionary<string, FieldType>?>? sectionOf = null) =>
        DocumentWriter.GuardQuery("АвансовыйОтчет", guard ?? Guard(), Ours, HeaderTypeOf, Source(filled, sectionOf));

    private static string Tuple(int t, bool supplier = true) =>
        $"(Т.НомерЧека = &g0_t{t}_0 И Т.ДатаЧека >= &g0_t{t}_1a И Т.ДатаЧека < &g0_t{t}_1b" + (supplier ? $" И Т.Поставщик = &g0_t{t}_2)" : ")");

    private static string Sub(string section, string tuples) =>
        $"Д.Ссылка В (ВЫБРАТЬ Т.Ссылка ИЗ Документ.АвансовыйОтчет.{section} КАК Т ГДЕ {tuples})";

    // ---------------- parse ----------------

    [Fact]
    public void ARowsClauseIsRead()
    {
        var g = Guard();
        Assert.Empty(g.Any);
        var r = Assert.Single(g.Rows);
        Assert.Equal("Организация", Assert.Single(r.Header).Field);
        Assert.Equal(new[] { "Товары", "Прочее" }, r.Sections.Select(s => s.Key));
        Assert.Equal(new[] { ("НомерЧека", false), ("ДатаЧека", false), ("Поставщик", true) },
                     r.Sections[1].Value.Select(c => (c.Name, c.Optional)));
        Assert.Equal(3, r.Width);
        Assert.Equal("Организация + same row of Товары(НомерЧека + ДатаЧека + ?Поставщик) or Прочее(НомерЧека + ДатаЧека + ?Поставщик)", g.ToString());

        // With any: both kinds, the any clauses first; header terms keep every header mode; no header at all is allowed.
        var both = Body("""{ "any": [["Организация", "Авансы.ДокументАванса"]], "rows": [ { "header": ["Дата:day", "?ДоговорКонтрагента"], "sections": { "Товары": ["НомерЧека"] } }, { "sections": { "Прочее": ["НомерЧека"] } } ] }""").DuplicateGuard!;
        Assert.Single(both.Any);
        Assert.Equal(2, both.Rows.Count);
        Assert.Equal(GuardMode.Day, both.Rows[0].Header[0].Mode);
        Assert.True(both.Rows[0].Header[1].Optional);
        Assert.Empty(both.Rows[1].Header);
    }

    [Theory]
    // Column lists are positional: one length for every section.
    [InlineData("""{ "rows": [ { "sections": { "Товары": ["НомерЧека", "ДатаЧека"], "Прочее": ["НомерЧека"] } } ] }""", "one length")]
    // Bad identifiers: section, column, header.
    [InlineData("""{ "rows": [ { "sections": { "Тов ары": ["НомерЧека"] } } ] }""", "illegal character")]
    [InlineData("""{ "rows": [ { "sections": { "Товары.X": ["НомерЧека"] } } ] }""", "plain name")]
    [InlineData("""{ "rows": [ { "sections": { "Товары": ["Номер Чека"] } } ] }""", "illegal character")]
    [InlineData("""{ "rows": [ { "sections": { "Товары": ["Т.НомерЧека"] } } ] }""", "plain name")]
    [InlineData("""{ "rows": [ { "sections": { "Товары": ["НомерЧека:day"] } } ] }""", "illegal character")]
    [InlineData("""{ "rows": [ { "sections": { "Товары": ["?"] } } ] }""", "empty")]
    [InlineData("""{ "rows": [ { "sections": { "Товары": ["??НомерЧека"] } } ] }""", "illegal character")]
    [InlineData("""{ "rows": [ { "header": ["Товары.НомерЧека"], "sections": { "Товары": ["НомерЧека"] } } ] }""", "header field")]
    [InlineData("""{ "rows": [ { "header": ["Сумма:week"], "sections": { "Товары": ["НомерЧека"] } } ] }""", "unknown mode")]
    // A tuple of optional columns only could match every row; a column named twice is a mistake.
    [InlineData("""{ "rows": [ { "sections": { "Товары": ["?НомерЧека", "?ДатаЧека"] } } ] }""", "at least one required")]
    [InlineData("""{ "rows": [ { "sections": { "Товары": ["НомерЧека", "?НомерЧека"] } } ] }""", "twice")]
    // Shape.
    [InlineData("""{ "rows": [] }""", "must be")]
    [InlineData("""{ "rows": {} }""", "must be")]
    [InlineData("""{ "rows": [ { "sections": {} } ] }""", "must be")]
    [InlineData("""{ "rows": [ { "header": ["Организация"] } ] }""", "must be")]
    [InlineData("""{ "rows": [ { "sections": { "Товары": [] } } ] }""", "must be")]
    [InlineData("""{ "rows": [ { "sections": { "Товары": [1] } } ] }""", "must be")]
    [InlineData("""{ "rows": [ { "sections": { "Товары": ["НомерЧека"] }, "mode": "x" } ] }""", "must be")]
    [InlineData("""{ "rows": [ { "header": "Организация", "sections": { "Товары": ["НомерЧека"] } } ] }""", "must be")]
    [InlineData("""{ "rows": [ { "sections": { "A": ["X"], "B": ["X"], "C": ["X"], "D": ["X"], "E": ["X"] } } ] }""", "must be")]
    // any and rows count together: at most 4 clauses.
    [InlineData("""{ "any": [["A"], ["B"]], "rows": [ { "sections": { "Товары": ["X"] } }, { "sections": { "Товары": ["X"] } }, { "sections": { "Товары": ["X"] } } ] }""", "must be")]
    [InlineData("""{ "any": [], "rows": [ { "sections": { "Товары": ["X"] } } ] }""", "must be")]
    public void AMalformedRowsClauseIsRefused(string guard, string message)
    {
        var e = Assert.Throws<WriteRejected>(() => Body(guard));
        Assert.False(e.Unprocessable);
        Assert.Contains(message, e.Message);
    }

    [Fact]
    public void FourClausesOfBothKindsAreAllowed() =>
        Assert.Equal(4, Body("""{ "any": [["A"], ["B"]], "rows": [ { "sections": { "Товары": ["X"] } }, { "sections": { "Прочее": ["X"] } } ] }""")
                            .DuplicateGuard!.ToString().Split(" OR ").Length);

    /// <summary>A rows header term identifies the write like an any term: _fitText never cuts it.</summary>
    [Fact]
    public void ARowsHeaderFieldIsNeverCut()
    {
        var e = Assert.Throws<WriteRejected>(() => DocumentWriteBody.Parse(JsonNode.Parse(
            """{ "Date": "2026-12-03", "Комментарий": "AIBA_X_1: x", "_fitText": ["НомерВходящегоДокумента"], "_duplicateGuard": { "rows": [ { "header": ["НомерВходящегоДокумента"], "sections": { "Товары": ["НомерЧека"] } } ] } }""")!.AsObject(), "AIBA_"));
        Assert.Contains("identifies", e.Message);
    }

    // ---------------- query ----------------

    /// <summary>The bug: cheque A (A-1, 5 Nov) and cheque B (B-2, 20 Nov). Each is one tuple on one row alias — an existing
    /// report holding A-1 on one row and 20 Nov on another does not match. Searched in Товары AND Прочее.</summary>
    [Fact]
    public void CrossedNumbersAndDatesStayOnePerRow()
    {
        var q = Plan(new() { ["Товары"] = new[] { Row("A-1", Nov5, "sup-a"), Row("B-2", Nov20, "sup-b") } });
        Assert.Empty(q.Unavailable);
        Assert.Equal(0, q.Unmatchable);
        string tuples = Tuple(0) + " ИЛИ " + Tuple(1);
        Assert.Equal("ВЫБРАТЬ ПЕРВЫЕ 3 Д.Ссылка КАК r, Д.Номер КАК n, Д.Дата КАК d, Д.Проведен КАК p ИЗ Документ.АвансовыйОтчет КАК Д ГДЕ НЕ Д.ПометкаУдаления И "
                     + $"((Д.Организация = &g0_0 И ({Sub("Товары", tuples)} ИЛИ {Sub("Прочее", tuples)})))", q.Text);
        var ps = q.Parameters.ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal(("A-1", new DateTime(2026, 11, 5), new DateTime(2026, 11, 6), "sup-a"), (ps["g0_t0_0"], ps["g0_t0_1a"], ps["g0_t0_1b"], ps["g0_t0_2"]));
        Assert.Equal(("B-2", Nov20, new DateTime(2026, 11, 21), "sup-b"), (ps["g0_t1_0"], ps["g0_t1_1a"], ps["g0_t1_1b"], ps["g0_t1_2"]));
        Assert.Equal("org", ps["g0_0"]);
        Assert.Equal(9, ps.Count);                                  // each value once, though two sections use it
        // Never the old independent sets: no condition ORs numbers (or dates) of different cheques together.
        Assert.DoesNotContain("Т.НомерЧека = &g0_t0_0 ИЛИ", q.Text);
        Assert.DoesNotContain("(Т.НомерЧека = &g0_t0_0 ИЛИ Т.НомерЧека = &g0_t1_0)", q.Text);
        Assert.Equal("Организация + same row of Товары(НомерЧека + ДатаЧека + ?Поставщик) or Прочее(НомерЧека + ДатаЧека + ?Поставщик) [2 row tuple(s) of this write]", q.Asked);
    }

    [Fact]
    public void AGenuineSingleChequeIsOneTuple()
    {
        var q = Plan(new() { ["Прочее"] = new[] { Row("A-1", Nov5, null) } });
        Assert.Empty(q.Unavailable);
        Assert.Contains(Sub("Товары", Tuple(0, supplier: false)) + " ИЛИ " + Sub("Прочее", Tuple(0, supplier: false)), q.Text);
        Assert.DoesNotContain("g0_t1", q.Text);
    }

    /// <summary>The incoming document fills only Товары; an accountant booked the same cheque under Прочее.</summary>
    [Fact]
    public void BothSectionsAreSearchedWhenTheWriteFillsOne()
    {
        var q = Plan(new() { ["Товары"] = new[] { Row("A-1", Nov5, "sup-a") } });
        Assert.Contains(Sub("Товары", Tuple(0)), q.Text);
        Assert.Contains(Sub("Прочее", Tuple(0)), q.Text);

        // Tuples from both sections of the write are searched in both.
        var both = Plan(new() { ["Товары"] = new[] { Row("A-1", Nov5, "sup-a") }, ["Прочее"] = new[] { Row("C-3", Nov20, "sup-c") } });
        Assert.Contains(Sub("Прочее", Tuple(0) + " ИЛИ " + Tuple(1)), both.Text);
        Assert.Equal("C-3", both.Parameters.Single(p => p.Name == "g0_t1_0").Value);
    }

    /// <summary>The same number and day from two suppliers are two cheques; the very same cheque twice is one tuple.</summary>
    [Fact]
    public void MultipleSuppliersAreSeparateTuples()
    {
        var q = Plan(new() { ["Товары"] = new[] { Row("7", Nov5, "sup-a"), Row("7", Nov5, "sup-b"), Row("7", Nov5.Date, "sup-a") } });
        Assert.Contains(Tuple(0) + " ИЛИ " + Tuple(1) + ")", q.Text);
        Assert.DoesNotContain("g0_t2", q.Text);
        var ps = q.Parameters.ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal(("sup-a", "sup-b"), (ps["g0_t0_2"], ps["g0_t1_2"]));
        Assert.Contains("[2 row tuple(s) of this write]", q.Asked);
    }

    /// <summary>An optional column with no value in one row is left out of THAT tuple only (wider, never narrower).</summary>
    [Fact]
    public void AnOptionalColumnEmptyInOneRowIsLeftOutOfThatTupleOnly()
    {
        var q = Plan(new() { ["Товары"] = new[] { Row("A-1", Nov5, "sup-a"), Row("B-2", Nov20, null) } });
        Assert.Empty(q.Unavailable);
        Assert.Contains(Tuple(0) + " ИЛИ " + Tuple(1, supplier: false), q.Text);
        Assert.DoesNotContain(q.Parameters, p => p.Name == "g0_t1_2");
    }

    [Fact]
    public void ARequiredColumnWithNoValueMakesTheCheckUnavailable()
    {
        var q = Plan(new() { ["Товары"] = new[] { Row("A-1", Nov5, "sup-a"), Row("B-2", null, "sup-b") } });
        Assert.Null(q.Text);
        Assert.Equal(new[] { "Товары[1].ДатаЧека: this write has no value for it" }, q.Unavailable);
        Assert.Empty(q.Parameters);

        var failed = Plan(new() { ["Товары"] = new[] { Row(new GV.Failed("not a date"), Nov5, null) } });
        Assert.Equal(new[] { "Товары[0].НомерЧека: not a date" }, failed.Unavailable);
    }

    [Fact]
    public void AListedSectionOrRequiredColumnMissingFromTheConfigurationMakesItUnavailable()
    {
        var filled = new Dictionary<string, GV[][]> { ["Товары"] = new[] { Row("A-1", Nov5, "sup-a") } };
        var noOther = Plan(filled, sectionOf: s => s == "Товары" ? ChequeColumns : null);
        Assert.Null(noOther.Text);
        Assert.Equal(new[] { "Прочее: АвансовыйОтчет has no such tabular section" }, noOther.Unavailable);

        var noDate = Plan(filled, sectionOf: s => s == "Товары" ? ChequeColumns
                                                 : new Dictionary<string, FieldType> { ["НомерЧека"] = Str, ["Поставщик"] = Ref });
        Assert.Equal(new[] { "Прочее.ДатаЧека: АвансовыйОтчет has no such column" }, noDate.Unavailable);

        // An optional column this configuration's section lacks is left out for that section only.
        var noSupplier = Plan(filled, sectionOf: s => s == "Товары" ? ChequeColumns
                                                     : new Dictionary<string, FieldType> { ["НомерЧека"] = Str, ["ДатаЧека"] = Date });
        Assert.Empty(noSupplier.Unavailable);
        Assert.Contains(Sub("Товары", Tuple(0)) + " ИЛИ " + Sub("Прочее", Tuple(0, supplier: false)), noSupplier.Text);
    }

    [Fact]
    public void AWriteThatFillsNoListedSectionCannotBeChecked()
    {
        var q = Plan(new() { ["Услуги"] = new[] { Row("A-1", Nov5, null) } });
        Assert.Null(q.Text);
        Assert.Equal(new[] { "same row of Товары(НомерЧека + ДатаЧека + ?Поставщик) or Прочее(НомерЧека + ДатаЧека + ?Поставщик): this write fills none of these sections" },
                     q.Unavailable);
        // No rows reader at all: unavailable, never skipped.
        var blind = DocumentWriter.GuardQuery("АвансовыйОтчет", Guard(), Ours, HeaderTypeOf);
        Assert.Null(blind.Text);
        Assert.Single(blind.Unavailable);
    }

    private const string RequiredSupplier = """[ { "header": ["Организация"], "sections": { "Товары": ["НомерЧека", "ДатаЧека", "Поставщик"], "Прочее": ["НомерЧека", "ДатаЧека", "Поставщик"] } } ]""";

    /// <summary>A REQUIRED supplier 1C does not hold yet cannot be on an existing row: that tuple is skipped, the others asked.</summary>
    [Fact]
    public void ATupleWithARequiredValueNotYetIn1CIsSkipped()
    {
        var q = Plan(new() { ["Товары"] = new[] { Row("A-1", Nov5, GV.New), Row("B-2", Nov20, "sup-b") } }, Guard(RequiredSupplier));
        Assert.Empty(q.Unavailable);
        Assert.Equal(0, q.Unmatchable);
        Assert.Contains(Sub("Товары", Tuple(0)), q.Text);
        Assert.Equal("B-2", q.Parameters.Single(p => p.Name == "g0_t0_0").Value);
        Assert.DoesNotContain("g0_t1", q.Text);
        Assert.Contains("[1 row tuple(s) of this write; 1 more refer to items 1C does not hold yet]", q.Asked);

        // Every tuple unknown to 1C: the clause cannot match (counted, not refused).
        var none = Plan(new() { ["Товары"] = new[] { Row("A-1", Nov5, GV.New) } }, Guard(RequiredSupplier));
        Assert.Null(none.Text);
        Assert.Empty(none.Unavailable);
        Assert.Equal(1, none.Unmatchable);
    }

    /// <summary>An OPTIONAL supplier 1C does not hold yet is left out of that tuple (number + date still identify the cheque),
    /// exactly like an optional supplier with no value — never the whole tuple skipped.</summary>
    [Fact]
    public void AnOptionalValueNotYetIn1CIsLeftOutOfThatTupleOnly()
    {
        var q = Plan(new() { ["Товары"] = new[] { Row("A-1", Nov5, GV.New), Row("B-2", Nov20, "sup-b") } });
        Assert.Empty(q.Unavailable);
        Assert.Equal(0, q.Unmatchable);
        Assert.Contains(Sub("Товары", Tuple(0, supplier: false) + " ИЛИ " + Tuple(1)), q.Text);
        Assert.Contains(Sub("Прочее", Tuple(0, supplier: false) + " ИЛИ " + Tuple(1)), q.Text);
        var ps = q.Parameters.ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal(("A-1", new DateTime(2026, 11, 5)), (ps["g0_t0_0"], ps["g0_t0_1a"]));
        Assert.False(ps.ContainsKey("g0_t0_2"));
        Assert.Equal("sup-b", ps["g0_t1_2"]);
        Assert.Contains("[2 row tuple(s) of this write]", q.Asked);
        Assert.DoesNotContain("1C does not hold yet", q.Asked);

        // The only row, its supplier new: still asked on number + date, never "cannot match".
        var only = Plan(new() { ["Прочее"] = new[] { Row("A-1", Nov5, GV.New) } });
        Assert.Equal(0, only.Unmatchable);
        Assert.Contains(Sub("Прочее", Tuple(0, supplier: false)), only.Text);
        // A new supplier and an empty one on the same cheque are one tuple.
        var same = Plan(new() { ["Товары"] = new[] { Row("A-1", Nov5, GV.New), Row("A-1", Nov5, null) } });
        Assert.DoesNotContain("g0_t1", same.Text);
    }

    /// <summary>The target schema is checked first: a listed section or required column the configuration lacks is
    /// unavailable even when every tuple of this write would be skipped as not yet in 1C.</summary>
    [Fact]
    public void ASchemaErrorIsUnavailableEvenWhenEveryTupleIsSkipped()
    {
        var filled = new Dictionary<string, GV[][]> { ["Товары"] = new[] { Row("A-1", Nov5, GV.New) } };
        var noOther = Plan(filled, Guard(RequiredSupplier), s => s == "Товары" ? ChequeColumns : null);
        Assert.Null(noOther.Text);
        Assert.Equal(0, noOther.Unmatchable);
        Assert.Equal(new[] { "Прочее: АвансовыйОтчет has no such tabular section" }, noOther.Unavailable);

        var noSupplier = Plan(filled, Guard(RequiredSupplier), s => s == "Товары" ? ChequeColumns
                                                                     : new Dictionary<string, FieldType> { ["НомерЧека"] = Str, ["ДатаЧека"] = Date });
        Assert.Equal(0, noSupplier.Unmatchable);
        Assert.Equal(new[] { "Прочее.Поставщик: АвансовыйОтчет has no such column" }, noSupplier.Unavailable);
    }

    [Fact]
    public void MoreThanTheCapOfDistinctTuplesIsUnavailable()
    {
        GV[][] Rows(int n) => Enumerable.Range(0, n).Select(i => Row($"N{i}", Nov5, null)).ToArray();
        Assert.Empty(Plan(new() { ["Товары"] = Rows(DuplicateGuard.MaxTuples) }).Unavailable);
        var q = Plan(new() { ["Товары"] = Rows(DuplicateGuard.MaxTuples + 1) });
        Assert.Null(q.Text);
        Assert.Contains("201 distinct row tuples, more than the 200", Assert.Single(q.Unavailable));
    }

    /// <summary>Rows clauses come after the any clauses, with their own parameters; header rules are the any rules.</summary>
    [Fact]
    public void RowsAndAnyClausesAreAskedTogether()
    {
        var g = Body("""{ "any": [["Дата:day", "СуммаДокумента"]], "rows": [ { "header": ["Организация", "?ДоговорКонтрагента"], "sections": { "Товары": ["НомерЧека"] } } ] }""").DuplicateGuard!;
        var q = DocumentWriter.GuardQuery("АвансовыйОтчет", g, Ours, HeaderTypeOf,
                                          Source(new() { ["Товары"] = new[] { new[] { V("A-1") } } }));
        Assert.Contains("((Д.Дата >= &g0_0a И Д.Дата < &g0_0b) И Д.СуммаДокумента = &g0_1) ИЛИ (Д.Организация = &g1_0 И "
                        + Sub("Товары", "(Т.НомерЧека = &g1_t0_0)") + ")", q.Text);
        Assert.Equal("Дата:day + СуммаДокумента OR Организация + same row of Товары(НомерЧека) [1 row tuple(s) of this write]", q.Asked);

        // A header term the rows clause cannot ask makes that clause unavailable; the any clause is still asked.
        var noOrg = DocumentWriter.GuardQuery("АвансовыйОтчет", g, t => t.Field == "Организация" ? GV.None : Ours(t), HeaderTypeOf,
                                              Source(new() { ["Товары"] = new[] { new[] { V("A-1") } } }));
        Assert.Equal(new[] { "Организация: this write has no value for it" }, noOrg.Unavailable);
        Assert.DoesNotContain("g1_", noOrg.Text);
        // A header reference 1C does not hold yet: the rows clause cannot match.
        var newOrg = DocumentWriter.GuardQuery("АвансовыйОтчет", g, t => t.Field == "Организация" ? GV.New : Ours(t), HeaderTypeOf,
                                               Source(new() { ["Товары"] = new[] { new[] { V("A-1") } } }));
        Assert.Equal(1, newOrg.Unmatchable);
        Assert.Empty(newOrg.Unavailable);
    }
}
