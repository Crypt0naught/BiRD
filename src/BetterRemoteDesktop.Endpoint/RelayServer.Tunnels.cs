using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using BetterRemoteDesktop;
using Microsoft.AspNetCore.HttpOverrides;

namespace BetterRemoteDesktop.Endpoint;

public sealed partial class RelayServer
{
    internal static bool Permitted(EndpointConfig current, string id) => !current.Deny.Contains(id) && (!current.AllowOnly || current.Allow.Contains(id));
    internal static bool ValidMachineName(string? name) => name is { Length: >= 1 and <= 80 } &&
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);
    private bool Permitted(string id) => Permitted(config, id);

    private Enrollment? FindPermittedHost(string? id)
    {
        var current = config;
        return current.Hosts.FirstOrDefault(h => h.Id == id && Permitted(current, h.Id) &&
            (h.PreviewUntil is null || h.PreviewUntil > DateTimeOffset.UtcNow));
    }

    private Enrollment[] ReservableMachines()
    {
        var current = config;
        return current.Hosts.Where(h => h.PreviewUntil is null && h.WorkerEligible && Permitted(current, h.Id)).ToArray();
    }

    private bool AuthorizedWireGuardRelay(CloudHello hello)
    {
        if (config.WireGuardEnabled == false) return false;
        if (hello.Role != WireGuardRelayProtocol.Role || hello.Traffic is not null) return false;
        var enrollment = FindPermittedHost(hello.HostId);
        return enrollment is not null && enrollment.PreviewUntil is null && Wire.SecretEquals(hello.Key, enrollment.HostKey);
    }

    private void DisconnectUnpermittedWgRelays()
    {
        bool wgKilled = config.WireGuardEnabled == false;
        foreach (var (hostId, session) in wgRelaySessions)
        {
            var host = wgKilled ? null : FindPermittedHost(hostId);
            if (host is null || host.PreviewUntil is not null)
                session.Cancel();
        }
    }

    private bool Authorized(CloudHello hello, NestAccounts accounts, out Guid? seedGrant)
    {
        seedGrant = null;
        if (hello.Traffic is not null && (hello.Role != "viewer" || hello.Traffic != "audio")) return false;
        var enrollment = FindPermittedHost(hello.HostId);
        if (enrollment is null || hello.Role is not ("host" or "viewer")) return false;
        if (hello.Role == "viewer" && NestProtocol.IsBirdSeedKey(hello.Key))
            return (seedGrant = accounts.SeedGrant(enrollment.Id, hello.Key)) is not null;
        return Wire.SecretEquals(hello.Key, hello.Role == "host" ? enrollment.HostKey : enrollment.ViewerKey);
    }

    // The gate protects admission and the per-enrollment count, including upgrades that are still starting.
    private int ReserveSession(CloudHello hello, bool isQuic = false)
    {
        string host = hello.HostId;
        int count = enrolledSlots.GetValueOrDefault(host);
        if (count >= 48) return 503;
        bool isHost = hello.Role == "host";
        int hostCount = hostSlots.GetValueOrDefault(host);
        if (isHost)
        {
            int online = hostSlots.Count + (hostCount == 0 ? 1 : 0);
            int viewerBudget = Math.Max(sessionLimit / 4, viewerSlots + 4);
            int fairShare = Math.Clamp((sessionLimit - viewerBudget) / online, 2, 8);
            var memory = GC.GetGCMemoryInfo();
            if (memory.HighMemoryLoadThresholdBytes > 0 && memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes)
                fairShare = 2;
            int active = peers.Values.Count(p => p.Host == host && p.Role == "host" && p.Match.Task.IsCompletedSuccessfully);
            // Allow 2 dedicated QUIC standby slots above WebSocket fairShare so WebSocket & QUIC standbys never starve each other.
            int hostLimit = isQuic
                ? Math.Min(24, Math.Max(fairShare + 2, active + 5))
                : Math.Min(22, Math.Max(fairShare, active + 4));
            if (hostCount >= hostLimit) return 429;
            if (capacity.CurrentCount <= viewerBudget - viewerSlots)
            {
                bool essential = hostCount - active < 2;
                if (!essential || TrimIdleHost(host) || capacity.CurrentCount <= 4) return 429;
            }
        }
        if (!capacity.Wait(0))
        {
            if (!isHost) TrimIdleHost(host);
            return isHost ? 429 : 503;
        }
        enrolledSlots[host] = count + 1;
        if (isHost) hostSlots[host] = hostCount + 1;
        else viewerSlots++;
        return 0;
    }

    private bool TrimIdleHost(string except)
    {
        Peer? candidate = null;
        int mostIdle = 2;
        foreach (var (id, queue) in waiting)
        {
            if (id == except || queue.Count <= mostIdle) continue;
            var idle = queue.Where(p => !p.Token.IsCancellationRequested &&
                !p.Match.Task.IsCompleted && p.StandbyRead is { IsCompleted: false }).ToArray();
            if (idle.Length <= mostIdle) continue;
            mostIdle = idle.Length;
            candidate = idle[^1];
        }
        if (candidate is null) return false;
        try { candidate.Stop.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    private void ReleaseSession(CloudHello reservation)
    {
        lock (gate)
        {
            Release(enrolledSlots, reservation.HostId);
            if (reservation.Role == "host") Release(hostSlots, reservation.HostId);
            else viewerSlots--;
            capacity.Release();
        }

        static void Release(Dictionary<string, int> slots, string id)
        {
            int count = slots[id];
            if (count == 1) slots.Remove(id);
            else slots[id] = count - 1;
        }
    }

    private static CloudHello? ReadUpgradeHello(string header)
    {
        const string prefix = CloudTransport.UpgradeScheme + " ";
        const int maxEncodedSize = ((CloudTransport.MaxHelloSize + 2) / 3) * 4;
        if (header.Length > prefix.Length + maxEncodedSize || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        Span<byte> bytes = stackalloc byte[CloudTransport.MaxHelloSize];
        if (!Convert.TryFromBase64Chars(header.AsSpan(prefix.Length), bytes, out int count)) return null;
        try { return JsonSerializer.Deserialize<CloudHello>(bytes[..count], Wire.Json); }
        catch (JsonException) { return null; }
    }

    private async Task Relay(HttpContext context, NestAccounts accounts, CancellationToken stopping)
    {
        var header = context.Request.Headers.Authorization.ToString();
        CloudHello? upgradeHello = null;
        bool handshakeSlot = false;
        CloudHello? reservation = null;
        var sourceIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (header.Length == 0)
        {
            // Legacy clients send their credentials in the first WebSocket frame.
            if (!(handshakeSlot = handshakes.Wait(0)))
            {
                diagnostics?.IncrementRelayRejections();
                diagnostics?.Warn(NestDiagnostics.CatRelay, "relay.rejected", "Legacy WebSocket handshake queue full (503).", sourceIp: sourceIp, statusCode: 503);
                context.Response.StatusCode = 503;
                return;
            }
        }
        else
        {
            upgradeHello = ReadUpgradeHello(header);
            int rejectStatus = 0;
            string? rejectHostLabel = null;
            int activeSnapshot = 0;
            lock (gate)
            {
                if (upgradeHello?.Role == WireGuardRelayProtocol.Role)
                {
                    if (!AuthorizedWireGuardRelay(upgradeHello))
                        rejectStatus = 403;
                }
                else if (upgradeHello is null || !Authorized(upgradeHello, accounts, out _))
                {
                    rejectStatus = 403;
                }
                else
                {
                    int rejected = ReserveSession(upgradeHello);
                    if (rejected != 0)
                    {
                        rejectStatus = rejected;
                        rejectHostLabel = config.Hosts.FirstOrDefault(h => h.Id == upgradeHello.HostId)?.Name ?? upgradeHello.HostId;
                        activeSnapshot = peers.Count;
                    }
                    else
                    {
                        reservation = upgradeHello;
                    }
                }
            }
            if (rejectStatus != 0)
            {
                if (rejectStatus == 403)
                {
                    diagnostics?.IncrementRelayRejections();
                    diagnostics?.Warn(NestDiagnostics.CatRelay, "relay.rejected",
                        $"Unauthorized relay upgrade rejected (403) for role '{upgradeHello?.Role ?? "unknown"}'.",
                        sourceIp: sourceIp, target: upgradeHello?.HostId, statusCode: 403);
                }
                else if (rejectStatus == 429 && upgradeHello?.Role == "host")
                {
                    diagnostics?.InfoThrottled($"relay.429|{upgradeHello.HostId}", TimeSpan.FromSeconds(60),
                        NestDiagnostics.CatRelay, "relay.standby.throttled",
                        $"Host '{rejectHostLabel}' excess standby slot deferred (429; active={activeSnapshot}/{sessionLimit}).",
                        sourceIp: sourceIp, actor: rejectHostLabel, target: "host", statusCode: 429);
                }
                else
                {
                    diagnostics?.IncrementRelayRejections();
                    diagnostics?.Warn(NestDiagnostics.CatRelay, "relay.rejected",
                        $"Relay admission rejected ({rejectStatus}) for {upgradeHello?.Role} '{rejectHostLabel}' (active={activeSnapshot}/{sessionLimit}).",
                        sourceIp: sourceIp, actor: rejectHostLabel, target: upgradeHello?.Role, statusCode: rejectStatus);
                }
                context.Response.StatusCode = rejectStatus;
                return;
            }
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        WebSocketStream? stream = null;
        Peer? peer = null;
        try
        {
            var ws = await context.WebSockets.AcceptWebSocketAsync();
            stream = new WebSocketStream(ws);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(5));
            var hello = await Wire.Read<CloudHello>(stream, CloudTransport.MaxHelloSize, handshake.Token);
            if (hello.Role == WireGuardRelayProtocol.Role)
            {
                bool wgOk;
                lock (gate)
                {
                    wgOk = AuthorizedWireGuardRelay(hello) && (upgradeHello is null ||
                        (hello.HostId == upgradeHello.HostId && hello.Role == upgradeHello.Role &&
                         hello.Traffic == upgradeHello.Traffic && Wire.SecretEquals(hello.Key, upgradeHello.Key)));
                    if (handshakeSlot)
                    {
                        handshakes.Release();
                        handshakeSlot = false;
                    }
                }
                if (!wgOk) return;
                await Wire.Write(stream, new Reply(true), handshake.Token);
                await RunWireGuardRelayAsync(ws, hello.HostId, sourceIp, accounts, lifetime.Token);
                return;
            }
            string? onlineHostName = null;
            string? matchedHostName = null;
            lock (gate)
            {
                // Recheck current policy, and bind the framed hello to the authenticated upgrade.
                if (!Authorized(hello, accounts, out var seedGrant) || (upgradeHello is not null &&
                    (hello.HostId != upgradeHello.HostId || hello.Role != upgradeHello.Role || hello.Traffic != upgradeHello.Traffic ||
                    !Wire.SecretEquals(hello.Key, upgradeHello.Key)))) return;
                if (reservation is null)
                {
                    if (ReserveSession(hello) != 0) return;
                    reservation = hello;
                }
                if (handshakeSlot)
                {
                    handshakes.Release();
                    handshakeSlot = false;
                }

                bool wasHostOnline = hello.Role == "host" && peers.Values.Any(p => p.Host == hello.HostId && p.Role == "host" && !p.Token.IsCancellationRequested);
                peer = new Peer(hello.HostId, hello.Role, context.Connection.RemoteIpAddress?.ToString() ?? "unknown", stream, lifetime.Token)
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
                    if (DequeuePreferredHost(queue, preferQuic: false) is { } host)
                    {
                        peer.Match.SetResult(host);
                        host.Match.SetResult(peer);
                        matchedHostName = config.Hosts.FirstOrDefault(h => h.Id == peer.Host)?.Name ?? peer.Host;
                    }
                }
            }
            if (onlineHostName is not null)
            {
                diagnostics?.Info(NestDiagnostics.CatRelay, "relay.host.online",
                    $"Host '{onlineHostName}' came online.", sourceIp: peer.Address, actor: onlineHostName, target: peer.Host);
            }
            else if (matchedHostName is not null)
            {
                string trafficKind = hello.Traffic ?? "control";
                diagnostics?.InfoThrottled($"relay.matched|{peer.Address}|{peer.Host}|{trafficKind}", TimeSpan.FromSeconds(60),
                    NestDiagnostics.CatRelay, "relay.matched",
                    $"Viewer ({trafficKind}) paired with host '{matchedHostName}'.",
                    sourceIp: peer.Address, target: matchedHostName);
            }
            if (peer.Role == "host")
            {
                // The single pending receive detects closure while idle. A match transfers it to the bridge.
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
        catch (Exception ex) when (ExpectedDisconnect(ex) || ex is InvalidDataException or JsonException) { }
        finally
        {
            try
            {
                if (peer is not null)
                    await CleanupPeerAsync(peer, diagnostics);
            }
            finally
            {
                stream?.Dispose();
                if (handshakeSlot) handshakes.Release();
                if (reservation is not null) ReleaseSession(reservation);
            }
        }
    }

    private async Task CleanupPeerAsync(Peer peer, NestDiagnostics? diag)
    {
        bool wentOffline = false;
        string? offlineHostName = null;
        lock (gate)
        {
            peers.TryRemove(peer.Id, out _);
            if (peer.Role == "host" && waiting.TryGetValue(peer.Host, out var queue))
            {
                var remaining = queue.Where(p => p.Id != peer.Id).ToArray();
                if (remaining.Length == 0) waiting.Remove(peer.Host);
                else waiting[peer.Host] = new Queue<Peer>(remaining);
            }
            try { peer.Stop.Cancel(); } catch (ObjectDisposedException) { }
            if (peer.Role == "host" && !peers.Values.Any(p => p.Host == peer.Host && p.Role == "host" && !p.Token.IsCancellationRequested))
            {
                wentOffline = true;
                offlineHostName = config.Hosts.FirstOrDefault(h => h.Id == peer.Host)?.Name ?? peer.Host;
            }
        }
        if (wentOffline && offlineHostName is not null)
            diag?.Warn(NestDiagnostics.CatRelay, "relay.host.offline",
                $"Host '{offlineHostName}' went offline.", sourceIp: peer.Address, actor: offlineHostName, target: peer.Host);
        if (peer.StandbyRead is { } read)
        {
            try { await read.ConfigureAwait(false); }
            catch (Exception ex) when (ExpectedDisconnect(ex) || ex is System.Net.Quic.QuicException or ObjectDisposedException) { }
        }
        peer.Stop.Dispose();
        peer.Done.TrySetResult();
    }

    private async Task RunWireGuardRelayAsync(WebSocket ws, string hostId, string sourceIp, NestAccounts accounts, CancellationToken ct)
    {
        var session = new WgRelaySession(hostId, ct);
        wgRelaySessions.AddOrUpdate(hostId, session, (_, old) =>
        {
            old.Cancel();
            return session;
        });

        string hostName = config.Hosts.FirstOrDefault(h => h.Id == hostId)?.Name ?? hostId;
        diagnostics?.InfoThrottled($"wg.relay.connected|{hostId}", TimeSpan.FromSeconds(60),
            NestDiagnostics.CatWireGuard, "wg.relay.connected",
            $"Host '{hostName}' connected to WireGuard packet relay.",
            sourceIp: sourceIp, actor: hostName, target: hostId);

        try
        {
            var sendTask = PumpWgOutboundAsync(ws, session);
            var recvTask = PumpWgInboundAsync(ws, hostId, accounts, session.Token);
            await Task.WhenAny(sendTask, recvTask).ConfigureAwait(false);
            session.Cancel();
            try { await Task.WhenAll(sendTask, recvTask).ConfigureAwait(false); } catch { }
        }
        finally
        {
            wgRelaySessions.TryRemove(new KeyValuePair<string, WgRelaySession>(hostId, session));
            session.Dispose();
        }
    }

    private async Task PumpWgOutboundAsync(WebSocket ws, WgRelaySession session)
    {
        var ct = session.Token;
        while (await session.Outbound.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (session.Outbound.Reader.TryRead(out var envelope))
            {
                await relayBudget.Wait(envelope.Length, ct).ConfigureAwait(false);
                await ws.SendAsync(envelope, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task PumpWgInboundAsync(WebSocket ws, string srcHostId, NestAccounts accounts, CancellationToken ct)
    {
        byte[] buffer = new byte[WireGuardRelayProtocol.MaxEnvelopeBytes];
        while (!ct.IsCancellationRequested)
        {
            int total = 0;
            ValueWebSocketReceiveResult result;
            do
            {
                if (total >= buffer.Length)
                    throw new InvalidDataException("WireGuard relay datagram exceeded maximum envelope size.");
                result = await ws.ReceiveAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
                if (result.MessageType != WebSocketMessageType.Binary)
                    throw new InvalidDataException("Expected binary WireGuard relay datagram.");
                total += result.Count;
            }
            while (!result.EndOfMessage);

            if (total < WireGuardRelayProtocol.MinEnvelopeBytes) continue;
            var destKey = new WgKey32(buffer.AsSpan(0, WireGuardRelayProtocol.KeySize));
            if (!accounts.TryAuthorizeWireGuardRelayPacket(srcHostId, destKey, out var srcKey, out var destHostId))
                continue;
            if (!wgRelaySessions.TryGetValue(destHostId, out var destSession))
                continue;

            byte[] forwarded = new byte[total];
            srcKey.CopyTo(forwarded.AsSpan(0, WireGuardRelayProtocol.KeySize));
            Buffer.BlockCopy(buffer, WireGuardRelayProtocol.KeySize, forwarded, WireGuardRelayProtocol.KeySize, total - WireGuardRelayProtocol.KeySize);
            destSession.Enqueue(forwarded);
        }
    }

    private static bool ExpectedDisconnect(Exception error) =>
        error is IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException or TimeoutException;
}
