using Microsoft.Win32;

namespace OneC.Cloud;

/// <summary>
/// The <c>X-Device-Id</c> the old Connector sends: Windows' MachineGuid (connector
/// src-tauri/src/utils/fingerprint.rs:1-7, the machine_uid crate). Read-only registry access.
/// It only feeds the main API's audit log (spec §4).
/// </summary>
public static class DeviceId
{
    public static string Get()
    {
        try
        {
            using var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                                     .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (k?.GetValue("MachineGuid") is string g && g.Length > 0) return g;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return "unknown-device";
    }

    /// <summary>
    /// C2: this install's own id (<c>install-id</c> in the data folder, made once). MachineGuid is shared by two
    /// Windows users on one RDP box and by cloned VMs; with this id the module can tell those Connectors apart and keep
    /// one writer per connection. Never throws: an unwritable folder gives a per-run id.
    /// </summary>
    public static string InstallId(string dataDir)
    {
        string path = Path.Combine(dataDir, "install-id");
        try
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: 32 } have && Guid.TryParseExact(have, "N", out _)) return have;
            Directory.CreateDirectory(dataDir);
            bool damaged = File.Exists(path);                        // here only when missing or not an id
            string id = Guid.NewGuid().ToString("N");
            string tmp = path + "." + id + ".tmp";
            File.WriteAllText(tmp, id);
            try { File.Move(tmp, path, overwrite: damaged); }
            catch (IOException) { File.Delete(tmp); }                // another process made it first: take theirs
            string stored = File.ReadAllText(path).Trim();
            return Guid.TryParseExact(stored, "N", out _) ? stored : id;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return _runId; }
    }

    private static readonly string _runId = Guid.NewGuid().ToString("N");
}
