using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed record NestEnrollmentCommand(string Op, string? HostId = null, string[]? Tags = null,
    bool IncludeAssigned = false, string? Name = null, string? MachineKind = null, bool? NotForCodex = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public Enrollment? RemovedEnrollment { get; set; }
}
internal sealed record NestEnrollmentInfo(string Id, string Name, string? Kind, DateTimeOffset? EnrolledAt,
    bool Online, bool Allowed, string[] WorkerTags, string[] AssignedTo, bool Reserved, bool Registered, bool NotForCodex = false,
    NestHostReport? Report = null, DateTimeOffset? LastCheckIn = null, bool? IsNest = null,
    string? NestVersion = null, string? HostAddress = null, string[]? ObservedAddresses = null, string[]? AccessUsers = null, string? NestAddress = null,
    bool ReviewRequired = false, LocalHostTarget? LocalTarget = null,
    DateTimeOffset? RecentActivityAt = null, NestRecentTrigger[]? RecentTriggers = null, NestRecentTrigger[]? RecentCodexTriggers = null,
    NestMachineCustody? Custody = null, string[]? RevocableUsers = null);
internal sealed record NestEnrollmentReply(NestEnrollmentInfo[] Machines, NestRecentTrigger[]? RecentCodexTriggers = null);

internal sealed partial class NestAccounts
{
    private Dictionary<string, string[]> workerTags = new(StringComparer.Ordinal);

    private string[] TagsFor(string id) => workerTags.GetValueOrDefault(id) ?? [];

    internal static void ValidateWorkerTags(string[]? tags)
    {
        if (tags is not null && (tags.Length > NestProtocol.MaxWorkerTags || !tags.All(NestProtocol.ValidWorkerTag)))
            throw new ArgumentException("Use up to eight tags of 1–32 letters, digits, hyphens, or underscores.");
    }

