using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace BetterRemoteDesktop.Presentation;

internal readonly record struct PresentationStatus(
    bool Enabled,
    string? Url,
    string? Pin,
    bool RequirePin,
    int Viewers,
    int Port,
    string? LanAddress);

internal readonly record struct PresentationVideoFrame(
    byte[] Data,
    int Width,
    int Height,
    int FrameRate,
    long Epoch,
    long Timestamp,
    bool RandomAccess);

internal interface IPresentationMediaSource
{
    string HostName { get; }
    bool TryOpenVideo(out IPresentationVideoFeed? feed);
    bool TryOpenAudio(out AudioCapture.Subscription? subscription, out Task<bool>? ready);
    void Log(string message);
}

internal interface IPresentationVideoFeed : IDisposable
{
    PresentationVideoFrame? TryNext(out bool desktopPaused);
    void RequestKeyframe();
}

// Hardened, LAN-only, strictly View-Only HTTP/1.1 + RFC 6455 WebSocket presentation server.
// Only listens while enabled; closes all viewers and releases the TCP port immediately on Disable/Dispose.
internal sealed class LocalPresentationServer : IDisposable
{
    internal const int DefaultPort = 47995;
    private const int MaxViewers = 16;
    private const int MaxHttpHeaderBytes = 4096;
    private const int MaxPinBodyBytes = 256;
    private const int MaxPinFailuresPerMinute = 5;
    private const string CookieName = "bird_pres";
    private const string WsMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const string TokenAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    private readonly IPresentationMediaSource media;
    private readonly int preferredPort;
    private readonly bool manageFirewall;
    private readonly IPAddress listenAddress;
    private readonly object gate = new();

    private TcpListener? listener;
    private CancellationTokenSource? sessionCts;
    private Task? acceptLoop;
    private string? token;
    private string? pin;
    private string? lanAddress;
    private int boundPort;

