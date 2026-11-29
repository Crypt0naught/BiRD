using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

// Host-side WireGuard-over-Nest WebSocket datagram relay client (DERP-style).
// Gives each relayed WireGuard peer a stable local loopback UDP bridge endpoint (127.0.0.1:<port>)
// and multiplexes opaque encrypted kernel WireGuard UDP datagrams over a single authenticated
// WebSocket connection to Nest (/relay, Role="wg-relay").
internal sealed class WireGuardRelayClient : IDisposable
{
    private readonly CloudEndpoint endpoint;
    private readonly Action<string>? log;
    private readonly Action? onRelayInterrupted;
    private readonly CancellationTokenSource lifetimeCts = new();
    private readonly SemaphoreSlim wakeSignal = new(0, 1);
    private readonly Channel<byte[]> outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(WireGuardRelayProtocol.ChannelCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly object bridgeGate = new();
    private readonly Dictionary<WgKey32, PeerUdpBridge> bridges = new();
    private volatile HashSet<WgKey32> authorizedPeers = [];
    private int localWireGuardPort;
    private volatile bool connected;
    private bool disposed;
    private readonly Task workerTask;

    private sealed class PeerUdpBridge : IDisposable
    {
        public WgKey32 PeerKey { get; }
        public UdpClient Udp { get; }
        public IPEndPoint LocalEndPoint { get; }
        public CancellationTokenSource Cts { get; } = new();

        public PeerUdpBridge(WgKey32 peerKey, UdpClient udp, IPEndPoint localEndPoint)
        {
            PeerKey = peerKey;
            Udp = udp;
            LocalEndPoint = localEndPoint;
        }

        public void Dispose()
        {
            try { Cts.Cancel(); } catch { }
            try { Udp.Dispose(); } catch { }
            Cts.Dispose();
        }
    }

    internal WireGuardRelayClient(CloudEndpoint endpoint, ushort localWireGuardPort, Action<string>? log = null, Action? onRelayInterrupted = null)
    {
        this.endpoint = endpoint;
        _ = WireGuardConfig.ValidatePort(localWireGuardPort, nameof(localWireGuardPort));
        this.localWireGuardPort = localWireGuardPort;
        this.log = log;
        this.onRelayInterrupted = onRelayInterrupted;
        workerTask = Task.Run(() => RunWebSocketLoopAsync(lifetimeCts.Token));
    }

    internal bool IsConnected => connected;

    internal void UpdateLocalWireGuardPort(ushort port)
    {
        _ = WireGuardConfig.ValidatePort(port, nameof(port));
        Volatile.Write(ref localWireGuardPort, port);
    }

    internal void SyncAuthorizedPeers(WireGuardPeerSpec[] peers)
    {
        var next = new HashSet<WgKey32>();
        foreach (var peer in peers)
        {
            if (peer is null || string.IsNullOrWhiteSpace(peer.PublicKey)) continue;
            try { next.Add(WgKey32.FromBase64(peer.PublicKey)); }
            catch { }
        }
        authorizedPeers = next;

        List<PeerUdpBridge>? removed = null;
        lock (bridgeGate)
        {
            if (disposed) return;
            foreach (var key in bridges.Keys.ToArray())
            {
                if (!next.Contains(key))
                {
                    removed ??= [];
                    removed.Add(bridges[key]);
                    bridges.Remove(key);
                }
            }
        }
        if (removed is not null)
        {
            foreach (var b in removed) b.Dispose();
        }
        SignalWake();
    }

    internal IPEndPoint GetOrCreatePeerEndpoint(string peerPublicKeyBase64) =>
        GetOrCreateBridge(WgKey32.FromBase64(peerPublicKeyBase64)).LocalEndPoint;

    private PeerUdpBridge GetOrCreateBridge(WgKey32 peerKey)
    {
        lock (bridgeGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (bridges.TryGetValue(peerKey, out var existing))
                return existing;

            UdpClient udp = BindLoopbackUdpAvoidForbiddenPort(out var localEp);
            var bridge = new PeerUdpBridge(peerKey, udp, localEp);
            bridges[peerKey] = bridge;
            _ = Task.Run(() => ReceiveFromKernelLoopAsync(bridge));
            return bridge;
        }
    }

    private static UdpClient BindLoopbackUdpAvoidForbiddenPort(out IPEndPoint localEp)
    {
        UdpClient? heldForbidden = null;
        try
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var ep = (IPEndPoint)udp.Client.LocalEndPoint!;
                if (ep.Port != WireGuardConfig.ForbiddenStandardPort)
                {
                    // Prevent Windows ICMP Port Unreachable (SIO_UDP_CONNRESET) from faulting ReceiveAsync
                    // while WireGuardNT is briefly restarting.
                    try { udp.Client.IOControl(-1744830452, [0, 0, 0, 0], null); } catch { }
                    localEp = ep;
                    return udp;
                }
                heldForbidden?.Dispose();
                heldForbidden = udp;
            }
            throw new IOException("Could not allocate a non-standard local loopback UDP port for WireGuard relay.");
        }
        finally
        {
            heldForbidden?.Dispose();
        }
    }

    private async Task ReceiveFromKernelLoopAsync(PeerUdpBridge bridge)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, bridge.Cts.Token);
        var ct = linked.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await bridge.Udp.ReceiveAsync(ct).ConfigureAwait(false);
                int expectedWgPort = Volatile.Read(ref localWireGuardPort);
                // Strictly accept datagrams only from our local WireGuardNT kernel socket on loopback.
                if (!result.RemoteEndPoint.Address.Equals(IPAddress.Loopback) || result.RemoteEndPoint.Port != expectedWgPort)
                    continue;
                byte[] payload = result.Buffer;
                if (payload.Length < WireGuardRelayProtocol.MinWireGuardDatagramBytes ||
                    payload.Length > WireGuardRelayProtocol.MaxWireGuardDatagramBytes)
                    continue;
                if (!authorizedPeers.Contains(bridge.PeerKey))
                    continue;

                byte[] envelope = new byte[WireGuardRelayProtocol.KeySize + payload.Length];
                bridge.PeerKey.CopyTo(envelope.AsSpan(0, WireGuardRelayProtocol.KeySize));
                Buffer.BlockCopy(payload, 0, envelope, WireGuardRelayProtocol.KeySize, payload.Length);
                outbound.Writer.TryWrite(envelope);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch (SocketException)
            {
                try { await Task.Delay(50, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void SignalWake()
    {
        try
        {
            if (wakeSignal.CurrentCount == 0) wakeSignal.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RunWebSocketLoopAsync(CancellationToken stop)
    {
        int backoffMs = 1000;
        bool loggedUnsupported = false;
        while (!stop.IsCancellationRequested)
        {
            if (authorizedPeers.Count == 0)
            {
                connected = false;
                try { await wakeSignal.WaitAsync(TimeSpan.FromSeconds(15), stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            ClientWebSocket? socket = null;
            WebSocketStream? handshakeStream = null;
            try
            {
                var uri = endpoint.Validate();
                socket = new ClientWebSocket();
                socket.Options.CollectHttpResponseDetails = true;
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
                socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
                var proxy = ProxyTransport.EnvironmentProxy();
                if (proxy is not null) socket.Options.Proxy = new WebProxy(proxy);

                var hello = new CloudHello(WireGuardRelayProtocol.Role, endpoint.HostId, endpoint.Key);
                socket.Options.SetRequestHeader("Authorization", CloudTransport.UpgradeScheme + " " +
                    Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(hello, Wire.Json)));

                using (var setup = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    setup.CancelAfter(TimeSpan.FromSeconds(8));
                    try
                    {
                        await socket.ConnectAsync(uri, setup.Token).ConfigureAwait(false);
                    }
                    catch (WebSocketException ex) when ((int)socket.HttpStatusCode >= 400)
                    {
                        throw new RelayUpgradeException(socket.HttpStatusCode, ex);
                    }
                    handshakeStream = new WebSocketStream(socket);
                    await Wire.Write(handshakeStream, hello, setup.Token).ConfigureAwait(false);
                    var ready = await Wire.Read<Reply>(handshakeStream, CloudTransport.MaxHelloSize, setup.Token).ConfigureAwait(false);
                    if (!ready.Ok) throw new IOException("Nest WireGuard relay refused the session.");
                }

                connected = true;
                backoffMs = 1000;
                loggedUnsupported = false;
                log?.Invoke($"WireGuard relay connected to {uri.Host}.");

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var sendTask = PumpOutboundAsync(socket, sessionCts.Token);
                var recvTask = PumpInboundAsync(socket, sessionCts.Token);
                await Task.WhenAny(sendTask, recvTask).ConfigureAwait(false);
                sessionCts.Cancel();
                try { await Task.WhenAll(sendTask, recvTask).ConfigureAwait(false); } catch { }
                if (!stop.IsCancellationRequested) onRelayInterrupted?.Invoke();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (RelayUpgradeException ex) when (ex.Status == HttpStatusCode.Forbidden)
            {
                if (!loggedUnsupported)
                {
                    loggedUnsupported = true;
                    log?.Invoke("WireGuard relay upgrade rejected (403); will retry periodically.");
                }
                onRelayInterrupted?.Invoke();
                backoffMs = 60_000;
            }
            catch (Exception ex)
            {
                if (!stop.IsCancellationRequested)
                    log?.Invoke($"WireGuard relay reconnecting ({ex.GetType().Name}: {ex.Message}).");
            }
            finally
            {
                connected = false;
                if (handshakeStream is not null) handshakeStream.Dispose();
                else socket?.Dispose();
            }

            if (stop.IsCancellationRequested) break;
            try { await Task.Delay(backoffMs, stop).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            backoffMs = Math.Min(15_000, backoffMs * 2);
        }
    }

    private async Task PumpOutboundAsync(ClientWebSocket socket, CancellationToken ct)
    {
        while (await outbound.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (outbound.Reader.TryRead(out var envelope))
            {
                await socket.SendAsync(envelope, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task PumpInboundAsync(ClientWebSocket socket, CancellationToken ct)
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
                result = await socket.ReceiveAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
                if (result.MessageType != WebSocketMessageType.Binary)
                    throw new InvalidDataException("Expected binary WireGuard relay datagram.");
                total += result.Count;
            }
            while (!result.EndOfMessage);

            if (total < WireGuardRelayProtocol.MinEnvelopeBytes) continue;
            var srcKey = new WgKey32(buffer.AsSpan(0, WireGuardRelayProtocol.KeySize));
            // Defense in depth: only forward packets from peers currently authorized by Nest.
            if (!authorizedPeers.Contains(srcKey)) continue;

            int payloadLen = total - WireGuardRelayProtocol.KeySize;
            var bridge = GetOrCreateBridge(srcKey);
            int wgPort = Volatile.Read(ref localWireGuardPort);
            try
            {
                await bridge.Udp.SendAsync(
                    buffer.AsMemory(WireGuardRelayProtocol.KeySize, payloadLen),
                    new IPEndPoint(IPAddress.Loopback, wgPort),
                    ct).ConfigureAwait(false);
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        List<PeerUdpBridge> toDispose;
        lock (bridgeGate)
        {
            if (disposed) return;
            disposed = true;
            toDispose = [.. bridges.Values];
            bridges.Clear();
        }
        try { lifetimeCts.Cancel(); } catch { }
        outbound.Writer.TryComplete();
        foreach (var b in toDispose) b.Dispose();
        try { workerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        wakeSignal.Dispose();
        lifetimeCts.Dispose();
    }
}
