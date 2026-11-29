using System.Collections.Concurrent;
using System.Drawing.Printing;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace BetterRemoteDesktop;

// User-session WireGuard-bound resource server for BiRD-native File Shares (WebDAV/HTTP),
// Printers (IPP + Web Print), and Local Web Proxies. Runs under the logged-in user's own
// Windows token (zero UAC, zero LPE) and enforces WireGuard Peer IP -> Nest Username checks
// on every incoming TCP connection.
public sealed partial class WorkstationResourceServer : IDisposable
{
    private readonly object gate = new();
    private readonly object peerMissGate = new();
    private readonly Dictionary<Guid, ActiveListener> active = new();
    private readonly HttpClient proxyHttp;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HttpClient> pinnedProxyClients = new(StringComparer.OrdinalIgnoreCase);
    private volatile IPAddress? bindAddress;
    private long lastTunnelGeneration;
    private volatile Dictionary<string, string> peerIpToUser = new(StringComparer.Ordinal);
    private volatile string? localSignedInUser;
    private Func<CancellationToken, Task>? onPeerMissRefresh;
    private Task? inFlightPeerMissRefresh;
    private long lastPeerMissCompletedTicks;
    private bool disposed;

    public void SetPeerMissRefreshCallback(Func<CancellationToken, Task>? callback) => onPeerMissRefresh = callback;

    private sealed class ActiveListener(LocalWorkstationResource resource, TcpListener listener, CancellationTokenSource cts) : IDisposable
    {
        public LocalWorkstationResource Resource { get; set; } = resource;
        public TcpListener Listener { get; } = listener;
        public CancellationTokenSource Cts { get; } = cts;
        public ushort BoundPort => (ushort)((IPEndPoint)Listener.LocalEndpoint).Port;
        public void Dispose()
        {
            try { Cts.Cancel(); } catch { }
            try { Listener.Stop(); } catch { }
            Cts.Dispose();
        }
    }

    public WorkstationResourceServer()
    {
        // Validate upstream HTTPS certificates using the OS trust store and hostname matching by default.
        // Targets with self-signed or private-CA certificates must be explicitly pinned via LocalWorkstationResource.TlsCertSha256.
        proxyHttp = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    private HttpClient ResolveProxyClient(Uri baseUri, LocalWorkstationResource resource)
    {
        if (!string.Equals(baseUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return proxyHttp;
        string? pin = HostResourceProtocol.NormalizeTlsCertSha256(resource.TlsCertSha256);
        if (pin is null) return proxyHttp;
        string authority = baseUri.GetLeftPart(UriPartial.Authority);
        string cacheKey = $"{authority}|{pin}";
        return pinnedProxyClients.GetOrAdd(cacheKey, _ => new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    byte[] hash = cert.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                    string actual = Convert.ToHexString(hash);
                    return Wire.SecretEquals(actual, pin);
                }
            }
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        });
    }

    public void UpdateAuthorization(string? bindIpv4, Dictionary<string, string>? peerUsers, string? localUser = null, long tunnelGeneration = 0)
    {
        IPAddress? parsed = !string.IsNullOrWhiteSpace(bindIpv4) && IPAddress.TryParse(bindIpv4.Trim(), out var ip) ? ip : null;
        peerIpToUser = peerUsers is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(peerUsers, StringComparer.Ordinal);
        localSignedInUser = string.IsNullOrWhiteSpace(localUser) ? null : localUser.Trim();

        lock (gate)
        {
            bool genChanged = tunnelGeneration > 0 && lastTunnelGeneration > 0 && tunnelGeneration != lastTunnelGeneration;
            if (tunnelGeneration > 0) lastTunnelGeneration = tunnelGeneration;
            bool bindChanged = !Equals(bindAddress, parsed) || genChanged;
            bindAddress = parsed;
            if (bindChanged)
            {
                var current = active.Values.Select(a => a.Resource).ToArray();
                StopAllLocked();
                if (parsed is not null)
                {
                    foreach (var res in current) StartListenerLocked(res, parsed);
                }
            }
        }
    }