    private readonly ConcurrentDictionary<string, DateTimeOffset> authSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset WindowStart)> pinFailures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, BrowserViewer> viewers = new();
    private readonly SemaphoreSlim connectionSlots = new(64, 64);
    private int activeViewerSlots;
    private long nextViewerId;

    private readonly object hubGate = new();
    private CancellationTokenSource? videoHubCts;
    private Task? videoHubTask;
    private CancellationTokenSource? audioHubCts;
    private Task? audioHubTask;
    private IPresentationVideoFeed? activeVideoFeed;
    private long timelineOriginTicks;
    private byte[]? cachedVideoInitPacket;
    private byte[]? cachedSps;
    private byte[]? cachedPps;
    private int cachedWidth, cachedHeight, cachedFps;
    private bool desktopCurrentlyPaused;

    private bool firewallAttempted;

    internal LocalPresentationServer(IPresentationMediaSource media, int preferredPort = DefaultPort, bool manageFirewall = true, IPAddress? listenAddress = null)
    {
        this.media = media;
        this.preferredPort = preferredPort;
        this.manageFirewall = manageFirewall;
        this.listenAddress = listenAddress ?? IPAddress.Any;
    }

    internal bool IsEnabled { get { lock (gate) return listener is not null; } }
    internal int ViewerCount => viewers.Count;

    internal PresentationStatus GetStatus()
    {
        lock (gate)
        {
            if (listener is null || token is null)
                return new(false, null, null, false, 0, 0, null);
            string hostPart = lanAddress ?? "127.0.0.1";
            string url = $"http://{hostPart}:{boundPort}/p/{token}";
            return new(true, url, pin, pin is not null, viewers.Count, boundPort, hostPart);
        }
    }

    internal PresentationStatus Enable(bool requirePin, string? requestedPin = null)
    {
        lock (gate)
        {
            if (listener is not null)
                return GetStatus();

            string? normalizedPin = null;
            if (requirePin)
            {
                if (!string.IsNullOrWhiteSpace(requestedPin))
                {
                    string trimmed = requestedPin.Trim();
                    if (trimmed.Length != 4 || !trimmed.All(char.IsAsciiDigit))
                        throw new ArgumentException("Presentation PIN must be exactly 4 digits.");
                    normalizedPin = trimmed;
                }
                else
                {
                    normalizedPin = RandomNumberGenerator.GetInt32(0, 10000).ToString("D4");
                }
            }

            string newToken = GenerateToken(12);
            TcpListener tcp;
            int actualPort;
            try
            {
                tcp = new TcpListener(listenAddress, preferredPort);
                tcp.Start(backlog: 32);
                actualPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
            }
            catch (SocketException) when (preferredPort != 0)
            {
                tcp = new TcpListener(listenAddress, 0);
                tcp.Start(backlog: 32);
                actualPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
            }

            if (manageFirewall && actualPort == DefaultPort && !firewallAttempted && ServerAccess.IsAdministrator)
            {
                firewallAttempted = true;
                _ = Task.Run(() => EnsureLanFirewallRule(actualPort));
            }

            string? pickedLan = PickPrimaryLanIpv4();
            authSessions.Clear();
            pinFailures.Clear();
            token = newToken;
            pin = normalizedPin;
            lanAddress = pickedLan ?? "127.0.0.1";
            boundPort = actualPort;
            listener = tcp;
            sessionCts = new CancellationTokenSource();
            timelineOriginTicks = AudioStream.ClockNow;
            cachedVideoInitPacket = null;
            cachedSps = null;
            cachedPps = null;
            desktopCurrentlyPaused = false;
            var ct = sessionCts.Token;
            acceptLoop = Task.Run(() => AcceptConnectionsAsync(tcp, ct), CancellationToken.None);
            media.Log($"Local presentation enabled on port {actualPort} (PIN={(normalizedPin is not null ? "required" : "off")}).");
            return GetStatus();
        }
    }

    internal void Disable()
    {
        TcpListener? oldListener;
        CancellationTokenSource? oldCts;
        lock (gate)
        {
            if (listener is null) return;
            oldListener = listener;
            oldCts = sessionCts;
            listener = null;
            sessionCts = null;
            token = null;
            pin = null;
            boundPort = 0;
            lanAddress = null;
        }

        try { oldListener.Stop(); } catch { }
        try { oldCts?.Cancel(); } catch { }

        // Notify every connected browser that the host ended presentation, then close sockets.
        byte[] endedMsg = Encoding.UTF8.GetBytes("{\"type\":\"status\",\"state\":\"ended\"}");
        foreach (var kvp in viewers)
        {
            kvp.Value.EnqueueText(endedMsg);
            kvp.Value.Close();
        }
        viewers.Clear();
        authSessions.Clear();
        pinFailures.Clear();

        StopMediaHubs();
        try { oldCts?.Dispose(); } catch { }
        media.Log("Local presentation disabled.");
    }

    public void Dispose() => Disable();

    private async Task AcceptConnectionsAsync(TcpListener tcp, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await tcp.AcceptTcpClientAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) when (ct.IsCancellationRequested) { break; }
                catch { continue; }

                if (!connectionSlots.Wait(0))
                {
                    try { client.Dispose(); } catch { }
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try { await HandleClientAsync(client, ct); }
                    finally { connectionSlots.Release(); }
                }, CancellationToken.None);
            }
        }
        catch { }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            if (remoteIp is null || !IsPrivateLanAddress(remoteIp))
            {
                client.Dispose();
                return;
            }
            string remoteIpKey = NormalizeIp(remoteIp);

            using var stream = client.GetStream();
            using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerTimeout.CancelAfter(TimeSpan.FromSeconds(10));

            var request = await ReadHttpRequestAsync(stream, headerTimeout.Token);
            if (request is null) { client.Dispose(); return; }

            string? activeToken;
            string? activePin;
            lock (gate) { activeToken = token; activePin = pin; }
            if (activeToken is null)
            {
                await WriteHttpResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "Not found", ct);
                client.Dispose();
                return;
            }

            string path = request.Path;
            int qIdx = path.IndexOf('?');
            if (qIdx >= 0) path = path[..qIdx];

            string basePath = $"/p/{activeToken}";
            bool tokenMatches = path.Length >= basePath.Length &&
                path.StartsWith("/p/", StringComparison.Ordinal) &&
                FixedTimeAsciiEquals(path.AsSpan(0, basePath.Length), basePath.AsSpan()) &&
                (path.Length == basePath.Length || path[basePath.Length] == '/');

            if (!tokenMatches)
            {
                await WriteHttpResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "Not found", ct);
                client.Dispose();
                return;
            }

            string suffix = path.Length == basePath.Length ? "" : path[basePath.Length..];

            // Route 1: GET /p/<token> or /p/<token>/ -> HTML5 View-Only viewer page
            if (request.Method == "GET" && (suffix == "" || suffix == "/"))
            {
                bool authed = activePin is null || HasValidAuthCookie(request);
                string html = PresentationPage.Render(media.HostName, activeToken, activePin is not null, authed);
                byte[] body = Encoding.UTF8.GetBytes(html);
                await WriteHttpResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", body, ct,
                    extraHeaders: "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self' ws: wss:; media-src blob:; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'\r\n");
                client.Dispose();
                return;
            }

            // Route 2: POST /p/<token>/auth -> 4-digit PIN verification
            if (request.Method == "POST" && suffix == "/auth")
            {
                if (activePin is null)
                {
                    await WriteHttpResponseAsync(stream, 200, "OK", "application/json", "{\"ok\":true}", ct);
                    client.Dispose();
                    return;
                }
                if (IsPinRateLimited(remoteIpKey))
                {
                    await WriteHttpResponseAsync(stream, 429, "Too Many Requests", "application/json", "{\"ok\":false,\"error\":\"rate_limited\"}", ct);
                    client.Dispose();
                    return;
                }
                string? submittedPin = null;
                try
                {
                    using var doc = JsonDocument.Parse(request.Body);
                    if (doc.RootElement.TryGetProperty("pin", out var pEl) && pEl.ValueKind == JsonValueKind.String)
                        submittedPin = pEl.GetString()?.Trim();
                }
                catch { }

                if (submittedPin is null || !FixedTimeAsciiEquals(submittedPin, activePin))
                {
                    RecordPinFailure(remoteIpKey);
                    await WriteHttpResponseAsync(stream, 401, "Unauthorized", "application/json", "{\"ok\":false}", ct);
                    client.Dispose();
                    return;
                }

                string sessionCookie = IssueAuthCookie();
                string cookieHeader = $"Set-Cookie: {CookieName}={sessionCookie}; Path={basePath}; HttpOnly; SameSite=Strict\r\n";
                await WriteHttpResponseAsync(stream, 200, "OK", "application/json", "{\"ok\":true}", ct, extraHeaders: cookieHeader);
                client.Dispose();
                return;
            }

            // Route 3: GET /p/<token>/ws -> Read-only media WebSocket
            if (request.Method == "GET" && suffix == "/ws")
            {
                if (!IsWebSocketUpgrade(request, out string wsKey))
                {
                    await WriteHttpResponseAsync(stream, 400, "Bad Request", "text/plain; charset=utf-8", "WebSocket required", ct);
                    client.Dispose();
                    return;
                }
                if (!IsSameOriginWebSocket(request))
                {
                    await WriteHttpResponseAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8", "Forbidden origin", ct);
                    client.Dispose();
                    return;
                }
                if (activePin is not null && !HasValidAuthCookie(request))
                {
                    await WriteHttpResponseAsync(stream, 401, "Unauthorized", "text/plain; charset=utf-8", "PIN required", ct);
                    client.Dispose();
                    return;
                }
                int reserved = Interlocked.Increment(ref activeViewerSlots);
                if (reserved > MaxViewers)
                {
                    Interlocked.Decrement(ref activeViewerSlots);
                    await WriteHttpResponseAsync(stream, 503, "Service Unavailable", "text/plain; charset=utf-8", "Viewer limit reached", ct);
                    client.Dispose();
                    return;
                }

                bool handedOff = false;
                try
                {
                    string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + WsMagicGuid)));
                    string handshake =
                        "HTTP/1.1 101 Switching Protocols\r\n" +
                        "Upgrade: websocket\r\n" +
                        "Connection: Upgrade\r\n" +
                        $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct);
                    await stream.FlushAsync(ct);

                    handedOff = true;
                    await ServeWebSocketViewerAsync(client, stream, ct);
                }
                finally
                {
                    if (!handedOff) Interlocked.Decrement(ref activeViewerSlots);
                }
                return;
            }

            await WriteHttpResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "Not found", ct);
            client.Dispose();
        }
        catch
        {
            try { client.Dispose(); } catch { }
        }
    }

    private async Task ServeWebSocketViewerAsync(TcpClient client, NetworkStream stream, CancellationToken ct)
    {
        long id = Interlocked.Increment(ref nextViewerId);
        using var viewer = new BrowserViewer(id, client, stream, ct);
        if (!viewers.TryAdd(id, viewer))
        {
            Interlocked.Decrement(ref activeViewerSlots);
            return;
        }

        try
        {
            EnsureVideoHubRunning();
            lock (hubGate)
            {
                if (desktopCurrentlyPaused)
                    viewer.EnqueueText(Encoding.UTF8.GetBytes("{\"type\":\"status\",\"state\":\"paused\"}"));
                else if (cachedVideoInitPacket is not null)
                {
                    viewer.EnqueueBinary(cachedVideoInitPacket, isInit: true);
                    viewer.EnqueueText(BuildLiveStatusJson(cachedWidth, cachedHeight, cachedFps, audioAvailable: true));
                }
                activeVideoFeed?.RequestKeyframe();
            }

            var sendTask = viewer.SendLoopAsync();
            var recvTask = ReceiveControlLoopAsync(viewer);
            await Task.WhenAny(sendTask, recvTask);
            viewer.Close();
            try { await Task.WhenAll(sendTask, recvTask); } catch { }
        }
        finally
        {
            viewers.TryRemove(id, out _);
            Interlocked.Decrement(ref activeViewerSlots);
            ReconcileMediaHubs();
            try { client.Dispose(); } catch { }
        }
    }

    private async Task ReceiveControlLoopAsync(BrowserViewer viewer)
    {
        var stream = viewer.Stream;
        var ct = viewer.Token;
        byte[] header = new byte[2];
        byte[] extLen = new byte[8];
        byte[] mask = new byte[4];
        byte[] payloadBuf = new byte[512];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, header, 0, 2, ct)) break;
                int opcode = header[0] & 0x0F;
                bool masked = (header[1] & 0x80) != 0;
                ulong len = (ulong)(header[1] & 0x7F);
                if (len == 126)
                {
                    if (!await ReadExactAsync(stream, extLen, 0, 2, ct)) break;
                    len = BinaryPrimitives.ReadUInt16BigEndian(extLen);
                }
                else if (len == 127)
                {
                    if (!await ReadExactAsync(stream, extLen, 0, 8, ct)) break;
                    len = BinaryPrimitives.ReadUInt64BigEndian(extLen);
                }
                // Strictly view-only: browsers may only send tiny control/ping/close frames.
                if (!masked || len > (ulong)payloadBuf.Length) break;
                if (!await ReadExactAsync(stream, mask, 0, 4, ct)) break;
                int payLen = (int)len;
                if (payLen > 0 && !await ReadExactAsync(stream, payloadBuf, 0, payLen, ct)) break;
                for (int i = 0; i < payLen; i++) payloadBuf[i] ^= mask[i & 3];

                if (opcode == 0x8) break; // Close
                if (opcode == 0x9) // Ping -> Pong
                {
                    viewer.EnqueueControl(0xA, payloadBuf.AsSpan(0, payLen).ToArray());
                    continue;
                }
                if (opcode == 0xA) continue; // Pong
                if (opcode == 0x1 && payLen > 0) // Text JSON: ONLY { "audio": true|false }
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(payloadBuf.AsMemory(0, payLen));
                        if (doc.RootElement.TryGetProperty("audio", out var audioEl) &&
                            (audioEl.ValueKind == JsonValueKind.True || audioEl.ValueKind == JsonValueKind.False))
                        {
                            bool wantAudio = audioEl.GetBoolean();
                            viewer.SetAudioWanted(wantAudio);
                            if (wantAudio) EnsureAudioHubRunning(viewer);
                            else ReconcileAudioHub();
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private void EnsureVideoHubRunning()
    {
        lock (hubGate)
        {
            if (videoHubTask is { IsCompleted: false }) return;
            videoHubCts?.Cancel();
            videoHubCts?.Dispose();
            videoHubCts = new CancellationTokenSource();
            var ct = videoHubCts.Token;
            videoHubTask = Task.Run(() => RunVideoHubAsync(ct), CancellationToken.None);
        }
    }

    private void EnsureAudioHubRunning(BrowserViewer requestingViewer)
    {
        lock (hubGate)
        {
            if (audioHubTask is { IsCompleted: false } && audioHubCts is { IsCancellationRequested: false })
            {
                // Send cached audio init segment so this viewer's audio SourceBuffer initializes immediately.
                byte[] init = WrapTagged(3, Fmp4Muxer.BuildAudioInitSegment());
                requestingViewer.EnqueueBinary(init, isInit: true);
                requestingViewer.MarkAudioInitReceived();
                return;
            }
            audioHubCts?.Cancel();
            audioHubCts?.Dispose();
            audioHubCts = new CancellationTokenSource();
            var ct = audioHubCts.Token;
            audioHubTask = Task.Run(() => RunAudioHubAsync(ct), CancellationToken.None);
        }
    }

    private void ReconcileMediaHubs()
    {
        if (viewers.IsEmpty)
        {
            StopMediaHubs();
            return;
        }
        ReconcileAudioHub();
    }

    private void ReconcileAudioHub()
    {
        bool anyAudio = viewers.Values.Any(v => v.AudioWanted);
        if (!anyAudio)
        {
            lock (hubGate)
            {
                try { audioHubCts?.Cancel(); } catch { }
            }
        }
    }

    private void StopMediaHubs()
    {
        CancellationTokenSource? vCts, aCts;
        lock (hubGate)
        {
            vCts = videoHubCts; videoHubCts = null; videoHubTask = null;
            aCts = audioHubCts; audioHubCts = null; audioHubTask = null;
            activeVideoFeed = null;
            cachedVideoInitPacket = null;
            cachedSps = null;
            cachedPps = null;
            desktopCurrentlyPaused = false;
        }
        try { vCts?.Cancel(); } catch { }
        try { aCts?.Cancel(); } catch { }
        try { vCts?.Dispose(); } catch { }
        try { aCts?.Dispose(); } catch { }
    }

    private readonly record struct PendingVideoFrame(
        byte[] AvccPayload, bool IsKeyFrame, ulong DecodeTime, int FrameRate,
        byte[]? InitPacket, byte[]? StatusJson);

    private async Task RunVideoHubAsync(CancellationToken ct)
    {
        IPresentationVideoFeed? feed = null;
        uint seq = 0;
        PendingVideoFrame? pending = null;
        ulong lastEmittedEnd = 0;
        bool hadLastEmittedEnd = false;

        void EmitPending(PendingVideoFrame prev, uint duration)
        {
            if (prev.InitPacket is not null)
                BroadcastBinary(prev.InitPacket, isInit: true, isKeyFrame: true, audioOnly: false);
            if (prev.StatusJson is not null)
                BroadcastText(prev.StatusJson);
            byte[] mediaMp4 = Fmp4Muxer.BuildMediaSegment(1, ++seq, prev.DecodeTime, duration, prev.AvccPayload, prev.IsKeyFrame);
            BroadcastBinary(WrapTagged(2, mediaMp4), isInit: false, isKeyFrame: prev.IsKeyFrame, audioOnly: false);
            lastEmittedEnd = prev.DecodeTime + duration;
            hadLastEmittedEnd = true;
        }

        try
        {
            while (!ct.IsCancellationRequested && !viewers.IsEmpty)
            {
                if (feed is null)
                {
                    if (!media.TryOpenVideo(out feed) || feed is null)
                    {
                        await Task.Delay(250, ct);
                        continue;
                    }
                    lock (hubGate) activeVideoFeed = feed;
                }

                PresentationVideoFrame? frame;
                bool paused;
                try
                {
                    frame = feed.TryNext(out paused);
                }
                catch
                {
                    lock (hubGate) activeVideoFeed = null;
                    feed.Dispose();
                    feed = null;
                    await Task.Delay(200, ct);
                    continue;
                }

                if (paused)
                {
                    if (pending is { } flushing)
                    {
                        EmitPending(flushing, (uint)(Fmp4Muxer.VideoTimescale / Math.Max(1, flushing.FrameRate)));
                        pending = null;
                    }
                    bool notify = false;
                    lock (hubGate)
                    {
                        if (!desktopCurrentlyPaused) { desktopCurrentlyPaused = true; notify = true; }
                    }
                    if (notify) BroadcastText(Encoding.UTF8.GetBytes("{\"type\":\"status\",\"state\":\"paused\"}"));
                    await Task.Delay(120, ct);
                    continue;
                }

                if (frame is null)
                {
                    await Task.Delay(4, ct);
                    continue;
                }

                var f = frame.Value;
                var au = Fmp4Muxer.ParseH264AnnexB(f.Data);

                byte[]? spsToUse = au.Sps ?? cachedSps;
                byte[]? ppsToUse = au.Pps ?? cachedPps;
                if (spsToUse is null || ppsToUse is null || au.AvccPayload.Length == 0)
                    continue;

                bool paramsChanged = cachedVideoInitPacket is null ||
                    cachedWidth != f.Width || cachedHeight != f.Height ||
                    cachedSps is null || !cachedSps.AsSpan().SequenceEqual(spsToUse) ||
                    cachedPps is null || !cachedPps.AsSpan().SequenceEqual(ppsToUse);

                bool resumedFromPause = false;
                byte[]? initPacketToBroadcast = null;
                byte[]? statusToBroadcast = null;
                lock (hubGate)
                {
                    if (desktopCurrentlyPaused) { desktopCurrentlyPaused = false; resumedFromPause = true; }
                    if (paramsChanged)
                    {
                        cachedSps = spsToUse;
                        cachedPps = ppsToUse;
                        cachedWidth = f.Width;
                        cachedHeight = f.Height;
                        cachedFps = f.FrameRate;
                        string codec = Fmp4Muxer.H264CodecString(spsToUse);
                        byte[] initMp4 = Fmp4Muxer.BuildVideoInitSegment(f.Width, f.Height, spsToUse, ppsToUse);
                        cachedVideoInitPacket = WrapVideoInit(codec, initMp4);
                        initPacketToBroadcast = cachedVideoInitPacket;
                        statusToBroadcast = BuildLiveStatusJson(f.Width, f.Height, f.FrameRate, audioAvailable: true);
                    }
                    else if (resumedFromPause || cachedFps != f.FrameRate)
                    {
                        cachedFps = f.FrameRate;
                        statusToBroadcast = BuildLiveStatusJson(f.Width, f.Height, f.FrameRate, audioAvailable: true);
                    }
                }

                long tsTicks = f.Timestamp > 0 ? f.Timestamp : AudioStream.ClockNow;
                long deltaTicks = Math.Max(0, tsTicks - timelineOriginTicks);
                ulong rawDecodeTime = (ulong)((double)deltaTicks * Fmp4Muxer.VideoTimescale / TimeSpan.TicksPerSecond);
                bool isKey = au.IsKeyFrame || f.RandomAccess;

                // 1-frame lookahead sets each frame's fMP4 sample duration to the exact 90 kHz delta
                // to the next frame so MSE video.buffered stays strictly contiguous (zero gaps even when
                // 24 fps video plays inside a 60 fps target window or during 2 fps static heartbeats).
                ulong nextDecodeTime;
                if (pending is { } prev)
                {
                    uint duration;
                    if (rawDecodeTime > prev.DecodeTime)
                    {
                        ulong rawDelta = rawDecodeTime - prev.DecodeTime;
                        if (rawDelta <= Fmp4Muxer.VideoTimescale * 2)
                        {
                            duration = (uint)rawDelta;
                            nextDecodeTime = prev.DecodeTime + duration;
                        }
                        else
                        {
                            duration = (uint)(Fmp4Muxer.VideoTimescale / Math.Max(1, prev.FrameRate));
                            nextDecodeTime = rawDecodeTime;
                        }
                    }
                    else
                    {
                        duration = (uint)Math.Max(1, Fmp4Muxer.VideoTimescale / Math.Max(1, prev.FrameRate) / 2);
                        nextDecodeTime = prev.DecodeTime + duration;
                    }
                    EmitPending(prev, duration);
                }
                else
                {
                    nextDecodeTime = hadLastEmittedEnd && rawDecodeTime < lastEmittedEnd ? lastEmittedEnd : rawDecodeTime;
                }

                pending = new PendingVideoFrame(au.AvccPayload, isKey, nextDecodeTime, f.FrameRate,
                    initPacketToBroadcast, statusToBroadcast);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (hubGate) activeVideoFeed = null;
            feed?.Dispose();
        }
    }

    private async Task RunAudioHubAsync(CancellationToken ct)
    {
        AudioCapture.Subscription? sub = null;
        uint seq = 0;
        ulong nextDecodeTime = 0;
        bool anchored = false;

        try
        {
            if (!media.TryOpenAudio(out sub, out var ready) || sub is null || ready is null)
            {
                BroadcastText(BuildLiveStatusJson(cachedWidth, cachedHeight, cachedFps, audioAvailable: false));
                return;
            }
            using (sub)
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                startup.CancelAfter(TimeSpan.FromSeconds(5));
                if (!await ready.WaitAsync(startup.Token))
                {
                    BroadcastText(BuildLiveStatusJson(cachedWidth, cachedHeight, cachedFps, audioAvailable: false));
                    return;
                }

                byte[] initPacket = WrapTagged(3, Fmp4Muxer.BuildAudioInitSegment());
                BroadcastBinary(initPacket, isInit: true, isKeyFrame: true, audioOnly: true);

                await foreach (var (timestamp, samples) in sub.ReadPackets(ct))
                {
                    if (!viewers.Values.Any(v => v.AudioWanted)) break;
                    long deltaTicks = Math.Max(0, timestamp - timelineOriginTicks);
                    ulong wallDecodeTime = (ulong)((double)deltaTicks * Fmp4Muxer.AudioTimescale / TimeSpan.TicksPerSecond);
                    if (!anchored)
                    {
                        nextDecodeTime = wallDecodeTime;
                        anchored = true;
                    }
                    else
                    {
                        long drift = (long)wallDecodeTime - (long)nextDecodeTime;
                        // Keep AAC timestamps strictly contiguous unless a real discontinuity (>250 ms) occurs.
                        if (Math.Abs(drift) > AacAudio.Rate / 4)
                            nextDecodeTime = wallDecodeTime;
                    }

                    byte[] seg = Fmp4Muxer.BuildMediaSegment(1, ++seq, nextDecodeTime, AacAudio.Frames, samples, isSyncSample: true);
                    nextDecodeTime += AacAudio.Frames;
                    BroadcastBinary(WrapTagged(4, seg), isInit: false, isKeyFrame: true, audioOnly: true);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void BroadcastText(byte[] utf8Json)
    {
        foreach (var v in viewers.Values) v.EnqueueText(utf8Json);
    }

    private void BroadcastBinary(byte[] payload, bool isInit, bool isKeyFrame, bool audioOnly)
    {
        foreach (var v in viewers.Values)
        {
            if (audioOnly)
            {
                if (!v.AudioWanted) continue;
                if (isInit) v.MarkAudioInitReceived();
                else if (!v.HasReceivedAudioInit) continue;
            }
            else if (!isInit && !v.HasReceivedKeyFrame)
            {
                if (!isKeyFrame) continue;
                v.MarkKeyFrameReceived();
            }
            v.EnqueueBinary(payload, isInit);
        }
    }

    private static byte[] WrapVideoInit(string codec, byte[] initMp4)
    {
        byte[] codecBytes = Encoding.ASCII.GetBytes(codec);
        byte[] packet = new byte[2 + codecBytes.Length + initMp4.Length];
        packet[0] = 1;
        packet[1] = (byte)codecBytes.Length;
        codecBytes.CopyTo(packet, 2);
        initMp4.CopyTo(packet, 2 + codecBytes.Length);
        return packet;
    }

    private static byte[] WrapTagged(byte tag, byte[] payload)
    {
        byte[] packet = new byte[1 + payload.Length];
        packet[0] = tag;
        payload.CopyTo(packet, 1);
        return packet;
    }

    private byte[] BuildLiveStatusJson(int width, int height, int fps, bool audioAvailable) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "status",
            state = "live",
            width,
            height,
            fps,
            audioAvailable,
            host = media.HostName
        });

    private string IssueAuthCookie()
    {
        if (authSessions.Count >= 128)
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-12);
            foreach (var kv in authSessions)
                if (kv.Value < cutoff) authSessions.TryRemove(kv.Key, out _);
            if (authSessions.Count >= 128) authSessions.Clear();
        }
        string cookie = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        authSessions[cookie] = DateTimeOffset.UtcNow;
        return cookie;
    }

    private bool HasValidAuthCookie(HttpRequest req)
    {
        if (!req.Headers.TryGetValue("cookie", out string? cookieHeader) || string.IsNullOrEmpty(cookieHeader))
            return false;
        foreach (var part in cookieHeader.Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string name = part[..eq].Trim();
            if (!string.Equals(name, CookieName, StringComparison.Ordinal)) continue;
            string val = part[(eq + 1)..].Trim();
            if (authSessions.ContainsKey(val)) return true;
        }
        return false;
    }

    private bool IsPinRateLimited(string ip)
    {
        if (!pinFailures.TryGetValue(ip, out var entry)) return false;
        if (DateTimeOffset.UtcNow - entry.WindowStart > TimeSpan.FromMinutes(1))
        {
            pinFailures.TryRemove(ip, out _);
            return false;
        }
        return entry.Count >= MaxPinFailuresPerMinute;
    }

    private void RecordPinFailure(string ip)
    {
        var now = DateTimeOffset.UtcNow;
        pinFailures.AddOrUpdate(ip,
            _ => (1, now),
            (_, prev) => now - prev.WindowStart > TimeSpan.FromMinutes(1) ? (1, now) : (prev.Count + 1, prev.WindowStart));
    }

    private static bool IsWebSocketUpgrade(HttpRequest req, out string key)
    {
        key = "";
        if (!req.Headers.TryGetValue("upgrade", out var up) || !up.Contains("websocket", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!req.Headers.TryGetValue("sec-websocket-key", out var k) || string.IsNullOrWhiteSpace(k))
            return false;
        key = k.Trim();
        return true;
    }

    private static bool IsSameOriginWebSocket(HttpRequest req)
    {
        if (!req.Headers.TryGetValue("origin", out var origin) || string.IsNullOrWhiteSpace(origin))
            return true; // Non-browser clients / tools without Origin
        if (!req.Headers.TryGetValue("host", out var host) || string.IsNullOrWhiteSpace(host))
            return false;
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        string originHost = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        return string.Equals(originHost, host.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsPrivateLanAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = address.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            return false;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            byte[] b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // ULA fc00::/7
            if (address.IsIPv6LinkLocal) return true;
            return false;
        }
        return false;
    }

    internal static string? PickPrimaryLanIpv4()
    {
        var subnets = LocalNetwork.Subnets();
        foreach (var s in subnets)
        {
            var ip = s.Address;
            if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                return ip.ToString();
        }
        return null;
    }

    private static string NormalizeIp(IPAddress ip) =>
        (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();

    private static string GenerateToken(int length)
    {
        char[] chars = new char[length];
        for (int i = 0; i < length; i++)
            chars[i] = TokenAlphabet[RandomNumberGenerator.GetInt32(TokenAlphabet.Length)];
        return new string(chars);
    }

    private static bool FixedTimeAsciiEquals(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length != b.Length) return false;
        Span<byte> ba = a.Length <= 128 ? stackalloc byte[a.Length] : new byte[a.Length];
        Span<byte> bb = b.Length <= 128 ? stackalloc byte[b.Length] : new byte[b.Length];
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] > 0x7F || b[i] > 0x7F) return false;
            ba[i] = (byte)a[i];
            bb[i] = (byte)b[i];
        }
        return CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static void EnsureLanFirewallRule(int port)
    {
        try
        {
            const string ruleName = "BiRD Local Presentation";
            string netshPath = Path.Combine(Environment.SystemDirectory, "netsh.exe");
            var checkInfo = new ProcessStartInfo(netshPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            checkInfo.ArgumentList.Add("advfirewall");
            checkInfo.ArgumentList.Add("firewall");
            checkInfo.ArgumentList.Add("show");
            checkInfo.ArgumentList.Add("rule");
            checkInfo.ArgumentList.Add($"name={ruleName}");
            using var check = Process.Start(checkInfo);
            if (check is not null)
            {
                check.WaitForExit(4000);
                if (check.ExitCode == 0) return;
            }
            var addInfo = new ProcessStartInfo(netshPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            addInfo.ArgumentList.Add("advfirewall");
            addInfo.ArgumentList.Add("firewall");
            addInfo.ArgumentList.Add("add");
            addInfo.ArgumentList.Add("rule");
            addInfo.ArgumentList.Add($"name={ruleName}");
            addInfo.ArgumentList.Add("dir=in");
            addInfo.ArgumentList.Add("action=allow");
            addInfo.ArgumentList.Add("protocol=TCP");
            addInfo.ArgumentList.Add($"localport={port}");
            addInfo.ArgumentList.Add("remoteip=LocalSubnet");
            addInfo.ArgumentList.Add("profile=private,domain");
            using var add = Process.Start(addInfo);
            add?.WaitForExit(4000);
        }
        catch { }
    }

    private sealed record HttpRequest(string Method, string Path, Dictionary<string, string> Headers, byte[] Body);

    private static async Task<HttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[MaxHttpHeaderBytes];
        int total = 0;
        int headerEnd = -1;

        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (n <= 0) return null;
            total += n;
            headerEnd = FindHeaderEnd(buffer.AsSpan(0, total));
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;

        string headText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        string[] lines = headText.Split("\r\n");
        if (lines.Length == 0) return null;
        string[] parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        string method = parts[0].ToUpperInvariant();
        string path = parts[1];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string k = lines[i][..colon].Trim();
            string v = lines[i][(colon + 1)..].Trim();
            headers[k] = headers.TryGetValue(k, out var existing) ? existing + "; " + v : v;
        }

        int bodyStart = headerEnd + 4;
        int contentLength = 0;
        if (headers.TryGetValue("content-length", out var clText) && int.TryParse(clText, out int cl) && cl > 0)
        {
            if (cl > MaxPinBodyBytes) return null;
            contentLength = cl;
        }
        byte[] body = contentLength == 0 ? [] : new byte[contentLength];
        if (contentLength > 0)
        {
            int already = Math.Min(contentLength, total - bodyStart);
            if (already > 0) Buffer.BlockCopy(buffer, bodyStart, body, 0, already);
            int remaining = contentLength - already;
            if (remaining > 0 && !await ReadExactAsync(stream, body, already, remaining, ct))
                return null;
        }
        return new HttpRequest(method, path, headers, body);
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        return -1;
    }

    private static Task WriteHttpResponseAsync(NetworkStream stream, int code, string reason, string contentType,
        string bodyText, CancellationToken ct, string? extraHeaders = null) =>
        WriteHttpResponseAsync(stream, code, reason, contentType, Encoding.UTF8.GetBytes(bodyText), ct, extraHeaders);

    private static async Task WriteHttpResponseAsync(NetworkStream stream, int code, string reason, string contentType,
        ReadOnlyMemory<byte> body, CancellationToken ct, string? extraHeaders = null)
    {
        bool hasCsp = extraHeaders is not null && extraHeaders.Contains("Content-Security-Policy:", StringComparison.OrdinalIgnoreCase);
        string head =
            $"HTTP/1.1 {code} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "X-Frame-Options: DENY\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "Permissions-Policy: accelerometer=(), autoplay=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()\r\n" +
            (hasCsp ? "" : "Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'\r\n") +
            (extraHeaders ?? "") +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        if (body.Length > 0) await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset + read, count - read), ct);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    private sealed class BrowserViewer : IDisposable
    {
        private readonly record struct WsFrame(byte Opcode, byte[] Payload);
        private readonly TcpClient client;
        private readonly CancellationTokenSource cts;
        private readonly Channel<WsFrame> outbound;
        private volatile bool audioWanted;
        private volatile bool receivedKeyFrame;
        private volatile bool receivedAudioInit;

        internal long Id { get; }
        internal NetworkStream Stream { get; }
        internal CancellationToken Token => cts.Token;
        internal bool AudioWanted => audioWanted;
        internal bool HasReceivedKeyFrame => receivedKeyFrame;
        internal bool HasReceivedAudioInit => receivedAudioInit;

        internal BrowserViewer(long id, TcpClient client, NetworkStream stream, CancellationToken parentCt)
        {
            Id = id;
            this.client = client;
            Stream = stream;
            cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
            outbound = Channel.CreateBounded<WsFrame>(new BoundedChannelOptions(240)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
        }

        internal void SetAudioWanted(bool want)
        {
            if (!want) receivedAudioInit = false;
            audioWanted = want;
        }
        internal void MarkKeyFrameReceived() => receivedKeyFrame = true;
        internal void MarkAudioInitReceived() => receivedAudioInit = true;

        internal void EnqueueText(byte[] utf8) => outbound.Writer.TryWrite(new(0x1, utf8));
        internal void EnqueueBinary(byte[] payload, bool isInit) => outbound.Writer.TryWrite(new(0x2, payload));
        internal void EnqueueControl(byte opcode, byte[] payload) => outbound.Writer.TryWrite(new(opcode, payload));

        internal async Task SendLoopAsync()
        {
            try
            {
                await foreach (var frame in outbound.Reader.ReadAllAsync(cts.Token))
                {
                    await WriteWsFrameAsync(Stream, frame.Opcode, frame.Payload, cts.Token);
                }
            }
            catch { }
        }

        private static async Task WriteWsFrameAsync(NetworkStream stream, byte opcode, byte[] payload, CancellationToken ct)
        {
            int len = payload.Length;
            int headerLen = len < 126 ? 2 : len <= ushort.MaxValue ? 4 : 10;
            byte[] buf = ArrayPool<byte>.Shared.Rent(headerLen + len);
            try
            {
                buf[0] = (byte)(0x80 | (opcode & 0x0F));
                if (len < 126)
                {
                    buf[1] = (byte)len;
                }
                else if (len <= ushort.MaxValue)
                {
                    buf[1] = 126;
                    BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2), (ushort)len);
                }
                else
                {
                    buf[1] = 127;
                    BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(2), (ulong)len);
                }
                if (len > 0) Buffer.BlockCopy(payload, 0, buf, headerLen, len);
                using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                await stream.WriteAsync(buf.AsMemory(0, headerLen + len), writeTimeout.Token);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        internal void Close()
        {
            outbound.Writer.TryComplete();
            try { cts.Cancel(); } catch { }
            try { client.Close(); } catch { }
        }

        public void Dispose()
        {
            Close();
            cts.Dispose();
        }
    }
}
