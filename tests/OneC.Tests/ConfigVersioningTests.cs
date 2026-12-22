using System.Text.Json.Nodes;
using OneC.Desktop.Services;
using OneC.Supervisor;
using Xunit;

namespace OneC.Tests;

/// <summary>AIBA's table lists are fetched at start and when the lease's config stamp changes — never polled.</summary>
public class ConfigVersioningTests
{
    [Fact]
    public void TheLeaseCarriesTheConfigStamp()
    {
        Assert.Equal("ab12", DeviceLeaseClient.Parse(JsonNode.Parse("""{"commands":[],"configStamp":"ab12"}""")).ConfigStamp);
        Assert.Null(DeviceLeaseClient.Parse(JsonNode.Parse("""{"commands":[],"configStamp":""}""")).ConfigStamp);
        Assert.Null(DeviceLeaseClient.Parse(JsonNode.Parse("""{"commands":[]}""")).ConfigStamp);      // an older module
    }

    [Fact]
    public void TheAppHearsTheStampFromTheEngine()
    {
        var app = new SupervisorProcess();
        var seen = new List<string>();
        app.ConfigStampSeen += (_, s) => seen.Add(s);
        app.OnSignalLine("""{"event":"config_stamp","stamp":"ab12"}""");
        app.OnSignalLine("""{"event":"config_stamp","stamp":""}""");
        app.OnSignalLine("""{"event":"config_stamp"}""");
        Assert.Equal(new[] { "ab12" }, seen);
    }

    [Fact]
    public void OnlyChangedBasesComeBack()
    {
        var c = OneC.Cloud.CloudClient.ParseDeviceConfig(JsonNode.Parse("""
            {"bases":{"10":{"stamp":"3.1.aa","source":"stored","tables":[{"table":"Catalog_A","reports":false},{"table":""}]},
                      "11":{"source":"default","tables":[]}},
             "refused":[{"oneCId":"12","status":404}],"configStamp":"ff00"}
            """));
        Assert.Equal(new[] { "10" }, c.Changed.Keys);                 // no stamp, not a usable answer
        Assert.Equal(new[] { "Catalog_A" }, c.Changed["10"].Tables);
        Assert.Equal("3.1.aa", c.Changed["10"].Stamp);
        Assert.Equal(new[] { "12" }, c.Refused);
        Assert.Equal("ff00", c.ConfigStamp);
    }

    [Fact]
    public void NamesLoseTheOldRegisterSuffixAndSortOnce()
    {
        Assert.Equal(new[] { "AccountingRegister_Хозрасчетный", "Catalog_A" },
            AibaTables.Normalize(new[] { "Catalog_A", "AccountingRegister_Хозрасчетный_RecordType", " Catalog_A ", "" }));
    }

    [Fact]
    public void NewNamesAreAskedAndDroppedOnesRemoved_HandAddedKept()
    {
        var aiba = new[] { "Catalog_A", "Catalog_C" };
        var seenBefore = new[] { "Catalog_A", "Catalog_B", "Document_X" };
        var have = new[] { "Catalog_A", "Catalog_B", "Catalog_Mine" };   // Document_X: AIBA listed it, this 1C has not
        var (ask, remove) = AibaTables.Diff(aiba, seenBefore, have);
        Assert.Equal(new[] { "Catalog_C" }, ask);
        Assert.Equal(new[] { "Catalog_B" }, remove);                     // Catalog_Mine is the user's: kept
    }

    [Fact]
    public void AFirstApplyRemovesNothing_AndANameThisOneCLacksIsNotAskedAgain()
    {
        var (ask, remove) = AibaTables.Diff(new[] { "Catalog_A", "Catalog_B" }, null, new[] { "Catalog_A" });
        Assert.Equal(new[] { "Catalog_B" }, ask);
        Assert.Empty(remove);
        (ask, remove) = AibaTables.Diff(new[] { "Catalog_A", "Catalog_B" }, new[] { "Catalog_A", "Catalog_B" }, new[] { "Catalog_A" });
        Assert.Empty(ask);
        Assert.Empty(remove);
    }

    [Fact]
    public void FailedChecksBackOff()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), AibaTables.RetryAfter(1));
        Assert.Equal(TimeSpan.FromMinutes(5), AibaTables.RetryAfter(2));
        Assert.Equal(TimeSpan.FromMinutes(15), AibaTables.RetryAfter(9));
    }
}
