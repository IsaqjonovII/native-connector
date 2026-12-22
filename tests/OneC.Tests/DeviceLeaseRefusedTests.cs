using System.Text.Json.Nodes;
using OneC.Supervisor;
using Xunit;

namespace OneC.Tests;

/// <summary>The device lease names connections it would not lease for; the others' commands still come.</summary>
public class DeviceLeaseRefusedTests
{
    [Fact]
    public void RefusedConnectionsAreReadBesideTheCommands()
    {
        var a = DeviceLeaseClient.Parse(JsonNode.Parse("""
            {"commands":[{"oneCId":"7","lane":"write","commandId":"c1","kind":"document.create","payload":{}}],
             "pollAfterMs":500,"refused":[{"oneCId":"9","status":410},{"oneCId":"11","status":503}]}
            """));
        Assert.Single(a.Commands);
        Assert.Equal(TimeSpan.FromMilliseconds(500), a.PollAfter);
        Assert.Equal(new[] { ("9", 410), ("11", 503) }, a.Refused!);
    }
}
