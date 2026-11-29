using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record CrsSupportBridgeConfig(
    string RelayUrl,
    string HostId,
    string Fingerprint,
    string TicketKey,
    string Capability,
    string? TicketId = null,
    string? DirectHost = null,
    int DirectPort = 0);

// Local authenticated HTTP bridge (`brd.exe crs-support-bridge --connection-stdin --parent-pid <pid>`).
// Proxies CRS IT Support Tools HTTP calls over pinned TLS + `scope: "resource"` relay +
// HMAC-SHA256 `itSupport: true` capability directly to the remote `CrsSupportServer`.
internal sealed class CrsSupportBridge : IDisposable
{
    private const int MaxConcurrentBridgeRequests = 16;
    private const int MaxIdlePooledTunnels = 4;
    private static readonly TimeSpan MaxIdleTunnelAge = TimeSpan.FromMinutes(3);

    private sealed class PooledSupportTunnel(IAsyncDisposable underlying, SslStream ssl) : IAsyncDisposable
    {
        public IAsyncDisposable Underlying { get; } = underlying;
        public SslStream Ssl { get; } = ssl;
        public DateTimeOffset LastUsedUtc { get; set; } = DateTimeOffset.UtcNow;

        public ValueTask DisposeAsync()
        {
            try { Ssl.Dispose(); } catch { }
            return Underlying.DisposeAsync();
        }
    }

    private readonly record struct RemoteResponseHead(
        string StatusLine,
        byte[] LocalHeaderBytes,
        long? ContentLength,
        bool RemoteKeepAlive,
        byte[] Leftover);

    private readonly CrsSupportBridgeConfig config;
    private readonly CloudEndpoint? relayEndpoint;
    private readonly string fingerprint;
    private readonly string authToken;
    private readonly TcpListener listener;
    private readonly SemaphoreSlim concurrencyGate = new(MaxConcurrentBridgeRequests, MaxConcurrentBridgeRequests);
    private readonly ConcurrentStack<PooledSupportTunnel> idlePool = new();
    private readonly CancellationTokenSource cts = new();
    private int totalTunnelsOpened;
    private bool disposed;

    public int BoundPort { get; }
    public string AuthToken => authToken;
    public int TotalTunnelsOpened => Volatile.Read(ref totalTunnelsOpened);

    public CrsSupportBridge(CrsSupportBridgeConfig config)
    {
        this.config = config;
        fingerprint = config.Fingerprint.Trim().ToUpperInvariant();
        if (config.DirectPort <= 0)
        {
            relayEndpoint = new CloudEndpoint("CRS", config.RelayUrl, config.HostId, config.TicketKey);
            relayEndpoint.Validate();
        }
        authToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(32);
        BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public static async Task<int> RunCliAsync(Options options)
    {
        CrsSupportBridgeConfig config;
        try
        {
            config = ReadConfigFromStdin();
        }
        catch (Exception ex)
        {
            EmitLine(new { ok = false, error = ex.Message });
            return 1;
        }

        using var bridge = new CrsSupportBridge(config);
        using var stop = new CancellationTokenSource();
        try { Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); }; }
        catch (IOException) { }

        // Start parent watcher BEFORE probing remote so we never miss a fast parent exit or PID reuse.
        Task? parentWatch = null;
        if (options.Has("parent-pid"))
        {
            int parentPid = options.RequiredInt("parent-pid");
            parentWatch = WatchParentAsync(parentPid, stop);
            if (stop.IsCancellationRequested)
                return 0;
        }

        // Verify pinned-TLS + capability handshake with the remote host before reporting ready.
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            probeCts.CancelAfter(TimeSpan.FromSeconds(15));
            await bridge.ProbeRemoteAsync(probeCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (stop.IsCancellationRequested) return 0;
            EmitLine(new { ok = false, error = "Could not connect to remote support host: " + ex.Message });
            return 1;
        }

        if (stop.IsCancellationRequested)
            return 0;

        EmitLine(new { ok = true, port = bridge.BoundPort, authToken = bridge.AuthToken });

