using System.Net;
using System.Net.Sockets;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private const string HostOwnerPrefix = "host:";
    private const string HostUserPeerPrefix = "hostuser:";
    private const string UserOwnerPrefix = "user:";
    private const int MaxWireGuardDevicesPerUser = 8;
    private const int MaxWireGuardTombstonesPerUser = 16;
    private const int MaxWireGuardRecords = 4096;
    private sealed record StoredHostUserBinding(string HostId, string Username, DateTimeOffset ExpiresUtc);

    private static readonly TimeSpan HostUserBindTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan HostUserBindPersistThreshold = TimeSpan.FromMinutes(7);
    private readonly Dictionary<(string HostId, string UsernameLower), (string Username, DateTimeOffset ExpiresUtc)> hostUserBindings = new();
    private readonly Dictionary<string, string> hostObservedSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> lastLoggedHostWgState = new(StringComparer.Ordinal);
    private volatile Dictionary<string, (WgKey32 SelfKey, Dictionary<WgKey32, string> AllowedPeers)>? wgRelayAuthCache;
    private long wgRelayAuthCacheTicks;
    private WireGuardIpam? wireGuard;

    internal void InvalidateWireGuardRelayAuthCache() => wgRelayAuthCache = null;

    internal string CurrentWireGuardPool()
    {
        lock (gate) return EnsureWireGuard().PrivatePool;
    }

    internal static string? NormalizeObservedIp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (!IPAddress.TryParse(trimmed, out var ip)) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return ip.ToString();
    }

    internal static bool IsPrivateOrLoopbackIp(string? hostOrIp)
    {
        if (string.IsNullOrWhiteSpace(hostOrIp)) return true;
        if (!IPAddress.TryParse(hostOrIp.Trim(), out var ip)) return false; // Explicit DNS name -> public/external
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 10) return true; // 10.0.0.0/8
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true; // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return true; // 192.168.0.0/16
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return true; // 100.64.0.0/10 CGNAT
            if (b[0] == 169 && b[1] == 254) return true; // 169.254.0.0/16 link-local
            if (b[0] == 0) return true;
            return false;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
            byte[] b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 ULA
            return false;
        }
        return false;
    }

    // Determines symmetrically whether two enrolled hosts should immediately route WireGuard over Nest Relay
    // instead of attempting direct UDP to an unreachable RFC1918 LAN address across WAN/NAT.
    internal static bool ShouldPreferRelay(string? myEndpointHost, string? myObservedIp, string? peerEndpointHost, string? peerObservedIp)
    {
        if (string.IsNullOrWhiteSpace(peerEndpointHost)) return true;
        if (!IsPrivateOrLoopbackIp(peerEndpointHost)) return false; // Peer advertised a public IP or DNS name.
        string? mine = NormalizeObservedIp(myObservedIp);
        string? theirs = NormalizeObservedIp(peerObservedIp);
        if (mine is null || theirs is null) return false;
        // Same public NAT/WAN IP (two hosts behind the same router) -> direct LAN may work.
        if (string.Equals(mine, theirs, StringComparison.OrdinalIgnoreCase)) return false;
        // Both observed on Nest's local private network (no WAN NAT hop) -> direct LAN UDP.
        if (IsPrivateOrLoopbackIp(mine) && IsPrivateOrLoopbackIp(theirs)) return false;
        // Otherwise: LAN<->WAN or two different remote WAN networks -> private LAN endpoints cannot reach directly.
        return true;
    }

    internal bool TryAuthorizeWireGuardRelayPacket(string srcHostId, WgKey32 destPublicKey, out WgKey32 srcPublicKey, out string destHostId)
    {
        srcPublicKey = default;
        destHostId = "";
        if (!IsWireGuardEnabled) return false;
        var snapshot = wgRelayAuthCache;
        long now = Environment.TickCount64;
        if (snapshot is null || (now - Volatile.Read(ref wgRelayAuthCacheTicks)) >= 3000)
        {
            lock (gate)
            {
                snapshot = wgRelayAuthCache;
                if (snapshot is null || (Environment.TickCount64 - wgRelayAuthCacheTicks) >= 3000)
                {
                    snapshot = BuildWireGuardRelayAuthSnapshotLocked();
                    wgRelayAuthCache = snapshot;
                    Volatile.Write(ref wgRelayAuthCacheTicks, Environment.TickCount64);
                }
            }
        }
        if (!snapshot.TryGetValue(srcHostId, out var entry)) return false;
        if (!entry.AllowedPeers.TryGetValue(destPublicKey, out var target)) return false;
        srcPublicKey = entry.SelfKey;
        destHostId = target;
        return true;
    }

    private Dictionary<string, (WgKey32 SelfKey, Dictionary<WgKey32, string> AllowedPeers)> BuildWireGuardRelayAuthSnapshotLocked()
    {
        var ipam = EnsureWireGuard();
        var activeHostLeases = new Dictionary<string, (Enrollment Host, WgKey32 Key)>(StringComparer.Ordinal);
        foreach (var lease in ipam.ActiveLeases())
        {
            if (!lease.OwnerId.StartsWith(HostOwnerPrefix, StringComparison.Ordinal)) continue;
            string hostId = lease.OwnerId[HostOwnerPrefix.Length..];
            var host = findHost?.Invoke(hostId);
            if (host is null || host.PreviewUntil is not null) continue;
            try { activeHostLeases[hostId] = (host, WgKey32.FromBase64(lease.PublicKey)); }
            catch { }
        }

        var keyToHostId = new Dictionary<WgKey32, string>();
        foreach (var (hostId, info) in activeHostLeases)
            keyToHostId[info.Key] = hostId;

        var map = new Dictionary<string, (WgKey32, Dictionary<WgKey32, string>)>(activeHostLeases.Count, StringComparer.Ordinal);
        foreach (var (hostId, info) in activeHostLeases)
        {
            var peers = AuthorizedPeersForHost(ipam, info.Host);
            var allowed = new Dictionary<WgKey32, string>();
            foreach (var peer in peers)
            {
                if (!peer.Id.StartsWith(HostOwnerPrefix, StringComparison.Ordinal) &&
                    !peer.Id.StartsWith(HostUserPeerPrefix, StringComparison.Ordinal))
                    continue;
                try
                {
                    var peerKey = WgKey32.FromBase64(peer.PublicKey);
                    if (keyToHostId.TryGetValue(peerKey, out var otherHostId) && otherHostId != hostId)
                        allowed[peerKey] = otherHostId;
                }
                catch { }
            }
            map[hostId] = (info.Key, allowed);
        }
        return map;
    }

    private WireGuardIpam EnsureWireGuard()
    {
        _ = Accounts;
        return wireGuard ??= new WireGuardIpam(WireGuardConfig.DefaultPrivatePool, WireGuardConfig.SuggestedDefaultPort);
    }

    private void LoadWireGuard(WireGuardIpamState? state)
    {
        wireGuard = state is null
            ? new WireGuardIpam(WireGuardConfig.DefaultPrivatePool, WireGuardConfig.SuggestedDefaultPort)
            : new WireGuardIpam(state.PrivatePool, state.DefaultUdpPort, state.Leases);
    }

    private WireGuardIpamState? SnapshotWireGuard() => wireGuard?.ExportState();

    private void LoadHostUserBindings(StoredHostUserBinding[]? saved)
    {
        hostUserBindings.Clear();
        if (saved is null) return;
        var now = SessionNow;
        foreach (var item in saved)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.HostId) || string.IsNullOrWhiteSpace(item.Username)) continue;
            if (item.ExpiresUtc <= now) continue;
            var key = (item.HostId, item.Username.ToLowerInvariant());
            hostUserBindings[key] = (item.Username, item.ExpiresUtc);
        }
    }

    private StoredHostUserBinding[]? SnapshotHostUserBindings()
    {
        PruneExpiredHostUserBindings();
        if (hostUserBindings.Count == 0) return null;
        return hostUserBindings
            .Select(kv => new StoredHostUserBinding(kv.Key.HostId, kv.Value.Username, kv.Value.ExpiresUtc))
            .ToArray();
    }

    // Dual-authenticated workstation user binding (HostKey + interactive Nest user session token)
    // so enrolled BiRD hosts can peer directly over their LocalSystem WireGuard adapter without UAC.
    private (int, NestReply) BindHostWireGuardUser(NestCommand command, string? token, string? source = null)
    {
        var host = findHost?.Invoke(command.HostId);
        if (host is null || host.PreviewUntil is not null || !Wire.SecretEquals(token, host.HostKey))
            return Error(403, "Workstation WireGuard user binding requires a valid Nest host enrollment.");
        var userToken = command.WireGuard?.UserToken;
        if (string.IsNullOrWhiteSpace(userToken) || FindSession(userToken) is not { Banned: false, MustChange: false } account)
            return Error(401, "Sign in to Nest again.");
        if (NestProtocol.IsAgenticRole(account.Role) && (!IsAgenticEnabled || host.NotForCodex))
            return Error(403, !IsAgenticEnabled ? AgenticDisabledMessage : "This host is excluded from Codex access.");
        if (!IsWireGuardEnabled)
        {
            var disabledIpam = EnsureWireGuard();
            return (200, new NestReply(
                Role: account.Username,
                WireGuard: new NestWireGuardReply(disabledIpam.PrivatePool, disabledIpam.DefaultUdpPort, null, [], Enabled: false)));
        }

        if (NormalizeObservedIp(source) is { } observedIp)
            hostObservedSources[host.Id] = observedIp;

        PruneExpiredHostUserBindings();
        var key = (host.Id, account.Username.ToLowerInvariant());
        bool isBind = command.Op == "host-wg-user-bind";
        bool hadExisting = hostUserBindings.TryGetValue(key, out var previousBinding);
        bool shouldPersist = false;
        if (isBind)
        {
            var nextExpiry = SessionNow + HostUserBindTtl;
            hostUserBindings[key] = (account.Username, nextExpiry);
            shouldPersist = !hadExisting || (previousBinding.ExpiresUtc - SessionNow) < HostUserBindPersistThreshold;
        }
        else
        {
            hostUserBindings.Remove(key);
            shouldPersist = hadExisting;
        }
        if (shouldPersist)
        {
            InvalidateWireGuardRelayAuthCache();
            Save(Accounts);
        }

        var ipam = EnsureWireGuard();
        string? hostIpv4 = ipam.FindActive(HostOwnerPrefix + host.Id)?.Ipv4;
        var peers = AuthorizedPeersForHost(ipam, host);
        if (isBind && !hadExisting)
        {
            diagnostics?.Info(NestDiagnostics.CatWireGuard, "wg.user.bind",
                $"Bound '{account.Username}' on host '{host.Name}' ({hostIpv4 ?? "no-wg-ip"}; {peers.Length} peer(s)).",
                actor: account.Username, target: host.Name, statusCode: 200);
        }
        else if (!isBind && hadExisting)
        {
            diagnostics?.Info(NestDiagnostics.CatWireGuard, "wg.user.unbind",
                $"Unbound '{account.Username}' from host '{host.Name}' ({peers.Length} peer(s) remaining).",
                actor: account.Username, target: host.Name, statusCode: 200);
        }
        return (200, new NestReply(
            Role: account.Username,
            WireGuard: new NestWireGuardReply(ipam.PrivatePool, ipam.DefaultUdpPort, hostIpv4, peers)));
    }

    private void PruneExpiredHostUserBindings()
    {
        if (hostUserBindings.Count == 0) return;
        var now = SessionNow;
        foreach (var k in hostUserBindings.Where(kv => kv.Value.ExpiresUtc <= now).Select(kv => kv.Key).ToArray())
            hostUserBindings.Remove(k);
    }

    private Account[] ActiveBoundAccountsOnHost(string hostId)
    {
        if (hostUserBindings.Count == 0) return [];
        var now = SessionNow;
        var list = new List<Account>();
        foreach (var ((boundHostId, _), (username, expiresUtc)) in hostUserBindings)
        {
            if (boundHostId != hostId || expiresUtc <= now) continue;
            if (FindAccount(username) is { Banned: false, MustChange: false } account)
                list.Add(account);
        }
        return list.ToArray();
    }

    // Host-authenticated WireGuard registration (uses the enrolled Host's HostKey).
    private (int, NestReply) RegisterHostWireGuard(NestCommand command, string? token, string? source = null)
    {
        var host = findHost?.Invoke(command.HostId);
        if (host is null || host.PreviewUntil is not null || !Wire.SecretEquals(token, host.HostKey))
            return Error(403, "WireGuard registration requires a valid Nest host enrollment.");
        if (command.WireGuard is not { PublicKey: { } publicKey } wg)
            return Error(400, "Supply a WireGuard public key.");

        try
        {
            if (NormalizeObservedIp(source) is { } observedIp)
                hostObservedSources[host.Id] = observedIp;
            var ipam = EnsureWireGuard();
            if (!IsWireGuardEnabled)
            {
                return (200, new NestReply(WireGuard: new NestWireGuardReply(
                    ipam.PrivatePool, ipam.DefaultUdpPort, AssignedIpv4: null, Peers: [], Enabled: false)));
            }
            ushort port = wg.EndpointHost is not null
                ? (wg.EndpointPort == 0 ? ipam.DefaultUdpPort : WireGuardConfig.ValidatePort(wg.EndpointPort))
                : (ushort)0;
            string ownerId = HostOwnerPrefix + host.Id;
            var existingLease = ipam.FindActive(ownerId);
            if (existingLease is null && ipam.TotalRecordCount >= MaxWireGuardRecords)
                return Error(409, "WireGuard lease storage has reached its limit.");
            bool leaseChanged = existingLease is null ||
                !string.Equals(existingLease.PublicKey, publicKey, StringComparison.Ordinal) ||
                !string.Equals(existingLease.EndpointHost, wg.EndpointHost, StringComparison.OrdinalIgnoreCase) ||
                existingLease.EndpointPort != port;
            var lease = ipam.RegisterOrUpdate(ownerId, publicKey, wg.EndpointHost, port, SessionNow);
            if (leaseChanged)
            {
                InvalidateWireGuardRelayAuthCache();
                Save(Accounts);
            }

            var peers = AuthorizedPeersForHost(ipam, host);
            string stateSig = $"{lease.Ipv4}|{wg.EndpointHost}:{port}|{hostObservedSources.GetValueOrDefault(host.Id)}|{peers.Length}|{string.Join(",", peers.Select(p => $"{p.Id}:{(p.PreferRelay ? "R" : "D")}"))}";
            if (!lastLoggedHostWgState.TryGetValue(host.Id, out var prevSig) || prevSig != stateSig)
            {
                lastLoggedHostWgState[host.Id] = stateSig;
                string epText = wg.EndpointHost is not null ? $"{wg.EndpointHost}:{port}" : "(roaming)";
                diagnostics?.Info(NestDiagnostics.CatWireGuard, "wg.host.register",
                    $"Host '{host.Name}' WG {lease.Ipv4} @ {epText} ({peers.Length} peer(s)).",
                    sourceIp: hostObservedSources.GetValueOrDefault(host.Id),
                    actor: host.Name, target: lease.Ipv4, statusCode: 200,
                    detail: peers.Length > 0 ? "Peers: " + string.Join("; ", peers.Select(p => $"{p.Id}={p.AllowedIpv4}{(p.PreferRelay ? " [relay]" : "")}")) : null);
            }
            return (200, new NestReply(WireGuard: new NestWireGuardReply(
                ipam.PrivatePool, ipam.DefaultUdpPort, lease.Ipv4, peers, Enabled: true)));
        }
        catch (InvalidOperationException ex) { return Error(409, ex.Message); }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return Error(400, ex.Message);
        }
    }

    // User-authenticated WireGuard operations (register, peers, revoke, pool-set, tombstone-release, list).
    private (int, NestReply) ExecuteWireGuard(NestWireGuardCommand? command, Account account)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Op))
            return Error(400, "Supply a WireGuard operation.");

        var ipam = EnsureWireGuard();
        if (!IsWireGuardEnabled && command.Op is "register" or "peers")
            return Error(403, WireGuardDisabledMessage);
        try
        {
            switch (command.Op)
            {
                case "register":
                {
                    if (string.IsNullOrWhiteSpace(command.PublicKey))
                        return Error(400, "Supply a WireGuard public key.");
                    if (account.Role != "Admin" && !AccountHasAnyWireGuardAccess(account))
                        return Error(403, "WireGuard access requires at least one assigned machine or shared resource.");
                    string deviceId = NormalizeDeviceId(command.DeviceId);
                    ushort port = command.EndpointHost is not null
                        ? (command.EndpointPort == 0 ? ipam.DefaultUdpPort : WireGuardConfig.ValidatePort(command.EndpointPort))
                        : (ushort)0;
                    string ownerId = UserOwnerId(account.Username, deviceId);
                    string userPrefix = UserOwnerPrefix + account.Username.ToLowerInvariant() + ":";
                    if (ipam.FindActive(ownerId) is null && (ipam.TotalRecordCount >= MaxWireGuardRecords ||
                        ipam.CountActiveByPrefix(userPrefix) >= MaxWireGuardDevicesPerUser))
                        return Error(409, "This account has reached its WireGuard device limit.");
                    var lease = ipam.RegisterOrUpdate(ownerId, command.PublicKey, command.EndpointHost, port, SessionNow);
                    Save(Accounts);
                    return (200, new NestReply(WireGuard: new NestWireGuardReply(
                        ipam.PrivatePool, ipam.DefaultUdpPort, lease.Ipv4, AuthorizedHostsForAccount(ipam, account), Enabled: true)));
                }
                case "peers":
                {
                    string deviceId = NormalizeDeviceId(command.DeviceId);
                    var mine = ipam.FindActive(UserOwnerId(account.Username, deviceId));
                    return (200, new NestReply(WireGuard: new NestWireGuardReply(
                        ipam.PrivatePool, ipam.DefaultUdpPort, mine?.Ipv4, AuthorizedHostsForAccount(ipam, account), Enabled: true)));
                }
                case "revoke":
                {
                    string target = command.TargetOwnerId is { Length: > 0 } explicitOwner
                        ? (account.Role == "Admin" ? explicitOwner : throw new UnauthorizedAccessException("Only a Nest Admin can revoke another owner's WireGuard lease."))
                        : UserOwnerId(account.Username, NormalizeDeviceId(command.DeviceId));
                    if (account.Role != "Admin")
                    {
                        string userPrefix = UserOwnerPrefix + account.Username.ToLowerInvariant() + ":";
                        if (ipam.CountTombstonesByPrefix(userPrefix) >= MaxWireGuardTombstonesPerUser)
                            return Error(409, "This account has reached its WireGuard revocation limit. Ask a Nest Admin to release tombstoned addresses.");
                    }
                    if (!ipam.RevokeToTombstone(target, SessionNow))
                        return Error(404, "No active WireGuard lease found for that owner.");
                    InvalidateWireGuardRelayAuthCache();
                    Save(Accounts);
                    return (200, new NestReply(WireGuard: new NestWireGuardReply(ipam.PrivatePool, ipam.DefaultUdpPort)));
                }
                case "pool-set":
                {
                    if (account.Role != "Admin") return Error(403, "A Nest Admin role is required.");
                    string nextPool = string.IsNullOrWhiteSpace(command.PrivatePool) ? ipam.PrivatePool : command.PrivatePool;
                    ushort nextPort = command.DefaultUdpPort == 0 ? ipam.DefaultUdpPort : WireGuardConfig.ValidatePort(command.DefaultUdpPort);
                    _ = WireGuardConfig.ParseRfc1918Pool16(nextPool);
                    var existingState = ipam.ExportState();
                    if (!string.Equals(nextPool, ipam.PrivatePool, StringComparison.Ordinal) && existingState.Leases.Length != 0)
                        return Error(409, "Cannot change the WireGuard /16 pool while active or tombstoned leases exist.");
                    wireGuard = new WireGuardIpam(nextPool, nextPort, existingState.Leases);
                    Save(Accounts);
                    return (200, new NestReply(WireGuard: new NestWireGuardReply(wireGuard.PrivatePool, wireGuard.DefaultUdpPort)));
                }
                case "tombstone-release":
                {
                    if (account.Role != "Admin") return Error(403, "A Nest Admin role is required.");
                    if (string.IsNullOrWhiteSpace(command.ReleaseIpv4))
                        return Error(400, "Supply the tombstoned IPv4 address to release.");
                    if (!ipam.ReleaseTombstone(command.ReleaseIpv4.Trim()))
                        return Error(404, "No tombstoned WireGuard lease found for that IPv4 address.");
                    Save(Accounts);
                    return (200, new NestReply(WireGuard: new NestWireGuardReply(ipam.PrivatePool, ipam.DefaultUdpPort)));
                }
                case "list":
                {
                    if (account.Role != "Admin") return Error(403, "A Nest Admin role is required.");
                    var snapshot = ipam.ExportState();
                    return (200, new NestReply(WireGuard: new NestWireGuardReply(
                        snapshot.PrivatePool, snapshot.DefaultUdpPort, Leases: snapshot.Leases)));
                }
                default:
                    return Error(400, "Unknown WireGuard operation.");
            }
        }
        catch (UnauthorizedAccessException ex) { return Error(403, ex.Message); }
        catch (InvalidOperationException ex) { return Error(409, ex.Message); }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return Error(400, ex.Message);
        }
    }

    internal (int Status, NestReply Reply) AdminWireGuard(NestWireGuardCommand? command)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Op))
            return Error(400, "Supply a WireGuard operation.");
        lock (gate)
        {
            var ipam = EnsureWireGuard();
            bool wgEnabled = IsWireGuardEnabled;
            try
            {
                switch (command.Op)
                {
                    case "list":
                    {
                        var snapshot = ipam.ExportState();
                        return (200, new NestReply(WireGuard: new NestWireGuardReply(
                            snapshot.PrivatePool, snapshot.DefaultUdpPort, Leases: snapshot.Leases, Enabled: wgEnabled)));
                    }
                    case "pool-set":
                    {
                        string nextPool = string.IsNullOrWhiteSpace(command.PrivatePool) ? ipam.PrivatePool : command.PrivatePool.Trim();
                        ushort nextPort = command.DefaultUdpPort == 0 ? ipam.DefaultUdpPort : WireGuardConfig.ValidatePort(command.DefaultUdpPort);
                        _ = WireGuardConfig.ParseRfc1918Pool16(nextPool);
                        var existingState = ipam.ExportState();
                        if (!string.Equals(nextPool, ipam.PrivatePool, StringComparison.Ordinal) && existingState.Leases.Length != 0)
                            return Error(409, "Cannot change the WireGuard /16 pool while active or tombstoned leases exist.");
                        wireGuard = new WireGuardIpam(nextPool, nextPort, existingState.Leases);
                        Save(Accounts);
                        var snapshot = wireGuard.ExportState();
                        return (200, new NestReply(WireGuard: new NestWireGuardReply(
                            snapshot.PrivatePool, snapshot.DefaultUdpPort, Leases: snapshot.Leases, Enabled: wgEnabled)));
                    }
                    case "revoke":
                    {
                        if (string.IsNullOrWhiteSpace(command.TargetOwnerId))
                            return Error(400, "Select a WireGuard lease owner to revoke.");
                        if (!ipam.RevokeToTombstone(command.TargetOwnerId.Trim(), SessionNow))
                            return Error(404, "No active WireGuard lease found for that owner.");
                        InvalidateWireGuardRelayAuthCache();
                        Save(Accounts);
                        var snapshot = ipam.ExportState();
                        return (200, new NestReply(WireGuard: new NestWireGuardReply(
                            snapshot.PrivatePool, snapshot.DefaultUdpPort, Leases: snapshot.Leases, Enabled: wgEnabled)));
                    }
                    case "tombstone-release":
                    {
                        if (string.IsNullOrWhiteSpace(command.ReleaseIpv4))
                            return Error(400, "Select a tombstoned IPv4 address to release.");
                        if (!ipam.ReleaseTombstone(command.ReleaseIpv4.Trim()))
                            return Error(404, "No tombstoned WireGuard lease found for that IPv4 address.");
                        Save(Accounts);
                        var snapshot = ipam.ExportState();
                        return (200, new NestReply(WireGuard: new NestWireGuardReply(
                            snapshot.PrivatePool, snapshot.DefaultUdpPort, Leases: snapshot.Leases, Enabled: wgEnabled)));
                    }
                    default:
                        return Error(400, "Unknown WireGuard admin operation.");
                }
            }
            catch (InvalidOperationException ex) { return Error(409, ex.Message); }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                return Error(400, ex.Message);
            }
        }
    }

    private WireGuardPeerSpec[] AuthorizedHostsForAccount(WireGuardIpam ipam, Account account)
    {
        var peers = new List<WireGuardPeerSpec>();
        foreach (var lease in ipam.ActiveLeases())
        {
            if (!lease.OwnerId.StartsWith(HostOwnerPrefix, StringComparison.Ordinal)) continue;
            string hostId = lease.OwnerId[HostOwnerPrefix.Length..];
            var host = findHost?.Invoke(hostId);
            if (host is null || host.PreviewUntil is not null) continue;
            if (!AccountMayAccessWireGuardHost(account, host)) continue;
            peers.Add(new WireGuardPeerSpec(hostId, lease.PublicKey, lease.Ipv4, lease.EndpointHost, lease.EndpointPort));
        }
        return peers.ToArray();
    }

    private WireGuardPeerSpec[] AuthorizedPeersForHost(WireGuardIpam ipam, Enrollment host)
    {
        var peers = new List<WireGuardPeerSpec>();
        var activeLeases = ipam.ActiveLeases().ToArray();
        foreach (var lease in activeLeases)
        {
            if (!lease.OwnerId.StartsWith(UserOwnerPrefix, StringComparison.Ordinal)) continue;
            string rest = lease.OwnerId[UserOwnerPrefix.Length..];
            int sep = rest.IndexOf(':');
            if (sep <= 0) continue;
            string username = rest[..sep];
            var account = FindAccount(username);
            if (account is not { Banned: false, MustChange: false }) continue;
            if (!AccountMayAccessWireGuardHost(account, host)) continue;
            // Clients initiate to hosts and roam behind NAT; do not push untrusted client EndpointHost/keepalive to hosts.
            peers.Add(new WireGuardPeerSpec(lease.OwnerId, lease.PublicKey, lease.Ipv4, null, 0, PersistentKeepaliveSeconds: 0));
        }

        // Enrolled Host-to-Host peering scoped strictly to active dual-authenticated user sessions.
        PruneExpiredHostUserBindings();
        if (hostUserBindings.Count > 0)
        {
            var myLease = ipam.FindActive(HostOwnerPrefix + host.Id);
            string? myObservedIp = hostObservedSources.GetValueOrDefault(host.Id);
            var localBoundAccounts = ActiveBoundAccountsOnHost(host.Id);
            foreach (var lease in activeLeases)
            {
                if (!lease.OwnerId.StartsWith(HostOwnerPrefix, StringComparison.Ordinal)) continue;
                string otherHostId = lease.OwnerId[HostOwnerPrefix.Length..];
                if (string.Equals(otherHostId, host.Id, StringComparison.Ordinal)) continue;
                var otherHost = findHost?.Invoke(otherHostId);
                if (otherHost is null || otherHost.PreviewUntil is not null) continue;

                bool outboundAuthorized = localBoundAccounts.Any(a => AccountMayAccessWireGuardHost(a, otherHost));
                string[] inboundAuthorizedUsers = ActiveBoundAccountsOnHost(otherHostId)
                    .Where(a => AccountMayAccessWireGuardHost(a, host))
                    .Select(a => a.Username)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(u => u, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (!outboundAuthorized && inboundAuthorizedUsers.Length == 0) continue;

                string peerId = inboundAuthorizedUsers.Length > 0
                    ? HostUserPeerPrefix + otherHostId + ":" + string.Join(",", inboundAuthorizedUsers)
                    : HostOwnerPrefix + otherHostId;
                string? peerObservedIp = hostObservedSources.GetValueOrDefault(otherHostId);
                bool preferRelay = ShouldPreferRelay(myLease?.EndpointHost, myObservedIp, lease.EndpointHost, peerObservedIp);
                ushort keepalive = (lease.EndpointHost is not null || preferRelay) ? (ushort)25 : (ushort)0;
                peers.Add(new WireGuardPeerSpec(
                    peerId,
                    lease.PublicKey,
                    lease.Ipv4,
                    lease.EndpointHost,
                    lease.EndpointPort,
                    PersistentKeepaliveSeconds: keepalive,
                    PreferRelay: preferRelay));
            }
        }
        return peers.ToArray();
    }

    private bool AccountHasAnyWireGuardAccess(Account account)
    {
        if (account.Role == "Admin") return true;
        foreach (var host in inventory?.Invoke() ?? [])
        {
            if (host.PreviewUntil is not null || findHost?.Invoke(host.Id) is null) continue;
            if (AccountMayAccessWireGuardHost(account, host)) return true;
        }
        return false;
    }

    private bool AccountMayAccessWireGuardHost(Account account, Enrollment host)
    {
        if (account.Role == "Codex" && host.NotForCodex) return false;
        return account.Role == "Admin" || HasHostAssignment(account, host) || HasSharedResourceOnHost(account, host);
    }

    private static string UserOwnerId(string username, string deviceId) =>
        UserOwnerPrefix + username.ToLowerInvariant() + ":" + deviceId;

    private static string NormalizeDeviceId(string? deviceId)
    {
        string value = string.IsNullOrWhiteSpace(deviceId) ? "default" : deviceId.Trim();
        if (value.Length > 64 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Device ID must be 1–64 ASCII letters, digits, hyphens, underscores, or dots.");
        return value.ToLowerInvariant();
    }
}
