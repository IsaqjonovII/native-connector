using OneC.Host;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// Catalog filters arrive as query-string text: compared as text with a Boolean or Date attribute they matched
/// nothing, silently (old f26ff3f: `?posted=false` returned 0 of 43 262). Cast like the document filters.
/// </summary>
public class CatalogFilterCastTests
{
    [Fact]
    public void BooleanAndDateTextIsCastAndAliasesResolve()
    {
        var terms = CatalogReadService.FilterTerms(new Dictionary<string, object?>
        {
            ["deletionMark"] = "false", ["ЭтоГруппа"] = "истина", ["ДатаРождения"] = "1990-05-01", ["code"] = "000123"
        });
        Assert.Equal(("ПометкаУдаления = &f0", false), (terms[0].Term, terms[0].Value));
        Assert.Equal(true, terms[1].Value);
        Assert.Equal(new DateTime(1990, 5, 1), terms[2].Value);
        Assert.Equal(("Код = &f3", "000123"), (terms[3].Term, terms[3].Value));   // codes stay text
    }
}
