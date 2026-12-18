using OneC.Cloud;
using OneC.Sync.Targets.Rust;

namespace OneC.Supervisor;

/// <summary>
/// The desktop's real target: the tenant's Rust onec module on AIBA Next, reached through the BFF's
/// <c>/api/sync/v1/*</c> pipe with the signed-in user's own token (the module checks it and limits the
/// user to their companies' connections). The token is the app's AIBA Next session in its data folder,
/// refreshed through the same <see cref="CloudClient"/> on a 401 — the client coordinates that refresh
/// with the app, which uses the same session. Nothing here writes a token anywhere.
///
/// Development only for now (user 2026-10-13: "for now we only work with dev-next"): a host other than
/// <see cref="AllowedHost"/> is refused, production (<c>*.aiba.group</c>, next.aiba.uz) by construction.
/// <para>Write v2 D7: the allowed hosts are a LIST — this build's default plus the sync config's
/// <c>allowedHosts</c> — so moving a customer to another AIBA Next host is a config change the app writes,
/// not a new release. A listed host must still be the root of a known AIBA Next environment
/// (<see cref="CloudEnvironment"/>) over HTTPS: the list can only widen to AIBA's own hosts.</para>
/// </summary>
internal static class NextBackend
{
    public const string Spec = "next";
    public const string AllowedHost = "dev-next.aiba.uz";

    /// <summary>The hosts this run may sync with: the default plus the configured ones. Pure.</summary>
    public static IReadOnlyList<string> AllowedHosts(IEnumerable<string>? configured) =>
        new[] { AllowedHost }.Concat(configured ?? Array.Empty<string>())
            .Select(h => h.Trim().ToLowerInvariant()).Where(h => h.Length > 0).Distinct().ToList();

    /// <summary>
    /// Is <paramref name="root"/> a host this run may sync with? A listed host over HTTPS, or a local AIBA Next
    /// stack on this machine (plain http on loopback, the custom <c>cloud.json</c> with <c>"next": true</c>):
    /// a token sent there never leaves the machine. Pure; unit-tested.
    /// </summary>
    public static bool Allowed(Uri root, IReadOnlyList<string> hosts) =>
        (root.Scheme == Uri.UriSchemeHttps && hosts.Contains(root.Host.ToLowerInvariant()))
        || (root.Scheme == Uri.UriSchemeHttp && root.IsLoopback);

    /// <summary>
    /// What <see cref="Connect"/> opens: the sync target (one Rust connection per base), the shared session, and the
    /// device lease (C2) on the same client and credential. Deconstructs as the old (Target, Cloud) pair.
    /// </summary>
    public sealed record Connected(RustConnectionsTarget Target, CloudClient Cloud, DeviceLeaseClient Lease)
    {
        public void Deconstruct(out RustConnectionsTarget target, out CloudClient cloud) { target = Target; cloud = Cloud; }
    }

    public static Connected Connect(string sessionDir, string envKey, IReadOnlyList<string> connectionIds, HttpFaults faults,
                                     IEnumerable<string>? allowedHosts = null)
    {
        var env = CloudEnvironment.Find(sessionDir, envKey);
        if (!env.IsNext || env.Key != envKey)
            throw new ArgumentException($"sync next target: \"{envKey}\" is not an AIBA Next environment");
        var root = env.Root;
        var hosts = AllowedHosts(allowedHosts);
        if (!Allowed(root, hosts))
            throw new InvalidOperationException($"sync next target resolved to {root}: refused (allowed: {string.Join(", ", hosts)})");
        var cloud = new CloudClient(env, new SessionStore(sessionDir), DeviceId.Get());
        if (!cloud.SignedIn) throw new InvalidOperationException($"no {env.Label} session in {sessionDir}: sign in to AIBA in the app first");
        // C1/C2: AIBA refused the shared session (a 400/401 from /auth/refresh — never a 5xx or a network
        // error): the client has forgotten it, and the app is told at once, even while it sits in the tray.
        cloud.SessionEnded += (_, _) => AppSignals.SessionEnded();
        foreach (var id in connectionIds)
            if (!long.TryParse(id, out _)) throw new ArgumentException($"sync next target: connectionId must be the Rust connection id (a number), not \"{id}\"");

        faults.InnerHandler = new HttpClientHandler();
        var http = new HttpClient(faults) { BaseAddress = root, Timeout = TimeSpan.FromMinutes(5) };
        var credential = new BearerCredential(
            _ => Task.FromResult(cloud.Session?.AccessToken ?? throw new InvalidOperationException($"signed out of {env.Label}")),
            cloud.RefreshAccessAsync,
            () => cloud.CloudUnreachable);
        var lease = new DeviceLeaseClient(http, credential, DeviceId.Get(), DeviceId.InstallId(sessionDir), () => cloud.SignedIn);
        return new Connected(new RustConnectionsTarget(connectionIds.Distinct().Select(id => new RustSyncTarget(http, credential, id))), cloud, lease);
    }
}
