using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Quic;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterRemoteDesktop;

public sealed record CloudEndpoint(string Name, string Url, string HostId, string Key)
{
    public Uri Validate()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "wss" && !(uri.Scheme == "ws" && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(HostId) || HostId.Length > 100 || Key is null || Key.Length is < 32 or > 256)
            throw new ArgumentException("Use a wss:// endpoint URL, host ID, and enrollment key. Plain ws:// is only allowed on loopback.");
        return uri;
    }
}

public sealed record CloudHostSettings(CloudEndpoint[] Endpoints);
public sealed record CloudHello(string Role, string HostId, string Key,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Traffic = null);

internal sealed class RelayUpgradeException(HttpStatusCode status, Exception inner) : IOException("Cloud relay rejected the upgrade.", inner)
{
    internal HttpStatusCode Status { get; } = status;
}
internal sealed class RelayChannelUnavailableException(Exception inner) : IOException("The relay closed before opening a host channel.", inner);

// WebSocket message boundaries are immaterial: the inner protocol remains pinned TLS.
public sealed class WebSocketStream(WebSocket socket) : Stream
{
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    private readonly byte[] firstByte = new byte[1];
    private Task<int>? pendingRead;

    // Start exactly one receive while a relay host is waiting for a viewer.
    // The tunnel inherits this receive, including any byte it already consumed.
    public Task<int> WatchStandby(CancellationToken ct) =>
        pendingRead = Receive(firstByte, ct).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0) return 0;
        if (pendingRead is { } pending)
        {
            int count = await pending.WaitAsync(ct);
            pendingRead = null;
            if (count != 0) firstByte.AsMemory().CopyTo(buffer);
            return count;
        }
        return await Receive(buffer, ct);
    }

    private async ValueTask<int> Receive(Memory<byte> buffer, CancellationToken ct)
    {
        while (true)
        {
            ValueWebSocketReceiveResult result;
            try { result = await socket.ReceiveAsync(buffer, ct); }
            catch (WebSocketException ex) { throw new IOException("The cloud connection was interrupted while receiving data.", ex); }
            if (result.MessageType == WebSocketMessageType.Close) return 0;
            if (result.MessageType != WebSocketMessageType.Binary) throw new IOException("Expected binary relay data.");
            if (result.Count != 0) return result.Count;
        }
    }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        try { await socket.SendAsync(buffer, WebSocketMessageType.Binary, true, ct); }
        catch (WebSocketException ex) { throw new IOException("The cloud connection was interrupted while sending data. Delivery may be uncertain.", ex); }
    }
    public override Task<int> ReadAsync(byte[] b, int o, int n, CancellationToken ct) => ReadAsync(b.AsMemory(o, n), ct).AsTask();
    public override Task WriteAsync(byte[] b, int o, int n, CancellationToken ct) => WriteAsync(b.AsMemory(o, n), ct).AsTask();
    public override int Read(byte[] b, int o, int n) => ReadAsync(b, o, n).GetAwaiter().GetResult();
    public override void Write(byte[] b, int o, int n) => WriteAsync(b, o, n).GetAwaiter().GetResult();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
    public override void SetLength(long n) => throw new NotSupportedException();

    public async Task SendCloseOutputOnlyAsync(CancellationToken ct = default)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                closeCts.CancelAfter(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, closeCts.Token).ConfigureAwait(false);
            }
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (socket.State is not (WebSocketState.Closed or WebSocketState.CloseSent or WebSocketState.Aborted))
                try { socket.Abort(); } catch { }
            socket.Dispose();
        }
        base.Dispose(disposing);
    }
}

public static class CloudTransport
{
    public const string UpgradeScheme = "BRD";
    public const int MaxHelloSize = 4096;