    public Dictionary<Guid, ushort> ApplyResources(IEnumerable<LocalWorkstationResource> resources)
    {
        var desired = resources
            .Where(r => r.Protocol != HostResourceProtocol.ProtocolSmb && r.SharedWith.Length > 0)
            .ToDictionary(r => r.Id);

        lock (gate)
        {
            foreach (var id in active.Keys.Where(id => !desired.ContainsKey(id)).ToArray())
            {
                active[id].Dispose();
                active.Remove(id);
            }

            if (bindAddress is { } ip)
            {
                foreach (var (id, res) in desired)
                {
                    if (active.TryGetValue(id, out var existing))
                    {
                        if (existing.Resource.Port == res.Port && existing.Resource.Kind == res.Kind &&
                            existing.Resource.Target == res.Target && existing.Resource.Protocol == res.Protocol)
                        {
                            existing.Resource = res;
                            continue;
                        }
                        existing.Dispose();
                        active.Remove(id);
                    }
                    StartListenerLocked(res, ip);
                }
            }

            return active.ToDictionary(kv => kv.Key, kv => kv.Value.BoundPort);
        }
    }

    private void StartListenerLocked(LocalWorkstationResource res, IPAddress ip)
    {
        try
        {
            var listener = new TcpListener(ip, res.Port);
            listener.Start(32);
            var cts = new CancellationTokenSource();
            var entry = new ActiveListener(res, listener, cts);
            active[res.Id] = entry;
            _ = Task.Run(() => AcceptLoopAsync(entry), CancellationToken.None);
        }
        catch { /* Port unavailable or interface not yet ready; will retry on next refresh. */ }
    }

    private void StopAllLocked()
    {
        foreach (var entry in active.Values) entry.Dispose();
        active.Clear();
    }

    private readonly SemaphoreSlim connectionSlots = new(64, 64);

