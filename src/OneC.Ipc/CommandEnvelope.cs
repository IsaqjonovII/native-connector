using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OneC.Ipc;

/// <summary>
/// Who runs a command (IPC_CONTRACT.md §9). Independent of <see cref="ExecutionMode"/> and <see cref="ConnectionMethod"/>.
/// <c>relay</c> is the legacy Tauri Connector (the module's ledger already names that path <c>relay</c>).
/// </summary>
public enum Executor { Native, Relay, Cloud }

/// <summary><c>queue</c>: durable, written when the computer is back. <c>live</c>: a person waits, so it must carry an expiry.</summary>
public enum ExecutionMode { Queue, Live }

/// <summary>How the executor reaches 1C. The native Connector only speaks <see cref="Com"/>.</summary>
public enum ConnectionMethod { Com, Odata, HttpService, OneUz }

/// <summary>The wire spelling of the command contract's enums. Exact, lower-case, never guessed.</summary>
public static class CommandWire
{
    /// <summary>A lease row with no <c>v</c>: the v1 row (commandId, kind, partition, payload, attempt, leaseToken, writeId).</summary>
    public const int LegacyVersion = 1;

    /// <summary>The typed envelope: the same row plus <c>operationId, tenant, executor, mode, method, deadline, stepIndex, stepCount</c>.</summary>
    public const int CurrentVersion = 2;

    private static readonly (string Name, Executor Value)[] Executors = [("native", Executor.Native), ("relay", Executor.Relay), ("cloud", Executor.Cloud)];
    private static readonly (string Name, ExecutionMode Value)[] Modes = [("queue", ExecutionMode.Queue), ("live", ExecutionMode.Live)];
    private static readonly (string Name, ConnectionMethod Value)[] Methods =
        [("com", ConnectionMethod.Com), ("odata", ConnectionMethod.Odata), ("http_service", ConnectionMethod.HttpService), ("oneuz", ConnectionMethod.OneUz)];

    public static string Name(Executor e) => Executors.First(x => x.Value == e).Name;
    public static string Name(ExecutionMode m) => Modes.First(x => x.Value == m).Name;
    public static string Name(ConnectionMethod m) => Methods.First(x => x.Value == m).Name;

    public static bool TryParse(string? s, out Executor e) { e = default; foreach (var x in Executors) if (x.Name == s) { e = x.Value; return true; } return false; }
    public static bool TryParse(string? s, out ExecutionMode m) { m = default; foreach (var x in Modes) if (x.Name == s) { m = x.Value; return true; } return false; }
    public static bool TryParse(string? s, out ConnectionMethod m) { m = default; foreach (var x in Methods) if (x.Name == s) { m = x.Value; return true; } return false; }
}

/// <summary>Stable machine-readable codes of a refused command. Part of the contract: a caller may switch on them.</summary>
public static class CommandCodes
{
    public const string UnsupportedVersion = "unsupported_version";
    public const string MissingField = "missing_field";
    public const string InvalidField = "invalid_field";
    public const string PayloadNotObject = "payload_not_object";
    public const string PayloadTooLarge = "payload_too_large";
    public const string LiveNeedsDeadline = "live_needs_deadline";
    public const string DeadlinePassed = "deadline_passed";
    public const string WrongExecutor = "wrong_executor";
    /// <summary>The row names a connection this runner does not serve (a misrouted command): never run on the wrong base.</summary>
    public const string WrongConnection = "wrong_connection";
    public const string UnsupportedMethod = "unsupported_method";
    public const string CapabilityMissing = "capability_missing";
    public const string InvalidPayload = "invalid_payload";
}

/// <summary>One thing wrong with a command: a stable <see cref="Code"/>, the offending <see cref="Field"/>, a human <see cref="Message"/>.</summary>
public sealed record CommandIssue(string Code, string? Field, string Message)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["code"] = Code, ["message"] = Message };
        if (Field is not null) o["field"] = Field;
        return o;
    }
}

/// <summary>
/// When a command may start and how long it may run. <see cref="ExpiresAt"/> is "do not START after" — a write already
/// inside 1C is never cut by it (it would turn a landed write into an unknown one); <see cref="TimeoutMs"/> is the run
/// limit once started (the host's own deadline).
/// </summary>
public sealed record CommandDeadline(DateTimeOffset? ExpiresAt, int? TimeoutMs)
{
    public const int MinTimeoutMs = 1_000;

    public bool Expired(DateTimeOffset now) => ExpiresAt is { } e && now >= e;

    public JsonObject ToJson()
    {
        var o = new JsonObject();
        if (ExpiresAt is { } e) o["expiresAt"] = e.ToString("O", CultureInfo.InvariantCulture);
        if (TimeoutMs is { } t) o["timeoutMs"] = t;
        return o;
    }
}

