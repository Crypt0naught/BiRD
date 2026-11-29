using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private sealed record StoredHostResource(
        Guid Id,
        string HostId,
        string Kind,
        string Name,
        string AccessMode,
        string Protocol,
        ushort Port,
        string Path,
        string[] SharedWith,
        DateTimeOffset UpdatedUtc,
        string? PublishedBy = null,
        bool ManagedSmb = false);

    private sealed record StoredHostSmbCredential(
        string HostId,
        string TargetUsername,
        string WindowsUsername,
        string Password,
        DateTimeOffset UpdatedUtc);

    private StoredHostResource[] hostResources = [];
    private StoredHostSmbCredential[] hostSmbCredentials = [];
    private readonly Dictionary<string, string> lastLoggedHostResources = new(StringComparer.Ordinal);

    private void LoadHostResources(StoredHostResource[]? saved)
    {
        if (saved is null) { hostResources = []; return; }
        hostResources = saved
            .Where(r => r is not null && r.Id != Guid.Empty && !string.IsNullOrWhiteSpace(r.HostId) &&
                HostResourceProtocol.ValidKind(r.Kind) && HostResourceProtocol.ValidName(r.Name) &&
                HostResourceProtocol.ValidAccessMode(r.Kind, r.AccessMode) &&
                HostResourceProtocol.ValidProtocol(r.Kind, r.Protocol) &&
                HostResourceProtocol.ValidPath(r.Path))
            .Take(HostResourceProtocol.MaxTotalResources)
            .ToArray();
    }

    private void LoadHostSmbCredentials(StoredHostSmbCredential[]? saved)
    {
        if (saved is null) { hostSmbCredentials = []; return; }
        hostSmbCredentials = saved
            .Where(c => c is not null &&
                !string.IsNullOrWhiteSpace(c.HostId) &&
                !string.IsNullOrWhiteSpace(c.TargetUsername) &&
                HostSmbManager.IsManagedBridgeSamName(c.WindowsUsername) &&
                c.Password is { Length: >= 12 and <= 128 })
            .Take(HostResourceProtocol.MaxTotalResources)
            .ToArray();
    }

    private StoredHostResource[]? SnapshotHostResources() => hostResources.Length == 0 ? null : hostResources;
    private StoredHostSmbCredential[]? SnapshotHostSmbCredentials() => hostSmbCredentials.Length == 0 ? null : hostSmbCredentials;

    private bool HasSharedResourceOnHost(Account account, Enrollment host)
    {
        _ = Accounts;
        return hostResources.Any(r => r.HostId == host.Id &&
            r.SharedWith.Any(u => SameName(u, account.Username)));
    }

    private void RemoveHostResourcesForHost(string hostId)
    {
        hostResources = hostResources.Where(r => r.HostId != hostId).ToArray();
        hostSmbCredentials = hostSmbCredentials.Where(c => c.HostId != hostId).ToArray();
    }

    private (int, NestReply) ExecuteHostResource(NestCommand command, string? token)
    {
        var host = findHost?.Invoke(command.HostId);
        if (host is null || host.PreviewUntil is not null || !Wire.SecretEquals(token, host.HostKey))
            return Error(403, "Workstation resource management requires a valid Nest host enrollment.");
        _ = Accounts;
        var ipam = EnsureWireGuard();
        string? hostWgIp = ipam.FindActive(HostOwnerPrefix + host.Id)?.Ipv4;
        string[] shareableUsers = Accounts
            .Where(a => !a.Banned)
            .Select(a => a.Username)
            .OrderBy(u => u, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (command.Op == "host-resource-list")
        {
            var mine = DescribeHostResources(host, hostWgIp);
            return (200, new NestReply(Resource: new NestResourceReply(mine, shareableUsers, hostWgIp, host.Id, host.Name)));
        }

        if (command.Op == "host-resource-smb-sync")
        {
            var incomingCreds = command.Resource?.SmbCredentials ?? [];
            if (incomingCreds.Length > HostResourceProtocol.MaxTotalResources)
                return Error(400, "Too many SMB bridge credentials supplied.");
            var activeHostManagedUsers = new HashSet<string>(
                hostResources
                    .Where(r => r.HostId == host.Id && r.Protocol == HostResourceProtocol.ProtocolSmb && r.ManagedSmb)
                    .SelectMany(r => r.SharedWith),
                StringComparer.OrdinalIgnoreCase);

            var (credsOk, credsErr, validatedCreds) = ValidateSmbCredentials(host.Id, incomingCreds, activeHostManagedUsers, SessionNow);
            if (!credsOk) return Error(400, credsErr!);

            var prevCreds = hostSmbCredentials;
            hostSmbCredentials = [.. hostSmbCredentials.Where(c => c.HostId != host.Id), .. validatedCreds];
            try { Save(Accounts); }
            catch { hostSmbCredentials = prevCreds; throw; }

            var mine = DescribeHostResources(host, hostWgIp);
            return (200, new NestReply(Resource: new NestResourceReply(mine, shareableUsers, hostWgIp, host.Id, host.Name)));
        }

        if (command.Op != "host-resource-sync")
            return Error(400, "Unknown host resource operation.");

        string? syncUserToken = command.Resource?.UserToken;
        if (syncUserToken is not null)
        {
            if (string.IsNullOrWhiteSpace(syncUserToken) || FindSession(syncUserToken) is not { Banned: false })
                return Error(401, "Sign in to Nest again.");
        }

        var incoming = command.Resource?.Resources;
        if (incoming is null || incoming.Length > HostResourceProtocol.MaxResourcesPerHost)
            return Error(400, $"Supply up to {HostResourceProtocol.MaxResourcesPerHost} workstation resources.");

        var seenIds = new HashSet<Guid>();
        var now = SessionNow;
        var validated = new List<StoredHostResource>(incoming.Length);
        var managedSmbUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in incoming)
        {
            if (!HostResourceProtocol.ValidItem(item) || !seenIds.Add(item.Id))
                return Error(400, "One or more workstation resources are invalid or have duplicate IDs.");

            var normalizedShared = new List<string>(item.SharedWith.Length);
            var seenUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawUser in item.SharedWith)
            {
                string trimmed = (rawUser ?? "").Trim();
                if (trimmed.Length == 0) continue;
                var targetAccount = FindAccount(trimmed);
                if (targetAccount is not { Banned: false })
                    return Error(404, $"Nest account '{trimmed}' was not found or is disabled.");
                if (seenUsers.Add(targetAccount.Username))
                    normalizedShared.Add(targetAccount.Username);
            }

            bool isManagedSmb = item.Protocol == HostResourceProtocol.ProtocolSmb && item.ManagedSmb;
            if (isManagedSmb)
            {
                foreach (var u in normalizedShared) managedSmbUsers.Add(u);
            }

            validated.Add(new StoredHostResource(
                item.Id,
                host.Id,
                item.Kind,
                item.Name.Trim(),
                item.AccessMode,
                item.Protocol,
                item.Port,
                item.Path.Trim(),
                normalizedShared.ToArray(),
                now,
                item.PublishedBy?.Trim(),
                isManagedSmb));
        }

        var others = hostResources.Where(r => r.HostId != host.Id).ToArray();
        if (others.Length + validated.Count > HostResourceProtocol.MaxTotalResources)
            return Error(409, "Nest has reached its shared resource storage limit.");

        // Update or prune host SMB bridge credentials strictly to active ManagedSmb SharedWith users.
        StoredHostSmbCredential[] nextHostCreds;
        if (command.Resource?.SmbCredentials is { } suppliedCreds)
        {
            var (credsOk, credsErr, validatedCreds) = ValidateSmbCredentials(host.Id, suppliedCreds, managedSmbUsers, now);
            if (!credsOk) return Error(400, credsErr!);
            nextHostCreds = [.. hostSmbCredentials.Where(c => c.HostId != host.Id), .. validatedCreds];
        }
        else
        {
            // Keep existing credentials only for users who still have a ManagedSmb share on this host.
            nextHostCreds = hostSmbCredentials
                .Where(c => c.HostId != host.Id || managedSmbUsers.Contains(c.TargetUsername))
                .ToArray();
        }

        var previous = hostResources;
        var previousCreds = hostSmbCredentials;
        hostResources = [.. others, .. validated];
        hostSmbCredentials = nextHostCreds;
        try { Save(Accounts); }
        catch
        {
            hostResources = previous;
            hostSmbCredentials = previousCreds;
            throw;
        }

        var updated = DescribeHostResources(host, hostWgIp);
        string resourceNames = updated.Length == 0
            ? "(none)"
            : string.Join("; ", updated.Select(r => $"{r.Name} [{r.Kind} {r.Protocol}{(r.ManagedSmb ? "/managed" : "")}:{r.Port} -> {string.Join(",", r.SharedWith)}]"));
        if (!lastLoggedHostResources.TryGetValue(host.Id, out var prevRes) || prevRes != resourceNames)
        {
            lastLoggedHostResources[host.Id] = resourceNames;
            diagnostics?.Info(NestDiagnostics.CatResources, "resources.sync",
                $"Host '{host.Name}' synced {updated.Length} shared resource(s) (WG={hostWgIp ?? "inactive"}).",
                actor: host.Name, target: hostWgIp, statusCode: 200, detail: resourceNames);
        }
        return (200, new NestReply(Resource: new NestResourceReply(updated, shareableUsers, hostWgIp, host.Id, host.Name)));
    }

    private (bool Ok, string? Error, StoredHostSmbCredential[] Validated) ValidateSmbCredentials(
        string hostId,
        NestSmbCredential[] incoming,
        HashSet<string> allowedUsers,
        DateTimeOffset now)
    {
        var list = new List<StoredHostSmbCredential>(incoming.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cred in incoming)
        {
            if (cred is null || string.IsNullOrWhiteSpace(cred.TargetUsername))
                return (false, "Invalid SMB bridge credential target.", []);
            string trimmedUser = cred.TargetUsername.Trim();
            if (!HostSmbManager.IsManagedBridgeSamName(cred.WindowsUsername))
                return (false, "Invalid SMB bridge Windows username format.", []);
            if (cred.Password is not { Length: >= 12 and <= 128 } || cred.Password.Any(char.IsControl))
                return (false, "Invalid SMB bridge password format.", []);
            var acct = FindAccount(trimmedUser);
            if (acct is not { Banned: false })
                continue;
            if (!allowedUsers.Contains(acct.Username))
                continue;
            if (seen.Add(acct.Username))
            {
                list.Add(new StoredHostSmbCredential(hostId, acct.Username, cred.WindowsUsername.Trim(), cred.Password, now));
            }
        }
        return (true, null, list.ToArray());
    }

    private (int, NestReply) BrokerSmbConnect(NestCommand command, Account account, string source)
    {
        _ = Accounts;
        if (account.Banned)
            return Error(403, "This Nest account is disabled.");
        var resourceId = command.Resource?.ResourceId ?? Guid.Empty;
        if (resourceId == Guid.Empty)
            return Error(400, "Specify the SMB resource ID to connect to.");

        var stored = hostResources.FirstOrDefault(r =>
            r.Id == resourceId &&
            (string.IsNullOrWhiteSpace(command.Resource?.TargetHostId) ||
             string.Equals(r.HostId, command.Resource.TargetHostId, StringComparison.Ordinal)));
        if (stored is null)
            return Error(404, "Shared resource was not found.");
        if (stored.Kind != HostResourceProtocol.KindFileShare || stored.Protocol != HostResourceProtocol.ProtocolSmb || !stored.ManagedSmb)
            return Error(400, "This resource is not a BiRD-managed SMB share.");
        if (!stored.SharedWith.Any(u => SameName(u, account.Username)))
            return Error(403, "Your account is not authorized to access this SMB share.");

        var host = findHost?.Invoke(stored.HostId);
        if (host is null || host.PreviewUntil is not null)
            return Error(403, "This host is not enrolled.");
        if (NestProtocol.IsAgenticRole(account.Role) && host.NotForCodex)
            return Error(403, "This machine is marked Not For Agentic.");

        var ipam = EnsureWireGuard();
        string? hostWgIp = ipam.FindActive(HostOwnerPrefix + host.Id)?.Ipv4;
        if (string.IsNullOrWhiteSpace(hostWgIp))
            return Error(409, "The host does not currently have an active WireGuard IP address.");

        var cred = hostSmbCredentials.FirstOrDefault(c =>
            c.HostId == host.Id && SameName(c.TargetUsername, account.Username));
        if (cred is null)
            return Error(409, "SMB bridge credentials for this host have not synced yet. Refresh the host and try again.");

        string accessUrl = HostResourceProtocol.FormatAccessUrl(hostWgIp, HostResourceProtocol.ProtocolSmb, 0, stored.Path)
            ?? $@"\\{hostWgIp}\{stored.Path.TrimStart('\\', '/')}";

        diagnostics?.Info(NestDiagnostics.CatResources, "resources.smb.connect",
            $"Brokered native SMB connect for '{account.Username}' -> '{host.Name}' share '{stored.Path}' ({stored.AccessMode}).",
            sourceIp: source, actor: account.Username, target: host.Name, statusCode: 200);

        return (200, new NestReply(Resource: new NestResourceReply(
            [],
            SmbConnect: new NestSmbConnectReply(
                stored.Id,
                host.Id,
                host.Name,
                hostWgIp,
                stored.Path,
                accessUrl,
                stored.AccessMode,
                cred.WindowsUsername,
                cred.Password))));
    }

    private (int, NestReply) ListResourcesSharedToAccount(Account account)
    {
        _ = Accounts;
        var ipam = EnsureWireGuard();
        var results = new List<NestResourceDescriptor>();
        foreach (var stored in hostResources)
        {
            if (!stored.SharedWith.Any(u => SameName(u, account.Username))) continue;
            var host = findHost?.Invoke(stored.HostId);
            if (host is null || host.PreviewUntil is not null) continue;
            if (account.Role == "Codex" && host.NotForCodex) continue;
            string? hostWgIp = ipam.FindActive(HostOwnerPrefix + host.Id)?.Ipv4;
            bool hostOnline = online?.Invoke(host.Id) == true;
            string? accessUrl = HostResourceProtocol.FormatAccessUrl(hostWgIp, stored.Protocol, stored.Port, stored.Path);
            results.Add(new NestResourceDescriptor(
                stored.Id,
                host.Id,
                host.Name,
                stored.Kind,
                stored.Name,
                stored.AccessMode,
                stored.Protocol,
                stored.Port,
                stored.Path,
                [account.Username],
                hostOnline,
                stored.UpdatedUtc,
                hostWgIp,
                accessUrl,
                stored.PublishedBy,
                stored.ManagedSmb));
        }

        var ordered = results
            .OrderByDescending(r => r.Online)
            .ThenBy(r => r.HostName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Kind, StringComparer.Ordinal)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return (200, new NestReply(Resource: new NestResourceReply(ordered)));
    }

    private NestResourceDescriptor[] DescribeHostResources(Enrollment host, string? hostWgIp)
    {
        bool hostOnline = online?.Invoke(host.Id) == true;
        return hostResources
            .Where(r => r.HostId == host.Id)
            .OrderBy(r => r.Kind, StringComparer.Ordinal)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r => new NestResourceDescriptor(
                r.Id,
                host.Id,
                host.Name,
                r.Kind,
                r.Name,
                r.AccessMode,
                r.Protocol,
                r.Port,
                r.Path,
                r.SharedWith,
                hostOnline,
                r.UpdatedUtc,
                hostWgIp,
                HostResourceProtocol.FormatAccessUrl(hostWgIp, r.Protocol, r.Port, r.Path),
                r.PublishedBy,
                r.ManagedSmb))
            .ToArray();
    }
}
