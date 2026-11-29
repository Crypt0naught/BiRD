using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private sealed record LocalViewerGrant(Guid Id, string HostId, string Fingerprint, DateTimeOffset Expires);
    private readonly Dictionary<string, LocalViewerGrant> localViewers = new(StringComparer.Ordinal);

    // Only the authenticated loopback administration route calls this method.
    // Use temporary credentials rather than handing the host's permanent key to UI.
    internal (int, NestReply) LocalViewer(NestCommand command)
    {
        lock (gate)
        {
            _ = Accounts;
            if (command.Op is "message-reply" or "message-reply-receipt") return HumanReply(command, null);
            if (command.Op == "activity-feed") return (200, new NestReply(RecentCodexTriggers: WorkspaceActivity(null)));
            if (command.Op == "message-feed") return (200, new NestReply(Collaboration: Collaboration.MessageFeed("", true)));
            if (command.Op == "admin-view-close")
            {
                foreach (string key in localViewers.Where(p => p.Value.Id == command.Id).Select(p => p.Key).ToArray()) localViewers.Remove(key);
                foreach (string key in panelGrants.Where(p => p.Value.Id == command.Id && p.Value.Owner is null).Select(p => p.Key).ToArray()) panelGrants.Remove(key);
                return (200, new NestReply());
            }
            var host = findHost?.Invoke(command.HostId);
            var registered = registeredHosts.FirstOrDefault(h => h.Id == command.HostId);
            if (host is null) return Error(403, "This machine is blocked or no longer enrolled.");
            if (registered is null || registered.Pending is not null || registered.Kind == "runner")
                return Error(409, "An approved desktop host check-in is required.");
            if (command.Op == "admin-view-proof")
            {
                if (!NestControlProof.ValidChallenge(command.Challenge)) return Error(400, "Invalid control challenge.");
                if (!localViewers.Values.Any(g => g.Id == command.Id && g.HostId == host.Id && ValidLocalViewer(g)))
                    return Error(403, "Reopen this Nest desktop connection.");
                return (200, new NestReply(ControlProof: NestControlProof.Issue(host.Id, host.HostKey, "Nest administrator", command.Challenge!, DateTimeOffset.UtcNow)));
            }
            if (command.Op != "admin-view-open") return Error(400, "Unknown local viewer operation.");
            foreach (string key in localViewers.Where(p => !ValidLocalViewer(p.Value)).Select(p => p.Key).ToArray()) localViewers.Remove(key);
            if (localViewers.Count >= 128) return Error(429, "Close an existing Nest desktop connection first.");
            string access = NestProtocol.BirdSeedKeyPrefix + EndpointConfig.NewKey();
            var grant = new LocalViewerGrant(Guid.NewGuid(), host.Id, registered.Target.Fingerprint, DateTimeOffset.UtcNow.AddHours(1));
            var connection = new Connection(registered.Target.Host, registered.Target.Port, registered.Target.Fingerprint, access)
            { Cloud = [new CloudEndpoint("Nest", registered.RelayUrl, host.Id, access)],
                Route = new UriBuilder("http", registered.Target.Host).Uri.IsLoopback ? "cloud" : "local-first" };
            var profile = new NestProfile(grant.Id, host.Name, connection);
            if (!NestProtocol.ValidProfile(profile)) return Error(409, "This host has invalid connection details.");
            localViewers.Add(TokenKey(access), grant);
            return (200, new NestReply(Profiles: [profile]));
        }
    }

    private bool ValidLocalViewer(LocalViewerGrant grant) => grant.Expires > DateTimeOffset.UtcNow && findHost?.Invoke(grant.HostId) is not null &&
        registeredHosts.Any(h => h.Id == grant.HostId && h.Pending is null && h.Kind != "runner" && h.Target.Fingerprint == grant.Fingerprint);

    private Guid? LocalViewerGrantId(string hostId, string? key) => key is not null &&
        localViewers.TryGetValue(TokenKey(key), out var grant) && grant.HostId == hostId && ValidLocalViewer(grant) ? grant.Id : null;
}