    private async Task AcceptLoopAsync(ActiveListener entry)
    {
        var ct = entry.Cts.Token;
        int consecutiveErrors = 0;
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await entry.Listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                consecutiveErrors = 0;
                if (!connectionSlots.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                var accepted = client;
                client = null;
                _ = Task.Run(async () =>
                {
                    try { await HandleConnectionAsync(entry, accepted, ct).ConfigureAwait(false); }
                    finally { connectionSlots.Release(); }
                }, CancellationToken.None);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch
            {
                client?.Dispose();
                int delayMs = Math.Min(2000, 100 * Math.Min(20, ++consecutiveErrors));
                try { await Task.Delay(delayMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private bool IsPeerAuthorized(IPAddress remoteIp, LocalWorkstationResource resource, out string? username)
    {
        var normalized = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
        string ipText = normalized.ToString();
        if (peerIpToUser.TryGetValue(ipText, out var mappedUsers) && !string.IsNullOrWhiteSpace(mappedUsers))
        {
            foreach (var candidate in mappedUsers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (resource.SharedWith.Any(u => string.Equals(u?.Trim(), candidate, StringComparison.OrdinalIgnoreCase)))
                {
                    username = candidate;
                    return true;
                }
            }
        }
        // Same-workstation loopback over the host's own WireGuard IP (e.g. opening a resource shared to self).
        if (bindAddress is { } localBind && normalized.Equals(localBind) &&
            localSignedInUser is { Length: > 0 } localUser &&
            resource.SharedWith.Any(u => string.Equals(u?.Trim(), localUser, StringComparison.OrdinalIgnoreCase)))
        {
            username = localUser;
            return true;
        }
        username = null;
        return false;
    }

    private async Task RefreshPeersSingleFlightAsync(Func<CancellationToken, Task> refreshPeers, CancellationToken callerCt)
    {
        Task taskToAwait;
        lock (peerMissGate)
        {
            if (inFlightPeerMissRefresh is { IsCompleted: false } existing)
            {
                taskToAwait = existing;
            }
            else if (Environment.TickCount64 - lastPeerMissCompletedTicks < 1000)
            {
                return;
            }
            else
            {
                taskToAwait = RunRefreshAsync();
                inFlightPeerMissRefresh = taskToAwait;
            }
        }

        async Task RunRefreshAsync()
        {
            try
            {
                using var refreshCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await refreshPeers(refreshCts.Token).ConfigureAwait(false);
                Interlocked.Exchange(ref lastPeerMissCompletedTicks, Environment.TickCount64);
            }
            catch { }
        }

        try { await taskToAwait.WaitAsync(callerCt).ConfigureAwait(false); }
        catch { }
    }

    private async Task HandleConnectionAsync(ActiveListener entry, TcpClient client, CancellationToken stop)
    {
        using (client)
        {
            client.NoDelay = true;
            var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
            var resource = entry.Resource;
            using var stream = client.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));

            bool authorized = remoteEp is not null && IsPeerAuthorized(remoteEp.Address, resource, out _);
            if (!authorized && remoteEp is not null && onPeerMissRefresh is { } refreshPeers)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                waitCts.CancelAfter(TimeSpan.FromSeconds(4));
                await RefreshPeersSingleFlightAsync(refreshPeers, waitCts.Token).ConfigureAwait(false);
                authorized = IsPeerAuthorized(remoteEp.Address, resource, out _);
            }

            if (!authorized)
            {
                string peerDesc = remoteEp is not null
                    ? (remoteEp.Address.IsIPv4MappedToIPv6 ? remoteEp.Address.MapToIPv4() : remoteEp.Address).ToString()
                    : "unknown";
                await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes($"Access denied: WireGuard peer is not authorized for this BiRD resource (peer {peerDesc})."), timeout.Token).ConfigureAwait(false);
                try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                try
                {
                    using var drainCts = new CancellationTokenSource(100);
                    byte[] drain = new byte[1024];
                    while (await stream.ReadAsync(drain, drainCts.Token).ConfigureAwait(false) > 0) { }
                }
                catch { }
                return;
            }

            await HandleHttpStreamCoreAsync(stream, resource, bindAddress?.ToString(), timeout.Token, stop).ConfigureAwait(false);
        }
    }

    // Serves an already-authenticated stream directly in-process (e.g., from CrsResourceTunnelServer's
    // pinned SslStream) with zero loopback TCP listeners exposed on 127.0.0.1.
    internal async Task HandleDirectStreamAsync(LocalWorkstationResource resource, Stream stream, CancellationToken stop)
    {
        if (!connectionSlots.Wait(0)) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await HandleHttpStreamCoreAsync(stream, resource, advertiseHost: null, timeout.Token, stop).ConfigureAwait(false);
        }
        finally
        {
            connectionSlots.Release();
        }
    }