    internal NestEnrollmentReply Enrollments(NestEnrollmentCommand command, EndpointConfig inventory, Func<string, bool> online,
        Action<Guid[]>? disconnect = null)
    {
        Guid[] revokedIds = [];
        NestEnrollmentReply reply;
        lock (gate)
        {
            if (command.Op == "remove") RemoveEnrollment(command.HostId, command.RemovedEnrollment);
            var hosts = inventory.Hosts.ToDictionary(h => h.Id, StringComparer.Ordinal);
            if (command.Op == "settings" && hosts.TryGetValue(command.HostId ?? "", out var changed))
            {
                ValidateWorkerTags(command.Tags);
                if (command.Tags is { } tags)
                {
                    _ = Accounts;
                    var updated = workerTags.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                    updated[changed.Id] = tags.Select(t => t.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray();
                    Save(Accounts, updatedWorkerTags: updated);
                }
                if (!changed.WorkerEligible) reservations?.RemoveHost(changed.Id);
                if (changed.NotForCodex)
                {
                    _ = Accounts;
                    var revokedCodexSeeds = guestSeeds.Where(s => s.HostId == changed.Id && s.Mode == "codex").Select(s => s.Id).ToArray();
                    var codexAccounts = Accounts.Where(a => a.Role == "Codex").Select(a => a.Username).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var revokedCodexGrants = grants.Where(g => g.HostId == changed.Id && codexAccounts.Contains(g.Owner)).Select(g => g.Id).ToArray();
                    revokedIds = revokedCodexSeeds.Concat(revokedCodexGrants).Distinct().ToArray();
                    Save(Accounts, updatedGuestSeeds: guestSeeds.Where(s => s.HostId != changed.Id || s.Mode != "codex").ToArray());
                    foreach (var key in seeds.Where(s => s.Value.HostId == changed.Id && s.Value.Codex).Select(s => s.Key).ToArray())
                        seeds.Remove(key);
                }
            }
            var assigned = AssignedEnrollments(hosts);
            ObserveOfflineRecentActivity();
            var reserved = reservations?.ReservedHostIds() ?? new(StringComparer.Ordinal);
            bool Unassigned(string id) => !assigned.ContainsKey(id) && !reserved.Contains(id);
            if (command.Op == "worker-tags")
            {
                if (command.HostId is not { } id || !hosts.TryGetValue(id, out var host) || (!command.IncludeAssigned && !Unassigned(id)) ||
                    host.MachineKind is not ("vm" or "physical") || !RelayServer.Permitted(inventory, id))
                    throw new ArgumentException("Select an eligible job-runner enrollment.");
                if (command.Tags is not { Length: <= NestProtocol.MaxWorkerTags } tags ||
                    !tags.All(NestProtocol.ValidWorkerTag))
                    throw new ArgumentException("Use up to eight tags of 1–32 letters, digits, hyphens, or underscores.");
                var updated = workerTags.Where(p => hosts.ContainsKey(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                if (tags.Length == 0) updated.Remove(id);
                else updated[id] = tags.Select(t => t.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray();
                Save(Accounts, updatedWorkerTags: updated);
            }
            else if (command.Op is not ("list" or "rename" or "settings" or "remove")) throw new ArgumentException("Unknown enrollment action.");

            var registered = registeredHosts.Select(host => host.Id).ToHashSet(StringComparer.Ordinal);
            var names = ActivitySessionNames(null);
            reply = new NestEnrollmentReply(inventory.Hosts.Where(h => h.PreviewUntil is null && (command.IncludeAssigned || Unassigned(h.Id)))
                .OrderByDescending(h => RecentActivity(h.Id)?.At).ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.Id, StringComparer.Ordinal)
                .Select(h => new NestEnrollmentInfo(h.Id, h.Name, h.MachineKind, h.EnrolledAt, online(h.Id),
                    RelayServer.Permitted(inventory, h.Id), TagsFor(h.Id),
                    assigned.GetValueOrDefault(h.Id)?.Order(StringComparer.OrdinalIgnoreCase).ToArray() ?? [],
                    reserved.Contains(h.Id), registered.Contains(h.Id), h.NotForCodex,
                    hostReports.GetValueOrDefault(h.Id).Report,
                    hostReports.TryGetValue(h.Id, out var seen) ? seen.Seen : null,
                    hostReports.TryGetValue(h.Id, out var report) && report.Report.MachineId.Length > 0 && NestHostReport.LocalMachineId.Length > 0
                        ? report.Report.MachineId == NestHostReport.LocalMachineId : null,
                    hostReports.TryGetValue(h.Id, out var local) && local.Report.MachineId.Length > 0 && local.Report.MachineId == NestHostReport.LocalMachineId
                        ? typeof(RelayServer).Assembly.GetName().Version?.ToString() : null,
                    registeredHosts.FirstOrDefault(r => r.Id == h.Id)?.Target.Host,
                    AccessUsers: RelayServer.Permitted(inventory, h.Id) ? Accounts.Where(a => !a.Banned && !a.MustChange &&
                        (a.Role == "Admin" || (a.Role != "Codex" || !h.NotForCodex) && assigned.GetValueOrDefault(h.Id)?.Contains(a.Username) == true))
                        .Select(a => a.Username).Order(StringComparer.OrdinalIgnoreCase).ToArray() : [],
                    NestAddress: inventory.DeploymentSettings?.Relay,
                    ReviewRequired: registeredHosts.Any(r => r.Id == h.Id && r.Pending is not null),
                    LocalTarget: ReportedLocalTarget(h.Id), RecentActivityAt: RecentActivity(h.Id)?.At,
                    RecentTriggers: WithActivitySessionNames(RecentActivity(h.Id)?.Triggers, names),
                    RecentCodexTriggers: WithActivitySessionNames(RecentActivity(h.Id)?.CodexTriggers, names),
                    Custody: Collaboration.LastMachineCustody(h.Id),
                    RevocableUsers: Accounts.Where(a => a.Role != "Admin" && assigned.GetValueOrDefault(h.Id)?.Contains(a.Username) == true)
                        .Select(a => a.Username).Order(StringComparer.OrdinalIgnoreCase).ToArray())).ToArray(),
                    AccountToolHistory(null, names));
        }
        if (revokedIds.Length > 0) disconnect?.Invoke(revokedIds);
        return reply;
    }

    private void RemoveEnrollment(string? hostId, Enrollment? enrollment)
    {
        if (string.IsNullOrWhiteSpace(hostId)) throw new ArgumentException("Select a machine to remove.");
        _ = Accounts;
        var removedActivity = recentActivity.GetValueOrDefault(hostId);
        recentActivity.Remove(hostId);
        var removedGrants = grants.Where(g => g.HostId == hostId).Select(g => g.Id).ToHashSet();
        bool Matches(NestProfile p) => removedGrants.Contains(p.Id) || p.Endpoint.Cloud.Any(e => e.HostId == hostId &&
            enrollment is not null && Wire.SecretEquals(e.Key, enrollment.ViewerKey));
        var wgBefore = wireGuard?.ExportState();
        var resourcesBefore = hostResources;
        wireGuard?.RevokeToTombstone(HostOwnerPrefix + hostId, SessionNow);
        RemoveHostResourcesForHost(hostId);
        try { Save(Accounts.Select(a => a with
        {
            Profiles = a.Profiles.Where(p => !Matches(p)).ToArray(),
            Removed = a.Removed.Concat(a.Profiles.Where(Matches).Select(p => p.Id)).Distinct().ToArray()
        }).ToArray(), grants.Where(g => g.HostId != hostId).ToArray(),
            workerTags.Where(p => p.Key != hostId).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            registeredHosts.Where(h => h.Id != hostId).ToArray(), guestSeeds.Where(s => s.HostId != hostId).ToArray()); }
        catch { if (removedActivity is not null) recentActivity[hostId] = removedActivity; if (wgBefore is not null) LoadWireGuard(wgBefore); hostResources = resourcesBefore; throw; }
        foreach (var key in seeds.Where(p => p.Value.HostId == hostId).Select(p => p.Key).ToArray()) seeds.Remove(key);
        foreach (var key in localViewers.Where(p => p.Value.HostId == hostId).Select(p => p.Key).ToArray()) localViewers.Remove(key);
        foreach (var key in panelGrants.Where(p => p.Value.HostId == hostId).Select(p => p.Key).ToArray()) panelGrants.Remove(key);
        hostReports.Remove(hostId);
        reservations?.RemoveHost(hostId);
    }

    private Dictionary<string, HashSet<string>> AssignedEnrollments(Dictionary<string, Enrollment> hosts)
    {
        var current = Accounts;
        var assigned = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var grantsByProfile = grants.ToLookup(g => g.Id);
        foreach (var account in current)
        foreach (var profile in account.Profiles)
        {
            foreach (var endpoint in profile.Endpoint.Cloud)
                if (hosts.TryGetValue(endpoint.HostId, out var host) && Wire.SecretEquals(host.ViewerKey, endpoint.Key))
                    Add(host.Id, account.Username);
            foreach (var grant in grantsByProfile[profile.Id])
                if (SameName(grant.Owner, account.Username)) Add(grant.HostId, account.Username);
        }
        return assigned;

        void Add(string id, string username)
        {
            if (!assigned.TryGetValue(id, out var users)) assigned[id] = users = new(StringComparer.OrdinalIgnoreCase);
            users.Add(username);
        }
    }
}
