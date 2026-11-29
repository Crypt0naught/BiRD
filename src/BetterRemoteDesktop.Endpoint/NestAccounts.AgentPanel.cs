using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private sealed record PanelGrant(Guid Id, string HostId, string? Owner, DateTimeOffset Expires);
    private readonly Dictionary<string, PanelGrant> panelGrants = new(StringComparer.Ordinal);

    internal (int, NestReply) AdminAgentPanel(NestCommand command)
    {
        lock (gate) return AgentPanel(command, null);
    }

    private (int, NestReply) AgentPanel(NestCommand command, Account? account)
    {
        if (account is not null && account.Role != "Admin") return Error(403, "A Nest Admin role is required.");
        var host = findHost?.Invoke(command.HostId);
        if (host is null) return Error(403, "This machine is blocked or no longer enrolled.");
        var now = DateTimeOffset.UtcNow;
        if (command.Op == "admin-panel-proof")
        {
            if (!NestControlProof.ValidChallenge(command.Challenge)) return Error(400, "Invalid control challenge.");
            return (200, new NestReply(ControlProof: NestControlProof.Issue(host.Id, host.HostKey,
                account?.Username ?? "Nest administrator", command.Challenge!, now)));
        }
        if (command.Op != "admin-panel-open") return Error(400, "Unknown panel operation.");
        _ = Accounts;
        var registered = registeredHosts.FirstOrDefault(r => r.Id == host.Id);
        if (registered is null || registered.Pending is not null || registered.Kind == "runner")
            return Error(409, "The desktop host needs an approved check-in before opening its Codex panel.");
        foreach (var key in panelGrants.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray()) panelGrants.Remove(key);
        if (panelGrants.Count >= 256) return Error(429, "Too many open administrator panels.");
        string access = NestProtocol.AdminPanelKeyPrefix + EndpointConfig.NewKey();
        var grant = new PanelGrant(Guid.NewGuid(), host.Id, account?.Username, now.AddHours(1));
        panelGrants.Add(TokenKey(access), grant);
        var target = registered.Target;
        var connection = new Connection(target.Host, target.Port, target.Fingerprint, access)
        { Cloud = [new CloudEndpoint("Nest", registered.RelayUrl, host.Id, access)], Route = "cloud" };
        return (200, new NestReply(Profiles: [new NestProfile(grant.Id, host.Name, connection)]));
    }

    private Guid? PanelGrantId(string hostId, string? key)
    {
        if (key is null || !panelGrants.TryGetValue(TokenKey(key), out var grant) || grant.HostId != hostId || grant.Expires <= DateTimeOffset.UtcNow)
            return null;
        return grant.Owner is null || FindAccount(grant.Owner) is { Role: "Admin", Banned: false, MustChange: false } ? grant.Id : null;
    }
}