/// <summary>The outcome of <see cref="CommandEnvelope.Parse"/>: the typed command, or every reason it was refused.</summary>
public sealed record CommandParse(CommandEnvelope? Envelope, IReadOnlyList<CommandIssue> Issues)
{
    public bool Ok => Envelope is not null;
}

/// <summary>
/// The typed native command (IPC_CONTRACT.md §9): what a lease row says, with each dimension its own field — stable
/// operation and step identity, tenant and base, <see cref="Executor"/>, <see cref="Mode"/>, <see cref="Method"/>, the
/// operation type (<see cref="Kind"/>) and its <see cref="Payload"/>, <see cref="Deadline"/>, <see cref="Attempt"/>.
/// Built only by <see cref="Parse"/>, which treats the row as untrusted. A row without <c>v</c> is the v1 lease row and
/// normalises to executor native, method com, mode queue, operation = its write (or its own command).
/// </summary>
public sealed record CommandEnvelope
{
    public int Version { get; init; } = CommandWire.CurrentVersion;

    /// <summary>The business operation this step belongs to; the same on every step and every attempt (the module's <c>writeId</c>).</summary>
    public required string OperationId { get; init; }

    /// <summary>This step; the wire's <c>commandId</c>, and the key of its result route.</summary>
    public required string StepId { get; init; }

    public int StepIndex { get; init; }
    public int StepCount { get; init; } = 1;

    /// <summary>The AIBA tenant. Required in v2; unknown (null) on a v1 row — the authenticated lease route is per tenant.</summary>
    public string? Tenant { get; init; }

    /// <summary>The cloud's connection id (the lease row's <c>oneCId</c>, else the partition).</summary>
    public required string ConnectionId { get; init; }

    public required string Partition { get; init; }

    /// <summary>The Connector's own name for the base. Never on the wire in; set locally by the runner.</summary>
    public string? BaseName { get; init; }

    public Executor Executor { get; init; } = Executor.Native;
    public ExecutionMode Mode { get; init; } = ExecutionMode.Queue;
    public ConnectionMethod Method { get; init; } = ConnectionMethod.Com;

    /// <summary>The operation type: <c>document.create</c>, <c>document.post</c>, <c>document.get</c>, <c>metadata.refresh</c>, …</summary>
    public required string Kind { get; init; }

    public required JsonObject Payload { get; init; }
    public CommandDeadline Deadline { get; init; } = new(null, null);

    /// <summary>1-based delivery count of this step; the module raises it each time it hands the step out again.</summary>
    public int Attempt { get; init; } = 1;

    /// <summary>
    /// The module proved this is the first delivery of the step and its write was never retried, so nothing an earlier
    /// attempt wrote can exist: a create may trust its fast date-window marker check. Absent = not proven (full check).
    /// </summary>
    public bool FirstAttempt { get; init; }

    /// <summary>The lease's secret. A transport detail: never in <see cref="Identity"/>, never logged, never in an event.</summary>
    public required string LeaseToken { get; init; }

    public string? WriteId { get; init; }

    public CommandIdentity Identity => new(OperationId, StepId, StepIndex, StepCount, Tenant, ConnectionId, Partition, BaseName,
                                           Mode, Executor, Method, Kind, Attempt);

    /// <summary>Largest payload the boundary accepts: half a pipe frame, so the host request around it always fits.</summary>
    public const int MaxPayloadBytes = Frames.MaxFrameBytes / 2;

    private const int MaxText = 200;
    private const int MaxAttempt = 1_000;
    private const int MaxSteps = 10;
    public const int MaxTimeoutMs = IpcRequest.MaxDeadlineMs;