        try
        {
            await bridge.RunAsync(stop.Token).ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();
            if (parentWatch is not null)
            {
                try { await parentWatch.ConfigureAwait(false); } catch { }
            }
        }
        return 0;
    }

    private static CrsSupportBridgeConfig ReadConfigFromStdin()
    {
        using var stdin = Console.OpenStandardInput();
        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int total = 0;
        while (total <= CrsBridge.MaxStdinConnectionBytes)
        {
            int r = stdin.Read(buf, 0, Math.Min(buf.Length, CrsBridge.MaxStdinConnectionBytes + 1 - total));
            if (r <= 0) break;
            int nl = Array.IndexOf(buf, (byte)'\n', 0, r);
            if (nl >= 0)
            {
                ms.Write(buf, 0, nl);
                break;
            }
            total += r;
            if (total > CrsBridge.MaxStdinConnectionBytes)
                throw new InvalidDataException("Support bridge stdin JSON exceeded limit.");
            ms.Write(buf, 0, r);
        }
        string json = Encoding.UTF8.GetString(ms.ToArray()).TrimStart('\uFEFF').Trim();
        if (json.Length == 0)
            throw new ArgumentException("Expected support bridge JSON on stdin.");
        var cfg = JsonSerializer.Deserialize<CrsSupportBridgeConfig>(json, Wire.Json)
            ?? throw new ArgumentException("Invalid support bridge JSON.");
        if (string.IsNullOrWhiteSpace(cfg.Fingerprint) || string.IsNullOrWhiteSpace(cfg.Capability))
            throw new ArgumentException("Support bridge JSON must include fingerprint and capability.");
        if (cfg.DirectPort <= 0 && (string.IsNullOrWhiteSpace(cfg.RelayUrl) || string.IsNullOrWhiteSpace(cfg.HostId) || string.IsNullOrWhiteSpace(cfg.TicketKey)))
            throw new ArgumentException("Support bridge JSON must include relayUrl, hostId, and ticketKey.");
        return cfg;
    }

    private static void EmitLine(object payload)
    {
        Console.WriteLine(JsonSerializer.Serialize(payload, Wire.Json));
        Console.Out.Flush();
    }

    public async Task ProbeRemoteAsync(CancellationToken ct)
    {
        var tunnel = await OpenPooledTunnelAsync(ct).ConfigureAwait(false);
        bool keepInPool = false;
        try
        {
            byte[] req = Encoding.ASCII.GetBytes("GET /api/support/ping HTTP/1.1\r\nHost: support.local\r\nConnection: keep-alive\r\n\r\n");
            await tunnel.Ssl.WriteAsync(req, ct).ConfigureAwait(false);
            await tunnel.Ssl.FlushAsync(ct).ConfigureAwait(false);

            var resp = await ReadHttpResponseHeadAsync(tunnel.Ssl, ct).ConfigureAwait(false);
            if (!resp.StatusLine.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
                throw new IOException("Remote support server rejected ping probe.");

            if (resp.ContentLength.HasValue)
            {
                long remaining = resp.ContentLength.Value - resp.Leftover.Length;
                byte[] drain = new byte[4096];
                while (remaining > 0)
                {
                    int r = await tunnel.Ssl.ReadAsync(drain.AsMemory(0, (int)Math.Min(drain.Length, remaining)), ct).ConfigureAwait(false);
                    if (r <= 0) throw new EndOfStreamException("Ping probe response truncated.");
                    remaining -= r;
                }
                keepInPool = resp.RemoteKeepAlive;
            }
        }
        finally
        {
            if (keepInPool)
                await ReturnIdleTunnelAsync(tunnel).ConfigureAwait(false);
            else
                await tunnel.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<PooledSupportTunnel?> TryPopIdleTunnelAsync()
    {
        while (idlePool.TryPop(out var candidate))
        {
            if (DateTimeOffset.UtcNow - candidate.LastUsedUtc <= MaxIdleTunnelAge)
                return candidate;
            try { await candidate.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        return null;
    }

    private async Task ReturnIdleTunnelAsync(PooledSupportTunnel tunnel)
    {
        if (disposed || cts.IsCancellationRequested || idlePool.Count >= MaxIdlePooledTunnels)
        {
            try { await tunnel.DisposeAsync().ConfigureAwait(false); } catch { }
            return;
        }
        tunnel.LastUsedUtc = DateTimeOffset.UtcNow;
        idlePool.Push(tunnel);
    }

    private async Task<PooledSupportTunnel> OpenPooledTunnelAsync(CancellationToken ct)
    {
        var (underlying, ssl) = await OpenRemoteSupportStreamAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref totalTunnelsOpened);
        return new PooledSupportTunnel(underlying, ssl);
    }

    private static async Task<RemoteResponseHead> ReadHttpResponseHeadAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int headerEnd = -1;
        while (ms.Length < CrsSupportServer.MaxHeaderBytes)
        {
            int prevLen = (int)ms.Length;
            int r = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, CrsSupportServer.MaxHeaderBytes - prevLen)), ct).ConfigureAwait(false);
            if (r <= 0) throw new EndOfStreamException("Remote support tunnel closed before HTTP response headers.");
            ms.Write(buf, 0, r);
            headerEnd = CrsSupportServer.FindHeaderTerminator(ms.GetBuffer(), (int)ms.Length, Math.Max(0, prevLen - 3));
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0)
            throw new InvalidDataException("Remote support HTTP response headers too large.");

        byte[] all = ms.ToArray();
        string headText = Encoding.ASCII.GetString(all, 0, headerEnd);
        int bodyStart = headerEnd + 4;
        byte[] leftover = bodyStart < all.Length ? all[bodyStart..] : [];

        string[] lines = headText.Split("\r\n");
        if (lines.Length == 0 || !lines[0].StartsWith("HTTP/1.", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid HTTP response status line from support host.");

        long? contentLength = null;
        bool remoteKeepAlive = false;
        var localSb = new StringBuilder();
        localSb.Append(lines[0]).Append("\r\n");
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();
            if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Contains("keep-alive", StringComparison.OrdinalIgnoreCase))
                    remoteKeepAlive = true;
                continue;
            }
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(value, out long parsedCl) && parsedCl >= 0)
            {
                contentLength = parsedCl;
            }
            localSb.Append(name).Append(": ").Append(value).Append("\r\n");
        }
        localSb.Append("Connection: close\r\n\r\n");
        return new RemoteResponseHead(
            lines[0],
            Encoding.ASCII.GetBytes(localSb.ToString()),
            contentLength,
            remoteKeepAlive && contentLength.HasValue,
            leftover);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token);
        using var stopReg = linked.Token.Register(() => { try { listener.Stop(); } catch { } });
        var active = new List<Task>();
        try
        {
            while (!linked.Token.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(linked.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) when (linked.Token.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) when (linked.Token.IsCancellationRequested) { break; }

                client.NoDelay = true;
                active.RemoveAll(t => t.IsCompleted);
                active.Add(HandleLocalHttpAsync(client, linked.Token));
            }
        }
        finally
        {
            try { listener.Stop(); } catch { }
            try { await Task.WhenAll(active).ConfigureAwait(false); } catch { }
        }
    }

    private async Task HandleLocalHttpAsync(TcpClient localClient, CancellationToken ct)
    {
        using (localClient)
        {
            var localStream = localClient.GetStream();
            if (!await concurrencyGate.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            {
                try { await CrsSupportServer.WriteJsonAsync(localStream, 503, new { ok = false, error = "Bridge busy." }, ct).ConfigureAwait(false); }
                catch { }
                return;
            }

            bool responseStarted = false;
            try
            {
                using var headCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headCts.CancelAfter(TimeSpan.FromSeconds(15));
                var headResult = await CrsSupportServer.ReadHttpRequestHeadAsync(localStream, headCts.Token).ConfigureAwait(false);
                if (!headResult.Ok)
                {
                    if (headResult.ErrorStatus > 0)
                    {
                        responseStarted = true;
                        await CrsSupportServer.WriteJsonAsync(localStream, headResult.ErrorStatus, new { ok = false, error = headResult.Error ?? "Bad request." }, ct).ConfigureAwait(false);
                    }
                    return;
                }

                string method = headResult.Method!;
                string rawTarget = headResult.RawTarget!;
                var headers = headResult.Headers!;
                byte[] leftover = headResult.Leftover!;

                // Enforce constant-time Bearer auth on every local bridge call.
                if (!headers.TryGetValue("Authorization", out var authHdr) ||
                    !authHdr.StartsWith("Bearer ", StringComparison.Ordinal) ||
                    !Wire.SecretEquals(authHdr["Bearer ".Length..].Trim(), authToken))
                {
                    responseStarted = true;
                    await CrsSupportServer.WriteJsonAsync(localStream, 401, new { ok = false, error = "Unauthorized bridge request." }, ct).ConfigureAwait(false);
                    return;
                }

                // Reject unexpected cross-origin browser requests and Transfer-Encoding framing ambiguities BEFORE opening upstream.
                if (headers.ContainsKey("Origin"))
                {
                    responseStarted = true;
                    await CrsSupportServer.WriteJsonAsync(localStream, 403, new { ok = false, error = "Cross-origin requests are not allowed." }, ct).ConfigureAwait(false);
                    return;
                }
                if (headers.ContainsKey("Transfer-Encoding"))
                {
                    int code = headers.ContainsKey("Content-Length") ? 400 : 411;
                    responseStarted = true;
                    await CrsSupportServer.WriteJsonAsync(localStream, code, new { ok = false, error = "Transfer-Encoding is not supported; send explicit Content-Length." }, ct).ConfigureAwait(false);
                    return;
                }

                long contentLength = 0;
                if (headers.TryGetValue("Content-Length", out var clStr))
                {
                    if (!long.TryParse(clStr, out long cl) || cl < 0)
                    {
                        responseStarted = true;
                        await CrsSupportServer.WriteJsonAsync(localStream, 400, new { ok = false, error = "Invalid Content-Length." }, ct).ConfigureAwait(false);
                        return;
                    }
                    if (cl > CrsSupportServer.MaxFileTransferBytes)
                    {
                        responseStarted = true;
                        await CrsSupportServer.WriteJsonAsync(localStream, 413, new { ok = false, error = "Payload exceeds 256 MiB limit." }, ct).ConfigureAwait(false);
                        return;
                    }
                    contentLength = cl;
                }

                // Local bridge shutdown endpoint.
                if (method == "POST" && (rawTarget == "/__bridge/shutdown" || rawTarget.StartsWith("/__bridge/shutdown?", StringComparison.Ordinal)))
                {
                    responseStarted = true;
                    await CrsSupportServer.WriteJsonAsync(localStream, 200, new { ok = true, shuttingDown = true }, ct).ConfigureAwait(false);
                    try { cts.Cancel(); } catch (ObjectDisposedException) { }
                    return;
                }

                // Buffer small request bodies (all JSON control/file API calls) so we can transparently
                // retry once on a fresh tunnel if a pooled idle keep-alive socket was closed by the relay.
                byte[]? bufferedBody = null;
                if (contentLength > 0 && contentLength <= CrsSupportServer.MaxJsonBodyBytes)
                {
                    int len = (int)contentLength;
                    bufferedBody = new byte[len];
                    int copied = Math.Min(leftover.Length, len);
                    if (copied > 0) Buffer.BlockCopy(leftover, 0, bufferedBody, 0, copied);
                    while (copied < len)
                    {
                        using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        chunkCts.CancelAfter(TimeSpan.FromSeconds(30));
                        int r = await localStream.ReadAsync(bufferedBody.AsMemory(copied, len - copied), chunkCts.Token).ConfigureAwait(false);
                        if (r <= 0) return;
                        copied += r;
                    }
                }

                var reqHeadSb = new StringBuilder();
                reqHeadSb.Append(method).Append(' ').Append(rawTarget).Append(" HTTP/1.1\r\n");
                foreach (var (k, v) in headers)
                {
                    if (k.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                        continue;
                    reqHeadSb.Append(k).Append(": ").Append(v).Append("\r\n");
                }
                reqHeadSb.Append("Connection: keep-alive\r\n\r\n");
                byte[] reqHeadBytes = Encoding.ASCII.GetBytes(reqHeadSb.ToString());

                bool canRetryOnStale = contentLength == 0 || bufferedBody is not null;
                PooledSupportTunnel? tunnel = null;
                bool keepInPool = false;
                try
                {
                    RemoteResponseHead respHead;
                    bool triedFresh = false;
                    while (true)
                    {
                        bool reused = false;
                        if (!triedFresh)
                        {
                            tunnel = await TryPopIdleTunnelAsync().ConfigureAwait(false);
                            reused = tunnel is not null;
                        }
                        if (tunnel is null)
                        {
                            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            openCts.CancelAfter(TimeSpan.FromSeconds(15));
                            tunnel = await OpenPooledTunnelAsync(openCts.Token).ConfigureAwait(false);
                            triedFresh = true;
                        }

                        try
                        {
                            using (var headSendCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                            {
                                headSendCts.CancelAfter(TimeSpan.FromSeconds(30));
                                await tunnel.Ssl.WriteAsync(reqHeadBytes, headSendCts.Token).ConfigureAwait(false);
                                if (bufferedBody is not null)
                                    await tunnel.Ssl.WriteAsync(bufferedBody, headSendCts.Token).ConfigureAwait(false);
                            }

                            if (contentLength > 0 && bufferedBody is null)
                            {
                                long sent = 0;
                                int fromLeftover = (int)Math.Min(leftover.Length, contentLength);
                                if (fromLeftover > 0)
                                {
                                    using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    chunkCts.CancelAfter(TimeSpan.FromSeconds(60));
                                    await tunnel.Ssl.WriteAsync(leftover.AsMemory(0, fromLeftover), chunkCts.Token).ConfigureAwait(false);
                                    sent += fromLeftover;
                                }
                                byte[] buf = new byte[65536];
                                while (sent < contentLength)
                                {
                                    using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    chunkCts.CancelAfter(TimeSpan.FromSeconds(60));
                                    int want = (int)Math.Min(buf.Length, contentLength - sent);
                                    int r = await localStream.ReadAsync(buf.AsMemory(0, want), chunkCts.Token).ConfigureAwait(false);
                                    if (r <= 0)
                                    {
                                        // Local client disconnected mid-upload; abort upstream tunnel immediately so remote cleans up.
                                        return;
                                    }
                                    await tunnel.Ssl.WriteAsync(buf.AsMemory(0, r), chunkCts.Token).ConfigureAwait(false);
                                    sent += r;
                                }
                            }

                            using (var flushCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                            {
                                flushCts.CancelAfter(TimeSpan.FromSeconds(30));
                                await tunnel.Ssl.FlushAsync(flushCts.Token).ConfigureAwait(false);
                            }

                            using var respHeadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            respHeadCts.CancelAfter(TimeSpan.FromSeconds(60));
                            respHead = await ReadHttpResponseHeadAsync(tunnel.Ssl, respHeadCts.Token).ConfigureAwait(false);
                            break;
                        }
                        catch when (reused && canRetryOnStale && !ct.IsCancellationRequested)
                        {
                            try { await tunnel.DisposeAsync().ConfigureAwait(false); } catch { }
                            tunnel = null;
                            triedFresh = true;
                        }
                    }

                    // Buffer small responses (<= 1 MiB — covers all JSON telemetry/process/service/event/list calls)
                    // before writing local HTTP headers so a mid-body disconnect on an older host never emits a
                    // truncated HTTP 200 OK; large file downloads (> 1 MiB) still stream directly up to 256 MiB.
                    const long SmallResponseBufferLimit = 1024 * 1024;
                    if (respHead.ContentLength.HasValue && respHead.ContentLength.Value <= SmallResponseBufferLimit)
                    {
                        int totalBody = (int)respHead.ContentLength.Value;
                        byte[] bodyBytes = new byte[totalBody];
                        int filled = 0;
                        if (respHead.Leftover.Length > 0 && totalBody > 0)
                        {
                            int take = Math.Min(respHead.Leftover.Length, totalBody);
                            Buffer.BlockCopy(respHead.Leftover, 0, bodyBytes, 0, take);
                            filled = take;
                        }
                        while (filled < totalBody)
                        {
                            using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            chunkCts.CancelAfter(TimeSpan.FromSeconds(60));
                            int r = await tunnel.Ssl.ReadAsync(bodyBytes.AsMemory(filled, totalBody - filled), chunkCts.Token).ConfigureAwait(false);
                            if (r <= 0) throw new EndOfStreamException("Remote support response body truncated.");
                            filled += r;
                        }
                        keepInPool = respHead.RemoteKeepAlive;

                        responseStarted = true;
                        using (var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            writeCts.CancelAfter(TimeSpan.FromSeconds(30));
                            await localStream.WriteAsync(respHead.LocalHeaderBytes, writeCts.Token).ConfigureAwait(false);
                            if (totalBody > 0)
                                await localStream.WriteAsync(bodyBytes, writeCts.Token).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        // Stream large responses (> 1 MiB) or legacy non-Content-Length responses directly.
                        responseStarted = true;
                        using (var headWriteCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            headWriteCts.CancelAfter(TimeSpan.FromSeconds(30));
                            await localStream.WriteAsync(respHead.LocalHeaderBytes, headWriteCts.Token).ConfigureAwait(false);
                        }

                        if (respHead.ContentLength.HasValue)
                        {
                            long remaining = respHead.ContentLength.Value;
                            if (respHead.Leftover.Length > 0 && remaining > 0)
                            {
                                int take = (int)Math.Min(respHead.Leftover.Length, remaining);
                                using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                chunkCts.CancelAfter(TimeSpan.FromSeconds(60));
                                await localStream.WriteAsync(respHead.Leftover.AsMemory(0, take), chunkCts.Token).ConfigureAwait(false);
                                remaining -= take;
                            }
                            byte[] respBuf = new byte[65536];
                            while (remaining > 0)
                            {
                                using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                chunkCts.CancelAfter(TimeSpan.FromSeconds(60));
                                int want = (int)Math.Min(respBuf.Length, remaining);
                                int r = await tunnel.Ssl.ReadAsync(respBuf.AsMemory(0, want), chunkCts.Token).ConfigureAwait(false);
                                if (r <= 0) throw new EndOfStreamException("Remote support response body truncated.");
                                await localStream.WriteAsync(respBuf.AsMemory(0, r), chunkCts.Token).ConfigureAwait(false);
                                remaining -= r;
                            }
                            keepInPool = respHead.RemoteKeepAlive;
                        }
                        else
                        {
                            if (respHead.Leftover.Length > 0)
                            {
                                using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                chunkCts.CancelAfter(TimeSpan.FromSeconds(60));
                                await localStream.WriteAsync(respHead.Leftover, chunkCts.Token).ConfigureAwait(false);
                            }
                            byte[] respBuf = new byte[65536];
                            while (true)
                            {
                                using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                chunkCts.CancelAfter(TimeSpan.FromSeconds(60));
                                int r = await tunnel.Ssl.ReadAsync(respBuf, chunkCts.Token).ConfigureAwait(false);
                                if (r <= 0) break;
                                await localStream.WriteAsync(respBuf.AsMemory(0, r), chunkCts.Token).ConfigureAwait(false);
                            }
                        }
                    }

                    using var endFlushCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    endFlushCts.CancelAfter(TimeSpan.FromSeconds(30));
                    await localStream.FlushAsync(endFlushCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (tunnel is not null)
                    {
                        if (keepInPool)
                            await ReturnIdleTunnelAsync(tunnel).ConfigureAwait(false);
                        else
                            await tunnel.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !responseStarted)
            {
                try { await CrsSupportServer.WriteJsonAsync(localStream, 502, new { ok = false, error = "Bridge tunnel error: " + ex.Message }, CancellationToken.None).ConfigureAwait(false); }
                catch { }
            }
            finally
            {
                concurrencyGate.Release();
            }
        }
    }

    private async Task<(IAsyncDisposable Underlying, SslStream Ssl)> OpenRemoteSupportStreamAsync(CancellationToken ct)
    {
        Stream rawStream;
        IAsyncDisposable underlying;
        if (config.DirectPort > 0)
        {
            var tcp = new TcpClient { NoDelay = true };
            try
            {
                await tcp.ConnectAsync(config.DirectHost ?? "127.0.0.1", config.DirectPort, ct).ConfigureAwait(false);
            }
            catch
            {
                tcp.Dispose();
                throw;
            }
            rawStream = tcp.GetStream();
            underlying = new SyncDisposableAdapter(tcp);
        }
        else
        {
            var relayStream = await CloudTransport.Connect(relayEndpoint!, "viewer", ct, "resource").ConfigureAwait(false);
            rawStream = relayStream;
            underlying = relayStream;
        }

        var ssl = new SslStream(rawStream, leaveInnerStreamOpen: false, (_, cert, _, _) =>
            cert is not null && Wire.SecretEquals(cert.GetCertHashString(HashAlgorithmName.SHA256), fingerprint));
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "BetterRemoteDesktop",
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, ct).ConfigureAwait(false);

            await Wire.Write(ssl, new CrsResourceHello(config.Capability), ct).ConfigureAwait(false);
            var reply = await Wire.Read<Reply>(ssl, 4096, ct).ConfigureAwait(false);
            if (!reply.Ok)
                throw new UnauthorizedAccessException(reply.Error ?? "Remote host rejected support capability.");
            return (underlying, ssl);
        }
        catch
        {
            ssl.Dispose();
            await underlying.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task WatchParentAsync(int parentPid, CancellationTokenSource stop)
    {
        try
        {
            DateTime myStart = DateTime.MaxValue;
            try { using var self = Process.GetCurrentProcess(); myStart = self.StartTime; } catch { }
            using var parent = Process.GetProcessById(parentPid);
            try
            {
                if (parent.StartTime > myStart.AddSeconds(2))
                {
                    // PID was already reused by an unrelated newer process; exit immediately.
                    return;
                }
            }
            catch { }
            await parent.WaitForExitAsync(stop.Token).ConfigureAwait(false);
        }
        catch { }
        finally { try { stop.Cancel(); } catch { } }
    }

    private sealed class SyncDisposableAdapter(IDisposable inner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { inner.Dispose(); return ValueTask.CompletedTask; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { cts.Cancel(); } catch { }
        try { listener.Stop(); } catch { }
        while (idlePool.TryPop(out var pooled))
        {
            try { pooled.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        }
        cts.Dispose();
        concurrencyGate.Dispose();
    }

    public static async Task RunSelfTestAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bird-crs-support-test-" + Guid.NewGuid().ToString("N"));
        string stateDir = Path.Combine(tempDir, "state");
        string filesDir = Path.Combine(tempDir, "sandbox-files");
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(filesDir);
        try
        {
            string hostId = Guid.NewGuid().ToString("N");
            string hostKey = new string('c', 64);
            var enrolled = CrsBridge.Enroll(Options.Parse([
                "--state", stateDir,
                "--relay", "ws://127.0.0.1:47991/relay",
                "--host-id", hostId,
                "--host-key", hostKey,
                "--name", "CRS"
            ]));

            long exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();

            // 1. Capability isolation & secret path protection checks
            var badNonSupport = new CrsResourceCapability(1, hostId, CrsSupportServer.SupportResourceId, "it@city.gov", false, true, "t1", exp, ItSupport: false);
            if (CrsResourceCapabilitySigner.TryVerify(CrsResourceCapabilitySigner.Sign(badNonSupport, enrolled.ResourceToken), enrolled.ResourceToken, hostId, out _, out _))
                throw new Exception("itSupport=false was allowed on __crs_it_support__!");
            var badSupportGuid = new CrsResourceCapability(1, hostId, Guid.NewGuid().ToString("D"), "it@city.gov", false, true, "t2", exp, ItSupport: true);
            if (CrsResourceCapabilitySigner.TryVerify(CrsResourceCapabilitySigner.Sign(badSupportGuid, enrolled.ResourceToken), enrolled.ResourceToken, hostId, out _, out _))
                throw new Exception("itSupport=true was allowed on a non-support resource GUID!");

            string crsSecretFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRS.ITMessenger", "BiRD", "crs-resource.json");
            if (!CrsSupportServer.IsSecretStatePath(crsSecretFile))
                throw new Exception("IsSecretStatePath failed to protect crs-resource.json!");
            foreach (string secretSample in new[]
            {
                Path.Combine(filesDir, "nest.bin"),
                Path.Combine(filesDir, "smb-bridge.bin"),
                Path.Combine(filesDir, "quic-relay.pfx"),
                Path.Combine(filesDir, "quic-relay.pwd"),
                Path.Combine(filesDir, "update-signing.bin"),
                Path.Combine(filesDir, "backup-settings.bin"),
                Path.Combine(filesDir, "cloud-viewers.json"),
                Path.Combine(filesDir, "wireguard.key"),
                Path.Combine(filesDir, "wireguard.json"),
                Path.Combine(filesDir, "archive.birdbackup"),
                Path.Combine(filesDir, "cert.pfx"),
                @"C:\Users\OtherUser\AppData\Local\BetterRemoteDesktop\host.json",
                @"C:\Users\OtherUser\AppData\Local\CRS.ITMessenger\BiRD\crs-resource.json"
            })
            {
                if (!CrsSupportServer.IsSecretStatePath(secretSample))
                    throw new Exception($"IsSecretStatePath failed to protect '{secretSample}'!");
            }
            if (!CrsSupportServer.IsProtectedWritePath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), blockAncestors: true))
                throw new Exception("IsProtectedWritePath failed to block LocalAppData ancestor deletion!");

            var goodSupportCap = new CrsResourceCapability(1, hostId, CrsSupportServer.SupportResourceId, "it@city.gov", false, true, "t3", exp, ItSupport: true);
            string signedCap = CrsResourceCapabilitySigner.Sign(goodSupportCap, enrolled.ResourceToken);

            // 2. Start CrsResourceTunnelServer locally (no relay needed for direct loopback TLS test)
            using var serverCts = new CancellationTokenSource();
            using var tunnelServer = new CrsResourceTunnelServer(stateDir, enrolled.ResourceToken, catalogPath: Path.Combine(tempDir, "empty.json"), expectedHostId: hostId);
            var startedPort = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var serverTask = tunnelServer.RunAsync(serverCts.Token, msg =>
            {
                const string marker = "CRS resource tunnel listening on 127.0.0.1:";
                int idx = msg.IndexOf(marker, StringComparison.Ordinal);
                if (idx >= 0 && int.TryParse(msg[(idx + marker.Length)..].Trim(), out int p))
                    startedPort.TrySetResult(p);
            }, connectRelay: false);
            int serverPort = await startedPort.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // 3. Start CrsSupportBridge pointing to tunnelServer over direct loopback pinned TLS
            var cfg = new CrsSupportBridgeConfig("", hostId, enrolled.Fingerprint, "", signedCap, "t3", "127.0.0.1", serverPort);
            using var bridge = new CrsSupportBridge(cfg);
            await bridge.ProbeRemoteAsync(CancellationToken.None);
            using var bridgeCts = new CancellationTokenSource();
            var bridgeTask = bridge.RunAsync(bridgeCts.Token);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{bridge.BoundPort}/"), Timeout = TimeSpan.FromSeconds(15) };

            // 4. Missing Bearer token must return 401
            using (var unauth = await http.GetAsync("/api/support/info"))
            {
                if (unauth.StatusCode != HttpStatusCode.Unauthorized)
                    throw new Exception($"Expected 401 without Bearer token, got {(int)unauth.StatusCode}");
            }
            Console.WriteLine("PASS: Bridge rejects unauthenticated requests with 401");

            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bridge.AuthToken);

            // 5. Machine info, processes, kill guard, services, events, system-details
            var infoJson = JsonDocument.Parse(await http.GetStringAsync("/api/support/info"));
            if (!infoJson.RootElement.GetProperty("ok").GetBoolean() ||
                infoJson.RootElement.GetProperty("machineName").GetString() != Environment.MachineName)
                throw new Exception("GET /api/support/info failed.");
            Console.WriteLine("PASS: GET /api/support/info returned machine telemetry");

            var procJson = JsonDocument.Parse(await http.GetStringAsync("/api/support/processes"));
            if (procJson.RootElement.GetProperty("processes").GetArrayLength() == 0)
                throw new Exception("GET /api/support/processes returned empty.");
            using (var killSelf = await http.PostAsync("/api/support/processes/kill", new StringContent($"{{\"pid\":{Environment.ProcessId}}}", Encoding.UTF8, "application/json")))
            {
                if (killSelf.StatusCode != HttpStatusCode.Forbidden)
                    throw new Exception($"Expected 403 killing self, got {(int)killSelf.StatusCode}");
            }
            Console.WriteLine("PASS: GET /api/support/processes & protected-PID 403 guard");

            var svcJson = JsonDocument.Parse(await http.GetStringAsync("/api/support/services"));
            if (svcJson.RootElement.GetProperty("services").GetArrayLength() == 0)
                throw new Exception("GET /api/support/services returned empty.");
            var evJson = JsonDocument.Parse(await http.GetStringAsync("/api/support/events?log=Application&level=All&limit=5"));
            if (!evJson.RootElement.GetProperty("ok").GetBoolean())
                throw new Exception("GET /api/support/events failed.");
            var sysJson = JsonDocument.Parse(await http.GetStringAsync("/api/support/system-details"));
            if (!sysJson.RootElement.GetProperty("ok").GetBoolean())
                throw new Exception("GET /api/support/system-details failed.");
            Console.WriteLine("PASS: Services, Event Viewer, and System Details endpoints");

            // 6. Secret download & ADS guards + File Explorer full lifecycle
            using (var dlSecret = await http.GetAsync($"/api/support/files/download?path={Uri.EscapeDataString(crsSecretFile)}"))
            {
                if (dlSecret.StatusCode != HttpStatusCode.Forbidden)
                    throw new Exception($"Expected 403 downloading BiRD secret file, got {(int)dlSecret.StatusCode}");
            }
            string fakeNestBin = Path.Combine(filesDir, "nest.bin");
            string fakeBackup = Path.Combine(filesDir, "export.birdbackup");
            File.WriteAllText(fakeNestBin, "secret-token");
            File.WriteAllText(fakeBackup, "secret-backup");
            using (var dlNest = await http.GetAsync($"/api/support/files/download?path={Uri.EscapeDataString(fakeNestBin)}"))
            using (var dlBak = await http.GetAsync($"/api/support/files/download?path={Uri.EscapeDataString(fakeBackup)}"))
            {
                if (dlNest.StatusCode != HttpStatusCode.Forbidden || dlBak.StatusCode != HttpStatusCode.Forbidden)
                    throw new Exception($"Expected 403 downloading nest.bin/.birdbackup, got {(int)dlNest.StatusCode}/{(int)dlBak.StatusCode}");
            }
            using (var adsReq = await http.GetAsync($"/api/support/files/download?path={Uri.EscapeDataString(@"C:\Windows:ads")}"))
            {
                if (adsReq.StatusCode != HttpStatusCode.BadRequest)
                    throw new Exception($"Expected 400 on NTFS ADS path, got {(int)adsReq.StatusCode}");
            }

            var drivesJson = JsonDocument.Parse(await http.GetStringAsync("/api/support/files/drives"));
            if (drivesJson.RootElement.GetProperty("drives").GetArrayLength() == 0)
                throw new Exception("GET /api/support/files/drives returned empty.");

            string subDir = Path.Combine(filesDir, "sub1");
            using (var mkResp = await http.PostAsync("/api/support/files/mkdir", new StringContent(JsonSerializer.Serialize(new { path = subDir }), Encoding.UTF8, "application/json")))
            {
                if (!mkResp.IsSuccessStatusCode) throw new Exception("mkdir failed.");
            }
            byte[] samplePayload = Encoding.UTF8.GetBytes("CRS-SUPPORT-TOOLS-E2E-PAYLOAD-12345");
            using (var upResp = await http.PostAsync($"/api/support/files/upload?dir={Uri.EscapeDataString(subDir)}&name=hello.txt&overwrite=true", new ByteArrayContent(samplePayload)))
            {
                if (!upResp.IsSuccessStatusCode) throw new Exception("upload failed: " + await upResp.Content.ReadAsStringAsync());
            }
            byte[] downloaded = await http.GetByteArrayAsync($"/api/support/files/download?path={Uri.EscapeDataString(Path.Combine(subDir, "hello.txt"))}");
            if (!downloaded.AsSpan().SequenceEqual(samplePayload))
                throw new Exception("Downloaded bytes did not match uploaded payload.");

            using (var renResp = await http.PostAsync("/api/support/files/rename", new StringContent(JsonSerializer.Serialize(new { path = Path.Combine(subDir, "hello.txt"), newName = "renamed.txt" }), Encoding.UTF8, "application/json")))
            {
                if (!renResp.IsSuccessStatusCode) throw new Exception("rename failed.");
            }
            var listJson = JsonDocument.Parse(await http.GetStringAsync($"/api/support/files/list?path={Uri.EscapeDataString(subDir)}"));
            if (!listJson.RootElement.GetProperty("entries").EnumerateArray().Any(e => e.GetProperty("name").GetString() == "renamed.txt"))
                throw new Exception("Renamed file missing from list.");

            using (var delWin = await http.PostAsync("/api/support/files/delete", new StringContent(JsonSerializer.Serialize(new { path = @"C:\Windows" }), Encoding.UTF8, "application/json")))
            {
                if (delWin.StatusCode != HttpStatusCode.Forbidden) throw new Exception("Expected 403 deleting C:\\Windows.");
            }
            using (var delLocalAppData = await http.PostAsync("/api/support/files/delete", new StringContent(JsonSerializer.Serialize(new { path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), recursive = true }), Encoding.UTF8, "application/json")))
            {
                if (delLocalAppData.StatusCode != HttpStatusCode.Forbidden) throw new Exception("Expected 403 deleting LocalAppData ancestor.");
            }
            using (var delSub = await http.PostAsync("/api/support/files/delete", new StringContent(JsonSerializer.Serialize(new { path = subDir, recursive = true }), Encoding.UTF8, "application/json")))
            {
                if (!delSub.IsSuccessStatusCode) throw new Exception("delete temp folder failed.");
            }
            Console.WriteLine("PASS: File Explorer, BiRD secret 403, ADS 400, C:\\Windows & LocalAppData ancestor 403 guards");

            // 6b. Verify persistent HTTP/1.1 keep-alive tunnel reuse across 20+ sequential calls (1 tunnel total!)
            for (int i = 0; i < 20; i++)
            {
                string resp = await http.GetStringAsync(i % 2 == 0 ? "/api/support/ping" : "/api/support/info");
                if (!resp.Contains("\"ok\":true", StringComparison.Ordinal))
                    throw new Exception($"Keep-alive burst call #{i} failed.");
            }
            if (bridge.TotalTunnelsOpened != 1)
                throw new Exception($"Expected 1 persistent keep-alive tunnel for 35+ sequential requests, got {bridge.TotalTunnelsOpened}.");
            Console.WriteLine($"PASS: Persistent HTTP/1.1 keep-alive reused 1 tunnel across 35+ sequential Support Tools requests (tunnelsOpened={bridge.TotalTunnelsOpened})");

            // 7. Bridge clean shutdown endpoint
            using (var shutResp = await http.PostAsync("/__bridge/shutdown", new StringContent("{}", Encoding.UTF8, "application/json")))
            {
                if (!shutResp.IsSuccessStatusCode) throw new Exception("shutdown endpoint failed.");
            }
            await bridgeTask.WaitAsync(TimeSpan.FromSeconds(5));
            serverCts.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            Console.WriteLine("CRS_SUPPORT_SELFTEST_PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
