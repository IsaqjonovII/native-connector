using System.Text.Json.Nodes;
using OneC.Host;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// Bank bodies as next-be's v2 path sends them (lessons B1; the module's fixture
/// src/sync/fixtures/write_v2_bank_bodies.json, with the marker the module stamps before the command): a VAT-rated
/// payment and a tax payment must reach the host's writer. Before B1 both were refused here — `_explicitVat` is not a
/// host directive and `_autofill` came as the string "off" — so every such payment on a v2 base failed.
/// </summary>
public class BankV2BodyTests
{
    private const string Marker = "AIBA_BANK_77: bank row 77";

    private static JsonObject Body(string json)
    {
        var b = JsonNode.Parse(json)!.AsObject();
        b["Комментарий"] = Marker;                     // what the module adds when it plans the command
        return b;
    }

    // vat12_in, as in the fixture
    private const string VatIn = """
        { "Date": "2026-08-25", "ВидОперации": "ОплатаПокупателя", "СуммаДокумента": 1120.0,
          "Контрагент": { "id": "cp-guid", "type": "CatalogRef.Контрагенты" },
          "tabularSections": { "РасшифровкаПлатежа": [ { "СтавкаНДС": "НДС12", "СуммаНДС": 120.0, "СуммаПлатежа": 1120.0 } ],
                               "РеквизитыКонтрагента": [] } }
        """;

    // tax, as in the fixture: `_autofill` is a real boolean now
    private const string Tax = """
        { "Date": "2026-08-25", "_autofill": false, "ВидОперации": "ПеречислениеНалога", "ВидНалоговогоОбязательства": "Налог",
          "Налог": { "id": "nalog-guid", "type": "CatalogRef.ВидыНалоговИПлатежейВБюджет" }, "НалоговыйПериод": "2026-03-01",
          "СуммаДокумента": 152973408.0,
          "tabularSections": { "РасшифровкаПлатежа": [ { "СтавкаНДС": "БезНДС", "СуммаНДС": 0, "СуммаПлатежа": 152973408.0 } ] } }
        """;

    [Fact]
    public void TheV2BankBodiesAreAccepted()
    {
        var vat = DocumentWriteBody.Parse(Body(VatIn), "AIBA_");
        Assert.Contains(vat.Header, h => h.Key == "ВидОперации");
        var tax = DocumentWriteBody.Parse(Body(Tax), "AIBA_");
        Assert.False(tax.Autofill);
    }

    [Theory]
    [InlineData("_explicitVat", "true")]
    [InlineData("_autofill", "\"off\"")]
    public void TheOldBankDirectivesAreStillRefused(string key, string value)
    {
        // The relay-era forms: the host keeps refusing them, so a body that skipped B1's conversion fails loudly.
        var b = Body(VatIn);
        b[key] = JsonNode.Parse(value);
        Assert.ThrowsAny<Exception>(() => DocumentWriteBody.Parse(b, "AIBA_"));
    }
}
