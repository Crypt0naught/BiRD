using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private sealed record RegisteredHost(string Id, string Kind, string RelayUrl, BirdSeedTarget Target, BirdSeedTarget? Pending = null);
    private RegisteredHost[] registeredHosts = [];
    private readonly Dictionary<string, (NestHostReport Report, DateTimeOffset Seen)> hostReports = new(StringComparer.Ordinal);

    internal bool CanReportHost(string? hostId, string? token)
    {
        lock (gate) return hostId is { Length: > 0 and <= 128 } && findHost?.Invoke(hostId) is { } host && Wire.SecretEquals(token, host.HostKey);
    }

    private (int, NestReply) RegisterHost(NestCommand command, string? token)
    {
        var host = findHost?.Invoke(command.HostId);
        if (host is null || !Wire.SecretEquals(token, host.HostKey)) return Error(403, "Host enrollment was not accepted.");
        if (command.Report is { } report && !report.Valid()) return Error(400, "Invalid host inventory report.");
        if (command.HostKind is not ("desktop" or "service" or "runner") ||
            (command.HostKind == "runner" && host.MachineKind is not ("vm" or "physical")) ||
            command.Target is not { } reported || !NestProtocol.ValidSeedTarget(reported))
            return Error(400, "Supply valid host connection details and host type.");
        string? relay = host.RelayUrl ?? command.RelayUrl;
        if (relay is null) return Error(400, "Supply the enrolled host’s Nest relay URL.");
        try { _ = NestProtocol.AccountUri(relay); }
        catch (ArgumentException) { return Error(400, "Supply a valid Nest relay URL."); }

        _ = Accounts;
        var target = reported with { Fingerprint = reported.Fingerprint.ToUpperInvariant() };
        var existing = registeredHosts.FirstOrDefault(r => r.Id == host.Id);
        if (existing is null)
            SaveRegistration(new RegisteredHost(host.Id, command.HostKind, relay, target));
        else if (existing.Kind != command.HostKind)
            return Error(409, "Desktop and Windows service hosts need separate Nest enrollments.");
        else if (existing.RelayUrl != relay)
            return Error(409, "This enrollment checked in with a different Nest relay URL.");
        else if (existing.Target.Fingerprint != target.Fingerprint)
        {
            if (existing.Pending != target) SaveRegistration(existing with { Pending = target });
        }
        else if (existing.Target != target || existing.Pending is not null)
            SaveRegistration(existing with { Target = target, Pending = null }, refreshProfiles: existing.Target != target);
        if (command.Report is { } inventory)
        {
            hostReports[host.Id] = (inventory, DateTimeOffset.UtcNow);
            RecordRecentActivity(host.Id, inventory);
        }
        return (200, new NestReply(NotForCodex: host.NotForCodex, CliActivity: true));
    }

    internal NestGrantOptions GrantOptions()
    {
        lock (gate)
        {
            var users = Accounts.Where(a => !a.Banned && !a.MustChange)
                .Select(a => a.Username).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var hosts = registeredHosts.Select(r => findHost?.Invoke(r.Id) is { } host
                    ? new NestGrantHost(r.Id, host.Name, r.Kind, r.Target, r.Pending) : null)
                .OfType<NestGrantHost>().OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            return new NestGrantOptions(hosts, users);
        }
    }

    internal (int, NestReply) GrantAccess(NestCommand command, Enrollment? selectedHost = null)
    {
        lock (gate)
        {
            var host = selectedHost ?? findHost?.Invoke(command.HostId);
            if (host is null) return Error(403, "This machine is not an allowed enrollment.");
            if (host.PreviewUntil is not null) return Error(403, "Approve this machine's enrollment before granting account access.");
            if (FindAccount(command.Username ?? "") is not { Banned: false, MustChange: false } account)
                return Error(404, "Choose an active Nest account.");
            if (account.Role == "Codex" && host.NotForCodex) return Error(403, "This machine is marked Not For Codex.");
            if (registeredHosts.FirstOrDefault(r => r.Id == host.Id) is not { } registered)
                return Error(409, "This host has not checked in with Nest.");
            if (account.Profiles.Any(p => IsManagedHost(p, host.Id))) return Ok();
            if (registered.Pending is not null) return Error(409, "Approve the host's new certificate first.");
            var (status, reply) = AddGrant(account, host, registered.Target, registered.RelayUrl, Guid.NewGuid(), registered.Kind);
            return status == 200 ? Ok() : (status, reply);
        }
    }

    internal (int, NestReply) ApproveHostPin(NestCommand command)
    {
        lock (gate)
        {
            var host = findHost?.Invoke(command.HostId);
            if (host is null) return Error(403, "This machine is not an allowed enrollment.");
            _ = Accounts;
            var registered = registeredHosts.FirstOrDefault(r => r.Id == host.Id);
            if (registered?.Pending is not { } target || target != command.Target)
                return Error(409, "The reported certificate changed. Reopen Grant access to review it.");
            SaveRegistration(registered with { Target = target, Pending = null }, refreshProfiles: true);
            return Ok();
        }
    }

    // Loopback administrator operation only. Remove every saved route/grant for
    // this account/machine atomically, then let the HTTP layer close those links.
    internal (int Status, NestReply Reply, Guid[] Revoked) RevokeAccountMachine(NestCommand command)
    {
        lock (gate)
        {
            if (FindAccount(command.Username ?? "") is not { } account ||
                command.HostId is not { Length: > 0 } hostId)
                return (404, new NestReply(Error: "Choose an existing account and machine."), []);
            if (account.Role == "Admin")
                return (409, new NestReply(Error: "Admins inherit access to allowed machines. Change the account role in Accounts to limit that access."), []);
            var ids = grants.Where(g => SameName(g.Owner, account.Username) && g.HostId == hostId).Select(g => g.Id)
                .Concat(account.Profiles.Where(p => p.Endpoint.Cloud.Any(e => e.HostId == hostId)).Select(p => p.Id)).ToHashSet();
            if (ids.Count == 0) return (200, new NestReply(), []);
            var removed = account.Removed.Concat(ids).Distinct().ToArray();
            if (removed.Length > MaxRemoved) return (409, new NestReply(Error: "This account has reached its saved-connection removal limit."), []);
            Save(Accounts.Select(a => SameName(a.Username, account.Username) ? a with
            {
                Profiles = a.Profiles.Where(p => !ids.Contains(p.Id)).ToArray(),
                Removed = removed
            } : a).ToArray(), grants.Where(g => !(SameName(g.Owner, account.Username) && g.HostId == hostId)).ToArray());
            reservations?.RemoveOwner(account.Username, hostId);
            return (200, new NestReply(), ids.ToArray());
        }
    }

    private void SaveRegistration(RegisteredHost registration, bool refreshProfiles = false)
    {
        var updated = Accounts;
        if (refreshProfiles)
        {
            var target = registration.Target;
            updated = updated.Select(account => account.Profiles.Any(p => IsManagedHost(p, registration.Id))
                ? account with
                {
                    Profiles = account.Profiles.Select(p => IsManagedHost(p, registration.Id) ? p with
                    {
                        Endpoint = p.Endpoint with
                        {
                            Host = target.Host,
                            Port = target.Port,
                            Fingerprint = target.Fingerprint,
                            Route = p.Endpoint.Route == "cloud" &&
                                new UriBuilder("http", p.Endpoint.Host).Uri.IsLoopback &&
                                !new UriBuilder("http", target.Host).Uri.IsLoopback
                                    ? "local-first" : p.Endpoint.Route
                        },
                        Version = p.Version + 1
                    } : p).ToArray()
                } : account).ToArray();
        }
        Save(updated, updatedHosts: [.. registeredHosts.Where(r => r.Id != registration.Id), registration]);
    }

    private static bool IsManagedHost(NestProfile profile, string id) =>
        profile.Managed && profile.Endpoint.Cloud is [var relay] && relay.HostId == id;
}