    private static readonly Regex KindShape = new(@"^[A-Za-z][A-Za-z0-9._]{0,99}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}:\d{2})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Validates a lease row (untrusted) and types it. Pure. Collects every violation, not just the first. A <c>v</c> this
    /// build does not know is refused outright — its meaning is unknown, so nothing else is read.
    /// Required from v2: operationId, tenant, oneCId, executor, mode, method, attempt, payload. Always: commandId, kind,
    /// leaseToken, a connection (oneCId or partition); a live command also needs <c>deadline.expiresAt</c>.
    /// </summary>
    public static CommandParse Parse(JsonObject row)
    {
        var issues = new List<CommandIssue>();
        int version = CommandWire.LegacyVersion;
        if (row["v"] is { } vn)
        {
            if (!TryInt(vn, out version) || version is < CommandWire.LegacyVersion or > CommandWire.CurrentVersion)
                return new(null, [new(CommandCodes.UnsupportedVersion, "v",
                    $"command contract version {vn.ToJsonString()} is not supported (this build speaks {CommandWire.LegacyVersion}..{CommandWire.CurrentVersion})")]);
        }
        bool v2 = version >= CommandWire.CurrentVersion;

        string? Text(string key, bool required, int max = MaxText)
        {
            var n = row[key];
            if (n is null) { if (required) issues.Add(new(CommandCodes.MissingField, key, $"{key} is required")); return null; }
            if (n is not JsonValue jv || jv.GetValueKind() != JsonValueKind.String || !jv.TryGetValue(out string? s))
            { issues.Add(new(CommandCodes.InvalidField, key, $"{key} must be a string")); return null; }
            if (s.Length == 0) { if (required) issues.Add(new(CommandCodes.MissingField, key, $"{key} must not be empty")); return null; }
            if (s.Length > max || s.Any(char.IsControl)) { issues.Add(new(CommandCodes.InvalidField, key, $"{key} is too long or has control characters")); return null; }
            return s;
        }
        bool Int(JsonObject o, string key, string path, int min, int max, int dflt, bool required, out int value)
        {
            value = dflt;
            var n = o[key];
            if (n is null) { if (required) issues.Add(new(CommandCodes.MissingField, path, $"{path} is required")); return false; }
            if (!TryInt(n, out value) || value < min || value > max)
            { value = dflt; issues.Add(new(CommandCodes.InvalidField, path, $"{path} must be an integer in {min}..{max}")); return false; }
            return true;
        }
        T Choice<T>(string key, bool required, T dflt, TryEnum<T> parse)
        {
            string? s = Text(key, required, 32);
            if (s is null) return dflt;
            if (parse(s, out var v)) return v;
            issues.Add(new(CommandCodes.InvalidField, key, $"{key} '{s}' is not one of the contract's values"));
            return dflt;
        }

        string? commandId = Text("commandId", true);
        string? kind = Text("kind", true, 100);
        if (kind is not null && !KindShape.IsMatch(kind)) issues.Add(new(CommandCodes.InvalidField, "kind", "kind must look like document.create"));
        string? writeId = Text("writeId", false);
        string? operationId = Text("operationId", v2) ?? writeId ?? commandId;
        string? tenant = Text("tenant", v2, 64);
        // v2: the connection is named explicitly, never inferred from the partition or the wrapper that delivered the row.
        string? oneCId = Text("oneCId", v2);
        string? partition = Text("partition", false);
        if (oneCId is null && partition is null) issues.Add(new(CommandCodes.MissingField, "partition", "partition (or oneCId) is required"));
        string? leaseToken = Text("leaseToken", true, 512);
        var executor = Choice<Executor>("executor", v2, Executor.Native, CommandWire.TryParse);
        var mode = Choice<ExecutionMode>("mode", v2, ExecutionMode.Queue, CommandWire.TryParse);
        var method = Choice<ConnectionMethod>("method", v2, ConnectionMethod.Com, CommandWire.TryParse);
        Int(row, "attempt", "attempt", 1, MaxAttempt, 1, v2, out int attempt);
        Int(row, "stepIndex", "stepIndex", 0, MaxSteps - 1, 0, false, out int stepIndex);
        Int(row, "stepCount", "stepCount", 1, MaxSteps, 1, false, out int stepCount);
        if (stepIndex >= stepCount) issues.Add(new(CommandCodes.InvalidField, "stepIndex", "stepIndex must be below stepCount"));
        bool firstAttempt = false;
        if (row["firstAttempt"] is { } fa)
        {
            if (fa is JsonValue fv && fv.GetValueKind() is JsonValueKind.True or JsonValueKind.False) firstAttempt = fv.GetValue<bool>();
            else issues.Add(new(CommandCodes.InvalidField, "firstAttempt", "firstAttempt must be a boolean"));
        }

        DateTimeOffset? expiresAt = null;
        int? timeoutMs = null;
        if (row["deadline"] is { } dn)
        {
            if (dn is not JsonObject d) issues.Add(new(CommandCodes.InvalidField, "deadline", "deadline must be an object"));
            else
            {
                if (d["expiresAt"] is { } en)
                {
                    if (en is JsonValue ev && ev.GetValueKind() == JsonValueKind.String && ev.TryGetValue(out string? es) && HasOffset.IsMatch(es)
                        && DateTimeOffset.TryParse(es, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) expiresAt = at;
                    else issues.Add(new(CommandCodes.InvalidField, "deadline.expiresAt", "deadline.expiresAt must be an ISO-8601 time with an offset (Z or ±hh:mm)"));
                }
                if (Int(d, "timeoutMs", "deadline.timeoutMs", CommandDeadline.MinTimeoutMs, MaxTimeoutMs, 0, false, out int t)) timeoutMs = t;
            }
        }
        if (mode == ExecutionMode.Live && expiresAt is null)
            issues.Add(new(CommandCodes.LiveNeedsDeadline, "deadline.expiresAt", "a live command waits for a person: it must carry deadline.expiresAt"));

        JsonObject payload = new();
        switch (row["payload"])
        {
            case null when !v2: break;
            case null: issues.Add(new(CommandCodes.MissingField, "payload", "payload is required")); break;
            case JsonObject p:
                payload = p;
                if (Encoding.UTF8.GetByteCount(p.ToJsonString(IpcJson.Options)) > MaxPayloadBytes)
                    issues.Add(new(CommandCodes.PayloadTooLarge, "payload", $"payload is larger than {MaxPayloadBytes / (1024 * 1024)} MB"));
                break;
            default: issues.Add(new(CommandCodes.PayloadNotObject, "payload", "payload must be a JSON object")); break;
        }

        if (issues.Count > 0) return new(null, issues);
        return new(new CommandEnvelope
        {
            Version = version, OperationId = operationId!, StepId = commandId!, StepIndex = stepIndex, StepCount = stepCount, Tenant = tenant,
            ConnectionId = oneCId ?? partition!, Partition = partition ?? oneCId!, Executor = executor, Mode = mode, Method = method,
            Kind = kind!, Payload = payload, Deadline = new(expiresAt, timeoutMs), Attempt = attempt, LeaseToken = leaseToken!, WriteId = writeId,
            FirstAttempt = firstAttempt
        }, issues);
    }

    private delegate bool TryEnum<T>(string? s, out T value);

    private static bool TryInt(JsonNode n, out int value)
    {
        value = 0;
        return n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out value);
    }

    /// <summary>Time-dependent refusal, kept out of <see cref="Parse"/> so parsing stays pure: a command past <c>expiresAt</c> must not start.</summary>
    public CommandIssue? CheckStart(DateTimeOffset now) => Deadline.Expired(now)
        ? new(CommandCodes.DeadlinePassed, "deadline.expiresAt", $"deadline.expiresAt {Deadline.ExpiresAt:O} has passed; nothing was started")
        : null;

    /// <summary>The wire row of this command: <see cref="Parse"/> of it gives the same command. The lease token is part of the row, as on the wire.</summary>
    public JsonObject ToRow()
    {
        var row = new JsonObject
        {
            ["v"] = Version, ["operationId"] = OperationId, ["commandId"] = StepId, ["stepIndex"] = StepIndex, ["stepCount"] = StepCount,
            ["oneCId"] = ConnectionId, ["partition"] = Partition, ["executor"] = CommandWire.Name(Executor), ["mode"] = CommandWire.Name(Mode),
            ["method"] = CommandWire.Name(Method), ["kind"] = Kind, ["payload"] = Payload.DeepClone(), ["deadline"] = Deadline.ToJson(),
            ["attempt"] = Attempt, ["leaseToken"] = LeaseToken
        };
        if (Tenant is not null) row["tenant"] = Tenant;
        if (WriteId is not null) row["writeId"] = WriteId;
        if (FirstAttempt) row["firstAttempt"] = true;
        return row;
    }
}

/// <summary>
/// Who a command is, echoed on every acknowledgement, progress note and result so a caller can match them to the
/// operation and step it sent — across attempts (same operation and step, higher attempt) and across modes.
/// No payload and no lease token.
/// </summary>
public sealed record CommandIdentity(string OperationId, string StepId, int StepIndex, int StepCount, string? Tenant, string ConnectionId,
                                     string Partition, string? BaseName, ExecutionMode Mode, Executor Executor, ConnectionMethod Method,
                                     string Kind, int Attempt)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["operationId"] = OperationId, ["stepId"] = StepId, ["stepIndex"] = StepIndex, ["stepCount"] = StepCount,
            ["connectionId"] = ConnectionId, ["partition"] = Partition, ["mode"] = CommandWire.Name(Mode),
            ["executor"] = CommandWire.Name(Executor), ["method"] = CommandWire.Name(Method), ["kind"] = Kind, ["attempt"] = Attempt
        };
        if (Tenant is not null) o["tenant"] = Tenant;
        if (BaseName is not null) o["base"] = BaseName;
        return o;
    }

    /// <summary>For a row that could not be typed: what is known of it, so a refusal can still be told to the caller.</summary>
    public static CommandIdentity Unparsed(string commandId, string? writeId, string partition, string kind, int attempt) =>
        new(writeId ?? commandId, commandId, 0, 1, null, partition, partition, null, ExecutionMode.Queue, Executor.Native, ConnectionMethod.Com, kind, attempt);
}