    public static string SettingsPath(string directory) => Path.Combine(directory, "cloud.json");
    public static CloudEndpoint[] ReadHostEndpoints(string directory) => File.Exists(SettingsPath(directory))
        ? (JsonSerializer.Deserialize<CloudHostSettings>(File.ReadAllText(SettingsPath(directory)), Wire.Json)
            ?? throw new InvalidDataException("Invalid cloud settings.")).Endpoints : [];

    internal static void RequireSeparateHostEnrollments(string directory, CloudEndpoint[] endpoints)
    {
        if (HasSharedHostEnrollment(directory, endpoints))
            throw new InvalidOperationException("The Desktop host and Windows service use the same Nest enrollment. Remove it from the Desktop host in Cloud endpoints and restart the Desktop host if it is running. Use a separate enrollment if both hosts need Cloud access.");
    }

    internal static bool HasSharedHostEnrollment(string directory, CloudEndpoint[] endpoints)
    {
        if (endpoints.Length == 0) return false;
        string current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        bool service = current.Equals(WindowsHostService.StateDirectory, StringComparison.OrdinalIgnoreCase);
        if (!service && !current.Equals(Identity.DefaultDirectory, StringComparison.OrdinalIgnoreCase)) return false;
        var other = ReadHostEndpoints(service ? Identity.DefaultDirectory : WindowsHostService.StateDirectory);
        return endpoints.Any(endpoint => other.Any(entry => entry.HostId == endpoint.HostId &&
            Uri.TryCreate(entry.Url, UriKind.Absolute, out var otherUrl) && endpoint.Validate() == otherUrl));
    }

    public static Connection IncludeCloud(Connection connection, string directory)
    {
        // Host registration keys must never be exported as viewer keys.
        string path = Path.Combine(directory, "cloud-viewers.json");
        var endpoints = File.Exists(path) ? JsonSerializer.Deserialize<CloudHostSettings>(File.ReadAllText(path), Wire.Json)!.Endpoints : [];
        var hosts = ReadHostEndpoints(directory);
        foreach (var endpoint in endpoints)
        {
            endpoint.Validate();
            if (hosts.Any(h => Wire.SecretEquals(h.Key, endpoint.Key)))
                throw new InvalidDataException("Viewer enrollment must not contain a host registration key.");
        }
        return connection with { Cloud = endpoints, Route = endpoints.Length == 0 ? "direct" : "local-first" };
    }

    public static Task<Stream> Connect(CloudEndpoint endpoint, string role, CancellationToken ct, bool audio = false) =>
        Connect(endpoint, role, ct, audio ? "audio" : null);

