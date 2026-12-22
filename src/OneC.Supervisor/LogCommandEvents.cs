using OneC.Ipc;

namespace OneC.Supervisor;

/// <summary>
/// The Connector's own record of each command: one line when it is accepted and one with its outcome, carrying the
/// typed identity (operation, step, attempt, mode, executor, method) — never the payload, never the lease token.
/// Progress notes are not logged (a metadata refresh sends one per table). Until the module has an ack / progress
/// route, this is where they are visible.
/// </summary>
public sealed class LogCommandEvents(TextWriter? log = null) : ICommandEvents
{
    private readonly TextWriter _log = log ?? Console.Error;

    public void Ack(CommandAck ack) => Write($"ack {Who(ack.Identity)} timeout={ack.EffectiveTimeoutMs}ms" +
                                             (ack.ExpiresAt is { } e ? $" expiresAt={e:O}" : ""));

    public void Progress(CommandProgress progress) { }

    public void Result(CommandResult r) => Write($"result {Who(r.Identity)} {CommandResult.Name(r.State)} {r.ElapsedMs}ms" +
                                                 (r.Error is { } err ? $" {err.Code ?? err.Error.Layer}: {err.Error.Message}" : ""));

    private static string Who(CommandIdentity i) =>
        $"op={i.OperationId} step={i.StepId} {i.StepIndex + 1}/{i.StepCount} attempt={i.Attempt} {i.Kind} " +
        $"{CommandWire.Name(i.Mode)}/{CommandWire.Name(i.Executor)}/{CommandWire.Name(i.Method)} base={i.BaseName ?? i.ConnectionId}";

    private void Write(string line)
    {
        try { _log.WriteLine("command " + line); }
        catch (Exception) { /* a sink must not throw (ICommandEvents) */ }
    }
}
