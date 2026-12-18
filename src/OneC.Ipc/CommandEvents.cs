using System.Globalization;
using System.Text.Json.Nodes;

namespace OneC.Ipc;

/// <summary>
/// A structured command error (IPC_CONTRACT.md §9). It IS the host's <see cref="IpcError"/> — same fields, same JSON — plus
/// a stable <see cref="Code"/> for refusals the Connector itself raises before 1C is reached, and <see cref="Started"/> for a
/// retry: false only when the request certainly never began (Busy), true when it may be inside 1C. The wire form is a
/// superset of what the Connector already reported, so the module reads it unchanged.
/// </summary>
public sealed record CommandError(IpcError Error, string? Code = null, bool? Started = null)
{
    /// <summary>Repeating later can succeed — not an answer to report as final.</summary>
    public static bool IsRetryable(IpcError e) =>
        e.Retryable || e.HostFatal || e.Layer is Layers.Transport or Layers.Busy or Layers.Timeout or Layers.Cancelled;

    /// <summary>A host or transport error. For a write v2 step a retryable one carries <see cref="Started"/>.</summary>
    public static CommandError FromHost(IpcError e, bool v2) => new(e, null, v2 && IsRetryable(e) ? e.Layer != Layers.Busy : null);

    /// <summary>The Connector refused the command itself, before anything reached 1C: <see cref="Started"/> is false.</summary>
    public static CommandError Refused(string code, string message) => new(IpcError.Of(Layers.Validation, message), code, false);

    /// <summary>Refused for these reasons; the first is the <see cref="Code"/>, all are in <c>data.issues</c>. Never started.</summary>
    public static CommandError Refused(IReadOnlyList<CommandIssue> issues) => new(
        IpcError.Of(Layers.Validation, string.Join("; ", issues.Select(i => i.Message))) with
        {
            Data = new JsonObject { ["issues"] = new JsonArray(issues.Select(i => (JsonNode)i.ToJson()).ToArray()) }
        }, issues[0].Code, false);

    public JsonObject ToJson()
    {
        var o = IpcJson.ToNode(Error)!.AsObject();
        if (Code is not null) o["code"] = Code;
        if (Started is { } s) o["started"] = s;
        return o;
    }
}

public enum CommandOutcome { Succeeded, Failed, Retry }

/// <summary>The command has been accepted and will start: it parsed, this Connector can run it, and its deadline has not passed.</summary>
public sealed record CommandAck(CommandIdentity Identity, DateTimeOffset At, string Machine, string AppVersion, int EffectiveTimeoutMs,
                                DateTimeOffset? ExpiresAt)
{
    public JsonObject ToJson()
    {
        var o = Event(Identity, "ack", At);
        o["machine"] = Machine;
        o["appVersion"] = AppVersion;
        o["effectiveTimeoutMs"] = EffectiveTimeoutMs;
        if (ExpiresAt is { } e) o["expiresAt"] = e.ToString("O", CultureInfo.InvariantCulture);
        return o;
    }

    internal static JsonObject Event(CommandIdentity id, string type, DateTimeOffset at)
    {
        var o = id.ToJson();
        o["v"] = CommandWire.CurrentVersion;
        o["type"] = type;
        o["at"] = at.ToString("O", CultureInfo.InvariantCulture);
        return o;
    }
}

/// <summary>Phase names of <see cref="CommandProgress"/>. Open: a consumer must ignore a phase it does not know.</summary>
public static class CommandPhases
{
    /// <summary>The request has gone to the host (1C may now be working).</summary>
    public const string Dispatched = "dispatched";

    /// <summary>A multi-part command (metadata.refresh) is sending part <c>Done</c> of <c>Total</c> to the cloud.</summary>
    public const string Uploading = "uploading";
}

/// <summary>A running command's live note: <see cref="Seq"/> rises by one per note of one attempt.</summary>
public sealed record CommandProgress(CommandIdentity Identity, int Seq, DateTimeOffset At, string Phase, string? Message = null, int? Done = null,
                                     int? Total = null)
{
    public JsonObject ToJson()
    {
        var o = CommandAck.Event(Identity, "progress", At);
        o["seq"] = Seq;
        o["phase"] = Phase;
        if (Message is not null) o["message"] = Message;
        if (Done is { } d) o["done"] = d;
        if (Total is { } t) o["total"] = t;
        return o;
    }
}

/// <summary>
/// The final answer of one attempt: <c>succeeded</c> with a result, <c>failed</c> with an error, or (write v2 steps only)
/// <c>retry</c> with a retryable error. <see cref="ToReport"/> is exactly what the result route takes today.
/// </summary>
public sealed record CommandResult(CommandIdentity Identity, CommandOutcome State, DateTimeOffset? StartedAt, DateTimeOffset FinishedAt, long ElapsedMs,
                                   JsonNode? Result, CommandError? Error)
{
    public static string Name(CommandOutcome s) => s switch { CommandOutcome.Succeeded => "succeeded", CommandOutcome.Retry => "retry", _ => "failed" };

    /// <summary>The body of <c>POST …/commands/{id}/result</c> (besides the lease token): state, result, error — unchanged from v1.</summary>
    public (string State, JsonNode? Result, JsonNode? Error) ToReport() => (Name(State), Result, Error?.ToJson());

    public JsonObject ToJson()
    {
        var o = CommandAck.Event(Identity, "result", FinishedAt);
        o["state"] = Name(State);
        if (StartedAt is { } s) o["startedAt"] = s.ToString("O", CultureInfo.InvariantCulture);
        o["finishedAt"] = FinishedAt.ToString("O", CultureInfo.InvariantCulture);
        o["elapsedMs"] = ElapsedMs;
        if (Result is not null) o["result"] = Result.DeepClone();
        if (Error is not null) o["error"] = Error.ToJson();
        return o;
    }
}

/// <summary>
/// Where a command's acknowledgement, progress and result go on the Connector (a log by default). The cloud copy is not
/// this sink's job: for a v2 row the runner itself posts the ack (and waits for it) and the progress (never waited for)
/// to the module's event route, and the result to the result route (IPC_CONTRACT.md §9). A sink must not throw and must
/// not block.
/// </summary>
public interface ICommandEvents
{
    void Ack(CommandAck ack);
    void Progress(CommandProgress progress);
    void Result(CommandResult result);
}

public sealed class NullCommandEvents : ICommandEvents
{
    public static readonly NullCommandEvents Instance = new();
    public void Ack(CommandAck ack) { }
    public void Progress(CommandProgress progress) { }
    public void Result(CommandResult result) { }
}