    public static async Task<Stream> Connect(CloudEndpoint endpoint, string role, CancellationToken ct, string? traffic)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
        var proxy = ProxyTransport.EnvironmentProxy();
        if (proxy is not null) socket.Options.Proxy = new WebProxy(proxy);
        try
        {
            var uri = endpoint.Validate();
            var hello = new CloudHello(role, endpoint.HostId, endpoint.Key, traffic);
            socket.Options.SetRequestHeader("Authorization", UpgradeScheme + " " +
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(hello, Wire.Json)));
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            setup.CancelAfter(TimeSpan.FromSeconds(8));
            try { await socket.ConnectAsync(uri, setup.Token); }
            catch (WebSocketException ex) when ((int)socket.HttpStatusCode >= 400)
            { throw new RelayUpgradeException(socket.HttpStatusCode, ex); }
            var stream = new WebSocketStream(socket);
            // Older relays ignore the upgrade header and authenticate this hello.
            await Wire.Write(stream, hello, setup.Token);
            Reply ready;
            try { ready = await Wire.Read<Reply>(stream, MaxHelloSize, role == "host" ? ct : setup.Token); }
            catch (Exception ex) when (role == "viewer" && ex is EndOfStreamException or
                WebSocketException { WebSocketErrorCode: WebSocketError.ConnectionClosedPrematurely })
            { throw new RelayChannelUnavailableException(ex); }
            if (!ready.Ok) throw new IOException("Cloud endpoint refused the connection.");
            return stream;
        }
        catch { socket.Dispose(); throw; }
    }

    public static async Task Bridge(Stream left, Stream right, CancellationToken ct, Action<int>? countBytes = null,
        Func<int, CancellationToken, ValueTask>? waitForBudget = null,
        Func<int, CancellationToken, ValueTask>? waitForReverseBudget = null, Func<int>? chunkSize = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var a = Copy(left, right, waitForBudget);
        var b = Copy(right, left, waitForReverseBudget ?? waitForBudget);
        var finished = await Task.WhenAny(a, b);

        // Before cancelling stop (which aborts any pending ClientWebSocket.ReceiveAsync!),
        // complete a graceful WebSocket Close handshake on normal EOF so all buffered
        // binary frames flush cleanly to the peer (essential for Connection: close HTTP responses).
        if (!ct.IsCancellationRequested && finished.IsCompletedSuccessfully)
        {
            Task other = ReferenceEquals(finished, a) ? b : a;
            WebSocketStream? srcWs = ReferenceEquals(finished, a) ? left as WebSocketStream : right as WebSocketStream;
            WebSocketStream? dstWs = ReferenceEquals(finished, a) ? right as WebSocketStream : left as WebSocketStream;
            if (dstWs is not null) await dstWs.SendCloseOutputOnlyAsync(ct);
            try { await other.WaitAsync(TimeSpan.FromSeconds(2), ct); } catch { }
            if (srcWs is not null) await srcWs.SendCloseOutputOnlyAsync(ct);
        }

        stop.Cancel();
        try { await Task.WhenAll(a, b); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        async Task Copy(Stream source, Stream destination, Func<int, CancellationToken, ValueTask>? pace)
        {
            if (countBytes is null && pace is null)
            {
                await source.CopyToAsync(destination, 65536, stop.Token);
                return;
            }
            const int chunk = 16384;
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(chunk);
            try
            {
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, chunkSize?.Invoke() ?? chunk), stop.Token)) > 0)
                {
                    if (pace is not null) await pace(read, stop.Token);
                    await destination.WriteAsync(buffer.AsMemory(0, read), stop.Token);
                    countBytes?.Invoke(read);
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        }
    }

    private static readonly ConcurrentDictionary<string, (QuicRelayInfo? Info, long CachedAtTicks)> quicRelayInfoCache = new(StringComparer.OrdinalIgnoreCase);

    internal static void ClearQuicRelayInfoCache() => quicRelayInfoCache.Clear();

    internal static Uri QuicInfoUri(CloudEndpoint endpoint)
    {
        var uri = endpoint.Validate();
        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme == "wss" ? "https" : "http",
            Path = "/relay/quic-info",
            Query = "",
            Fragment = ""
        };
        return builder.Uri;
    }

    internal static async Task<QuicRelayInfo?> FetchQuicRelayInfoAsync(CloudEndpoint endpoint, CancellationToken ct)
    {
        if (!QuicTransport.IsSupported || ProxyTransport.EnvironmentProxy() is not null) return null;
        var infoUri = QuicInfoUri(endpoint);
        string cacheKey = infoUri.AbsoluteUri;
        long now = Environment.TickCount64;
        if (quicRelayInfoCache.TryGetValue(cacheKey, out var cached) && (now - cached.CachedAtTicks) < 300_000)
            return cached.Info;

        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            using var resp = await http.GetAsync(infoUri, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                quicRelayInfoCache[cacheKey] = (null, now);
                return null;
            }
            var info = await resp.Content.ReadFromJsonAsync<QuicRelayInfo>(Wire.Json, ct).ConfigureAwait(false);
            if (info is not { Enabled: true, Port: > 0 and <= 65535, Fingerprint.Length: 64 })
                info = null;
            quicRelayInfoCache[cacheKey] = (info, now);
            return info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            quicRelayInfoCache[cacheKey] = (null, now);
            return null;
        }
    }

    // Fast (<1ms) local check so portable/non-WireGuard viewers skip private WireGuard QUIC relays immediately
    // with zero timeout delay and go straight to Caddy TCP 443 WebSockets.
    private static bool CanReachQuicTargetLocally(string targetHost)
    {
        if (!IPAddress.TryParse(targetHost, out var targetIp)) return true;
        if (IPAddress.IsLoopback(targetIp)) return true;
        if (targetIp.AddressFamily != AddressFamily.InterNetwork) return true;
        byte[] targetBytes = targetIp.GetAddressBytes();
        // Check RFC1918 private /16 overlay (e.g. BiRD WireGuard 10.214.0.0/16): require an active local IPv4 in the same /16.
        if (targetBytes[0] == 10 || (targetBytes[0] == 172 && targetBytes[1] is >= 16 and <= 31) || (targetBytes[0] == 192 && targetBytes[1] == 168))
        {
            try
            {
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] b = ua.Address.GetAddressBytes();
                        if (b[0] == targetBytes[0] && b[1] == targetBytes[1]) return true;
                    }
                }
                return false;
            }
            catch { return true; }
        }
        return true;
    }

    internal static async Task<Stream?> TryConnectQuicViewer(CloudEndpoint endpoint, CancellationToken ct, bool audio = false)
    {
        if (!QuicTransport.IsSupported || ProxyTransport.EnvironmentProxy() is not null) return null;
        var info = await FetchQuicRelayInfoAsync(endpoint, ct).ConfigureAwait(false);
        if (info is null) return null;

        var uri = endpoint.Validate();
        string targetHost = !string.IsNullOrWhiteSpace(info.Host) ? info.Host.Trim() : uri.Host;
        if (!CanReachQuicTargetLocally(targetHost)) return null;

        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(TimeSpan.FromMilliseconds(900));
        QuicTransportStream? stream = null;
        try
        {
            stream = await QuicTransport.ConnectStreamAsync(
                targetHost, info.Port, info.Fingerprint, setup.Token, QuicTransport.RelayProtocol).ConfigureAwait(false);
            var hello = new CloudHello("viewer", endpoint.HostId, endpoint.Key, audio ? "audio" : null);
            await Wire.Write(stream, hello, setup.Token).ConfigureAwait(false);
            var ready = await Wire.Read<Reply>(stream, MaxHelloSize, setup.Token).ConfigureAwait(false);
            if (!ready.Ok)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            return stream;
        }
        catch (HostIdentityException)
        {
            quicRelayInfoCache.TryRemove(QuicInfoUri(endpoint).AbsoluteUri, out _);
            if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is QuicException or IOException or SocketException or OperationCanceledException or PlatformNotSupportedException)
        {
            if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    // Outbound-only Host QUIC punch-out to Nest QUIC Relay (over WireGuard mesh on info.Port, ephemeral local UDP port).
    // Zero inbound firewall rules required on Hosts.
    public static Task RunHostQuic(string directory, IPAddress address, int port, CancellationToken ct, Action<string>? log) =>
        RunHostQuicCore(directory, address, port, serveDirect: null, ct, log);

    internal static Task RunHostQuicDirect(string directory, Func<Stream, CancellationToken, Task> serveStream, CancellationToken ct, Action<string>? log) =>
        RunHostQuicCore(directory, IPAddress.Loopback, 0, serveDirect: serveStream, ct, log);

    private static Task RunHostQuicCore(string directory, IPAddress address, int port, Func<Stream, CancellationToken, Task>? serveDirect, CancellationToken ct, Action<string>? log)
    {
        if (!QuicTransport.IsSupported) return Task.CompletedTask;
        var endpoints = ReadHostEndpoints(directory);
        foreach (var endpoint in endpoints) endpoint.Validate();
        if (endpoints.Length == 0) return Task.CompletedTask;
        return Task.WhenAll(endpoints.Select(endpoint => RunHostQuicEndpointAsync(endpoint, address, port, serveDirect, ct, log)));
    }

    private static async Task RunHostQuicEndpointAsync(CloudEndpoint endpoint, IPAddress address, int port, Func<Stream, CancellationToken, Task>? serveDirect, CancellationToken ct, Action<string>? log)
    {
        int backoffSec = 5;
        bool loggedActive = false;
        while (!ct.IsCancellationRequested)
        {
            QuicConnection? conn = null;
            try
            {
                var info = await FetchQuicRelayInfoAsync(endpoint, ct).ConfigureAwait(false);
                if (info is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                    continue;
                }
                var uri = endpoint.Validate();
                string targetHost = !string.IsNullOrWhiteSpace(info.Host) ? info.Host.Trim() : uri.Host;
                if (!CanReachQuicTargetLocally(targetHost))
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                    continue;
                }
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                    conn = await QuicTransport.ConnectConnectionAsync(
                        targetHost, info.Port, info.Fingerprint, connectCts.Token, QuicTransport.RelayProtocol).ConfigureAwait(false);
                }
                backoffSec = 5;
                if (!loggedActive)
                {
                    loggedActive = true;
                    log?.Invoke($"QUIC relay outbound connected to {targetHost}:{info.Port} (inside WireGuard mesh; zero host firewall rules).");
                }

                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // Maintain 1 idle outbound QUIC standby stream and expand up to 10 concurrent active streams.
                await RunDynamicPoolAsync(standbyTarget: 1, maxTotal: 10, connCts.Token,
                    (onPaired, token) => RunHostQuicStreamSessionAsync(conn, endpoint, address, port, serveDirect, connCts, onPaired, token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception)
            {
                quicRelayInfoCache.TryRemove(QuicInfoUri(endpoint).AbsoluteUri, out _);
                loggedActive = false;
            }
            finally
            {
                if (conn is not null)
                {
                    try { await conn.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }

            if (ct.IsCancellationRequested) break;
            try { await Task.Delay(TimeSpan.FromSeconds(backoffSec + Random.Shared.NextDouble() * 3), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            backoffSec = Math.Min(60, backoffSec * 2);
        }
    }

    private sealed class DynamicRelayPoolState
    {
        internal int Standby, Total;
    }

    // Maintains standbyTarget idle relay slots and spawns a replacement whenever a standby slot
    // pairs with a viewer, up to maxTotal concurrent sessions. Excess workers retire cleanly after
    // their session ends so idle hosts never hold extra slots or trigger Nest 429 chatter.
    internal static async Task RunDynamicPoolAsync(
        int standbyTarget, int maxTotal, CancellationToken ct,
        Func<Action, CancellationToken, Task<int>> runOne)
    {
        standbyTarget = Math.Max(1, standbyTarget);
        maxTotal = Math.Max(standbyTarget, maxTotal);
        object gate = new();
        var state = new DynamicRelayPoolState();
        var running = new HashSet<Task>();
        var wakeup = new SemaphoreSlim(0, int.MaxValue);

        void Signal() { try { wakeup.Release(); } catch (SemaphoreFullException) { } }

        void SpawnLocked()
        {
            while (!ct.IsCancellationRequested && state.Standby < standbyTarget && state.Total < maxTotal)
            {
                state.Standby++;
                state.Total++;
                Task? workerTask = null;
                workerTask = Task.Run(async () =>
                {
                    bool isStandby = true;
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            void OnPaired()
                            {
                                lock (gate)
                                {
                                    if (!isStandby) return;
                                    isStandby = false;
                                    state.Standby--;
                                    SpawnLocked();
                                }
                            }

                            int delayMs = await runOne(OnPaired, ct).ConfigureAwait(false);
                            if (ct.IsCancellationRequested) break;

                            bool keepWorker;
                            lock (gate)
                            {
                                if (isStandby)
                                {
                                    keepWorker = state.Standby <= standbyTarget;
                                }
                                else if (state.Standby < standbyTarget)
                                {
                                    isStandby = true;
                                    state.Standby++;
                                    keepWorker = true;
                                }
                                else
                                {
                                    keepWorker = false;
                                }
                            }
                            if (!keepWorker) break;
                            if (delayMs > 0)
                            {
                                try { await Task.Delay(delayMs, ct).ConfigureAwait(false); }
                                catch (OperationCanceledException) { break; }
                            }
                        }
                    }
                    finally
                    {
                        lock (gate)
                        {
                            if (workerTask is not null && running.Remove(workerTask))
                            {
                                if (isStandby) state.Standby = Math.Max(0, state.Standby - 1);
                                state.Total = Math.Max(0, state.Total - 1);
                            }
                            if (!ct.IsCancellationRequested) SpawnLocked();
                            if (running.Count == 0) Signal();
                        }
                    }
                }, CancellationToken.None);
                running.Add(workerTask);
            }
        }

        try
        {
            lock (gate) SpawnLocked();
            using var reg = ct.Register(Signal);
            while (true)
            {
                Task[] snapshot;
                lock (gate)
                {
                    if (running.Count == 0) break;
                    if (!ct.IsCancellationRequested) SpawnLocked();
                    snapshot = running.ToArray();
                }
                if (ct.IsCancellationRequested)
                {
                    await Task.WhenAll(snapshot).ConfigureAwait(false);
                    continue;
                }
                await wakeup.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Task[] remaining;
            lock (gate) remaining = running.ToArray();
            if (remaining.Length > 0) await Task.WhenAll(remaining).ConfigureAwait(false);
        }
        finally { wakeup.Dispose(); }
    }

    private static async Task<int> RunHostQuicStreamSessionAsync(
        QuicConnection conn, CloudEndpoint endpoint, IPAddress address, int port,
        Func<Stream, CancellationToken, Task>? serveDirect,
        CancellationTokenSource connCts, Action onPaired, CancellationToken ct)
    {
        QuicTransportStream? relay = null;
        bool deferredByCapacity = false;
        bool ranSession = false;
        long startedTicks = Environment.TickCount64;
        try
        {
            var raw = await conn.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct).ConfigureAwait(false);
            relay = new QuicTransportStream(conn, raw, ownsConnection: false);
            var hello = new CloudHello("host", endpoint.HostId, endpoint.Key);
            using (var helloCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                helloCts.CancelAfter(TimeSpan.FromSeconds(5));
                await Wire.Write(relay, hello, helloCts.Token).ConfigureAwait(false);
            }
            var ready = await Wire.Read<Reply>(relay, MaxHelloSize, ct).ConfigureAwait(false);
            if (!ready.Ok)
            {
                // Nest deferred an excess standby slot (429): back off cleanly without spinning or dropping the connection.
                deferredByCapacity = true;
            }
            else
            {
                onPaired();
                if (serveDirect is not null)
                {
                    await serveDirect(relay, ct).ConfigureAwait(false);
                }
                else
                {
                    using var local = new TcpClient { NoDelay = true };
                    await local.ConnectAsync(address.Equals(IPAddress.Any) ? IPAddress.Loopback :
                        address.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : address, port, ct).ConfigureAwait(false);
                    await Bridge(relay, local.GetStream(), ct).ConfigureAwait(false);
                }
                ranSession = (Environment.TickCount64 - startedTicks) >= 2000;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 0; }
        catch (QuicException ex) when (ex.QuicError == QuicError.StreamAborted)
        {
            // Single relayed stream was reset by its peer; keep sibling streams on this QUIC connection alive.
        }
        catch (Exception ex) when (ex is QuicException or ObjectDisposedException)
        {
            // Underlying QUIC connection dropped; cancel sibling workers so outer loop reconnects cleanly.
            connCts.Cancel();
            return 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException or JsonException)
        {
            // Individual stream ended; apply backoff below so a rejected/short stream can never spin.
        }
        finally
        {
            if (relay is not null)
            {
                try { await relay.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }

        if (ct.IsCancellationRequested || ranSession) return 0;
        return deferredByCapacity
            ? (int)((20 + Random.Shared.NextDouble() * 10) * 1000)
            : (int)((2 + Random.Shared.NextDouble() * 2) * 1000);
    }

    public static Task RunHost(string directory, IPAddress address, int port, CancellationToken ct, Action<string>? log) =>
        RunHostTrafficCore(directory, address, port, serveDirect: null, traffic: null, workerCount: 2, maxConcurrent: 16, ct, log);

    internal static Task RunHostDirect(string directory, Func<Stream, CancellationToken, Task> serveStream, CancellationToken ct, Action<string>? log) =>
        RunHostTrafficCore(directory, IPAddress.Loopback, 0, serveDirect: serveStream, traffic: null, workerCount: 2, maxConcurrent: 16, ct, log);

    public static Task RunHostTraffic(string directory, IPAddress address, int port, string? traffic, int workerCount, CancellationToken ct, Action<string>? log) =>
        RunHostTrafficCore(directory, address, port, serveDirect: null, traffic, workerCount, maxConcurrent: Math.Max(workerCount, 12), ct, log);

    public static Task RunHostTraffic(string directory, IPAddress address, int port, string? traffic, int workerCount, int maxConcurrent, CancellationToken ct, Action<string>? log) =>
        RunHostTrafficCore(directory, address, port, serveDirect: null, traffic, workerCount, maxConcurrent, ct, log);

    private static Task RunHostTrafficCore(string directory, IPAddress address, int port, Func<Stream, CancellationToken, Task>? serveDirect, string? traffic, int workerCount, int maxConcurrent, CancellationToken ct, Action<string>? log)
    {
        var endpoints = ReadHostEndpoints(directory);
        foreach (var endpoint in endpoints) endpoint.Validate();
        return Task.WhenAll(endpoints.Select(endpoint => RunHostEndpointAsync(endpoint)));

        Task RunHostEndpointAsync(CloudEndpoint endpoint)
        {
            int reported = 0;
            return RunDynamicPoolAsync(workerCount, maxConcurrent, ct, async (onPaired, token) =>
            {
                try
                {
                    using var relay = await Connect(endpoint, "host", token, traffic).ConfigureAwait(false);
                    onPaired();
                    Interlocked.Exchange(ref reported, 0);
                    if (serveDirect is not null)
                    {
                        await serveDirect(relay, token).ConfigureAwait(false);
                        if (!token.IsCancellationRequested && relay is WebSocketStream ws)
                            await ws.SendCloseOutputOnlyAsync(token).ConfigureAwait(false);
                    }
                    else
                    {
                        using var local = new TcpClient { NoDelay = true };
                        await local.ConnectAsync(address.Equals(IPAddress.Any) ? IPAddress.Loopback :
                            address.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : address, port, token).ConfigureAwait(false);
                        await Bridge(relay, local.GetStream(), token).ConfigureAwait(false);
                    }
                    return 0;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return 0; }
                catch (RelayUpgradeException ex) when (ex.Status == HttpStatusCode.TooManyRequests)
                {
                    // Nest is holding idle capacity for other machines or for viewers.
                    return (int)((15 + Random.Shared.NextDouble() * 10) * 1000);
                }
                catch (Exception ex) when (ex is IOException or SocketException or WebSocketException or OperationCanceledException or JsonException)
                {
                    if (Interlocked.Exchange(ref reported, 1) == 0)
                        log?.Invoke($"Cloud endpoint unavailable ({ex.GetType().Name}); retrying.");
                    return (int)((2 + Random.Shared.NextDouble() * 2) * 1000);
                }
            });
        }
    }
}
