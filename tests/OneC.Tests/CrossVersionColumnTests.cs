using OneC.Host;
using Xunit;

namespace OneC.Tests;

/// <summary>A 3.0 body on a 1.3 base: the old adapter's column aliases and cross-version fields.</summary>
public class CrossVersionColumnTests
{
    private static Func<string, bool> Has(params string[] cols) => c => cols.Contains(c);
    private static readonly Func<string, bool> None = _ => false;

    [Fact]
    public void A_column_the_section_has_is_used_as_is()
        => Assert.Equal("СчетУчета", DocumentSchemas.ColumnFor("СчетУчета", Has("СчетУчета", "СчетУчетаБУ"), None));

    [Fact]
    public void A_30_account_column_lands_in_the_13_one()
        => Assert.Equal("СчетУчетаБУ", DocumentSchemas.ColumnFor("СчетУчета", Has("Номенклатура", "СчетУчетаБУ"), None));

    [Fact]
    public void A_services_account_falls_back_to_the_cost_account()
        => Assert.Equal("СчетЗатрат", DocumentSchemas.ColumnFor("СчетУчета", Has("СчетЗатрат"), None));

    [Fact]
    public void An_alias_the_row_already_sets_is_not_overwritten()
        => Assert.Null(DocumentSchemas.ColumnFor("СчетУчета", Has("СчетУчетаБУ"), c => c == "СчетУчетаБУ"));

    [Fact]
    public void An_unknown_column_has_no_alias()
        => Assert.Null(DocumentSchemas.ColumnFor("НетТакойКолонки", Has("СчетУчетаБУ"), None));

    [Theory]
    [InlineData("НомерНакладной", true)]
    [InlineData("НомерИсходящегоДокумента", true)]
    [InlineData("ДатаВыписки", true)]
    [InlineData("СуммаДокумента", false)]
    [InlineData("Контрагент", false)]
    public void Cross_version_fields_are_known(string field, bool known)
        => Assert.Equal(known, DocumentSchemas.IsCrossVersionField(field));
}
