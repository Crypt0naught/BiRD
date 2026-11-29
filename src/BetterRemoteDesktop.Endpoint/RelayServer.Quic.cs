using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.RateLimiting;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

public sealed partial class RelayServer
{
    private const int MaxQuicConnectionsPerSource = 16;
    private const int MaxQuicUnauthFailuresBeforeBan = 5;
    private static readonly TimeSpan QuicFirstAuthDeadline = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QuicFailureBanDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan QuicFailureWindow = TimeSpan.FromMinutes(2);

    private readonly object quicLifecycleGate = new();
    private readonly ConcurrentDictionary<Guid, QuicConnection> activeQuicConnections = new();
    private readonly Dictionary<string, int> quicConnectionsBySource = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Failures, DateTimeOffset WindowStart, DateTimeOffset BannedUntil)> quicSourceFailures = new(StringComparer.Ordinal);
    private readonly BoundedPartitionedRateLimiter quicSourceConnectRate = new(30, TimeSpan.FromMinutes(1));

    private string? quicListenIp;
    private int quicListenPort;
    private string? quicStateDir;
    private NestAccounts? quicAccounts;
    private NestDiagnostics? quicDiag;
    private CancellationToken quicAppStopping;

    private volatile QuicListener? quicRelayListener;
    private X509Certificate2? quicRelayCert;
    private volatile string? quicRelayFingerprint;
    private CancellationTokenSource? quicRelayCts;
    private Task? quicRelayAcceptTask;
    private int maxQuicConnections => Math.Clamp(sessionLimit + 32, 32, 32768);

    private void ConfigureQuicRelayHost(string listen, int port, string stateDir, NestAccounts accounts, NestDiagnostics diag, CancellationToken appStopping)
    {
        lock (quicLifecycleGate)
        {
            quicListenIp = listen;
            quicListenPort = port;
            quicStateDir = stateDir;
            quicAccounts = accounts;
            quicDiag = diag;
            quicAppStopping = appStopping;
        }
    }

    private void StartQuicRelay()
    {
        if (!QuicTransport.IsSupported) return;
        lock (quicLifecycleGate)
        {
            if (quicRelayListener is not null || quicListenIp is null || quicStateDir is null || quicAccounts is null || quicDiag is null)
                return;
            try
            {
                quicRelayCert ??= LoadOrCreateQuicRelayCertificate(quicStateDir);
                quicRelayFingerprint = quicRelayCert.GetCertHashString(HashAlgorithmName.SHA256);
                quicRelayCts = CancellationTokenSource.CreateLinkedTokenSource(quicAppStopping);
                IPAddress bindAddress = ResolveQuicBindAddress(quicListenIp);
                var listener = QuicTransport.TryStartListenerAsync(
                    bindAddress, quicListenPort, quicRelayCert, quicRelayCts.Token,
                    msg => quicDiag.Info(NestDiagnostics.CatRelay, "relay.quic.started", msg),
                    QuicTransport.RelayProtocol).AsTask().GetAwaiter().GetResult();
                if (listener is null)
                {
                    quicRelayCts.Dispose();
                    quicRelayCts = null;
                    return;
                }
                quicRelayListener = listener;
                var ctsToken = quicRelayCts.Token;
                var accountsRef = quicAccounts;
                var diagRef = quicDiag;
                quicRelayAcceptTask = Task.Run(() => AcceptQuicRelayConnectionsAsync(listener, accountsRef, diagRef, ctsToken));
            }
            catch (Exception ex)
            {
                quicDiag.Warn(NestDiagnostics.CatRelay, "relay.quic.unavailable",
                    $"QUIC relay listener did not start ({ex.GetType().Name}: {ex.Message}); WebSocket relay remains active.");
            }
        }
    }

    private void StopQuicRelay()
    {
        QuicListener? listenerToDispose;
        CancellationTokenSource? ctsToDispose;
        Task? acceptTask;
        lock (quicLifecycleGate)
        {
            listenerToDispose = quicRelayListener;
            quicRelayListener = null;
            ctsToDispose = quicRelayCts;
            quicRelayCts = null;
            acceptTask = quicRelayAcceptTask;
            quicRelayAcceptTask = null;
        }
        try { ctsToDispose?.Cancel(); } catch { }
        foreach (var (id, conn) in activeQuicConnections.ToArray())
        {
            activeQuicConnections.TryRemove(id, out _);
            try { conn.CloseAsync(0x02).AsTask().Wait(TimeSpan.FromMilliseconds(250)); } catch { }
            try { conn.DisposeAsync().AsTask().Wait(TimeSpan.FromMilliseconds(250)); } catch { }
        }
        try { acceptTask?.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
        try { listenerToDispose?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
        try { ctsToDispose?.Dispose(); } catch { }
        if (quicAppStopping.IsCancellationRequested)
        {
            lock (quicLifecycleGate)
            {
                try { quicRelayCert?.Dispose(); } catch { }
                quicRelayCert = null;
            }
            quicSourceConnectRate.Dispose();
        }
    }

    internal static IPAddress ResolveQuicBindAddress(string listenIp)
    {
        IPAddress parsed = IPAddress.Parse(listenIp);
        // Keep loopback strictly loopback for local-only/self-test endpoints. Otherwise bind IPAddress.Any so
        // MsQuic receives WireGuard mesh packets (e.g. 10.214.0.2:47991) even when Nest's TCP relay is pinned
        // to a LAN reverse-proxy IP (e.g. 192.0.2.10) or when the WireGuardNT Wintun adapter restarts.
        // Non-WireGuard peers remain blocked by Windows Firewall + IsAllowedQuicPeerAddress.
        return IPAddress.IsLoopback(parsed) ? parsed : IPAddress.Any;
    }

    private string? ResolveAdvertisedQuicRelayHost(string listen, string wireGuardPool)
    {
        if (!string.IsNullOrWhiteSpace(config.QuicRelayHost))
            return config.QuicRelayHost.Trim();
        if (IPAddress.TryParse(listen, out var listenIp) && IPAddress.IsLoopback(listenIp))
            return listenIp.ToString();
        return DetectLocalWireGuardIpv4(wireGuardPool);
    }

    internal static string? DetectLocalWireGuardIpv4(string wireGuardPool)
    {
        try
        {
            byte[] netBytes = WireGuardConfig.ParseRfc1918Pool16(wireGuardPool);
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    if (b[0] == netBytes[0] && b[1] == netBytes[1])
                        return ua.Address.ToString();
                }
            }
        }
        catch { }
        return null;
    }

    internal static bool IsAllowedQuicPeerAddress(IPAddress remoteAddress, string wireGuardPool)
    {
        if (remoteAddress.IsIPv4MappedToIPv6) remoteAddress = remoteAddress.MapToIPv4();
        if (IPAddress.IsLoopback(remoteAddress)) return true;
        if (remoteAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        try
        {
            byte[] netBytes = WireGuardConfig.ParseRfc1918Pool16(wireGuardPool);
            byte[] remoteBytes = remoteAddress.GetAddressBytes();
            return remoteBytes[0] == netBytes[0] && remoteBytes[1] == netBytes[1];
        }
        catch { return false; }
    }

    private static string NormalizeQuicSourceKey(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return DeploymentTickets.NormalizeSource(address.ToString());
    }

    private bool TryAdmitQuicConnection(IPAddress remoteAddress, string sourceKey, string wireGuardPool, out string rejectReason)
    {
        if (!IsAllowedQuicPeerAddress(remoteAddress, wireGuardPool))
        {
            rejectReason = $"source {sourceKey} is outside the authenticated WireGuard mesh ({wireGuardPool})";
            return false;
        }
        var now = DateTimeOffset.UtcNow;
        lock (quicLifecycleGate)
        {
            // Prune stale ban/failure entries periodically so memory stays bounded under distributed scans.
            if (quicSourceFailures.Count > 1024)
            {
                foreach (var key in quicSourceFailures.Where(kv => kv.Value.BannedUntil <= now && (now - kv.Value.WindowStart) > QuicFailureWindow).Select(kv => kv.Key).ToArray())
                    quicSourceFailures.Remove(key);
            }
            if (quicSourceFailures.TryGetValue(sourceKey, out var state) && state.BannedUntil > now)
            {
                rejectReason = "source temporarily banned after repeated unauthenticated QUIC probes";
                return false;
            }
            if (activeQuicConnections.Count >= maxQuicConnections)
            {
                rejectReason = "global QUIC connection limit reached";
                return false;
            }
            int currentForSource = quicConnectionsBySource.GetValueOrDefault(sourceKey);
            if (currentForSource >= MaxQuicConnectionsPerSource)
            {
                rejectReason = "per-IP QUIC connection cap reached";
                return false;
            }
            using var ratePermit = quicSourceConnectRate.AttemptAcquire(sourceKey);
            if (!ratePermit.IsAcquired)
            {
                rejectReason = "per-IP QUIC connect rate limit exceeded";
                return false;
            }
            quicConnectionsBySource[sourceKey] = currentForSource + 1;
            rejectReason = "";
            return true;
        }
    }

    private void ReleaseQuicSourceSlot(string sourceKey)
    {
        lock (quicLifecycleGate)
        {
            if (quicConnectionsBySource.TryGetValue(sourceKey, out int count))
            {
                if (count <= 1) quicConnectionsBySource.Remove(sourceKey);
                else quicConnectionsBySource[sourceKey] = count - 1;
            }
        }
    }

    private void RecordQuicUnauthFailure(string sourceKey, NestDiagnostics diag, string reason)
    {
        // Never ban loopback during local self-tests or local operator sessions.
        if (sourceKey is "127.0.0.1" or "::/64" or "::1") return;
        var now = DateTimeOffset.UtcNow;
        bool newlyBanned = false;
        lock (quicLifecycleGate)
        {
            var entry = quicSourceFailures.TryGetValue(sourceKey, out var existing) && (now - existing.WindowStart) <= QuicFailureWindow
                ? existing
                : (Failures: 0, WindowStart: now, BannedUntil: DateTimeOffset.MinValue);
            int nextFailures = entry.Failures + 1;
            var bannedUntil = entry.BannedUntil;
            if (nextFailures >= MaxQuicUnauthFailuresBeforeBan)
            {
                bannedUntil = now + QuicFailureBanDuration;
                newlyBanned = true;
            }
            quicSourceFailures[sourceKey] = (nextFailures, entry.WindowStart, bannedUntil);
        }
        if (newlyBanned)
        {
            diag.WarnThrottled($"relay.quic.ban|{sourceKey}", TimeSpan.FromMinutes(1),
                NestDiagnostics.CatRelay, "relay.quic.source_banned",
                $"Temporarily banned QUIC source {sourceKey} for {(int)QuicFailureBanDuration.TotalMinutes}m ({reason}).",
                sourceIp: sourceKey);
        }
    }

    private static X509Certificate2 LoadOrCreateQuicRelayCertificate(string stateDir)
    {
        string pfxPath = Path.Combine(stateDir, "quic-relay.pfx");
        string pwdPath = Path.Combine(stateDir, "quic-relay.pwd");
        if (File.Exists(pfxPath) && File.Exists(pwdPath))
        {
            try
            {
                string pwd = File.ReadAllText(pwdPath).Trim();
                var loaded = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, pwd, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
                if (loaded.NotAfter > DateTime.UtcNow.AddDays(30))
                    return loaded;
                loaded.Dispose();
            }
            catch { /* Regenerate corrupted or expired relay cert */ }
        }

        string password = EndpointConfig.NewKey();
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=BiRD-Nest-QuicRelay", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var now = DateTimeOffset.UtcNow;
        using var created = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10));
        byte[] pfxBytes = created.Export(X509ContentType.Pfx, password);

        Directory.CreateDirectory(stateDir);
        File.WriteAllText(pwdPath, password);
        File.WriteAllBytes(pfxPath, pfxBytes);
        return X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    private async Task AcceptQuicRelayConnectionsAsync(QuicListener listener, NestAccounts accounts, NestDiagnostics diag, CancellationToken stop)
    {
        var activeConns = new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                QuicConnection conn;
                try
                {
                    conn = await listener.AcceptConnectionAsync(stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex) when (ex is QuicException or AuthenticationException or IOException)
                {
                    continue;
                }

                string sourceKey = NormalizeQuicSourceKey(conn.RemoteEndPoint.Address);
                if (!TryAdmitQuicConnection(conn.RemoteEndPoint.Address, sourceKey, accounts.CurrentWireGuardPool(), out string reason))
                {
                    diag.WarnThrottled($"relay.quic.reject|{sourceKey}", TimeSpan.FromSeconds(30),
                        NestDiagnostics.CatRelay, "relay.quic.rejected",
                        $"Rejected QUIC connection from {sourceKey}: {reason}.",
                        sourceIp: sourceKey);
                    _ = Task.Run(async () =>
                    {
                        try { await conn.CloseAsync(0x03).ConfigureAwait(false); } catch { }
                        try { await conn.DisposeAsync().ConfigureAwait(false); } catch { }
                    });
                    continue;
                }

                activeConns.RemoveAll(t => t.IsCompleted);
                activeConns.Add(HandleQuicRelayConnectionAsync(conn, sourceKey, accounts, diag, stop));
            }
        }
        finally
        {
            if (activeConns.Count > 0)
            {
                try { await Task.WhenAll(activeConns).ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task HandleQuicRelayConnectionAsync(QuicConnection conn, string sourceKey, NestAccounts accounts, NestDiagnostics diag, CancellationToken stop)
    {
        Guid connId = Guid.NewGuid();
        activeQuicConnections[connId] = conn;
        string sourceIp = conn.RemoteEndPoint.Address.IsIPv4MappedToIPv6
            ? conn.RemoteEndPoint.Address.MapToIPv4().ToString()
            : conn.RemoteEndPoint.Address.ToString();

        var streamTasks = new List<Task>();
        int authenticatedStreams = 0;
        using var connLifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);

        // Hard 5-second first-auth deadline: kills unauthenticated/idle QUIC connection floods immediately.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(QuicFirstAuthDeadline, connLifetime.Token).ConfigureAwait(false);
                if (Volatile.Read(ref authenticatedStreams) == 0)
                {
                    RecordQuicUnauthFailure(sourceKey, diag, "idle unauthenticated connection timeout");
                    connLifetime.Cancel();
                    try { await conn.CloseAsync(0x04).ConfigureAwait(false); } catch { }
                }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            while (!connLifetime.Token.IsCancellationRequested)
            {
                QuicStream quicStream = await conn.AcceptInboundStreamAsync(connLifetime.Token).ConfigureAwait(false);
                streamTasks.RemoveAll(t => t.IsCompleted);
                streamTasks.Add(HandleQuicRelayStreamAsync(
                    conn, quicStream, sourceIp, accounts, diag, connLifetime.Token,
                    onAuthenticated: () => Interlocked.Increment(ref authenticatedStreams),
                    onAuthFailed: () =>
                    {
                        RecordQuicUnauthFailure(sourceKey, diag, "failed stream authentication");
                        if (Volatile.Read(ref authenticatedStreams) == 0)
                        {
                            connLifetime.Cancel();
                            _ = Task.Run(async () => { try { await conn.CloseAsync(0x05).ConfigureAwait(false); } catch { } });
                        }
                    }));
            }
        }
        catch (OperationCanceledException) { }
        catch (QuicException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            connLifetime.Cancel();
            if (streamTasks.Count > 0)
            {
                try { await Task.WhenAll(streamTasks).ConfigureAwait(false); } catch { }
            }
            activeQuicConnections.TryRemove(connId, out _);
            ReleaseQuicSourceSlot(sourceKey);
            try { await conn.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    private async Task HandleQuicRelayStreamAsync(
        QuicConnection conn, QuicStream rawStream, string sourceIp,
        NestAccounts accounts, NestDiagnostics diag, CancellationToken appStop,
        Action onAuthenticated, Action onAuthFailed)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(appStop);
        await using var stream = new QuicTransportStream(conn, rawStream, ownsConnection: false);
        bool handshakeSlot = false;
        CloudHello? reservation = null;
        Peer? peer = null;
        try
        {
            if (!handshakes.Wait(0)) return;
            handshakeSlot = true;

            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(5));
            CloudHello hello;
            try
            {
                hello = await Wire.Read<CloudHello>(stream, CloudTransport.MaxHelloSize, handshake.Token);
            }
            catch
            {
                onAuthFailed();
                return;
            }

            string? onlineHostName = null;
            string? matchedHostName = null;
            int reserveReject = 0;
            string? throttledHostLabel = null;
            int activeSnapshot = 0;
            lock (gate)
            {
                if (!Authorized(hello, accounts, out var seedGrant))
                {
                    onAuthFailed();
                    return;
                }
                // Mark authenticated BEFORE checking slot limits so an enrolled host deferred by 429
                // is never misclassified as an unauthenticated probe or banned.
                onAuthenticated();

                reserveReject = ReserveSession(hello, isQuic: true);
                if (reserveReject != 0)
                {
                    throttledHostLabel = config.Hosts.FirstOrDefault(h => h.Id == hello.HostId)?.Name ?? hello.HostId;
                    activeSnapshot = peers.Count;
                }
                else
                {
                    reservation = hello;
                    if (handshakeSlot)
                    {
                        handshakes.Release();
                        handshakeSlot = false;
                    }

                    bool wasHostOnline = hello.Role == "host" && peers.Values.Any(p => p.Host == hello.HostId && p.Role == "host" && !p.Token.IsCancellationRequested);
                    peer = new Peer(hello.HostId, hello.Role, sourceIp, stream, lifetime.Token, isQuic: true)
                        { SeedGrant = seedGrant };
                    peer.Token = peer.Stop.Token;
                    peers[peer.Id] = peer;
                    if (!waiting.TryGetValue(peer.Host, out var queue)) waiting[peer.Host] = queue = new();

                    if (hello.Role == "host")
                    {
                        peer.StandbyRead = stream.WatchStandby(peer.Token);
                        queue.Enqueue(peer);
                        if (!wasHostOnline)
                            onlineHostName = config.Hosts.FirstOrDefault(h => h.Id == peer.Host)?.Name ?? peer.Host;
                    }
                    else
                    {
                        Peer? matched = DequeuePreferredHost(queue, preferQuic: true);
                        if (matched is not null)
                        {
                            peer.Match.SetResult(matched);
                            matched.Match.SetResult(peer);
                            matchedHostName = config.Hosts.FirstOrDefault(h => h.Id == peer.Host)?.Name ?? peer.Host;
                        }
                    }
                }
            }

            if (reserveReject != 0)
            {
                if (handshakeSlot)
                {
                    handshakes.Release();
                    handshakeSlot = false;
                }
                if (reserveReject == 429 && hello.Role == "host")
                {
                    diag.InfoThrottled($"relay.quic.429|{hello.HostId}", TimeSpan.FromSeconds(60),
                        NestDiagnostics.CatRelay, "relay.standby.throttled",
                        $"Host '{throttledHostLabel}' excess QUIC standby slot deferred (429; active={activeSnapshot}/{sessionLimit}).",
                        sourceIp: sourceIp, actor: throttledHostLabel, target: "host", statusCode: 429);
                }
                // Send explicit Reply(false) so hosts back off cleanly (and older 1.0.84.24 hosts exit the worker instead of spinning on EOF).
                try { await Wire.Write(stream, new Reply(false), handshake.Token).ConfigureAwait(false); } catch { }
                try { await Task.Delay(TimeSpan.FromMilliseconds(500), lifetime.Token).ConfigureAwait(false); } catch { }
                return;
            }

            if (peer is null) return;
            if (onlineHostName is not null)
            {
                diag.Info(NestDiagnostics.CatRelay, "relay.host.online",
                    $"Host '{onlineHostName}' came online (QUIC).", sourceIp: sourceIp, actor: onlineHostName, target: peer.Host);
            }
            else if (matchedHostName is not null)
            {
                string trafficKind = hello.Traffic ?? "control";
                diag.InfoThrottled($"relay.quic.matched|{sourceIp}|{peer.Host}|{trafficKind}", TimeSpan.FromSeconds(60),
                    NestDiagnostics.CatRelay, "relay.quic.matched",
                    $"Viewer ({trafficKind}, QUIC) paired with host '{matchedHostName}'.",
                    sourceIp: sourceIp, target: matchedHostName);
            }

            if (peer.Role == "host")
            {
                await Task.WhenAny(peer.Match.Task, peer.StandbyRead!);
                if (!peer.Match.Task.IsCompletedSuccessfully) return;
                await peer.Done.Task.WaitAsync(peer.Token);
            }
            else
            {
                if (!peer.Match.Task.IsCompleted) return;
                var host = await peer.Match.Task;
                using var joined = CancellationTokenSource.CreateLinkedTokenSource(peer.Token, host.Token);
                peer.State = host.State = "Connected";
                try
                {
                    await Wire.Write(host.Stream, new Reply(true), joined.Token);
                    await Wire.Write(peer.Stream, new Reply(true), joined.Token);
                    await CloudTransport.Bridge(peer.Stream, host.Stream, joined.Token, null,
                        relayBudget.Wait, hello.Traffic == "audio" ? relayBudget.WaitAudio : null, () => relayBudget.ChunkSize);
                }
                finally { host.Done.TrySetResult(); }
            }
        }
        catch (Exception ex) when (ExpectedDisconnect(ex) || ex is QuicException or InvalidDataException or JsonException or ObjectDisposedException) { }
        finally
        {
            try
            {
                if (peer is not null)
                    await CleanupPeerAsync(peer, diag).ConfigureAwait(false);
            }
            finally
            {
                if (handshakeSlot) handshakes.Release();
                if (reservation is not null) ReleaseSession(reservation);
            }
        }
    }

    private static Peer? DequeuePreferredHost(Queue<Peer> queue, bool preferQuic)
    {
        if (queue.Count == 0) return null;
        Peer? chosen = null;
        var deferred = new List<Peer>();
        while (queue.TryDequeue(out var candidate))
        {
            if (candidate.Stop.IsCancellationRequested || (candidate.StandbyRead?.IsCompleted == true))
                continue;
            if (chosen is null && candidate.IsQuic == preferQuic)
            {
                chosen = candidate;
                continue;
            }
            deferred.Add(candidate);
        }
        if (chosen is null && deferred.Count > 0)
        {
            chosen = deferred[0];
            deferred.RemoveAt(0);
        }
        foreach (var item in deferred) queue.Enqueue(item);
        return chosen;
    }
}
