namespace OneC.Desktop.Services;

/// <summary>
/// C5: "Start with Windows" is ON after the first run (old Connector: <c>ensure_startup_entry</c> on every launch), so
/// sync comes back by itself after a reboot or an RDP re-login. Decided once per data folder: a user who turns it off
/// keeps it off. A development copy with its own data folder (<c>AIBA_CONNECTOR_DATA</c>) never takes the Run entry,
/// which is one per Windows user and belongs to the installed app. Pure; unit-tested.
/// </summary>
public static class AutostartDefault
{
    /// <summary>The ui.json key that records the first-run decision.</summary>
    public const string Key = "autostartDefaulted";

    /// <param name="decidedBefore">ui.json already has <see cref="Key"/>.</param>
    /// <param name="devCopy">AIBA_CONNECTOR_DATA is set.</param>
    /// <param name="alreadyOn">The Run entry exists.</param>
    /// <returns>Enable = write the Run entry now; Remember = record the decision.</returns>
    public static (bool Enable, bool Remember) Decide(bool decidedBefore, bool devCopy, bool alreadyOn) =>
        decidedBefore || devCopy ? (false, false) : (!alreadyOn, true);
}
