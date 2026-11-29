using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    // Execute holds the account lock. Inspection never creates a grant or returns
    // connection credentials; only an explicit changed preference writes storage.
    private (int Status, NestReply Reply) AdminRouting(NestCommand command, Account account)
    {
        if (account.Role != "Admin") return Error(403, "A Nest Admin role is required.");
        var host = findHost?.Invoke(command.HostId);
        var registered = registeredHosts.FirstOrDefault(h => h.Id == command.HostId);
        if (host is null || host.PreviewUntil is not null) return Error(403, "This machine is blocked or no longer approved.");
        if (registered is null || registered.Pending is not null || registered.Kind == "runner")
            return Error(409, "An approved desktop host check-in is required.");
        var profile = account.Profiles.FirstOrDefault(p => IsManagedHost(p, host.Id));
        string defaultRoute = new UriBuilder("http", registered.Target.Host).Uri.IsLoopback ? "cloud" : "local-first";
        string currentRoute = profile?.Endpoint.Route ?? defaultRoute;
        if (command.Op == "admin-routing-save")
        {
            if (command.Route is not ("direct" or "local-first" or "cloud")) return Error(400, "Choose a connection route.");
            if (command.RouteVersion != (profile?.Version ?? 0)) return Error(409, "Routing changed on another viewer. Reopen the routing settings.");
            if (command.Route != currentRoute)
            {
                if (profile is null)
                {
                    var added = AddGrant(account, host, registered.Target, registered.RelayUrl, Guid.NewGuid(), registered.Kind, adminOnly: true);
                    if (added.Status != 200) return added;
                    profile = added.Reply.Profiles!.Single();
                    account = FindAccount(account.Username)!;
                }
                var saved = SaveProfile(account, profile with { Endpoint = profile.Endpoint with { Route = command.Route } }, add: false);
                if (saved.Item1 != 200) return saved;
                profile = FindAccount(account.Username)!.Profiles.Single(p => p.Id == profile.Id);
                currentRoute = profile.Endpoint.Route;
            }
        }
        return (200, new NestReply(Routing: new(host.Id, host.Name, registered.Target.Host, registered.Target.Port, currentRoute, profile?.Version ?? 0)));
    }
}
