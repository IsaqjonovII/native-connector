using System.Text.Json.Nodes;
using OneC.Ipc;
using OneC.Supervisor;
using OneC.Sync.Abstractions;
using OneC.Sync.Targets.Rust;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// IPC_CONTRACT.md §9: the typed, versioned command/result contract of the native Connector — what a lease row may say,
/// what is refused (with which stable code, never started), and what an attempt reports.
/// </summary>
public sealed class CommandContractTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 10, 0, 0, TimeSpan.FromHours(5));

    private static JsonObject V1Row() => new()
    {
        ["commandId"] = "c-1", ["kind"] = "document.post", ["partition"] = "conn-7", ["payload"] = new JsonObject { ["docType"] = "D", ["ref"] = "r" },
        ["attempt"] = 2, ["leaseToken"] = "secret-token", ["writeId"] = "w-9"
    };

    private static JsonObject V2Row(string mode = "queue") => new()
    {
        ["v"] = 2, ["operationId"] = "op-1", ["commandId"] = "c-1", ["stepIndex"] = 1, ["stepCount"] = 3, ["tenant"] = "kansler",
        ["oneCId"] = "conn-7", ["partition"] = "conn-7", ["executor"] = "native", ["mode"] = mode, ["method"] = "com",
        ["kind"] = "document.create", ["payload"] = new JsonObject { ["docType"] = "D", ["body"] = new JsonObject(), ["post"] = true },
        ["deadline"] = new JsonObject { ["expiresAt"] = Now.AddMinutes(3).ToString("O"), ["timeoutMs"] = 30_000 },
        ["attempt"] = 1, ["leaseToken"] = "secret-token", ["writeId"] = "op-1"
    };

    private static IEnumerable<string> Codes(CommandParse p) => p.Issues.Select(i => i.Code);

    // ---------------- parsing ----------------

    [Fact]
    public void AV1RowIsTypedWithTheDefaultsItAlwaysMeant()
    {
        var p = CommandEnvelope.Parse(V1Row());
        Assert.True(p.Ok, string.Join("; ", p.Issues.Select(i => i.Message)));
        var e = p.Envelope!;
        Assert.Equal(CommandWire.LegacyVersion, e.Version);
        Assert.Equal("w-9", e.OperationId);                  // the write is the operation
        Assert.Equal("c-1", e.StepId);
        Assert.Equal((Executor.Native, ExecutionMode.Queue, ConnectionMethod.Com), (e.Executor, e.Mode, e.Method));
        Assert.Equal("conn-7", e.ConnectionId);
        Assert.Equal(2, e.Attempt);
        Assert.Null(e.Tenant);
        Assert.Null(e.Deadline.ExpiresAt);
    }

    [Fact]
    public void AV1RowWithoutAWriteIsItsOwnOperation() =>
        Assert.Equal("c-1", CommandEnvelope.Parse(new JsonObject { ["commandId"] = "c-1", ["kind"] = "test", ["partition"] = "p", ["leaseToken"] = "t" })
            .Envelope!.OperationId);

    [Fact]
    public void AV2RowKeepsEveryDimensionSeparateAndRoundTrips()
    {
        var e = CommandEnvelope.Parse(V2Row("live")).Envelope!;
        Assert.Equal(2, e.Version);
        Assert.Equal(("op-1", "c-1", 1, 3, "kansler"), (e.OperationId, e.StepId, e.StepIndex, e.StepCount, e.Tenant));
        Assert.Equal((Executor.Native, ExecutionMode.Live, ConnectionMethod.Com), (e.Executor, e.Mode, e.Method));
        Assert.Equal(Now.AddMinutes(3), e.Deadline.ExpiresAt);
        Assert.Equal(30_000, e.Deadline.TimeoutMs);
        var again = CommandEnvelope.Parse(e.ToRow()).Envelope!;
        Assert.Equal(e.ToRow().ToJsonString(), again.ToRow().ToJsonString());
    }

    [Fact]
    public void FirstAttemptIsOnlyAnExplicitBooleanAndRoundTrips()
    {
        Assert.False(CommandEnvelope.Parse(V2Row()).Envelope!.FirstAttempt);
        var row = V2Row();
        row["firstAttempt"] = true;
        var e = CommandEnvelope.Parse(row).Envelope!;
        Assert.True(e.FirstAttempt);
        Assert.True(CommandEnvelope.Parse(e.ToRow()).Envelope!.FirstAttempt);
        row["firstAttempt"] = "true";
        Assert.Contains("firstAttempt", CommandEnvelope.Parse(row).Issues.Select(i => i.Field));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    public void AnUnknownVersionIsRefusedOutright(int v)
    {
        var row = V2Row();
        row["v"] = v;
        var p = CommandEnvelope.Parse(row);
        Assert.False(p.Ok);
        Assert.Equal(new[] { CommandCodes.UnsupportedVersion }, Codes(p));
    }

    [Fact]
    public void AV2RowMissingItsIdentityIsRefusedWithEveryReason()
    {
        var p = CommandEnvelope.Parse(new JsonObject { ["v"] = 2, ["commandId"] = "c", ["kind"] = "test", ["partition"] = "p", ["leaseToken"] = "t" });
        Assert.False(p.Ok);
        var fields = p.Issues.Where(i => i.Code == CommandCodes.MissingField).Select(i => i.Field).Order().ToArray();
        Assert.Equal(new[] { "attempt", "executor", "method", "mode", "oneCId", "operationId", "payload", "tenant" }, fields);
    }

    [Fact]
    public void ALiveCommandMustSayWhenItIsTooLateToStart()
    {
        var row = V2Row("live");
        row.Remove("deadline");
        Assert.Contains(CommandCodes.LiveNeedsDeadline, Codes(CommandEnvelope.Parse(row)));

        var local = V2Row("live");
        local["deadline"] = new JsonObject { ["expiresAt"] = "2026-11-26T10:03:00" };   // no offset: ambiguous
        Assert.Contains("deadline.expiresAt", CommandEnvelope.Parse(local).Issues.Select(i => i.Field));
    }

    [Fact]
    public void ValuesAreTakenAsTheyAreNeverCoerced()
    {
        var row = V2Row();
        row["attempt"] = "1";
        row["kind"] = 5;
        row["mode"] = "Queue";            // exact lower-case only
        row["method"] = "OData";
        row["payload"] = new JsonArray();
        var p = CommandEnvelope.Parse(row);
        Assert.False(p.Ok);
        Assert.Equal(new[] { "attempt", "kind", "method", "mode", "payload" }, p.Issues.Select(i => i.Field).Distinct().Order());
        Assert.Contains(CommandCodes.PayloadNotObject, Codes(p));
    }

    [Fact]
    public void AStepMustBeInsideItsOperation()
    {
        var row = V2Row();
        row["stepIndex"] = 3;
        Assert.Contains("stepIndex", CommandEnvelope.Parse(row).Issues.Select(i => i.Field));
    }

    [Fact]
    public void AnOversizedPayloadIsRefusedBeforeItReachesThePipe()
    {
        var row = V2Row();
        row["payload"] = new JsonObject { ["body"] = new string('x', CommandEnvelope.MaxPayloadBytes + 1) };
        Assert.Contains(CommandCodes.PayloadTooLarge, Codes(CommandEnvelope.Parse(row)));
    }

    [Fact]
    public void TheWireNamesAreExactAndCoverEveryConnectionMethod()
    {
        Assert.Equal(new[] { "com", "odata", "http_service", "oneuz" },
            Enum.GetValues<ConnectionMethod>().Select(CommandWire.Name));
        Assert.Equal(new[] { "native", "relay", "cloud" }, Enum.GetValues<Executor>().Select(CommandWire.Name));
        Assert.Equal(new[] { "queue", "live" }, Enum.GetValues<ExecutionMode>().Select(CommandWire.Name));
        Assert.False(CommandWire.TryParse("COM", out ConnectionMethod _));
    }

    [Fact]
    public void TheIdentityEchoedOnEveryEventCarriesNoSecretAndNoPayload()
    {
        var json = CommandEnvelope.Parse(V2Row()).Envelope!.Identity.ToJson().ToJsonString();
        Assert.DoesNotContain("secret-token", json);
        Assert.DoesNotContain("leaseToken", json);
        Assert.DoesNotContain("payload", json);
        Assert.Contains("\"operationId\":\"op-1\"", json);
    }

    [Fact]
    public void ACommandPastItsExpiryMustNotStart()
    {
        var e = CommandEnvelope.Parse(V2Row("live")).Envelope!;
        Assert.Null(e.CheckStart(Now));
        Assert.Equal(CommandCodes.DeadlinePassed, e.CheckStart(Now.AddMinutes(3))!.Code);
    }

    [Fact]
    public void ThePipeRefusesAnEnvelopeVersionItDoesNotSpeak()
    {
        Assert.Null(IpcRequest.CheckVersion(1));
        var err = IpcRequest.CheckVersion(2)!;
        Assert.Equal(Layers.Validation, err.Layer);
        Assert.Equal("unsupported_version", (string?)err.Data!["code"]);
    }

    [Fact]
    public void TheDeviceLeaseKeepsTheWholeRowForTheContract()
    {
        var row = V2Row();
        var a = DeviceLeaseClient.Parse(new JsonObject { ["commands"] = new JsonArray(row) });
        var leased = Assert.Single(a.Commands);
        var p = CommandRunner.Envelope(leased.Command);
        Assert.True(p.Ok);
        Assert.Equal("op-1", p.Envelope!.OperationId);
        Assert.Equal("kansler", p.Envelope.Tenant);
    }

    // ---------------- admission and execution ----------------

    private sealed class Recorder : ICommandEvents
    {
        public readonly List<string> Seen = new();
        public readonly List<CommandResult> Results = new();
        public CommandAck? LastAck;
        public void Ack(CommandAck ack) { Seen.Add("ack"); LastAck = ack; }
        public void Progress(CommandProgress p) => Seen.Add("progress:" + p.Phase);
        public void Result(CommandResult r) { Seen.Add("result:" + CommandResult.Name(r.State)); Results.Add(r); }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }

    private sealed record Report(string State, JsonNode? Result, JsonNode? Error);

    private sealed class Rig
    {
        public readonly List<(string Op, JsonObject Args, int DeadlineMs)> HostCalls = new();
        public readonly List<Report> Reports = new();
        public readonly Recorder Events = new();
        /// <summary>Everything in the order it happened: event posts ("post:ack", "post:progress"), host calls, reports.</summary>
        public readonly List<string> Trace = new();
        public readonly List<JsonObject> Posted = new();
        public Func<string, IpcResponse> Answer = _ => IpcResponse.Success(1, new JsonObject { ["ref"] = "new-ref" }, 5);
        /// <summary>The cloud's answer to the n-th event post (0-based) of the given type.</summary>
        public Func<string, int, CancellationToken, Task<TargetResult>> EventAnswer = (_, _, _) => Task.FromResult(new TargetResult(Outcome.Ok, 200));
        public TimeProvider? Clock;
        private readonly Dictionary<string, int> _n = new();

        public CommandRunner Runner(string? connectionId = "conn-7", DateTimeOffset? now = null, TimeSpan? eventTimeout = null) =>
            new(null!, null!, "bilim")
            {
                Events = Events, Clock = Clock ?? new FixedClock(now ?? Now), ConnectionId = connectionId,
                AckBackoff = [TimeSpan.Zero, TimeSpan.Zero], EventTimeout = eventTimeout ?? TimeSpan.FromSeconds(10),
                HostOverride = (op, args, ms, _) =>
                {
                    lock (Trace) { HostCalls.Add((op, args, ms)); Trace.Add("host"); }
                    return Task.FromResult(Answer(op));
                },
                ReportOverride = (_, state, result, error, _) =>
                {
                    lock (Trace) { Reports.Add(new(state, result?.DeepClone(), error?.DeepClone())); Trace.Add("report:" + state); }
                    return Task.FromResult(new TargetResult(Outcome.Ok, 200, null));
                },
                EventOverride = (_, evt, ct) =>
                {
                    string type = (string)evt["type"]!;
                    int n;
                    lock (Trace)
                    {
                        Posted.Add((JsonObject)evt.DeepClone());
                        Trace.Add("post:" + type);
                        n = _n.TryGetValue(type, out var k) ? k : 0;
                        _n[type] = n + 1;
                    }
                    return EventAnswer(type, n, ct);
                }
            };
    }

    /// <summary>A clock a test moves by hand.</summary>
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    [Fact]
    public async Task AnAckThatLandsAfterTheLiveDeadlineNeverStartsTheCommand()
    {
        var clock = new ManualClock(Now);
        var rig = new Rig { Clock = clock };
        rig.EventAnswer = (type, _, _) =>
        {
            if (type == "ack") clock.Now = Now.AddMinutes(4);           // the deadline is Now + 3 min
            return Task.FromResult(new TargetResult(Outcome.Ok, 200));
        };
        await rig.Runner().ExecuteAsync(Leased(V2Row("live")), CancellationToken.None);
        Assert.Empty(rig.HostCalls);
        var r = Assert.Single(rig.Reports);
        Assert.Equal("failed", r.State);
        Assert.Equal(CommandCodes.DeadlinePassed, (string?)r.Error!["code"]);
        Assert.False((bool?)r.Error["started"]);
    }

    [Fact]
    public async Task ALiveCreateTellsTheHostItsStartDeadline()
    {
        var rig = new Rig();
        await rig.Runner().ExecuteAsync(Leased(V2Row("live")), CancellationToken.None);
        Assert.Equal(Now.AddMinutes(3), DateTimeOffset.Parse((string)Assert.Single(rig.HostCalls).Args["startBy"]!));
        var queued = new Rig();
        await queued.Runner().ExecuteAsync(Leased(V2Row("queue")), CancellationToken.None);
        Assert.Null(Assert.Single(queued.HostCalls).Args["startBy"]);
    }

    [Fact]
    public async Task EveryLiveMutationTellsTheHostItsStartDeadlineAndAReadDoesNot()
    {
        JsonObject Row(string kind, JsonObject payload) { var r = V2Row("live"); r["kind"] = kind; r["payload"] = payload; return r; }
        var post = new Rig();
        await post.Runner().ExecuteAsync(Leased(Row("document.post", new JsonObject { ["docType"] = "D", ["ref"] = "r" })), CancellationToken.None);
        Assert.Equal(Now.AddMinutes(3), DateTimeOffset.Parse((string)Assert.Single(post.HostCalls).Args["startBy"]!));
        var read = new Rig();
        await read.Runner().ExecuteAsync(Leased(Row("document.get", new JsonObject { ["docType"] = "D", ["ref"] = "r" })), CancellationToken.None);
        Assert.Null(Assert.Single(read.HostCalls).Args["startBy"]);
        // The preflight writes nothing: the host's validate op, its docType and body, and no start deadline.
        var check = new Rig();
        await check.Runner().ExecuteAsync(Leased(Row("document.validate", new JsonObject { ["docType"] = "D", ["body"] = new JsonObject { ["Дата"] = "2026-12-02" } })),
                                          CancellationToken.None);
        var call = Assert.Single(check.HostCalls);
        Assert.Equal(Ops.Validate, call.Op);
        Assert.Equal("D", (string?)call.Args["docType"]);
        Assert.Equal("2026-12-02", (string?)call.Args["body"]!["Дата"]);
        Assert.Null(call.Args["startBy"]);
        Assert.False(CommandRunner.IsWrite("document.validate"));
    }

    /// <summary>A clock that moves on by <paramref name="step"/> every time it is read.</summary>
    private sealed class SteppingClock(DateTimeOffset start, TimeSpan step) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() { var n = _now; _now += step; return n.ToUniversalTime(); }
    }

    private static RustSyncTarget.LeasedCommand Leased(JsonObject row, string? partition = null) =>
        RustSyncTarget.ReadLeased(row, partition)!;

    [Fact]
    public async Task AV1CommandRunsAsBeforeAndIsAcknowledgedProgressedAndAnswered()
    {
        var rig = new Rig();
        await rig.Runner(connectionId: null).ExecuteAsync(Leased(V1Row()), CancellationToken.None);
        var call = Assert.Single(rig.HostCalls);
        Assert.Equal((Ops.Post, 240_000), (call.Op, call.DeadlineMs));
        var r = Assert.Single(rig.Reports);
        Assert.Equal("succeeded", r.State);
        Assert.Equal("new-ref", (string?)r.Result!["ref"]);
        Assert.Null(r.Error);
        Assert.Equal(new[] { "ack", "progress:dispatched", "result:succeeded" }, rig.Events.Seen);
        Assert.Equal("w-9", rig.Events.Results[0].Identity.OperationId);
        Assert.Equal("bilim", rig.Events.Results[0].Identity.BaseName);
    }

    [Fact]
    public async Task TheCommandsOwnRunLimitIsTheHostDeadline()
    {
        var rig = new Rig();
        await rig.Runner().ExecuteAsync(Leased(V2Row("live")), CancellationToken.None);
        Assert.Equal(30_000, Assert.Single(rig.HostCalls).DeadlineMs);
        Assert.Equal(30_000, rig.Events.LastAck!.EffectiveTimeoutMs);
        Assert.Equal(ExecutionMode.Live, rig.Events.LastAck.Identity.Mode);
    }

    [Fact]
    public async Task OnlyAProvenFirstDeliveryLetsACreateSkipTheFullMarkerCheck()
    {
        var rig = new Rig();
        await rig.Runner().ExecuteAsync(Leased(V2Row()), CancellationToken.None);
        Assert.Null(Assert.Single(rig.HostCalls).Args["firstAttempt"]);

        var first = V2Row();
        first["firstAttempt"] = true;
        var rig2 = new Rig();
        await rig2.Runner().ExecuteAsync(Leased(first), CancellationToken.None);
        Assert.True((bool)Assert.Single(rig2.HostCalls).Args["firstAttempt"]!);
    }

    [Fact]
    public async Task ALiveCommandPastItsExpiryIsRefusedAndNeverStarted()
    {
        var rig = new Rig();
        await rig.Runner(now: Now.AddMinutes(5)).ExecuteAsync(Leased(V2Row("live")), CancellationToken.None);
        Assert.Empty(rig.HostCalls);
        var r = Assert.Single(rig.Reports);
        Assert.Equal("failed", r.State);
        Assert.Equal(CommandCodes.DeadlinePassed, (string?)r.Error!["code"]);
        Assert.False((bool?)r.Error["started"]);
        Assert.Equal(new[] { "result:failed" }, rig.Events.Seen);   // no ack: it was never accepted
    }

    [Theory]
    [InlineData("executor", "relay", CommandCodes.WrongExecutor)]
    [InlineData("executor", "cloud", CommandCodes.WrongExecutor)]
    [InlineData("method", "odata", CommandCodes.UnsupportedMethod)]
    [InlineData("method", "oneuz", CommandCodes.UnsupportedMethod)]
    [InlineData("oneCId", "conn-other", CommandCodes.WrongConnection)]
    [InlineData("kind", "document.delete", CommandCodes.CapabilityMissing)]
    public async Task ACommandThisConnectorMustNotRunIsRefusedWithItsCode(string field, string value, string code)
    {
        var rig = new Rig();
        var row = V2Row();
        row[field] = value;
        await rig.Runner().ExecuteAsync(Leased(row), CancellationToken.None);
        Assert.Empty(rig.HostCalls);
        var r = Assert.Single(rig.Reports);
        Assert.Equal("failed", r.State);
        Assert.Equal(code, (string?)r.Error!["code"]);
        Assert.Equal("Validation", (string?)r.Error["layer"]);
        Assert.False((bool?)r.Error["started"]);
    }

    [Fact]
    public async Task AMalformedRowIsReportedWithEveryReasonNotDropped()
    {
        var rig = new Rig();
        var row = V2Row();
        row["payload"] = new JsonArray();
        row["mode"] = "later";
        await rig.Runner().ExecuteAsync(Leased(row), CancellationToken.None);
        Assert.Empty(rig.HostCalls);
        var r = Assert.Single(rig.Reports);
        Assert.Equal("failed", r.State);
        var issues = (JsonArray)r.Error!["data"]!["issues"]!;
        Assert.Equal(2, issues.Count);
        Assert.Equal("op-1", rig.Events.Results[0].Identity.OperationId);   // the write it belonged to is still named
    }

    [Theory]
    [InlineData("Timeout", true)]
    [InlineData("Transport", true)]
    [InlineData("Busy", false)]
    public async Task AWriteStepThatMayHaveLandedSaysSo(string layer, bool started)
    {
        var rig = new Rig { Answer = _ => IpcResponse.Failure(1, IpcError.Of(layer, "x"), 0) };
        await rig.Runner().ExecuteAsync(Leased(V2Row()), CancellationToken.None);
        var r = Assert.Single(rig.Reports);
        Assert.Equal("retry", r.State);
        Assert.Equal(started, (bool?)r.Error!["started"]);
        Assert.Equal(layer, (string?)r.Error["layer"]);
    }

    /// <summary>v1: an outcome that may have landed is never reported as safe — the module holds it uncertain.</summary>
    [Theory]
    [InlineData(Layers.Timeout)]
    [InlineData(Layers.Transport)]
    [InlineData(Layers.Cancelled)]
    public async Task AV1OutcomeThatMayHaveLandedIsNotReported(string layer)
    {
        var row = V1Row();
        row.Remove("writeId");
        var rig = new Rig { Answer = _ => IpcResponse.Failure(1, IpcError.Of(layer, "x"), 0) };
        await rig.Runner().ExecuteAsync(Leased(row), CancellationToken.None);
        Assert.Single(rig.HostCalls);
        Assert.Empty(rig.Reports);
        var local = Assert.Single(rig.Events.Results);
        Assert.Equal("retry", CommandResult.Name(local.State));
        Assert.True(local.Error!.Started);                            // the local record says "may be inside 1C"
    }

    [Fact]
    public async Task AV1RetryableRuntimeOrDeadHostIsNotReportedEither()
    {
        var row = V1Row();
        row.Remove("writeId");
        foreach (var e in new[] { IpcError.Of(Layers.Runtime, "lock") with { Retryable = true }, IpcError.Of(Layers.Host, "died") with { HostFatal = true } })
        {
            var rig = new Rig { Answer = _ => IpcResponse.Failure(1, e, 0) };
            await rig.Runner().ExecuteAsync(Leased(row), CancellationToken.None);
            Assert.Empty(rig.Reports);
        }
    }

    /// <summary>v1: only a proven not-started Busy is reported, as retry with started:false, so the module can requeue it.</summary>
    [Fact]
    public async Task AV1BusyIsReportedAsANotStartedRetry()
    {
        var row = V1Row();
        row.Remove("writeId");
        var rig = new Rig { Answer = _ => IpcResponse.Failure(1, IpcError.Of(Layers.Busy, "gate full"), 0) };
        await rig.Runner().ExecuteAsync(Leased(row), CancellationToken.None);
        var r = Assert.Single(rig.Reports);
        Assert.Equal("retry", r.State);
        Assert.Null(r.Result);
        Assert.False((bool?)r.Error!["started"]);
        Assert.Equal("Busy", (string?)r.Error["layer"]);
    }

    [Fact]
    public async Task AV2RowWithoutItsConnectionIsRefusedBeforeTheHost()
    {
        var rig = new Rig();
        var row = V2Row();
        row.Remove("oneCId");                                         // per-connection lease: the wrapper's partition must not stand in
        await rig.Runner().ExecuteAsync(Leased(row, "conn-7"), CancellationToken.None);
        Assert.Empty(rig.HostCalls);
        var r = Assert.Single(rig.Reports);
        Assert.Equal("failed", r.State);
        Assert.Equal(CommandCodes.MissingField, (string?)r.Error!["code"]);
        Assert.Equal("oneCId", (string?)r.Error["data"]!["issues"]![0]!["field"]);
        Assert.False((bool?)r.Error["started"]);
    }

    [Fact]
    public async Task AV2RowOnARunnerWithNoKnownConnectionIsRefused()
    {
        var rig = new Rig();
        await rig.Runner(connectionId: null).ExecuteAsync(Leased(V2Row()), CancellationToken.None);
        Assert.Empty(rig.HostCalls);
        Assert.Equal(CommandCodes.WrongConnection, (string?)Assert.Single(rig.Reports).Error!["code"]);
    }

    [Fact]
    public async Task AV2DeviceRowForAnotherConnectionIsRefused()
    {
        var rig = new Rig();
        var row = V2Row();
        row["oneCId"] = "conn-8";
        var device = Assert.Single(DeviceLeaseClient.Parse(new JsonObject { ["commands"] = new JsonArray(row) }).Commands);
        await rig.Runner(connectionId: "conn-7").ExecuteAsync(device.Command, CancellationToken.None);
        Assert.Empty(rig.HostCalls);
        Assert.Equal(CommandCodes.WrongConnection, (string?)Assert.Single(rig.Reports).Error!["code"]);
    }

    [Fact]
    public async Task AV1RowWithoutOneCIdStillRunsOnAKnownConnection()
    {
        var rig = new Rig();
        await rig.Runner(connectionId: "conn-7").ExecuteAsync(Leased(V1Row()), CancellationToken.None);
        Assert.Single(rig.HostCalls);
        Assert.Equal("succeeded", Assert.Single(rig.Reports).State);
    }

    [Fact]
    public async Task A1CRefusalIsFinalWithItsOwnText()
    {
        var rig = new Rig { Answer = _ => IpcResponse.Failure(1, IpcError.Of(Layers.Runtime, "Период закрыт"), 0) };
        await rig.Runner().ExecuteAsync(Leased(V2Row()), CancellationToken.None);
        var r = Assert.Single(rig.Reports);
        Assert.Equal("failed", r.State);
        Assert.Equal("Период закрыт", (string?)r.Error!["message"]);
        Assert.Null(r.Error["started"]);          // a final answer, not a retry
    }

    [Fact]
    public void TheLogNeverHoldsTheLeaseTokenOrThePayload()
    {
        var w = new StringWriter();
        var log = new LogCommandEvents(w);
        var e = CommandEnvelope.Parse(V2Row()).Envelope!;
        log.Ack(new CommandAck(e.Identity, Now, "PC", "1.0.0", 30_000, e.Deadline.ExpiresAt));
        log.Result(new CommandResult(e.Identity, CommandOutcome.Failed, Now, Now, 0, null, CommandError.Refused("x", "nope")));
        string text = w.ToString();
        Assert.Contains("op=op-1", text);
        Assert.Contains("queue/native/com", text);
        Assert.DoesNotContain("secret-token", text);
        Assert.DoesNotContain("body", text);
    }

    // ---------------- ack gate and progress forwarding (module route …/commands/{id}/events) ----------------

    private static TargetResult Refused(string code) => new(Outcome.Validation, 409, code);
    private static TargetResult Lost() => new(Outcome.Transient, null, "connection reset");

    [Fact]
    public async Task AV2CommandStartsOnlyAfterTheCloudStoredItsAckAndItsProgressGoesUp()
    {
        var rig = new Rig();
        var runner = rig.Runner();
        await runner.ExecuteAsync(Leased(V2Row()), CancellationToken.None);
        await runner.DrainProgressAsync();
        // Progress goes up in the background (its place relative to the report is not fixed); the ack is first.
        Assert.Equal(new[] { "post:ack", "host", "report:succeeded" }, rig.Trace.Where(t => t != "post:progress"));
        Assert.Equal(1, rig.Trace.Count(t => t == "post:progress"));
        var ack = rig.Posted[0];
        // The identity the module checks: tenant, base, operation, step, attempt, dimensions.
        Assert.Equal(("kansler", "conn-7", "op-1", "c-1", 1), ((string?)ack["tenant"], (string?)ack["connectionId"], (string?)ack["operationId"], (string?)ack["stepId"], (int)ack["attempt"]!));
        Assert.Equal(("queue", "native", "com", 2), ((string?)ack["mode"], (string?)ack["executor"], (string?)ack["method"], (int)ack["v"]!));
        Assert.Null(ack["leaseToken"]);                      // added by the target on the wire, never in the event itself
        var progress = Assert.Single(rig.Posted, p => (string?)p["type"] == "progress");
        Assert.Equal((1, "dispatched"), ((int)progress["seq"]!, (string?)progress["phase"]));
        Assert.Equal(0, runner.ProgressLost);
    }

    [Fact]
    public async Task AV1CommandNeverPostsToTheEventRoute()
    {
        var rig = new Rig();
        var runner = rig.Runner(connectionId: null);
        await runner.ExecuteAsync(Leased(V1Row()), CancellationToken.None);
        await runner.DrainProgressAsync();
        Assert.Empty(rig.Posted);
        Assert.Equal(new[] { "host", "report:succeeded" }, rig.Trace);
    }

    [Theory]
    [InlineData("lease_not_held")]
    [InlineData("wrong_tenant")]
    [InlineData("wrong_connection")]
    [InlineData("identity_mismatch")]
    [InlineData("deadline_passed")]
    [InlineData("not_v2_lease")]
    public async Task ARefusedAckIsNeverStartedAndNeverReported(string code)
    {
        var rig = new Rig { EventAnswer = (_, _, _) => Task.FromResult(Refused(code)) };
        await rig.Runner().ExecuteAsync(Leased(V2Row()), CancellationToken.None);
        Assert.Equal(new[] { "post:ack" }, rig.Trace);          // one try: a refusal is final; the module owns the state
        Assert.Empty(rig.HostCalls);
        Assert.Empty(rig.Reports);
    }

    [Fact]
    public async Task ALostAckAnswerIsAskedAgainWithTheSameAckThenStarts()
    {
        var rig = new Rig { EventAnswer = (_, n, _) => Task.FromResult(n < 2 ? Lost() : new TargetResult(Outcome.Ok, 200)) };
        var runner = rig.Runner();
        await runner.ExecuteAsync(Leased(V2Row()), CancellationToken.None);
        await runner.DrainProgressAsync();
        Assert.Equal(new[] { "post:ack", "post:ack", "post:ack", "host", "report:succeeded" }, rig.Trace.Where(t => t != "post:progress"));
        // The same ack every time (the module answers a repeat as replayed, nothing written twice).
        var acks = rig.Posted.Where(p => (string?)p["type"] == "ack").Select(p => p.ToJsonString()).Distinct();
        Assert.Single(acks);
    }

    [Fact]
    public async Task AnAckThatIsNeverConfirmedIsBoundedAndNeverStarts()
    {
        var rig = new Rig { EventAnswer = (_, _, _) => Task.FromResult(Lost()) };
        await rig.Runner().ExecuteAsync(Leased(V2Row()), CancellationToken.None);
        Assert.Equal(3, rig.Trace.Count(t => t == "post:ack"));  // AckBackoff (2) + 1 tries, then it gives up
        Assert.Empty(rig.HostCalls);
        Assert.Empty(rig.Reports);                               // the module re-queues the unacknowledged lease when it runs out
    }

    [Fact]
    public async Task AHangingAckPostTimesOutAndNeverStarts()
    {
        var rig = new Rig { EventAnswer = async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return new TargetResult(Outcome.Ok); } };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await rig.Runner(eventTimeout: TimeSpan.FromMilliseconds(50)).ExecuteAsync(Leased(V2Row()), CancellationToken.None);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
        Assert.Equal(3, rig.Trace.Count(t => t == "post:ack"));
        Assert.Empty(rig.HostCalls);
        Assert.Empty(rig.Reports);
    }

    [Fact]
    public async Task ALiveStartDeadlineThatPassesWhileTheAckIsRetriedStopsIt()
    {
        // Each clock read moves on 70 s: admitted at +0, tries at +70 s and +140 s, the third would be past the 3 min expiry.
        var rig = new Rig { Clock = new SteppingClock(Now, TimeSpan.FromSeconds(70)), EventAnswer = (_, _, _) => Task.FromResult(Lost()) };
        await rig.Runner().ExecuteAsync(Leased(V2Row("live")), CancellationToken.None);
        Assert.Equal(2, rig.Trace.Count(t => t == "post:ack"));
        Assert.Empty(rig.HostCalls);
        Assert.Empty(rig.Reports);
    }

    [Fact]
    public async Task ProgressThatCannotGoUpNeverHoldsTheCommandOrItsResult()
    {
        var rig = new Rig
        {
            EventAnswer = async (type, _, ct) =>
            {
                if (type == "ack") return new TargetResult(Outcome.Ok, 200);
                await Task.Delay(Timeout.Infinite, ct);                 // the progress post hangs (network down)
                return new TargetResult(Outcome.Ok);
            }
        };
        var runner = rig.Runner(eventTimeout: TimeSpan.FromMilliseconds(50));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await runner.ExecuteAsync(Leased(V2Row()), CancellationToken.None);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
        Assert.Equal("succeeded", Assert.Single(rig.Reports).State);   // the result is the result route's, not progress
        await runner.DrainProgressAsync();
        Assert.Equal(1, runner.ProgressLost);
    }

    [Fact]
    public async Task TheTargetPostsTheEventWithTheLeaseTokenAndWithoutTheLocalBaseName()
    {
        var api = new EventApi();
        var http = new HttpClient(api) { BaseAddress = new Uri("https://dev-next.aiba.uz/") };
        var t = new RustSyncTarget(http, new BearerCredential(_ => Task.FromResult("user-token")), "conn-7");
        var e = CommandEnvelope.Parse(V2Row()).Envelope! with { BaseName = "bilim" };
        var ack = new CommandAck(e.Identity, Now, "PC", "1.0.0", 30_000, e.Deadline.ExpiresAt).ToJson();
        Assert.Equal("bilim", (string?)ack["base"]);
        Assert.True((await t.PostCommandEventAsync(Leased(V2Row()), ack, default)).Ok);
        Assert.Equal("/api/sync/v1/connections/conn-7/commands/c-1/events", api.Path);
        var body = JsonNode.Parse(api.Body!)!;
        Assert.Equal("secret-token", (string?)body["leaseToken"]);
        Assert.Null(body["base"]);
        Assert.Equal("ack", (string?)body["type"]);
        // A module refusal is a final Validation outcome; a 503 is a passing outage.
        api.Status = System.Net.HttpStatusCode.Conflict;
        Assert.Equal(Outcome.Validation, (await t.PostCommandEventAsync(Leased(V2Row()), ack, default)).Outcome);
        api.Status = System.Net.HttpStatusCode.ServiceUnavailable;
        Assert.Equal(Outcome.Transient, (await t.PostCommandEventAsync(Leased(V2Row()), ack, default)).Outcome);
    }

    private sealed class EventApi : HttpMessageHandler
    {
        public string? Path, Body;
        public System.Net.HttpStatusCode Status = System.Net.HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Path = r.RequestUri!.AbsolutePath;
            Body = r.Content is null ? null : await r.Content.ReadAsStringAsync(ct);
            string json = Status == System.Net.HttpStatusCode.OK ? """{"acked":true}""" : """{"error":"lease_not_held","detail":"x"}""";
            return new HttpResponseMessage(Status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
