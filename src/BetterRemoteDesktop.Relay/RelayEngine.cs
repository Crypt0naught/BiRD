using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

namespace BetterRemoteDesktop.Relay;

public sealed record HostStatusDto(
    string HostId,
    string Label,
    bool Online,
    int StandbyChannels,
    int ResourceStandbyChannels,
    int ActiveTunnels,
    DateTimeOffset EnrolledAt,
    DateTimeOffset? LastSeenAt,
    string? RemoteIp);

public sealed record TicketStatusDto(
    string TicketId,
    string HostId,
    string Actor,
    string Scope,
    string? ResourceId,
    string? ConversationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset SessionHardDeadline,
    int ActiveTunnels);

public sealed class RelayEngine : IDisposable
{
    private readonly RelayStore store;
    private readonly object gate = new();
    private readonly int sessionLimit;
    private readonly int handshakeLimit;
    private readonly SemaphoreSlim capacity;
    private readonly SemaphoreSlim handshakes;
    private readonly Dictionary<string, int> enrolledSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> hostSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> hostResourceSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> upgradeInFlightByTicket = new(StringComparer.Ordinal);
    private int viewerSlots;
    private readonly Dictionary<string, Queue<Peer>> waiting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<Peer>> waitingResource = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Peer> peers = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset SeenAt, string RemoteIp)> hostPresence = new(StringComparer.Ordinal);
    private readonly Timer deadlineTimer;

    private sealed class Peer(
        string host,
        string role,
        string address,
        RelayWebSocketStream stream,
        CancellationToken stop,
        string pool = "desktop",
        string? ticketId = null,
        string? actor = null,
        DateTimeOffset? hardDeadline = null)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Host { get; } = host;
        public string Role { get; } = role;
        public string Pool { get; } = pool;
        public string Address { get; } = address;
        public string? TicketId { get; } = ticketId;
        public string? Actor { get; } = actor;
        public DateTimeOffset? HardDeadline { get; } = hardDeadline;
        public RelayWebSocketStream Stream { get; } = stream;
        public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(stop);
        public CancellationToken Token { get; set; }
        public Task<int>? StandbyRead { get; set; }
        public TaskCompletionSource<Peer> Match { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Connected { get; set; }
    }

    public RelayEngine(RelayStore store, int maxConnections = 1024)
    {
        this.store = store;
        sessionLimit = Math.Clamp(maxConnections, 32, 32768);
        handshakeLimit = Math.Clamp(sessionLimit / 4, 4, 32);
        capacity = new SemaphoreSlim(sessionLimit);
        handshakes = new SemaphoreSlim(handshakeLimit);
        deadlineTimer = new Timer(_ => ReapExpiredPeers(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public int OnlineHostCount
    {
        get
        {
            lock (gate) return hostSlots.Count;
        }
    }

    public int ActiveTunnelCount =>
        peers.Values.Count(p => p.Role == "viewer" && p.Connected && !p.Token.IsCancellationRequested);

    public bool IsHostOnline(string hostId)
    {
        lock (gate) return hostSlots.GetValueOrDefault(hostId) > 0;
    }

    public HostStatusDto[] GetHostStatuses()
    {
        var enrolled = store.ListHosts();
        lock (gate)
        {
            var result = new HostStatusDto[enrolled.Length];
            for (int i = 0; i < enrolled.Length; i++)
                result[i] = BuildHostStatusLocked(enrolled[i]);
            return result;
        }
    }

    public HostStatusDto? GetHostStatus(string hostId)
    {
        if (!store.TryGetHost(hostId, out var h) || h is null) return null;
        lock (gate) return BuildHostStatusLocked(h);
    }

    private HostStatusDto BuildHostStatusLocked(EnrolledHostRecord h)
    {
        int standby = waiting.TryGetValue(h.HostId, out var q)
            ? q.Count(p => !p.Token.IsCancellationRequested && !p.Match.Task.IsCompleted)
            : 0;
        int resourceStandby = waitingResource.TryGetValue(h.HostId, out var rq)
            ? rq.Count(p => !p.Token.IsCancellationRequested && !p.Match.Task.IsCompleted)
            : 0;
        int active = peers.Values.Count(p => p.Host == h.HostId && p.Role == "viewer" && p.Connected && !p.Token.IsCancellationRequested);
        bool online = hostSlots.GetValueOrDefault(h.HostId) > 0;
        DateTimeOffset? lastSeen = null;
        string? ip = null;
        if (hostPresence.TryGetValue(h.HostId, out var info))
        {
            lastSeen = info.SeenAt;
            ip = info.RemoteIp;
        }
        return new HostStatusDto(h.HostId, h.Label, online, standby, resourceStandby, active, h.EnrolledAt, lastSeen, ip);
    }

    public TicketStatusDto[] GetTicketStatuses()
    {
        var activeTickets = store.ListTickets();
        return activeTickets.Select(t => new TicketStatusDto(
            t.TicketId,
            t.HostId,
            t.Actor,
            t.Scope,
            t.ResourceId,
            t.ConversationId,
            t.CreatedAt,
            t.ExpiresAt,
            t.SessionHardDeadline,
            peers.Values.Count(p => p.TicketId == t.TicketId && !p.Token.IsCancellationRequested)
        )).ToArray();
    }

    public int DisconnectHost(string hostId)
    {
        int count = 0;
        foreach (var p in peers.Values.Where(p => p.Host == hostId))
        {
            try { p.Stop.Cancel(); count++; } catch (ObjectDisposedException) { }
        }
        return count;
    }

    public int DisconnectTicket(string ticketId)
    {
        int count = 0;
        foreach (var p in peers.Values.Where(p => p.TicketId == ticketId))
        {
            try { p.Stop.Cancel(); count++; } catch (ObjectDisposedException) { }
        }
        return count;
    }

    public (int RevokedTickets, int DisconnectedTunnels) RevokeActor(string actor)
    {
        string[] ticketIds = store.RevokeByActor(actor);
        int disconnected = 0;
        foreach (var p in peers.Values.Where(p =>
            (p.Actor is not null && string.Equals(p.Actor, actor.Trim(), StringComparison.OrdinalIgnoreCase)) ||
            (p.TicketId is not null && ticketIds.Contains(p.TicketId, StringComparer.Ordinal))))
        {
            try { p.Stop.Cancel(); disconnected++; } catch (ObjectDisposedException) { }
        }
        return (ticketIds.Length, disconnected);
    }

    private void ReapExpiredPeers()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var p in peers.Values)
        {
            if (p.HardDeadline is { } deadline && now >= deadline)
            {
                try { p.Stop.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public async Task HandleWebSocketAsync(HttpContext context, CancellationToken stopping)
    {
        string header = context.Request.Headers.Authorization.ToString();
        string sourceIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        CloudHello? upgradeHello = null;
        bool handshakeSlot = false;
        CloudHello? reservation = null;
        ViewerTicket? upgradeTicket = null;

        string? trackedUpgradeTicketId = null;

        if (header.Length == 0)
        {
            if (!(handshakeSlot = handshakes.Wait(0)))
            {
                context.Response.StatusCode = 503;
                return;
            }
        }
        else
        {
            upgradeHello = ReadUpgradeHello(header);
            int rejectStatus = 0;
            lock (gate)
            {
                if (upgradeHello is null || !AuthorizeHello(upgradeHello, consumeTicketChannel: false, out upgradeTicket))
                {
                    rejectStatus = 403;
                }
                else if (upgradeTicket is not null &&
                         upgradeTicket.UsedChannels + upgradeInFlightByTicket.GetValueOrDefault(upgradeTicket.TicketId) >= upgradeTicket.MaxChannels)
                {
                    rejectStatus = 429;
                }
                else
                {
                    int rejected = ReserveSessionLocked(upgradeHello);
                    if (rejected != 0) rejectStatus = rejected;
                    else
                    {
                        reservation = upgradeHello;
                        if (upgradeTicket is not null)
                        {
                            trackedUpgradeTicketId = upgradeTicket.TicketId;
                            upgradeInFlightByTicket[trackedUpgradeTicketId] = upgradeInFlightByTicket.GetValueOrDefault(trackedUpgradeTicketId) + 1;
                        }
                    }
                }
            }
            if (rejectStatus != 0)
            {
                context.Response.StatusCode = rejectStatus;
                return;
            }
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        RelayWebSocketStream? stream = null;
        Peer? peer = null;
        try
        {
            var ws = await context.WebSockets.AcceptWebSocketAsync();
            stream = new RelayWebSocketStream(ws);
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));
            var hello = await WireCompat.ReadFrame<CloudHello>(stream, WireCompat.MaxHelloSize, handshakeCts.Token);

            lock (gate)
            {
                if (upgradeHello is not null &&
                    (hello.HostId != upgradeHello.HostId ||
                     hello.Role != upgradeHello.Role ||
                     hello.Traffic != upgradeHello.Traffic ||
                     !WireCompat.SecretEquals(hello.Key, upgradeHello.Key)))
                {
                    return;
                }

                if (!AuthorizeHello(hello, consumeTicketChannel: true, out var matchedTicket))
                    return;

                if (trackedUpgradeTicketId is not null)
                {
                    DecrementTicketInFlightLocked(trackedUpgradeTicketId);
                    trackedUpgradeTicketId = null;
                }

                if (reservation is null)
                {
                    if (ReserveSessionLocked(hello) != 0) return;
                    reservation = hello;
                }
                if (handshakeSlot)
                {
                    handshakes.Release();
                    handshakeSlot = false;
                }

                string pool = string.Equals(hello.Traffic, "resource", StringComparison.Ordinal) ? "resource" : "desktop";
                peer = new Peer(
                    hello.HostId,
                    hello.Role,
                    sourceIp,
                    stream,
                    lifetime.Token,
                    pool: pool,
                    ticketId: matchedTicket?.TicketId,
                    actor: matchedTicket?.Actor,
                    hardDeadline: matchedTicket?.SessionHardDeadline);
                peer.Token = peer.Stop.Token;
                peers[peer.Id] = peer;

                var poolMap = pool == "resource" ? waitingResource : waiting;
                if (!poolMap.TryGetValue(peer.Host, out var queue))
                    poolMap[peer.Host] = queue = new Queue<Peer>();

                if (hello.Role == "host")
                {
                    hostPresence[peer.Host] = (DateTimeOffset.UtcNow, sourceIp);
                    peer.StandbyRead = stream.WatchStandby(peer.Token);
                    queue.Enqueue(peer);
                }
                else
                {
                    while (queue.TryDequeue(out var host))
                    {
                        if (host.Stop.IsCancellationRequested || host.StandbyRead!.IsCompleted) continue;
                        peer.Match.SetResult(host);
                        host.Match.SetResult(peer);
                        break;
                    }
                }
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
                peer.Connected = host.Connected = true;
                try
                {
                    await WireCompat.WriteFrame(host.Stream, new RelayReply(true), joined.Token);
                    await WireCompat.WriteFrame(peer.Stream, new RelayReply(true), joined.Token);
                    await WireCompat.Bridge(peer.Stream, host.Stream, joined.Token);
                }
                finally
                {
                    host.Done.TrySetResult();
                }
            }
        }
        catch (Exception ex) when (ExpectedDisconnect(ex) || ex is InvalidDataException or JsonException) { }
        finally
        {
            if (trackedUpgradeTicketId is not null)
            {
                lock (gate) DecrementTicketInFlightLocked(trackedUpgradeTicketId);
                trackedUpgradeTicketId = null;
            }
            try
            {
                if (peer is not null)
                {
                    lock (gate)
                    {
                        peers.TryRemove(peer.Id, out _);
                        if (peer.Role == "host")
                        {
                            hostPresence[peer.Host] = (DateTimeOffset.UtcNow, peer.Address);
                            var poolMap = peer.Pool == "resource" ? waitingResource : waiting;
                            if (poolMap.TryGetValue(peer.Host, out var queue))
                            {
                                var remaining = queue.Where(p => p.Id != peer.Id).ToArray();
                                if (remaining.Length == 0) poolMap.Remove(peer.Host);
                                else poolMap[peer.Host] = new Queue<Peer>(remaining);
                            }
                        }
                        try { peer.Stop.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    if (peer.StandbyRead is { } read)
                    {
                        try { await read; }
                        catch (Exception ex) when (ExpectedDisconnect(ex)) { }
                    }
                    peer.Stop.Dispose();
                    peer.Done.TrySetResult();
                }
            }
            finally
            {
                stream?.Dispose();
                if (handshakeSlot) handshakes.Release();
                if (reservation is not null) ReleaseSession(reservation);
            }
        }
    }

    private bool AuthorizeHello(CloudHello hello, bool consumeTicketChannel, out ViewerTicket? ticket)
    {
        ticket = null;
        if (!RelayStore.ValidHostId(hello.HostId) || string.IsNullOrEmpty(hello.Key)) return false;
        if (hello.Role == "host")
        {
            if (hello.Traffic is not (null or "resource")) return false;
            return store.AuthorizeHost(hello.HostId, hello.Key);
        }
        if (hello.Role == "viewer")
        {
            if (hello.Traffic is not (null or "audio" or "resource")) return false;
            return store.TryAuthorizeViewer(hello.HostId, hello.Key, hello.Traffic, consumeTicketChannel, out ticket);
        }
        return false;
    }

    private void DecrementTicketInFlightLocked(string ticketId)
    {
        if (!upgradeInFlightByTicket.TryGetValue(ticketId, out int count)) return;
        if (count <= 1) upgradeInFlightByTicket.Remove(ticketId);
        else upgradeInFlightByTicket[ticketId] = count - 1;
    }

    private int ReserveSessionLocked(CloudHello hello)
    {
        string host = hello.HostId;
        int count = enrolledSlots.GetValueOrDefault(host);
        if (count >= 48) return 503;
        bool isHost = hello.Role == "host";
        bool isResourcePool = isHost && hello.Traffic == "resource";
        int hostCount = hostSlots.GetValueOrDefault(host);
        int resCount = hostResourceSlots.GetValueOrDefault(host);
        if (isResourcePool)
        {
            int activeRes = peers.Values.Count(p => p.Host == host && p.Role == "host" && p.Pool == "resource" && p.Match.Task.IsCompletedSuccessfully);
            if (resCount >= Math.Min(12, Math.Max(4, activeRes + 2))) return 429;
            if (capacity.CurrentCount <= Math.Max(4, sessionLimit / 8))
            {
                bool essential = resCount - activeRes < 2;
                if (!essential || TrimIdleHostLocked(host) || capacity.CurrentCount <= 2) return 429;
            }
        }
        else if (isHost)
        {
            int online = hostSlots.Count + (hostCount == 0 ? 1 : 0);
            int viewerBudget = Math.Max(sessionLimit / 4, viewerSlots + 4);
            int fairShare = Math.Clamp((sessionLimit - viewerBudget) / online, 2, 12);
            int active = peers.Values.Count(p => p.Host == host && p.Role == "host" && p.Pool != "resource" && p.Match.Task.IsCompletedSuccessfully);
            if (hostCount >= Math.Min(20, Math.Max(fairShare, active + 4))) return 429;
            if (capacity.CurrentCount <= viewerBudget - viewerSlots)
            {
                bool essential = hostCount - active < 2;
                if (!essential || TrimIdleHostLocked(host) || capacity.CurrentCount <= 4) return 429;
            }
        }
        if (!capacity.Wait(0))
        {
            if (!isHost) TrimIdleHostLocked(host);
            return isHost ? 429 : 503;
        }
        enrolledSlots[host] = count + 1;
        if (isResourcePool) hostResourceSlots[host] = resCount + 1;
        else if (isHost) hostSlots[host] = hostCount + 1;
        else viewerSlots++;
        return 0;
    }

    private bool TrimIdleHostLocked(string except)
    {
        Peer? candidate = null;
        int mostIdle = 2;
        foreach (var pool in new[] { waiting, waitingResource })
        {
            foreach (var (id, queue) in pool)
            {
                if (id == except || queue.Count <= mostIdle) continue;
                var idle = queue.Where(p => !p.Token.IsCancellationRequested &&
                    !p.Match.Task.IsCompleted && p.StandbyRead is { IsCompleted: false }).ToArray();
                if (idle.Length <= mostIdle) continue;
                mostIdle = idle.Length;
                candidate = idle[^1];
            }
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
            if (reservation.Role == "host" && reservation.Traffic == "resource")
                Release(hostResourceSlots, reservation.HostId);
            else if (reservation.Role == "host")
                Release(hostSlots, reservation.HostId);
            else
                viewerSlots--;
            capacity.Release();
        }

        static void Release(Dictionary<string, int> slots, string id)
        {
            if (!slots.TryGetValue(id, out int count)) return;
            if (count <= 1) slots.Remove(id);
            else slots[id] = count - 1;
        }
    }

    private static CloudHello? ReadUpgradeHello(string header)
    {
        const string prefix = WireCompat.UpgradeScheme + " ";
        const int maxEncodedSize = ((WireCompat.MaxHelloSize + 2) / 3) * 4;
        if (header.Length > prefix.Length + maxEncodedSize || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        Span<byte> bytes = stackalloc byte[WireCompat.MaxHelloSize];
        if (!Convert.TryFromBase64Chars(header.AsSpan(prefix.Length), bytes, out int count)) return null;
        try { return JsonSerializer.Deserialize<CloudHello>(bytes[..count], WireCompat.Json); }
        catch (JsonException) { return null; }
    }

    private static bool ExpectedDisconnect(Exception error) =>
        error is IOException or WebSocketException or OperationCanceledException or TimeoutException;

    public void Dispose()
    {
        deadlineTimer.Dispose();
        foreach (var p in peers.Values)
        {
            try { p.Stop.Cancel(); } catch (ObjectDisposedException) { }
        }
        capacity.Dispose();
        handshakes.Dispose();
    }
}
