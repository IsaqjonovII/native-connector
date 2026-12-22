using System.Text.Json.Nodes;
using OneC.Cloud;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// A base's write path is relay (live through the Tauri Connector) or native (this app, live or queued). Read in either
/// spelling while modules from before the rename still answer old / v2.
/// </summary>
public class WritePathNamesTests
{
    [Theory]
    [InlineData("""{"writePath":"native"}""", "native")]
    [InlineData("""{"writePath":"v2"}""", "native")]
    [InlineData("""{"writePath":"relay"}""", "relay")]
    [InlineData("""{"writePath":"old"}""", "relay")]
    [InlineData("""{}""", "relay")]
    public void BothSpellingsAreRead(string health, string expected) =>
        Assert.Equal(expected, CloudClient.WritePathOf(JsonNode.Parse(health)));
}
