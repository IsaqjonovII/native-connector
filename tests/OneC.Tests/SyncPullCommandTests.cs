using System.Text.Json.Nodes;
using OneC.Ipc;
using OneC.Supervisor;
using OneC.Sync.Abstractions;
using OneC.Sync.Engine;
using OneC.Sync.Targets.Rust;
using Xunit;

namespace OneC.Tests;

/// <summary>sync.pull (AIBA's «Sinxronlash» on a native base): payload, engine call, result and deadline.</summary>
public sealed class SyncPullCommandTests
{
    private sealed record Report(string State, JsonNode? Result, JsonNode? Error);

    private sealed class Rig
    {
        public readonly List<Report> Reports = new();
        public readonly List<(string Base, IReadOnlyList<string>? Tables, bool Full)> Pulls = new();
        public Func<CancellationToken, Task<PullResult>> Answer = _ => Task.FromResult(new PullResult(new Dictionary<string, long>()));
        public bool NoEngine;

        public CommandRunner Runner() => new(null!, null!, "bilim")
        {
            Events = NullCommandEvents.Instance,
            Pull = NoEngine ? null : (b, t, f, ct) => { Pulls.Add((b, t, f)); return Answer(ct); },
            ReportOverride = (_, state, result, error, _) =>
            {
                Reports.Add(new(state, result?.DeepClone(), error?.DeepClone()));
                return Task.FromResult(new TargetResult(Outcome.Ok, 200, null));
            }
        };

        public async Task<Report> RunAsync(JsonObject payload)
        {
            await Runner().ExecuteAsync(new RustSyncTarget.LeasedCommand("cmd-1", CommandRunner.SyncPullKind, "p", payload, 1, "lt"), CancellationToken.None);
            return Assert.Single(Reports);
        }
    }

    [Fact]
    public void TheBuildAnnouncesSyncPull() => Assert.Contains(CommandRunner.SyncPullCapability, CommandRunner.Capabilities);

    [Fact]
    public void APayloadIsReadAsTheContractSays()
    {
        var (a, e) = CommandRunner.ParseSyncPull(new JsonObject
        {
            ["tables"] = new JsonArray("Catalog_Контрагенты", "Document_РеализацияТоваровУслуг"), ["deadline_ms"] = 120000
        });
        Assert.Null(e);
        Assert.Equal(new[] { "Catalog_Контрагенты", "Document_РеализацияТоваровУслуг" }, a!.Tables);
        Assert.Equal((false, 120000), (a.Full, a.DeadlineMs));
        var (all, _) = CommandRunner.ParseSyncPull(new JsonObject { ["full"] = true });
        Assert.Equal((null, true, (int?)null), (all!.Tables, all.Full, all.DeadlineMs));
    }

    [Theory]
    [InlineData("{\"tables\":[]}")]
    [InlineData("{\"tables\":\"Catalog_X\"}")]
    [InlineData("{\"tables\":[\"\"]}")]
    [InlineData("{\"tables\":[1]}")]
    [InlineData("{\"full\":\"yes\"}")]
    [InlineData("{\"deadline_ms\":0}")]
    [InlineData("{\"deadline_ms\":\"soon\"}")]
    public void ABadPayloadIsRefused(string json) => Assert.NotNull(CommandRunner.ParseSyncPull(JsonNode.Parse(json)!.AsObject()).Error);

    [Fact]
    public void MoreThanFiftyTablesAreRefused()
    {
        var many = new JsonArray(Enumerable.Range(0, CommandRunner.SyncPullMaxTables + 1).Select(i => (JsonNode)$"Catalog_{i}").ToArray());
        Assert.NotNull(CommandRunner.ParseSyncPull(new JsonObject { ["tables"] = many }).Error);
    }

    [Fact]
    public async Task APullOfTheCommandsBaseAnswersTheRowsUploadedPerTable()
    {
        var rig = new Rig { Answer = _ => Task.FromResult(new PullResult(new Dictionary<string, long> { ["Catalog_Контрагенты"] = 3, ["Document_X"] = 0 })) };
        var r = await rig.RunAsync(new JsonObject { ["tables"] = new JsonArray("Catalog_Контрагенты", "Document_X"), ["full"] = true });
        Assert.Equal("succeeded", r.State);
        Assert.True((bool)r.Result!["ok"]!);
        Assert.Equal(3, (long)r.Result["tables"]!["Catalog_Контрагенты"]!["rows"]!);
        Assert.Equal(0, (long)r.Result["tables"]!["Document_X"]!["rows"]!);
        var call = Assert.Single(rig.Pulls);
        Assert.Equal("bilim", call.Base);
        Assert.Equal(new[] { "Catalog_Контрагенты", "Document_X" }, call.Tables);
        Assert.True(call.Full);
    }

    [Fact]
    public async Task AWholeBasePullMayUploadNothing()
    {
        var rig = new Rig();
        var r = await rig.RunAsync(new JsonObject());
        Assert.Equal("succeeded", r.State);
        Assert.Empty(r.Result!["tables"]!.AsObject());
        Assert.Null(Assert.Single(rig.Pulls).Tables);
    }

    [Fact]
    public async Task ARefusedTableFailsTheCommand()
    {
        var rig = new Rig { Answer = _ => Task.FromResult(new PullResult(null, "Catalog_Nope: not in this 1C base")) };
        var r = await rig.RunAsync(new JsonObject { ["tables"] = new JsonArray("Catalog_Nope") });
        Assert.Equal("failed", r.State);
        Assert.False((bool)r.Result!["ok"]!);
        Assert.Contains("Catalog_Nope", (string?)r.Result["error"]);
    }

    [Fact]
    public async Task AnEngineOrCloudFailureIsRetried()
    {
        var rig = new Rig { Answer = _ => Task.FromResult(new PullResult(null, "upload: Transient", Retryable: true)) };
        Assert.Equal("retry", (await rig.RunAsync(new JsonObject())).State);
        var none = new Rig { NoEngine = true };
        Assert.Equal("retry", (await none.RunAsync(new JsonObject())).State);
        var thrown = new Rig { Answer = _ => throw new InvalidOperationException("the sync engine is not running") };
        Assert.Equal("retry", (await thrown.RunAsync(new JsonObject())).State);
    }

    [Fact]
    public async Task APullNeverWaitsPastItsDeadline()
    {
        var rig = new Rig { Answer = async ct => { await Task.Delay(Timeout.Infinite, ct); return new PullResult(null); } };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await rig.RunAsync(new JsonObject { ["tables"] = new JsonArray("Catalog_X"), ["deadline_ms"] = 200 });
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal("failed", r.State);
        Assert.Equal("timeout", (string?)r.Error!["code"]);
        Assert.Contains("deadline", (string?)r.Result!["error"]);
    }

    [Fact]
    public async Task ABadPayloadNeverReachesTheEngine()
    {
        var rig = new Rig();
        var r = await rig.RunAsync(new JsonObject { ["tables"] = new JsonArray() });
        Assert.Equal("failed", r.State);
        Assert.Equal(CommandCodes.InvalidPayload, (string?)r.Error!["code"]);
        Assert.Empty(rig.Pulls);
    }
}
