using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record WireGuardHostConfiguration(
    string? WireGuardDll = null,
    ushort ListenPort = WireGuardConfig.SuggestedDefaultPort,
    string? AdvertisedHost = null,
    string AdapterName = WireGuardConfig.DefaultAdapterName,
    bool Enabled = true);

public sealed partial class Host
{
    internal const string WireGuardConfigFileName = "wireguard.json";
    private readonly TaskCompletionSource<string?> wireGuardIpv4Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim wireGuardRefreshSignal = new(0, 1);
    private readonly object wireGuardStateGate = new();
    private readonly HashSet<string> activeLocalBoundUsers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Username, long LastBindTicks)> statusBindCache = new(StringComparer.Ordinal);
    private volatile string? activeWireGuardIpv4;
    private volatile string activeWireGuardPool = WireGuardConfig.DefaultPrivatePool;
    private volatile WireGuardPeerSpec[] activeWireGuardPeers = [];
    private volatile Dictionary<string, string> activeWireGuardPeerUsers = new(StringComparer.Ordinal);
    private volatile string[] cachedShareableUsers = [];
    private volatile Func<CancellationToken, Task>? syncWireGuardPeersNow;
    private Task? inFlightPeerRefresh;
    private long lastCompletedPeerRefreshTicks;
    private long wireGuardTunnelGeneration;
    private HostSmbManager? hostSmbManager;

    private HostSmbManager EnsureHostSmbManager(Action<string>? log) =>
        hostSmbManager ??= new HostSmbManager(
            directory,
            protectForService: consoleDesktop is not null,
            log: log ?? (consoleDesktop is not null ? WindowsHostService.Log : null));

    private bool CanManageWindowsSmb()
    {
        if (consoleDesktop is not null) return true;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.IsSystem || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private void SignalWireGuardRefresh()
    {
        try
        {
            if (wireGuardRefreshSignal.CurrentCount == 0)
                wireGuardRefreshSignal.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private void RebuildActiveWireGuardPeerUsers()
    {
        string[] localUsers;
        lock (wireGuardStateGate) localUsers = activeLocalBoundUsers.ToArray();
        activeWireGuardPeerUsers = MapWireGuardPeerUsers(activeWireGuardPeers, activeWireGuardIpv4, localUsers);
    }

    private void ApplyFreshPeersFromNest(WireGuardPeerSpec[]? peers)
    {
        if (peers is null) return;
        bool kernelChanged = !SameKernelPeerList(activeWireGuardPeers, peers);
        activeWireGuardPeers = peers;
        RebuildActiveWireGuardPeerUsers();
        if (kernelChanged) SignalWireGuardRefresh();
    }

    private async Task RefreshWireGuardPeersCoalescedAsync(CancellationToken callerCt, CancellationToken hostStop)
    {
        var refreshNow = syncWireGuardPeersNow;
        if (refreshNow is null) return;

        Task taskToAwait;
        lock (wireGuardStateGate)
        {
            if (inFlightPeerRefresh is { IsCompleted: false } existing)
            {
                taskToAwait = existing;
            }
            else if (Environment.TickCount64 - lastCompletedPeerRefreshTicks < 500)
            {
                return;
            }
            else
            {
                taskToAwait = RunRefreshAsync();
                inFlightPeerRefresh = taskToAwait;
            }
        }

        async Task RunRefreshAsync()
        {
            try
            {
                await refreshNow(hostStop).ConfigureAwait(false);
                Interlocked.Exchange(ref lastCompletedPeerRefreshTicks, Environment.TickCount64);
            }
            catch { }
        }

        await taskToAwait.WaitAsync(callerCt).ConfigureAwait(false);
    }

    internal static Dictionary<string, string> MapWireGuardPeerUsers(
        WireGuardPeerSpec[] peers,
        string? localIpv4 = null,
        IEnumerable<string>? localUsers = null)
    {
        var buckets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void AddUser(string ip, string user)
        {
            if (string.IsNullOrWhiteSpace(ip) || string.IsNullOrWhiteSpace(user)) return;
            if (!buckets.TryGetValue(ip, out var set))
                buckets[ip] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(user.Trim());
        }

        foreach (var peer in peers)
        {
            if (peer is null || string.IsNullOrWhiteSpace(peer.Id) || string.IsNullOrWhiteSpace(peer.AllowedIpv4)) continue;
            string trimmedIp = peer.AllowedIpv4.Trim();
            string bareIp = trimmedIp.EndsWith("/32", StringComparison.Ordinal) ? trimmedIp[..^3] : trimmedIp;
            if (peer.Id.StartsWith("user:", StringComparison.Ordinal))
            {
                string rest = peer.Id["user:".Length..];
                int sep = rest.IndexOf(':');
                if (sep > 0) AddUser(bareIp, rest[..sep]);
            }
            else if (peer.Id.StartsWith("hostuser:", StringComparison.Ordinal))
            {
                string rest = peer.Id["hostuser:".Length..];
                int sep = rest.IndexOf(':');
                if (sep > 0 && sep + 1 < rest.Length)
                {
                    foreach (var u in rest[(sep + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        AddUser(bareIp, u);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(localIpv4) && localUsers is not null)
        {
            string bareLocal = localIpv4.EndsWith("/32", StringComparison.Ordinal) ? localIpv4[..^3] : localIpv4;
            foreach (var u in localUsers) AddUser(bareLocal, u);
        }

        var map = new Dictionary<string, string>(buckets.Count, StringComparer.Ordinal);
        foreach (var (ip, users) in buckets)
            map[ip] = string.Join(",", users.OrderBy(u => u, StringComparer.OrdinalIgnoreCase));
        return map;
    }

    internal static string? DetectPrimaryLanIpv4(string? excludePool = WireGuardConfig.DefaultPrivatePool, string? targetUrl = null)
    {
        byte[]? excludedPrefix = null;
        if (!string.IsNullOrWhiteSpace(excludePool))
        {
            try { excludedPrefix = WireGuardConfig.ParseRfc1918Pool16(excludePool); }
            catch { excludedPrefix = null; }
        }

        bool IsUsableIpv4(IPAddress addr, out string validated)
        {
            validated = "";
            if (addr.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] bytes = addr.GetAddressBytes();
            if (bytes[0] == 0 || bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254)) return false;
            if (excludedPrefix is not null && bytes[0] == excludedPrefix[0] && bytes[1] == excludedPrefix[1]) return false;
            try { validated = WireGuardConfig.ValidateEndpointHost(addr.ToString()); return true; }
            catch { return false; }
        }

        // First ask the OS routing table which local IPv4 reaches the Nest relay (or default route).
        try
        {
            string probeHost = "1.1.1.1";
            int probePort = 443;
            if (!string.IsNullOrWhiteSpace(targetUrl) && Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                probeHost = uri.Host;
                probePort = uri.Port > 0 ? uri.Port : 443;
            }
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(probeHost, probePort);
            if (probe.LocalEndPoint is IPEndPoint localEp && IsUsableIpv4(localEp.Address, out var routedIp))
                return routedIp;
        }
        catch { }

        string? fallbackCandidate = null;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                string name = nic.Name ?? "";
                string desc = nic.Description ?? "";
                if (IsVirtualOrOverlayAdapter(name, desc))
                    continue;

                var props = nic.GetIPProperties();
                bool hasIpv4Gateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any));

                foreach (var uni in props.UnicastAddresses)
                {
                    if (!IsUsableIpv4(uni.Address, out var candidate)) continue;
                    if (hasIpv4Gateway) return candidate;
                    fallbackCandidate ??= candidate;
                }
            }
        }
        catch { }

        return fallbackCandidate;
    }

    private static bool IsVirtualOrOverlayAdapter(string name, string desc)
    {
        static bool Has(string s, string token) => s.Contains(token, StringComparison.OrdinalIgnoreCase);
        return name.StartsWith("BiRD-WG", StringComparison.OrdinalIgnoreCase)
            || Has(desc, "WireGuard") || Has(desc, "Wintun") || Has(desc, "TAP-Windows")
            || Has(name, "WSL") || Has(name, "Default Switch") || Has(name, "vEthernet")
            || Has(desc, "Hyper-V") || Has(desc, "VMware") || Has(desc, "VirtualBox")
            || Has(name, "Docker") || Has(name, "Tailscale") || Has(desc, "Tailscale")
            || Has(name, "ZeroTier") || Has(desc, "ZeroTier") || Has(desc, "OpenVPN") || Has(name, "NordLynx");
    }

    internal static ushort SelectAvailableListenPort(ushort preferredPort, bool allowFallback)
    {
        _ = WireGuardConfig.ValidatePort(preferredPort, nameof(preferredPort));
        if (!allowFallback || IsUdpPortAvailable(preferredPort)) return preferredPort;

        ushort[] fallbacks = [51443, 51444, 51445, 51446];
        foreach (ushort candidate in fallbacks)
        {
            if (candidate != WireGuardConfig.ForbiddenStandardPort && IsUdpPortAvailable(candidate))
                return candidate;
        }

        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                using var probe = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                int ephemeral = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
                if (ephemeral is >= 1 and <= ushort.MaxValue && ephemeral != WireGuardConfig.ForbiddenStandardPort)
                    return (ushort)ephemeral;
            }
            catch { }
        }
        return preferredPort;
    }

    private static bool IsUdpPortAvailable(ushort port)
    {
        try
        {
            using var probe = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    internal static bool HasSyncUserToken(HostResourceBridgeRequest request, out string userToken, out string error)
    {
        if (string.IsNullOrWhiteSpace(request.UserToken))
        {
            userToken = "";
            error = "Sign in to Nest to sync shared resources.";
            return false;
        }
        userToken = request.UserToken;
        error = "";
        return true;
    }

    internal static bool SameKernelPeerList(WireGuardPeerSpec[] a, WireGuardPeerSpec[] b)
    {
        if (a.Length != b.Length) return false;
        var map = new Dictionary<string, WireGuardPeerSpec>(a.Length, StringComparer.Ordinal);
        foreach (var peer in a) map[peer.PublicKey] = peer;
        foreach (var peer in b)
        {
            if (!map.TryGetValue(peer.PublicKey, out var existing) || !WireGuardTunnel.SameKernelPeer(existing, peer))
                return false;
        }
        return true;
    }

    private async Task<(bool Ok, string? Username, string? Error)> VerifyBridgeNestUserAsync(
        string? userToken,
        CloudEndpoint endpoint,
        CancellationToken ct,
        bool forceRemoteCheck = false)
    {
        if (string.IsNullOrWhiteSpace(userToken))
            return (false, null, "Sign in to Nest to use host resources.");

        if (!forceRemoteCheck)
        {
            lock (wireGuardStateGate)
            {
                if (statusBindCache.TryGetValue(userToken, out var cached) &&
                    (Environment.TickCount64 - cached.LastBindTicks) < 60_000)
                {
                    return (true, cached.Username, null);
                }
            }
        }

        try
        {
            var bindReply = await NestCli.Send(endpoint.Url, new NestCommand(
                "host-wg-user-bind",
                HostId: endpoint.HostId,
                WireGuard: new NestWireGuardCommand("bind-user", UserToken: userToken)),
                endpoint.Key, ct).ConfigureAwait(false);
            string? boundUser = bindReply.Role is { Length: > 0 } u ? u : null;
            if (boundUser is null)
                return (false, null, "Nest session could not be verified.");

            lock (wireGuardStateGate)
            {
                activeLocalBoundUsers.Add(boundUser);
                statusBindCache[userToken] = (boundUser, Environment.TickCount64);
            }
            if (bindReply.WireGuard?.Peers is { } freshPeers)
                ApplyFreshPeersFromNest(freshPeers);
            else
                RebuildActiveWireGuardPeerUsers();
            return (true, boundUser, null);
        }
        catch (Exception ex) when (ex is NestSessionProblem || (ex is NestRequestFailed nrf && nrf.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            EvictStatusBindToken(userToken);
            return (false, null, "Nest session expired. Sign in again.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, "Could not verify Nest session: " + ex.Message);
        }
    }

    private Task RunLocalResourceBridge(CancellationToken stop, Action<string>? log)
    {
        var smbMgr = EnsureHostSmbManager(log);
        return HostResourceBridge.RunServerAsync(async (request, ctx, ct) =>
        {
            string? wgIp = activeWireGuardIpv4;
            var peerUsers = activeWireGuardPeerUsers;
            long tunnelGen = Volatile.Read(ref wireGuardTunnelGeneration);

            (bool Ok, HostSmbManager.CallerIdentity? Caller, string? Error) callerIdentity = (false, null, "Could not verify caller identity.");
            try
            {
                ctx.RunAsClient(() => callerIdentity = HostSmbManager.CaptureImpersonatedCaller(null));
            }
            catch (Exception ex)
            {
                callerIdentity = (false, null, $"Caller identity check failed: {ex.Message}");
            }
            if (!callerIdentity.Ok || callerIdentity.Caller is null)
            {
                return new HostResourceBridgeResponse(
                    Ok: false,
                    Error: callerIdentity.Error ?? "Unauthorized resource bridge caller.",
                    HostId: enrollments.Length > 0 ? enrollments[0].HostId : null,
                    HostName: Environment.MachineName,
                    NestRelay: enrollments.Length > 0 ? enrollments[0].Url : null);
            }
            var bridgeCaller = callerIdentity.Caller;

            if (request.Op is "smb-upsert" or "smb-remove")
            {
                if (!CanManageWindowsSmb())
                {
                    return new HostResourceBridgeResponse(
                        Ok: false,
                        Error: "Managing BiRD native SMB shares requires the elevated BiRD Host Service.",
                        HostId: enrollments.Length > 0 ? enrollments[0].HostId : null,
                        HostName: Environment.MachineName,
                        NestRelay: enrollments.Length > 0 ? enrollments[0].Url : null,
                        WireGuardIpv4: wgIp,
                        WireGuardActive: !string.IsNullOrEmpty(wgIp),
                        PeerUsers: peerUsers,
                        TunnelGeneration: tunnelGen,
                        ManagedShareNames: smbMgr.ListManagedShares().Select(s => s.ShareName).ToArray());
                }

                if (!bridgeCaller.IsAdmin)
                {
                    if (enrollments.Length == 0)
                    {
                        return new HostResourceBridgeResponse(
                            Ok: false,
                            Error: "Managing SMB shares as a standard user requires this host to be enrolled in Nest.",
                            HostName: Environment.MachineName);
                    }
                    var (authOk, _, authErr) = await VerifyBridgeNestUserAsync(request.UserToken, enrollments[0], ct).ConfigureAwait(false);
                    if (!authOk)
                    {
                        return new HostResourceBridgeResponse(
                            Ok: false,
                            Error: authErr ?? "Sign in to Nest to manage SMB shares.",
                            HostId: enrollments[0].HostId,
                            HostName: Environment.MachineName,
                            NestRelay: enrollments[0].Url);
                    }
                    if (request.Op == "smb-upsert" && (request.SharedWith?.Length ?? 0) > 0)
                    {
                        string[] allowed = cachedShareableUsers;
                        if (allowed.Length == 0)
                        {
                            try
                            {
                                var listReply = await NestCli.Send(enrollments[0].Url,
                                    new NestCommand("host-resource-list", HostId: enrollments[0].HostId),
                                    enrollments[0].Key, ct).ConfigureAwait(false);
                                if (listReply.Resource?.ShareableUsers is { } freshAllowed)
                                {
                                    allowed = freshAllowed;
                                    cachedShareableUsers = freshAllowed;
                                }
                            }
                            catch { }
                        }
                        var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
                        if (request.SharedWith!.Any(u => string.IsNullOrWhiteSpace(u) || !allowedSet.Contains(u.Trim())))
                        {
                            return new HostResourceBridgeResponse(
                                Ok: false,
                                Error: "Share recipients must be authorized Nest users for this host.",
                                HostId: enrollments[0].HostId,
                                HostName: Environment.MachineName,
                                NestRelay: enrollments[0].Url);
                        }
                    }
                }

                string? resolvedLocalPath = request.LocalPath;
                if (request.Op == "smb-upsert" && string.IsNullOrWhiteSpace(resolvedLocalPath) && !string.IsNullOrWhiteSpace(request.SourceShareName))
                {
                    resolvedLocalPath = HostSmbManager.TryResolveExistingSharePath(request.SourceShareName);
                    if (string.IsNullOrWhiteSpace(resolvedLocalPath))
                    {
                        return new HostResourceBridgeResponse(
                            Ok: false,
                            Error: $"Could not locate the local folder for Windows share '{request.SourceShareName}'.",
                            HostId: enrollments.Length > 0 ? enrollments[0].HostId : null,
                            HostName: Environment.MachineName,
                            NestRelay: enrollments.Length > 0 ? enrollments[0].Url : null,
                            WireGuardIpv4: wgIp,
                            WireGuardActive: !string.IsNullOrEmpty(wgIp),
                            PeerUsers: peerUsers,
                            TunnelGeneration: tunnelGen,
                            ManagedShareNames: smbMgr.ListManagedShares().Select(s => s.ShareName).ToArray());
                    }
                }

                (bool Ok, HostSmbManager.CallerIdentity? Caller, string? Error) callerCheck = (false, null, "Could not inspect caller identity.");
                try
                {
                    callerCheck = request.Op == "smb-upsert"
                        ? HostSmbManager.AuthorizeCallerForFolder(resolvedLocalPath, request.AccessMode, ctx.RunAsClient)
                        : HostSmbManager.AuthorizeCallerForFolder(null, null, ctx.RunAsClient);
                }
                catch (Exception ex)
                {
                    callerCheck = (false, null, $"Caller authorization check failed ({ex.GetType().Name}): {ex.Message}");
                }

                if (!callerCheck.Ok || callerCheck.Caller is null)
                {
                    return new HostResourceBridgeResponse(
                        Ok: false,
                        Error: callerCheck.Error ?? "Unauthorized SMB share request.",
                        HostId: enrollments.Length > 0 ? enrollments[0].HostId : null,
                        HostName: Environment.MachineName,
                        NestRelay: enrollments.Length > 0 ? enrollments[0].Url : null,
                        WireGuardIpv4: wgIp,
                        WireGuardActive: !string.IsNullOrEmpty(wgIp),
                        PeerUsers: peerUsers,
                        TunnelGeneration: tunnelGen,
                        ManagedShareNames: smbMgr.ListManagedShares().Select(s => s.ShareName).ToArray());
                }

                if (request.Op == "smb-upsert")
                {
                    var (ok, effectiveShareName, err) = smbMgr.UpsertShare(
                        request.ResourceId,
                        request.DisplayName ?? "",
                        resolvedLocalPath ?? "",
                        request.AccessMode ?? HostResourceProtocol.AccessReadOnly,
                        request.SharedWith ?? [],
                        callerCheck.Caller);
                    return new HostResourceBridgeResponse(
                        Ok: ok,
                        Error: err,
                        HostId: enrollments.Length > 0 ? enrollments[0].HostId : null,
                        HostName: Environment.MachineName,
                        NestRelay: enrollments.Length > 0 ? enrollments[0].Url : null,
                        WireGuardIpv4: activeWireGuardIpv4,
                        WireGuardActive: !string.IsNullOrEmpty(activeWireGuardIpv4),
                        PeerUsers: activeWireGuardPeerUsers,
                        TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration),
                        EffectiveShareName: effectiveShareName,
                        ManagedShareNames: smbMgr.ListManagedShares().Select(s => s.ShareName).ToArray());
                }
                else
                {
                    var (ok, err) = smbMgr.RemoveShare(request.ResourceId, callerCheck.Caller);
                    return new HostResourceBridgeResponse(
                        Ok: ok,
                        Error: err,
                        HostId: enrollments.Length > 0 ? enrollments[0].HostId : null,
                        HostName: Environment.MachineName,
                        NestRelay: enrollments.Length > 0 ? enrollments[0].Url : null,
                        WireGuardIpv4: activeWireGuardIpv4,
                        WireGuardActive: !string.IsNullOrEmpty(activeWireGuardIpv4),
                        PeerUsers: activeWireGuardPeerUsers,
                        TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration),
                        ManagedShareNames: smbMgr.ListManagedShares().Select(s => s.ShareName).ToArray());
                }
            }

            if (request.Op is "install-printer" or "uninstall-printer" or "ensure-webdav" or "peers" or "refresh-peers" or "status")
            {
                if (!bridgeCaller.IsAdmin)
                {
                    if (enrollments.Length == 0)
                    {
                        if (request.Op is "install-printer" or "uninstall-printer" or "ensure-webdav")
                        {
                            return new HostResourceBridgeResponse(false, "Sign in to Nest to use host resources.",
                                HostName: Environment.MachineName);
                        }
                    }
                    else
                    {
                        var (authOk, _, authErr) = await VerifyBridgeNestUserAsync(request.UserToken, enrollments[0], ct).ConfigureAwait(false);
                        if (!authOk)
                        {
                            return new HostResourceBridgeResponse(
                                Ok: false,
                                Error: authErr ?? "Sign in to Nest to use host resources.",
                                HostId: enrollments[0].HostId,
                                HostName: Environment.MachineName,
                                NestRelay: enrollments[0].Url);
                        }
                    }
                }
            }

            if (enrollments.Length == 0)
            {
                return new HostResourceBridgeResponse(
                    Ok: true,
                    HostName: Environment.MachineName,
                    WireGuardIpv4: wgIp,
                    WireGuardActive: !string.IsNullOrEmpty(wgIp),
                    PeerUsers: peerUsers,
                    ShareableUsers: [],
                    Resources: [],
                    TunnelGeneration: tunnelGen,
                    ManagedShareNames: smbMgr.ListManagedShares().Select(s => s.ShareName).ToArray());
            }

            var endpoint = enrollments[0];
            try
            {
                if (request.Op is "install-printer" or "uninstall-printer")
                {
                    var (ok, err, installedName) = request.Op == "install-printer"
                        ? InstallWireGuardIppPrinter(request.PrinterName, request.TargetIpv4, request.TargetPort, log)
                        : UninstallWireGuardIppPrinter(request.PrinterName, log);
                    return new HostResourceBridgeResponse(
                        Ok: ok,
                        Error: err,
                        HostId: endpoint.HostId,
                        HostName: Environment.MachineName,
                        NestRelay: endpoint.Url,
                        WireGuardIpv4: activeWireGuardIpv4,
                        WireGuardActive: !string.IsNullOrEmpty(activeWireGuardIpv4),
                        PeerUsers: activeWireGuardPeerUsers,
                        TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration),
                        InstalledPrinterName: installedName);
                }

                if (request.Op is "peers" or "refresh-peers" or "ensure-webdav")
                {
                    if (request.Op == "refresh-peers")
                    {
                        try { await RefreshWireGuardPeersCoalescedAsync(ct, stop).ConfigureAwait(false); } catch { }
                    }
                    else if (request.Op == "ensure-webdav")
                    {
                        EnsureWindowsWebClientRunning(log);
                    }
                    return new HostResourceBridgeResponse(
                        Ok: true,
                        HostId: endpoint.HostId,
                        HostName: Environment.MachineName,
                        NestRelay: endpoint.Url,
                        WireGuardIpv4: activeWireGuardIpv4,
                        WireGuardActive: !string.IsNullOrEmpty(activeWireGuardIpv4),
                        PeerUsers: activeWireGuardPeerUsers,
                        TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration));
                }

                if (request.Op is "bind-user" or "unbind-user")
                {
                    if (string.IsNullOrWhiteSpace(request.UserToken))
                        return new HostResourceBridgeResponse(false, "Missing user session token.", endpoint.HostId, Environment.MachineName,
                            endpoint.Url, wgIp, !string.IsNullOrEmpty(wgIp), peerUsers, TunnelGeneration: tunnelGen);
                    string nestOp = request.Op == "bind-user" ? "host-wg-user-bind" : "host-wg-user-unbind";
                    NestReply bindReply;
                    try
                    {
                        bindReply = await NestCli.Send(endpoint.Url, new NestCommand(
                            nestOp,
                            HostId: endpoint.HostId,
                            WireGuard: new NestWireGuardCommand(request.Op, UserToken: request.UserToken)),
                            endpoint.Key, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is NestSessionProblem || (ex is NestRequestFailed nrf && nrf.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
                    {
                        EvictStatusBindToken(request.UserToken);
                        return new HostResourceBridgeResponse(false, "Nest session expired. Sign in again.", endpoint.HostId, Environment.MachineName,
                            endpoint.Url, activeWireGuardIpv4, !string.IsNullOrEmpty(activeWireGuardIpv4), activeWireGuardPeerUsers,
                            TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration));
                    }
                    if (bindReply.Role is { Length: > 0 } boundUser)
                    {
                        lock (wireGuardStateGate)
                        {
                            if (request.Op == "bind-user")
                            {
                                activeLocalBoundUsers.Add(boundUser);
                                statusBindCache[request.UserToken] = (boundUser, Environment.TickCount64);
                            }
                            else
                            {
                                activeLocalBoundUsers.Remove(boundUser);
                                statusBindCache.Remove(request.UserToken);
                            }
                        }
                    }
                    if (bindReply.WireGuard?.Peers is { } freshPeers)
                        ApplyFreshPeersFromNest(freshPeers);
                    else
                        RebuildActiveWireGuardPeerUsers();
                    return new HostResourceBridgeResponse(
                        Ok: true,
                        HostId: endpoint.HostId,
                        HostName: Environment.MachineName,
                        NestRelay: endpoint.Url,
                        WireGuardIpv4: activeWireGuardIpv4,
                        WireGuardActive: !string.IsNullOrEmpty(activeWireGuardIpv4),
                        PeerUsers: activeWireGuardPeerUsers,
                        TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration));
                }

                NestResourceItem[]? verifiedSyncResources = null;
                if (request.Op == "sync")
                {
                    if (!HasSyncUserToken(request, out string syncUserToken, out string syncTokenErr))
                    {
                        return new HostResourceBridgeResponse(false, syncTokenErr, endpoint.HostId, Environment.MachineName,
                            endpoint.Url, activeWireGuardIpv4, !string.IsNullOrEmpty(activeWireGuardIpv4), activeWireGuardPeerUsers,
                            TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration));
                    }
                    var (syncAuthOk, verifiedUser, syncAuthErr) = await VerifyBridgeNestUserAsync(syncUserToken, endpoint, ct, forceRemoteCheck: true).ConfigureAwait(false);
                    if (!syncAuthOk)
                    {
                        return new HostResourceBridgeResponse(false, syncAuthErr ?? "Nest session expired. Sign in again.", endpoint.HostId, Environment.MachineName,
                            endpoint.Url, activeWireGuardIpv4, !string.IsNullOrEmpty(activeWireGuardIpv4), activeWireGuardPeerUsers,
                            TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration));
                    }

                    verifiedSyncResources = (request.Resources ?? [])
                        .Select(item => verifiedUser is not null ? item with { PublishedBy = verifiedUser } : item)
                        .ToArray();
                    smbMgr.ReconcileFromActiveResources(verifiedSyncResources, bridgeCaller);
                }
                NestCommand nestCmd = request.Op switch
                {
                    "status" => new NestCommand("host-resource-list", HostId: endpoint.HostId),
                    "sync" => new NestCommand("host-resource-sync", HostId: endpoint.HostId,
                        Resource: new NestResourceCommand("sync", verifiedSyncResources ?? [], smbMgr.GetActiveBridgeCredentials(), UserToken: request.UserToken)),
                    _ => throw new ArgumentException("Unknown local resource bridge operation.")
                };
                var reply = await NestCli.Send(endpoint.Url, nestCmd, endpoint.Key, ct).ConfigureAwait(false);
                if (request.Op == "sync") SignalWireGuardRefresh();
                var res = reply.Resource;
                if (res?.ShareableUsers is { } shareableUsers)
                    cachedShareableUsers = shareableUsers;
                return new HostResourceBridgeResponse(
                    Ok: true,
                    HostId: res?.HostId ?? endpoint.HostId,
                    HostName: res?.HostName ?? Environment.MachineName,
                    NestRelay: endpoint.Url,
                    WireGuardIpv4: activeWireGuardIpv4 ?? res?.WireGuardIpv4,
                    WireGuardActive: !string.IsNullOrEmpty(activeWireGuardIpv4),
                    PeerUsers: activeWireGuardPeerUsers,
                    ShareableUsers: res?.ShareableUsers ?? [],
                    Resources: res?.Resources ?? [],
                    TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration),
                    ManagedShareNames: smbMgr.ListManagedShares().Select(s => s.ShareName).ToArray());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (request.Op == "status")
                {
                    return new HostResourceBridgeResponse(
                        Ok: true,
                        Error: ex.Message,
                        HostId: endpoint.HostId,
                        HostName: Environment.MachineName,
                        NestRelay: endpoint.Url,
                        WireGuardIpv4: activeWireGuardIpv4,
                        WireGuardActive: !string.IsNullOrEmpty(activeWireGuardIpv4),
                        PeerUsers: activeWireGuardPeerUsers,
                        ShareableUsers: [],
                        Resources: [],
                        TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration),
                        ManagedShareNames: smbMgr.ListManagedShares().Select(s => s.ShareName).ToArray());
                }
                return new HostResourceBridgeResponse(false, ex.Message, endpoint.HostId, Environment.MachineName,
                    endpoint.Url, activeWireGuardIpv4, !string.IsNullOrEmpty(activeWireGuardIpv4), activeWireGuardPeerUsers,
                    TunnelGeneration: Volatile.Read(ref wireGuardTunnelGeneration));
            }
        }, stop, log: log);
    }

    private void EvictStatusBindToken(string token)
    {
        bool changed = false;
        lock (wireGuardStateGate)
        {
            if (statusBindCache.Remove(token, out var removed))
            {
                // Remove from activeLocalBoundUsers if no other live token maps to the same user.
                if (!statusBindCache.Values.Any(v => string.Equals(v.Username, removed.Username, StringComparison.OrdinalIgnoreCase)))
                    changed = activeLocalBoundUsers.Remove(removed.Username);
            }
        }
        if (changed) RebuildActiveWireGuardPeerUsers();
    }

    internal static string ResolveWireGuardDllPath(string? configuredPath)
    {
        string path = string.IsNullOrWhiteSpace(configuredPath) ||
                      string.Equals(configuredPath.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(AppContext.BaseDirectory, "wireguard.dll")
            : Path.GetFullPath(configuredPath.Trim());
        if (!File.Exists(path))
            throw new FileNotFoundException($"Signed wireguard.dll was not found at '{path}'.", path);
        EmbeddedSsh.RejectReparseAncestors(path);
        return path;
    }

    internal static string WriteWireGuardConfiguration(string stateDirectory, WireGuardHostConfiguration config, bool protectForService)
    {
        _ = WireGuardConfig.ValidatePort(config.ListenPort, nameof(config.ListenPort));
        if (!string.IsNullOrWhiteSpace(config.AdvertisedHost))
            _ = WireGuardConfig.ValidateEndpointHost(config.AdvertisedHost);
        if (string.IsNullOrWhiteSpace(config.AdapterName) || config.AdapterName.Length > 32)
            throw new ArgumentException("Adapter name must be 1–32 characters.");

        string root = Path.GetFullPath(stateDirectory);
        Directory.CreateDirectory(root);
        EmbeddedSsh.RejectReparseAncestors(root);
        string path = Path.Combine(root, WireGuardConfigFileName);
        if (File.Exists(path)) EmbeddedSsh.RejectReparseAncestors(path);

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(config, new JsonSerializerOptions(Wire.Json) { WriteIndented = true });
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            if (protectForService)
            {
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
                new FileInfo(staged).SetAccessControl(security);
            }
            File.Move(staged, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
        return path;
    }

    internal static string WriteWireGuardDisabled(string stateDirectory, bool protectForService) =>
        WriteWireGuardConfiguration(stateDirectory, new WireGuardHostConfiguration(Enabled: false), protectForService);

    private async Task<bool> WaitForNextWireGuardTickAsync(CancellationToken stop)
    {
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var delayTask = Task.Delay(TimeSpan.FromSeconds(15), waitCts.Token);
        var signalTask = wireGuardRefreshSignal.WaitAsync(waitCts.Token);
        try
        {
            _ = await Task.WhenAny(delayTask, signalTask).ConfigureAwait(false);
        }
        finally
        {
            try { waitCts.Cancel(); } catch { }
        }
        return !stop.IsCancellationRequested;
    }

    private async Task RunOptionalWireGuard(CancellationToken stop, Action<string>? log)
    {
        if (synthetic || jobs is not null || enrollments.Length == 0)
        {
            wireGuardIpv4Ready.TrySetResult(null);
            return;
        }

        Action<string>? wgLog = log ?? (consoleDesktop is not null ? WindowsHostService.Log : null);
        string configPath = Path.Combine(Path.GetFullPath(directory), WireGuardConfigFileName);
        bool autoDefault = !File.Exists(configPath);

        WireGuardHostConfiguration config;
        string dllPath;
        try
        {
            if (autoDefault)
            {
                // Auto-enable WireGuard backend by default for enrolled Windows Service hosts
                // whenever bundled wireguard.dll is present (non-service dev runs remain opt-in).
                if (consoleDesktop is null)
                {
                    wireGuardIpv4Ready.TrySetResult(null);
                    return;
                }
                string bundledDll = Path.Combine(AppContext.BaseDirectory, "wireguard.dll");
                if (!File.Exists(bundledDll))
                {
                    wireGuardIpv4Ready.TrySetResult(null);
                    return;
                }
                config = new WireGuardHostConfiguration(
                    WireGuardDll: null,
                    ListenPort: WireGuardConfig.SuggestedDefaultPort,
                    AdvertisedHost: null,
                    AdapterName: WireGuardConfig.DefaultAdapterName,
                    Enabled: true);
                dllPath = ResolveWireGuardDllPath(null);
            }
            else
            {
                EmbeddedSsh.RejectReparseAncestors(configPath);
                config = JsonSerializer.Deserialize<WireGuardHostConfiguration>(File.ReadAllText(configPath), Wire.Json)
                    ?? throw new InvalidDataException("Invalid wireguard.json.");
                if (!config.Enabled)
                {
                    wgLog?.Invoke("WireGuard backend is explicitly disabled in wireguard.json.");
                    wireGuardIpv4Ready.TrySetResult(null);
                    return;
                }
                _ = WireGuardConfig.ValidatePort(config.ListenPort, nameof(config.ListenPort));
                if (config.AdvertisedHost is not null) _ = WireGuardConfig.ValidateEndpointHost(config.AdvertisedHost);
                dllPath = ResolveWireGuardDllPath(config.WireGuardDll);
            }
        }
        catch (Exception ex)
        {
            wgLog?.Invoke($"WireGuard config rejected ({ex.GetType().Name}: {ex.Message}).");
            wireGuardIpv4Ready.TrySetResult(null);
            return;
        }

        ushort activeListenPort = SelectAvailableListenPort(config.ListenPort, allowFallback: autoDefault);
        var (privateKey, publicKey) = WireGuardKeyPair.LoadOrCreateProtected(directory, machineScope: consoleDesktop is not null);
        WireGuardTunnel? tunnel = null;
        WireGuardRelayClient? relayClient = null;
        WireGuardPeerSpec[] lastAppliedPeers = [];
        bool loggedKillSwitchDisabled = false;
        var relayFallbackPeers = new HashSet<string>(StringComparer.Ordinal);
        var directNoHandshakeSinceTicks = new Dictionary<string, long>(StringComparer.Ordinal);
        using var syncStepGate = new SemaphoreSlim(1, 1);
        try
        {
            var endpoint = enrollments[0];
            relayClient = new WireGuardRelayClient(endpoint, activeListenPort, wgLog, SignalWireGuardRefresh);

            WireGuardPeerSpec[] ResolveEffectivePeers(WireGuardPeerSpec[] nestPeers, WireGuardStatusSnapshot? status)
            {
                relayClient.SyncAuthorizedPeers(nestPeers);
                var currentKeys = new HashSet<string>(nestPeers.Length, StringComparer.Ordinal);
                foreach (var p in nestPeers) currentKeys.Add(p.PublicKey);
                relayFallbackPeers.RemoveWhere(k => !currentKeys.Contains(k));
                foreach (var k in directNoHandshakeSinceTicks.Keys.Where(k => !currentKeys.Contains(k)).ToArray())
                    directNoHandshakeSinceTicks.Remove(k);

                if (status is not null)
                {
                    var statusByKey = new Dictionary<string, WireGuardPeerStatus>(status.Peers.Length, StringComparer.Ordinal);
                    foreach (var s in status.Peers) statusByKey[s.PublicKey] = s;
                    var nowUtc = DateTimeOffset.UtcNow;
                    long nowTicks = Environment.TickCount64;

                    foreach (var peer in nestPeers)
                    {
                        if (peer.PreferRelay)
                        {
                            directNoHandshakeSinceTicks.Remove(peer.PublicKey);
                            relayFallbackPeers.Remove(peer.PublicKey);
                            continue;
                        }
                        if (!statusByKey.TryGetValue(peer.PublicKey, out var st)) continue;
                        bool recentHandshake = st.LastHandshakeUtc is { } hs && (nowUtc - hs) < TimeSpan.FromMinutes(3);
                        bool endpointIsLoopback = st.Endpoint is { } ep && ep.StartsWith("127.0.0.1:", StringComparison.Ordinal);
                        if (recentHandshake && !endpointIsLoopback)
                        {
                            directNoHandshakeSinceTicks.Remove(peer.PublicKey);
                            relayFallbackPeers.Remove(peer.PublicKey);
                        }
                        else if (!recentHandshake && !relayFallbackPeers.Contains(peer.PublicKey) && st.TxBytes > 0)
                        {
                            if (!directNoHandshakeSinceTicks.TryGetValue(peer.PublicKey, out long firstTicks))
                                directNoHandshakeSinceTicks[peer.PublicKey] = nowTicks;
                            else if (nowTicks - firstTicks >= 12_000)
                            {
                                relayFallbackPeers.Add(peer.PublicKey);
                                directNoHandshakeSinceTicks.Remove(peer.PublicKey);
                                wgLog?.Invoke($"WireGuard peer {peer.AllowedIpv4} direct handshake stalled; switching to Nest relay fallback.");
                            }
                        }
                    }
                }

                var effective = new WireGuardPeerSpec[nestPeers.Length];
                for (int i = 0; i < nestPeers.Length; i++)
                {
                    var peer = nestPeers[i];
                    if (peer.PreferRelay || relayFallbackPeers.Contains(peer.PublicKey))
                    {
                        var bridgeEp = relayClient.GetOrCreatePeerEndpoint(peer.PublicKey);
                        ushort keepalive = peer.PersistentKeepaliveSeconds > 0 ? peer.PersistentKeepaliveSeconds : (ushort)25;
                        effective[i] = peer with
                        {
                            EndpointHost = bridgeEp.Address.ToString(),
                            EndpointPort = (ushort)bridgeEp.Port,
                            PersistentKeepaliveSeconds = keepalive
                        };
                    }
                    else
                    {
                        effective[i] = peer;
                    }
                }
                return effective;
            }

            async Task SyncWireGuardOnceAsync(CancellationToken callCt)
            {
                await syncStepGate.WaitAsync(callCt).ConfigureAwait(false);
                try
                {
                    string? advertisedHost = config.AdvertisedHost ?? DetectPrimaryLanIpv4(targetUrl: endpoint.Url);
                    var reply = await NestCli.Send(endpoint.Url, new NestCommand(
                        "host-wg-register",
                        HostId: endpoint.HostId,
                        WireGuard: new NestWireGuardCommand("register", publicKey, advertisedHost,
                            advertisedHost is not null ? activeListenPort : (ushort)0)),
                        endpoint.Key, callCt).ConfigureAwait(false);
                    var wg = reply.WireGuard;
                    if (wg is { Enabled: false })
                    {
                        bool toreDown = tunnel is not null || activeWireGuardIpv4 is not null;
                        if (tunnel is not null)
                        {
                            try { tunnel.Dispose(); } catch { }
                            tunnel = null;
                        }
                        relayClient.SyncAuthorizedPeers([]);
                        relayFallbackPeers.Clear();
                        directNoHandshakeSinceTicks.Clear();
                        lastAppliedPeers = [];
                        activeWireGuardIpv4 = null;
                        activeWireGuardPeers = [];
                        RebuildActiveWireGuardPeerUsers();
                        if (toreDown) Interlocked.Increment(ref wireGuardTunnelGeneration);
                        wireGuardIpv4Ready.TrySetResult(null);
                        if (toreDown || !loggedKillSwitchDisabled)
                        {
                            loggedKillSwitchDisabled = true;
                            wgLog?.Invoke(toreDown
                                ? $"WireGuard '{config.AdapterName}' torn down immediately by Nest emergency kill switch."
                                : $"WireGuard '{config.AdapterName}' is paused by Nest emergency kill switch.");
                        }
                        return;
                    }
                    loggedKillSwitchDisabled = false;
                    if (wg is not { AssignedIpv4: { Length: > 0 } ip }) return;
                    if (!string.IsNullOrWhiteSpace(wg.PrivatePool)) activeWireGuardPool = wg.PrivatePool;
                    var peers = wg.Peers ?? [];
                    activeWireGuardPeers = peers;

                    // Health-check existing tunnel and detect IP reassignment from Nest.
                    WireGuardStatusSnapshot? tunnelStatus = null;
                    if (tunnel is not null)
                    {
                        bool needsRecreate = !string.Equals(ip, activeWireGuardIpv4, StringComparison.Ordinal);
                        if (!needsRecreate)
                        {
                            try { tunnelStatus = tunnel.ReadStatus(); }
                            catch (Exception ex)
                            {
                                wgLog?.Invoke($"WireGuard '{config.AdapterName}' health check failed ({ex.GetType().Name}: {ex.Message}); recreating tunnel.");
                                needsRecreate = true;
                            }
                        }
                        if (needsRecreate)
                        {
                            try { tunnel.Dispose(); } catch { }
                            tunnel = null;
                            tunnelStatus = null;
                        }
                    }

                    var effectivePeers = ResolveEffectivePeers(peers, tunnelStatus);

                    if (tunnel is null)
                    {
                        var spec = new WireGuardInterfaceSpec(
                            config.AdapterName, activeListenPort, wg.PrivatePool, ip, effectivePeers, advertisedHost);
                        bool usedFallbackPort = false;
                        try
                        {
                            tunnel = WireGuardTunnel.Start(spec, privateKey, dllPath);
                        }
                        catch when (autoDefault && activeListenPort == config.ListenPort)
                        {
                            ushort fallbackPort = SelectAvailableListenPort(51443, allowFallback: true);
                            spec = spec with { ListenPort = fallbackPort };
                            tunnel = WireGuardTunnel.Start(spec, privateKey, dllPath);
                            activeListenPort = fallbackPort;
                            relayClient.UpdateLocalWireGuardPort(activeListenPort);
                            usedFallbackPort = true;
                        }
                        lastAppliedPeers = effectivePeers;
                        activeWireGuardIpv4 = ip;
                        Interlocked.Increment(ref wireGuardTunnelGeneration);
                        RebuildActiveWireGuardPeerUsers();
                        wireGuardIpv4Ready.TrySetResult(ip);
                        int relayedCount = effectivePeers.Count(p => p.EndpointHost == "127.0.0.1");
                        wgLog?.Invoke($"WireGuard '{config.AdapterName}' active at {ip} on UDP {activeListenPort} (endpoint {advertisedHost ?? "none"}, {effectivePeers.Length} peer(s), {relayedCount} relayed).");
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var smbCreds = EnsureHostSmbManager(wgLog).GetActiveBridgeCredentials();
                                if (smbCreds.Length > 0)
                                {
                                    using var syncCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                                    await NestCli.Send(endpoint.Url, new NestCommand(
                                        "host-resource-smb-sync",
                                        HostId: endpoint.HostId,
                                        Resource: new NestResourceCommand("smb-sync", SmbCredentials: smbCreds)),
                                        endpoint.Key, syncCts.Token).ConfigureAwait(false);
                                }
                            }
                            catch { }
                        }, CancellationToken.None);
                        if (usedFallbackPort)
                        {
                            // Never mutate host Windows Firewall rules; WireGuard falls back cleanly to Nest relay over port 443.
                            SignalWireGuardRefresh();
                        }
                    }
                    else
                    {
                        RebuildActiveWireGuardPeerUsers();
                        if (!SameKernelPeerList(lastAppliedPeers, effectivePeers))
                        {
                            bool kernelUpdated = tunnel.UpdatePeers(effectivePeers);
                            lastAppliedPeers = effectivePeers;
                            if (kernelUpdated)
                            {
                                int relayedCount = effectivePeers.Count(p => p.EndpointHost == "127.0.0.1");
                                wgLog?.Invoke($"WireGuard '{config.AdapterName}' updated peer table incrementally ({effectivePeers.Length} peer(s), {relayedCount} relayed).");
                            }
                        }
                    }
                }
                finally { syncStepGate.Release(); }
            }

            syncWireGuardPeersNow = SyncWireGuardOnceAsync;
            do
            {
                try
                {
                    await SyncWireGuardOnceAsync(stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    wgLog?.Invoke($"WireGuard sync deferred ({ex.GetType().Name}: {ex.Message}).");
                }
            }
            while (await WaitForNextWireGuardTickAsync(stop).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            syncWireGuardPeersNow = null;
            activeWireGuardIpv4 = null;
            activeWireGuardPeers = [];
            activeWireGuardPeerUsers = new(StringComparer.Ordinal);
            wireGuardIpv4Ready.TrySetResult(null);
            relayClient?.Dispose();
            tunnel?.Dispose();
            CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    private (bool Ok, string? Error, string? InstalledName) InstallWireGuardIppPrinter(
        string? requestedName, string? targetIpv4, ushort targetPort, Action<string>? log)
    {
        if (consoleDesktop is null)
            return (false, "Installing a local Windows printer requires the BiRD Host Service.", null);
        if (string.IsNullOrWhiteSpace(targetIpv4) || targetPort < 1024)
            return (false, "Invalid WireGuard printer endpoint.", null);
        IPAddress validatedIp;
        try { validatedIp = WireGuardConfig.ParseHostIpv4InPool(targetIpv4.Trim(), activeWireGuardPool); }
        catch (Exception ex) { return (false, "Printer IP must be inside the active BiRD WireGuard network: " + ex.Message, null); }

        string safeName = SanitizeLocalPrinterName(requestedName);
        if (!safeName.StartsWith("BiRD - ", StringComparison.Ordinal))
            safeName = "BiRD - " + safeName;
        string ippUrl = $"http://{validatedIp}:{targetPort}/ipp/print";

        try
        {
            TryStartWindowsService("Spooler", TimeSpan.FromSeconds(5), log: null);
            if (IsLocalPrinterPresent(safeName))
                return (true, null, safeName);

            string rundll = Path.Combine(Environment.SystemDirectory, "rundll32.exe");
            var psi = new System.Diagnostics.ProcessStartInfo(rundll)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("printui.dll,PrintUIEntry");
            psi.ArgumentList.Add("/if");
            psi.ArgumentList.Add("/b");
            psi.ArgumentList.Add(safeName);
            psi.ArgumentList.Add("/r");
            psi.ArgumentList.Add(ippUrl);
            psi.ArgumentList.Add("/m");
            psi.ArgumentList.Add("Microsoft IPP Class Driver");

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return (false, "Could not start printer installer.", null);
            if (!proc.WaitForExit(25_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, "Printer installation timed out waiting for the remote host to respond over WireGuard.", null);
            }
            for (int i = 0; i < 10 && !IsLocalPrinterPresent(safeName); i++)
                Thread.Sleep(250);
            if (!IsLocalPrinterPresent(safeName))
                return (false, $"Could not register Microsoft IPP Class Driver printer (exit {proc.ExitCode}).", null);

            log?.Invoke($"Installed local BiRD IPP printer '{safeName}' -> {ippUrl}.");
            return (true, null, safeName);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private (bool Ok, string? Error, string? InstalledName) UninstallWireGuardIppPrinter(string? requestedName, Action<string>? log)
    {
        if (consoleDesktop is null)
            return (false, "Removing a local Windows printer requires the BiRD Host Service.", null);
        string safeName = SanitizeLocalPrinterName(requestedName);
        if (!safeName.StartsWith("BiRD - ", StringComparison.Ordinal))
            return (false, "Only BiRD-managed printers can be uninstalled here.", null);
        try
        {
            var defaults = new PRINTER_DEFAULTS { DesiredAccess = PrinterAllAccess };
            if (!OpenPrinterW(safeName, out nint printerHandle, ref defaults) || printerHandle == 0)
            {
                int openErr = Marshal.GetLastWin32Error();
                return (false, new Win32Exception(openErr).Message, null);
            }
            try
            {
                if (!DeletePrinter(printerHandle))
                {
                    int delErr = Marshal.GetLastWin32Error();
                    return (false, new Win32Exception(delErr).Message, null);
                }
            }
            finally
            {
                _ = ClosePrinter(printerHandle);
            }
            log?.Invoke($"Removed local BiRD IPP printer '{safeName}'.");
            return (true, null, safeName);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private static string SanitizeLocalPrinterName(string? name)
    {
        var sb = new System.Text.StringBuilder(80);
        foreach (char c in (name ?? "").Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '(' or ')')
                sb.Append(c);
            if (sb.Length >= 80) break;
        }
        string cleaned = sb.ToString().Trim();
        return cleaned.Length > 0 ? cleaned : "BiRD - Shared Printer";
    }

    private void EnsureWindowsWebClientRunning(Action<string>? log)
    {
        if (consoleDesktop is null) return;
        if (TryStartWindowsService("WebClient", TimeSpan.FromSeconds(3), out bool startedNow) && startedNow)
            log?.Invoke("Started Windows WebClient service for native File Explorer shares.");
    }

    private static bool IsLocalPrinterPresent(string printerName)
    {
        var defaults = new PRINTER_DEFAULTS { DesiredAccess = PrinterAccessUse };
        if (!OpenPrinterW(printerName, out nint handle, ref defaults) || handle == 0)
            return false;
        _ = ClosePrinter(handle);
        return true;
    }

    private static void TryStartWindowsService(string serviceName, TimeSpan waitTimeout, Action<string>? log) =>
        _ = TryStartWindowsService(serviceName, waitTimeout, out _);

    private static bool TryStartWindowsService(string serviceName, TimeSpan waitTimeout, out bool startedNow)
    {
        startedNow = false;
        nint scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == 0) return false;
        try
        {
            nint svc = OpenServiceW(scm, serviceName, ServiceQueryStatus | ServiceStart);
            if (svc == 0) return false;
            try
            {
                if (!QueryServiceStatus(svc, out var status)) return false;
                if (status.dwCurrentState == ServiceRunning) return true;
                if (status.dwCurrentState != ServiceStartPending)
                {
                    if (!StartServiceW(svc, 0, 0))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != ErrorServiceAlreadyRunning) return false;
                    }
                    else
                    {
                        startedNow = true;
                    }
                }
                long deadline = Environment.TickCount64 + (long)waitTimeout.TotalMilliseconds;
                while (Environment.TickCount64 < deadline)
                {
                    if (QueryServiceStatus(svc, out status) && status.dwCurrentState == ServiceRunning)
                        return true;
                    Thread.Sleep(100);
                }
                return false;
            }
            finally { _ = CloseServiceHandle(svc); }
        }
        finally { _ = CloseServiceHandle(scm); }
    }

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceRunning = 4;
    private const uint ServiceStartPending = 2;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const uint PrinterAccessUse = 0x00000008;
    private const uint PrinterAllAccess = 0x000F000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PRINTER_DEFAULTS
    {
        public string? pDatatype;
        public nint pDevMode;
        public uint DesiredAccess;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenServiceW(nint hSCManager, string serviceName, uint desiredAccess);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(nint hService, uint numServiceArgs, nint serviceArgVectors);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(nint hService, out SERVICE_STATUS serviceStatus);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(nint hSCObject);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinterW(string pPrinterName, out nint phPrinter, ref PRINTER_DEFAULTS pDefault);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool DeletePrinter(nint hPrinter);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(nint hPrinter);
}
