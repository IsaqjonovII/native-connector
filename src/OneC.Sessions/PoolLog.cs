namespace OneC.Sessions;

/// <summary>
/// Pool events (D55 follow-up), one line each: <c>&lt;event&gt; base=&lt;name&gt; key=value …</c>. Connect start/end/hand-off/
/// failure with its duration, session close with its reason, hung calls and their late return, failed idle probes,
/// budget refusals (when they start) and breaker transitions. Never a connection string, payload or document
/// content, and never a successful query — this runs on machines whose disk is already the bottleneck.
/// The host routes them to stderr with a <c>POOL </c> prefix; the supervisor adds its host key and pid and keeps
/// them in its event list (<c>/v1/events</c>) and its own log. No sink (tests, tools) = nothing written.
/// </summary>
public static class PoolLog
{
    public static Action<string>? Sink { get; set; }

    internal static void Write(string baseName, string evt, string details) =>
        Sink?.Invoke(details.Length == 0 ? $"{evt} base={baseName}" : $"{evt} base={baseName} {details}");
}
