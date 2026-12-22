using System.Text.Json.Nodes;
using OneC.Host;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// GPT order 6: a body that asks for catalog items to be created is written in one 1C transaction with its document.
/// Which bodies do is decided here (the transaction itself is proven live on signum: the card does not outlive a
/// refused document).
/// </summary>
public class CreatedRefsTests
{
    /// <summary>GPT P1: a commit that throws is a plain failure only when the transaction was still active and rolled
    /// back; otherwise the outcome is unknown — retryable (the module holds it uncertain) — and the session is retired.</summary>
    [Theory]
    [InlineData(true, false, false, false)]   // active, rolled back: nothing written
    [InlineData(false, false, false, true)]   // no longer active: it may have committed
    [InlineData(true, true, false, true)]     // the rollback failed
    [InlineData(false, false, true, true)]    // even the check failed (the connection is gone)
    public void ACommitThatThrowsIsUncertainUnlessRolledBack(bool active, bool rollbackFails, bool checkFails, bool uncertain)
    {
        bool rolledBack = false;
        var e = DocumentWriter.CommitFailed(new InvalidOperationException("commit"), "b",
            () => checkFails ? throw new InvalidOperationException("check") : active,
            () => { if (rollbackFails) throw new InvalidOperationException("rollback"); rolledBack = true; });
        Assert.True(e.IsSessionFatal);
        Assert.Equal(uncertain, e.IsRetryable);
        Assert.Equal(!uncertain, rolledBack);
        Assert.Contains(uncertain ? "outcome is unknown" : "nothing was written", e.Message);
    }

    [Theory]
    [InlineData("""{"type":"CatalogRef.Номенклатура","СоздатьНовый":true,"Наименование":"x"}""", true)]
    [InlineData("""{"type":"CatalogRef.БанковскиеСчета","allowCreate":true}""", true)]
    [InlineData("""[{"Номенклатура":{"type":"CatalogRef.Номенклатура","forceCreate":true}}]""", true)]
    [InlineData("""{"type":"CatalogRef.Номенклатура","СоздатьНовый":false,"Наименование":"x"}""", false)]
    [InlineData("""{"type":"CatalogRef.Номенклатура","id":"b3cae9a8-eeae-11f1-b4f2-b42e998ffa17"}""", false)]
    [InlineData("\"СоздатьНовый\"", false)]
    public void ABodyAsksToCreateOnlyWhenAFlagIsTrue(string json, bool asks) => Assert.Equal(asks, RefResolver.AsksToCreate(JsonNode.Parse(json)));

    /// <summary>GPT (fence pack review): when the answer was lost, the created cards are read back from the document
    /// at the places the body asked to create — a header field, or a column of one row (body order, 0-based).</summary>
    [Fact]
    public void TheSpotsAreWhereTheBodyAskedToCreate()
    {
        var body = DocumentWriteBody.Parse(JsonNode.Parse("""
            { "Date": "2026-12-03", "Комментарий": "AIBA_X_1: x",
              "Контрагент": { "type": "CatalogRef.Контрагенты", "СоздатьНовый": true, "clientKey": "counterparty", "Наименование": "N" },
              "ДоговорКонтрагента": { "type": "CatalogRef.ДоговорыКонтрагентов", "id": "b3cae9a8-eeae-11f1-b4f2-b42e998ffa17",
                                      "Владелец": { "СоздатьНовый": true, "Наименование": "nested: not on the document" } },
              "Товары": [
                { "Номенклатура": { "type": "CatalogRef.Номенклатура", "id": "b3cae9a8-eeae-11f1-b4f2-b42e998ffa18" }, "Количество": 1 },
                { "Номенклатура": { "СоздатьНовый": true, "clientKey": "product-line-1", "Наименование": "P" }, "Количество": 2 } ] }
            """)!.AsObject(), "AIBA_");
        var spots = CreatedRefSpots.Of(body);
        Assert.Equal(new[]
        {
            new RefSpot("CatalogRef.Контрагенты", "counterparty", "Контрагент", null, null, "N"),
            new RefSpot(null, "product-line-1", "Номенклатура", "Товары", 1, "P"),
        }, spots);
    }

    /// <summary>GPT follow-up review: more than 200 places are all kept (the reader says it was partial), never cut
    /// silently.</summary>
    [Fact]
    public void EverySpotIsKeptForTheReaderToSayItWasPartial()
    {
        var rows = string.Join(",", Enumerable.Range(0, 205).Select(i => $$"""{ "Номенклатура": { "СоздатьНовый": true, "Наименование": "P{{i}}" } }"""));
        var body = DocumentWriteBody.Parse(JsonNode.Parse($$"""{ "Date": "2026-12-03", "Комментарий": "AIBA_X_1: x", "Товары": [{{rows}}] }""")!.AsObject(), "AIBA_");
        Assert.Equal(205, CreatedRefSpots.Of(body).Count);
    }

    /// <summary>GPT follow-up review: a card read back is reported only when its ACTUAL catalog is the asked one and
    /// its name the name the body gave it — a row that moved or a field that was edited never attributes another card.</summary>
    [Theory]
    [InlineData("CatalogRef.Номенклатура", "P", "CatalogRef.Номенклатура", "P", true)]
    [InlineData(null, "P", "CatalogRef.Номенклатура", " P ", true)]                       // 1C's padding is not a difference
    [InlineData("CatalogRef.Номенклатура", null, "CatalogRef.Номенклатура", "anything", true)] // no name asked: type only
    [InlineData("CatalogRef.Номенклатура", "P", "CatalogRef.Контрагенты", "P", false)]   // the caller's type is checked
    [InlineData(null, "P", "CatalogRef.Номенклатура", "Q", false)]                        // another card at that row
    [InlineData(null, "P", "CatalogRef.Номенклатура", "p", false)]                        // exact, as written
    public void ACardIsReportedOnlyWhenItIsTheOneAskedFor(string? askedType, string? askedName, string type, string name, bool ok) =>
        Assert.Equal(ok, CreatedRefSpots.Verified(new RefSpot(askedType, null, "Номенклатура", "Товары", 0, askedName), type, name));

    [Theory]
    [InlineData("""[{"field":"Контрагент","clientKey":"counterparty","type":"CatalogRef.Контрагенты"}]""", 1)]
    [InlineData("""[{"field":"Номенклатура","section":"Товары","row":3,"name":"P"}]""", 1)]
    [InlineData("""[]""", 0)]
    public void RefsAtIsParsed(string json, int count) => Assert.Equal(count, CreatedRefSpots.Parse(JsonNode.Parse(json)).Count);

    [Theory]
    [InlineData("""{"field":"x"}""")]                                         // not an array
    [InlineData("""[{"section":"Товары","row":1}]""")]                        // no field
    [InlineData("""[{"field":"Номенклатура","section":"Товары"}]""")]         // a section without its row
    [InlineData("""[{"field":"Номенклатура","row":1}]""")]                    // a row without its section
    [InlineData("""[{"field":"a b"}]""")]                                     // not an identifier
    [InlineData("""[{"field":"Контрагент","type":"DocumentRef.X"}]""")]       // only catalogs are created
    [InlineData("""[{"field":"Контрагент","extra":1}]""")]                    // nothing else
    public void ABadRefsAtIsRefused(string json) => Assert.ThrowsAny<Exception>(() => CreatedRefSpots.Parse(JsonNode.Parse(json)));
}