    private async Task HandleHttpStreamCoreAsync(
        Stream stream,
        LocalWorkstationResource resource,
        string? advertiseHost,
        CancellationToken timeoutToken,
        CancellationToken stop)
    {
        try
        {
            bool streamFilePut = resource.Kind == HostResourceProtocol.KindFileShare;
            var head = await ReadHttpHeadersAsync(stream, timeoutToken).ConfigureAwait(false);
            if (head is null) return;

            if (streamFilePut && head.Method == "PUT")
            {
                await HandleFileShareStreamingPutAsync(stream, resource, head, stop).ConfigureAwait(false);
                return;
            }

            var req = await ReadHttpBodyAsync(stream, head, timeoutToken).ConfigureAwait(false);

            switch (resource.Kind)
            {
                case HostResourceProtocol.KindFileShare:
                    await HandleFileShareAsync(stream, resource, req, timeoutToken, stop).ConfigureAwait(false);
                    break;
                case HostResourceProtocol.KindPrinter:
                    await HandlePrinterAsync(stream, resource, req, advertiseHost, timeoutToken).ConfigureAwait(false);
                    break;
                case HostResourceProtocol.KindWeb:
                    await HandleLocalWebProxyAsync(stream, resource, req, timeoutToken).ConfigureAwait(false);
                    break;
                default:
                    await WriteSimpleResponseAsync(stream, 404, "Not Found", "text/plain", [], timeoutToken).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        catch (Exception)
        {
            try
            {
                using var errTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                errTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                await WriteSimpleResponseAsync(stream, 500, "Internal Server Error", "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("Internal resource error."), errTimeout.Token).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private sealed record HttpRequestHead(
        string Method,
        string RawTarget,
        string Path,
        string Query,
        Dictionary<string, string> Headers);

    private sealed record HttpRequestData(
        string Method,
        string RawTarget,
        string Path,
        string Query,
        Dictionary<string, string> Headers,
        byte[] Body);

    private static async Task<HttpRequestHead?> ReadHttpHeadersAsync(Stream stream, CancellationToken ct)
    {
        const int maxHeaderBytes = 32 * 1024;
        using var headerBuf = new MemoryStream();
        byte[] one = new byte[1];
        int match = 0;
        while (headerBuf.Length < maxHeaderBytes)
        {
            int r = await stream.ReadAsync(one, ct).ConfigureAwait(false);
            if (r == 0) return null;
            byte b = one[0];
            headerBuf.WriteByte(b);
            match = (match, b) switch
            {
                (0, (byte)'\r') => 1,
                (1, (byte)'\n') => 2,
                (2, (byte)'\r') => 3,
                (3, (byte)'\n') => 4,
                (_, (byte)'\r') => 1,
                _ => 0
            };
            if (match == 4) break;
        }
        if (match != 4) return null;

        string headerText = Encoding.ASCII.GetString(headerBuf.GetBuffer(), 0, (int)headerBuf.Length - 4);
        string[] lines = headerText.Split("\r\n");
        if (lines.Length == 0) return null;
        string[] parts = lines[0].Split(' ');
        if (parts.Length < 2) return null;
        string method = parts[0].ToUpperInvariant();
        string rawTarget = parts[1];
        int qIdx = rawTarget.IndexOf('?');
        string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        string query = qIdx >= 0 ? rawTarget[qIdx..] : "";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string k = lines[i][..colon].Trim();
            string v = lines[i][(colon + 1)..].Trim();
            headers[k] = v;
        }
        return new HttpRequestHead(method, rawTarget, path, query, headers);
    }

    private static async Task<HttpRequestData> ReadHttpBodyAsync(Stream stream, HttpRequestHead head, CancellationToken ct)
    {
        const int maxBodyBytes = 64 * 1024 * 1024;
        bool isChunked = head.Headers.TryGetValue("Transfer-Encoding", out var te) &&
            te.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        bool hasContentLength = head.Headers.TryGetValue("Content-Length", out var clText) &&
            long.TryParse(clText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long contentLength) && contentLength > 0;

        if ((isChunked || hasContentLength) &&
            head.Headers.TryGetValue("Expect", out var expect) &&
            expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        byte[] body = [];
        if (isChunked)
        {
            body = await ReadChunkedBodyAsync(stream, maxBodyBytes, ct).ConfigureAwait(false);
        }
        else if (hasContentLength)
        {
            long cl = long.Parse(clText!, CultureInfo.InvariantCulture);
            if (cl > maxBodyBytes) throw new InvalidDataException("Request payload exceeds 64 MiB limit.");
            body = new byte[(int)cl];
            await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        }
        return new HttpRequestData(head.Method, head.RawTarget, head.Path, head.Query, head.Headers, body);
    }

    private static bool IsCrossSiteRequest(Dictionary<string, string> headers)
    {
        if (headers.TryGetValue("Sec-Fetch-Site", out var sfs) &&
            string.Equals(sfs.Trim(), "cross-site", StringComparison.OrdinalIgnoreCase))
            return true;
        if (headers.TryGetValue("Origin", out var origin) && !string.IsNullOrWhiteSpace(origin))
        {
            string trimmedOrigin = origin.Trim();
            if (string.Equals(trimmedOrigin, "null", StringComparison.OrdinalIgnoreCase)) return true;
            if (!headers.TryGetValue("Host", out var host) || string.IsNullOrWhiteSpace(host))
                return true;
            if (!Uri.TryCreate(trimmedOrigin, UriKind.Absolute, out var originUri))
                return true;
            if (!string.Equals(originUri.Authority, host.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lock (gate) StopAllLocked();
        proxyHttp.Dispose();
        foreach (var kv in pinnedProxyClients)
        {
            try { kv.Value.Dispose(); } catch { }
        }
        pinnedProxyClients.Clear();
    }
}
