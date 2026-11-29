using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed class MachineManagementRejected(int status, string message) : Exception(message)
{
    internal int Status { get; } = status;
}

internal sealed partial class NestAccounts
{
    private readonly byte[] machineManagementKey = RandomNumberGenerator.GetBytes(32);
    private long machineManagementGeneration;
    private string? machineManagementAccessStamp;

    private (int, NestReply) ManageMachines(NestMachineManagementCommand? command, Account administrator,
        Action<NestMachineManagementReply> notifyCommitted)
    {
        if (administrator.Role != "Admin") return Error(403, "A Nest Admin role is required.");
        if (endpointConfigPath is null) return Error(503, "Machine management is unavailable on this Nest.");
        if (command is null || command.Op is not ("read" or "card" or "approve" or "deny" or "user-add" or "user-remove"))
            return Error(400, "Choose a supported machine management action.");
        bool committed = false;
        void Commit(NestMachineManagementReply effects) { committed = true; notifyCommitted(effects); }
        try
        {
            var config = EndpointConfig.Load(endpointConfigPath);
            if (command.Op == "read") return (200, new NestReply(MachineManagement: ManagementSnapshot(config)));
            if (command.Op == "card")
                return (200, new NestReply(MachineManagement: ManagementSnapshot(config, ManagementHost(config, command.HostId).Id)));
            if (command.ExpectedRevision is not { Length: 64 } revision || !revision.All(Uri.IsHexDigit))
                return Error(400, "Supply the selected target's exact revision.");
            if (command.Op is "approve" or "deny")
            {
                if (!Guid.TryParse(command.RequestId, out var requestId) || requestId == Guid.Empty)
                    return Error(400, "Select an enrollment request.");
                var reviewed = DeploymentTickets.Review(endpointConfigPath, requestId.ToString("N"), command.Op == "approve", revision);
                Commit(new([], [], []) { ConfigurationChanged = true });
                var result = ManagementSnapshot(EndpointConfig.Load(endpointConfigPath), reviewed.EnrollmentId);
                return (200, new NestReply(MachineManagement: result with { ConfigurationChanged = true }));
            }
            if (!ValidUsername(command.Username)) return Error(400, "Choose an existing Nest account.");
            Guid[] revoked = [];
            EndpointConfig.Update(endpointConfigPath, current =>
            {
                var host = ManagementHost(current, command.HostId);
                if (!Wire.SecretEquals(revision, ManagementRevision(current, host)))
                    throw new MachineManagementRejected(409, "This machine or its access changed. Refresh the machine card.");
                var selected = FindAccount(command.Username!);
                if (selected is null) throw new MachineManagementRejected(404, "This Nest account is unavailable.");
                if (selected.Role == "Admin")
                    throw new MachineManagementRejected(409, "Admins inherit access to allowed machines.");
                if (command.Op == "user-add")
                {
                    if (!RelayServer.Permitted(current, host.Id))
                        throw new MachineManagementRejected(403, "This machine is blocked by Nest.");
                    if (AssignedEnrollments(new(StringComparer.Ordinal) { [host.Id] = host }).GetValueOrDefault(host.Id)?.Contains(selected.Username) == true)
                        throw new MachineManagementRejected(409, "This account already has a saved machine assignment. Refresh the machine card.");
                    var granted = GrantAccess(new("grant-access", HostId: host.Id, Username: selected.Username), host);
                    if (granted.Item1 != 200) throw new MachineManagementRejected(granted.Item1, granted.Item2.Error!);
                    Commit(new([], [], []));
                }
                else
                {
                    var removed = RevokeAccountMachine(new("account-machine-revoke", HostId: host.Id, Username: selected.Username));
                    if (removed.Status != 200) throw new MachineManagementRejected(removed.Status, removed.Reply.Error!);
                    revoked = removed.Revoked;
                    Commit(new([], [], []) { RevokedGrants = revoked });
                }
                return current;
            });
            return (200, new NestReply(MachineManagement: ManagementSnapshot(EndpointConfig.Load(endpointConfigPath), command.HostId) with { RevokedGrants = revoked }));
        }
        catch (MachineManagementRejected ex) { return committed ? RefreshUnavailable() : Error(ex.Status, ex.Message); }
        catch (ArgumentException ex) { return committed ? RefreshUnavailable() : Error(400, ex.Message); }

        static (int, NestReply) RefreshUnavailable() => Error(503, "The change was saved, but its refreshed machine card is unavailable. Refresh before another action.");
    }

    private static Enrollment ManagementHost(EndpointConfig config, string? id) =>
        id is { Length: > 0 and <= 128 } && !id.Any(char.IsControl) && config.Hosts.FirstOrDefault(host => host.Id == id && host.PreviewUntil is null) is { } selected
            ? selected : throw new MachineManagementRejected(404, "This approved machine is unavailable.");

