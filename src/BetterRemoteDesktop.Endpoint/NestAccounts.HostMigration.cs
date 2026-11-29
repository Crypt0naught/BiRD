using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    // Exposed only through the local administrator endpoint. A normal Host
    // report cannot change its registration type or approve a new certificate.
    internal (int Status, NestReply Reply) PromoteServiceHost(NestCommand command)
    {
        lock (gate)
        {
            var host = findHost?.Invoke(command.HostId);
            if (host is null || host.PreviewUntil is not null)
                return Error(403, "Select an approved, allowed Host enrollment.");
            _ = Accounts;
            var existing = registeredHosts.FirstOrDefault(r => r.Id == host.Id);
            if (existing is null || existing.Pending is not null || command.Target is null || existing.Target != command.Target)
                return Error(409, "The registered Host identity changed. Reinspect its address, port and certificate before migrating.");
            if (existing.Kind == "service") return Ok();
            if (existing.Kind != "desktop")
                return Error(409, "Only an existing desktop Host can be migrated to a Windows service.");
            // No target refresh: enrollment, relay, profile IDs/routes, grants,
            // credentials and existing login sessions remain unchanged.
            SaveRegistration(existing with { Kind = "service" });
            return Ok();
        }
    }
}
