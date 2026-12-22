using System.Text.Json.Nodes;
using OneC.Ipc;
using OneC.Supervisor;
using OneC.Sync.Targets.Rust;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// Write v2 against a REAL local onec module (no 1C): the desktop's own lease and report bodies, as the
/// module takes them. Runs only when the e2e harness set it up (a local module on a test database copy,
/// a v2 base with two queued writes, a user token of the base's writer):
/// <c>AIBA_WRITE_V2_E2E_URL</c>, <c>AIBA_WRITE_V2_E2E_TOKEN</c>, <c>AIBA_WRITE_V2_E2E_CONN</c>.
/// </summary>
public sealed class SyncWriteV2LiveTests
{
    [Fact]
    public async Task TheDesktopLeasesAndReportsV2StepsTheModuleUnderstands()
    {
        string? url = Environment.GetEnvironmentVariable("AIBA_WRITE_V2_E2E_URL");
        string? token = Environment.GetEnvironmentVariable("AIBA_WRITE_V2_E2E_TOKEN");
        string? conn = Environment.GetEnvironmentVariable("AIBA_WRITE_V2_E2E_CONN");
        if (url is null || token is null || conn is null) return;          // the harness did not set it up

        var http = new HttpClient { BaseAddress = new Uri(url) };
        var t = new RustSyncTarget(http, new BearerCredential(_ => Task.FromResult(token)), conn);
        var id = new RustSyncTarget.ConnectorIdentity(CommandRunner.Capabilities, "E2E-DESKTOP", "1.1.0");

        Assert.Empty(await t.LeaseCommandsAsync(5, 300, default));          // an old-style lease: no v2 row
        var leased = await t.LeaseCommandsAsync(5, 300, default, id);
        Assert.Equal(2, leased.Count);
        Assert.All(leased, c => Assert.NotNull(c.WriteId));
        Assert.Equal("1.1.0", t.MinConnectorVersion);

        var done = leased[0];
        var landed = await t.ReportCommandAsync(done, true,
            new JsonObject { ["id"] = "5bb83281-5dff-11f0-bc58-00155de37007", ["number"] = "E2E-D1", ["posted"] = true }, null, default);
        Assert.True(landed.Ok, landed.Message);

        var busy = leased[1];
        var retry = await t.ReportCommandAsync(busy, "retry", null, CommandRunner.V2Error(IpcError.Of(Layers.Busy, "gate full")), default);
        Assert.True(retry.Ok, retry.Message);
        Assert.Empty(await t.LeaseCommandsAsync(5, 300, default, id));     // backed off: not handed out again yet
    }
}