    private NestMachineManagementReply ManagementSnapshot(EndpointConfig config, string? selected = null)
    {
        var machines = config.Hosts.Where(host => host.PreviewUntil is null)
            .OrderBy(host => host.Name, StringComparer.OrdinalIgnoreCase).ThenBy(host => host.Id, StringComparer.Ordinal)
            .Select(host => ManagementCard(config, host, includeUsers: false)).ToArray();
        var requests = (config.DeploymentRequests ?? []).Where(request => !request.Rejected && request.Expires > SessionNow)
            .OrderBy(request => request.Name, StringComparer.OrdinalIgnoreCase).ThenBy(request => request.Id, StringComparer.Ordinal)
            .Select(request =>
            {
                var preview = config.Hosts.FirstOrDefault(host => host.Id == request.PreviewHostId);
                return new NestMachineManagementRequest(request.Id, preview?.Name ?? request.Name, preview?.MachineKind ?? request.MachineKind,
                    request.Expires, DeploymentTickets.ManagementRevision(config, request));
            }).ToArray();
        var users = Accounts.Where(account => !account.Banned && !account.MustChange && account.Role != "Admin")
            .OrderBy(account => account.Username, StringComparer.OrdinalIgnoreCase)
            .Select(account => new NestMachineManagementUser(account.Username, account.Role)).ToArray();
        return new(machines, requests, users, selected is null ? null : ManagementCard(config, ManagementHost(config, selected), includeUsers: true));
    }

    private NestMachineManagementCard ManagementCard(EndpointConfig config, Enrollment host, bool includeUsers)
    {
        bool allowed = RelayServer.Permitted(config, host.Id);
        var registered = registeredHosts.FirstOrDefault(value => value.Id == host.Id);
        var assigned = includeUsers ? AssignedEnrollments(new(StringComparer.Ordinal) { [host.Id] = host }).GetValueOrDefault(host.Id) : null;
        var users = includeUsers ? Accounts.Where(account => account.Role == "Admin" && !account.Banned && !account.MustChange ||
                assigned?.Contains(account.Username) == true)
            .OrderBy(account => account.Username, StringComparer.OrdinalIgnoreCase)
            .Select(account => new NestMachineManagementUser(account.Username, account.Role, account.Role == "Admin", account.Role != "Admin",
                allowed && !account.Banned && !account.MustChange && (account.Role != "Codex" || !host.NotForCodex),
                ManagementAccessKind(account, host))).ToArray() : [];
        var report = hostReports.GetValueOrDefault(host.Id);
        return new(host.Id, host.Name, host.MachineKind, online?.Invoke(host.Id) == true, registered is not null,
            registered?.Pending is not null, host.NotForCodex, host.EnrolledAt, ManagementRevision(config, host), users,
            allowed, allowed && registered is { Pending: null }, report.Report?.Version, report.Report?.Build,
            report.Report is null ? null : report.Seen);
    }

    private string ManagementRevision(EndpointConfig config, Enrollment host)
    {
        machineManagementAccessStamp ??= ManagementAccessStamp(Accounts, grants, registeredHosts);
        return Convert.ToHexString(HMACSHA256.HashData(machineManagementKey, JsonSerializer.SerializeToUtf8Bytes(new
        {
            machineManagementGeneration, machineManagementAccessStamp, host,
            Allowed = RelayServer.Permitted(config, host.Id)
        }, Wire.Json)));
    }

    private static string ManagementAccessKind(Account account, Enrollment host)
    {
        if (account.Role == "Admin") return "admin";
        return account.Profiles.Any(profile => profile.Endpoint.Cloud.Any(endpoint => endpoint.HostId == host.Id &&
            Wire.SecretEquals(endpoint.Key, host.ViewerKey))) ? "legacy" : "managed";
    }

    private static string ManagementAccessStamp(Account[] values, Grant[] access, RegisteredHost[] hosts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Accounts = values.OrderBy(account => account.Username, StringComparer.OrdinalIgnoreCase).Select(account => new
            {
                account.Username, account.Role, account.Banned, account.MustChange, account.Salt, account.Hash,
                Profiles = account.Profiles.OrderBy(profile => profile.Id), Removed = account.Removed.Order()
            }),
            Grants = access.OrderBy(grant => grant.Id), Hosts = hosts.OrderBy(host => host.Id, StringComparer.Ordinal)
        }, Wire.Json)));

    private string? NextManagementAccessStamp(Account[] updated, Grant[]? updatedGrants, RegisteredHost[]? updatedHosts)
    {
        if (endpointConfigPath is null || ReferenceEquals(updated, accounts) && updatedGrants is null && updatedHosts is null) return null;
        machineManagementAccessStamp ??= ManagementAccessStamp(accounts ?? [], grants, registeredHosts);
        string next = ManagementAccessStamp(updated, updatedGrants ?? grants, updatedHosts ?? registeredHosts);
        return next == machineManagementAccessStamp ? null : next;
    }
}
