using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed class NestWebViewerServer : IDisposable
{
    private const int MaxConcurrentSessions = 32;
    private const int MaxAuthBytes = 8192;
    private const int MaxCommandBytes = 16384;
    private const int MaxTextInputLength = 512;

    private const byte FrameKindH264 = 0x01;
    private const byte FrameKindAudio = 0x02;
    private const byte FrameKindJpeg = 0x03;

    private const string CspHeaderValue =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; " +
        "connect-src 'self' wss: ws:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    private const string PermissionsPolicyValue =
        "accelerometer=(), autoplay=(self), camera=(), display-capture=(), geolocation=(), " +
        "gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()";

    private const string PrivacyNoticeText =
        "Web Viewer streams through this Nest gateway in volatile RAM with zero disk recording. " +
        "Use the native Windows or Android app for direct End-to-End TLS encryption.";

    private sealed class ActiveWebSession : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public required string Username { get; init; }
        public required string HostId { get; init; }
        public required Guid? GrantId { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public void Cancel() { try { Cts.Cancel(); } catch (ObjectDisposedException) { } }
        public void Dispose() { Cancel(); Cts.Dispose(); }
    }

    private sealed record WebAuthMessage(
        string? Op = null,
        string? Token = null,
        Guid? ProfileId = null,
        string? HostId = null,
        int Width = 1280,
        bool Audio = false,
        string? Codec = null);

    private sealed record WebCommandMessage(
        string? Op = null,
        int X = 0,
        int Y = 0,
        string? Button = null,
        int Delta = 0,
        string? Text = null,
        string[]? Modifiers = null,
        string? Codec = null,
        bool? Enabled = null,
        int? Width = null,
        long Ts = 0);

    private readonly NestAccounts accounts;
    private readonly NestDiagnostics diag;
    private readonly Func<bool> isEnabled;
    private readonly Func<int> relayPort;
    private readonly Func<string, bool> isHostPermitted;
    private readonly SemaphoreSlim slots = new(MaxConcurrentSessions, MaxConcurrentSessions);
    private readonly ConcurrentDictionary<Guid, ActiveWebSession> sessions = new();
    private int disposed;

    internal NestWebViewerServer(
        NestAccounts accounts,
        NestDiagnostics diag,
        Func<bool> isEnabled,
        Func<int> relayPort,
        Func<string, bool> isHostPermitted)
    {
        this.accounts = accounts;
        this.diag = diag;
        this.isEnabled = isEnabled;
        this.relayPort = relayPort;
        this.isHostPermitted = isHostPermitted;
    }

    internal void MapRoutes(WebApplication app, int port, CancellationToken appStopping)
    {
        app.MapGet("/relay/web/status", async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context))
            {
                context.Response.StatusCode = 403;
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(new
            {
                enabled = isEnabled(),
                playoutDelayMs = AudioPlayout.DelayMs,
                maxSessions = MaxConcurrentSessions,
                activeSessions = sessions.Count
            }, Wire.Json, context.RequestAborted);
        });

        app.MapMethods("/relay/web", [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context))
            {
                context.Response.StatusCode = 403;
                return;
            }
            if (!isEnabled())
            {
                context.Response.StatusCode = 403;
                context.Response.Headers.CacheControl = "no-store";
                context.Response.ContentType = "text/plain; charset=utf-8";
                if (!HttpMethods.IsHead(context.Request.Method))
                {
                    await context.Response.WriteAsync(
                        "BiRD Web Viewer is disabled on this Nest. Enable it in Deployment / Emergency Controls.",
                        context.RequestAborted);
                }
                return;
            }
            if (string.Equals(context.Request.Path.Value, "/relay/web", StringComparison.Ordinal))
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Redirect("/relay/web/", permanent: false);
                return;
            }
            await ServeStaticAssetAsync(context, "BiRD.WebViewer.index.html", "text/html; charset=utf-8", noStore: true);
        });

        MapStaticAsset(app, port, "/relay/web/app.js", "BiRD.WebViewer.app.js", "application/javascript; charset=utf-8", noStore: false);
        MapStaticAsset(app, port, "/relay/web/app.css", "BiRD.WebViewer.app.css", "text/css; charset=utf-8", noStore: false);
        MapStaticAsset(app, port, "/relay/web/birdseye-row.js", "BiRD.WebViewer.birdseye-row.js", "application/javascript; charset=utf-8", noStore: false);
        MapStaticAsset(app, port, "/relay/web/birdseye-row.css", "BiRD.WebViewer.birdseye-row.css", "text/css; charset=utf-8", noStore: false);
        MapStaticAsset(app, port, "/relay/web/birdseye.json", "BiRD.WebViewer.birdseye.json", "application/json; charset=utf-8", noStore: false);

        app.Map("/relay/web/session", async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context))
            {
                context.Response.StatusCode = 403;
                return;
            }
            if (!isEnabled() || Volatile.Read(ref disposed) != 0)
            {
                context.Response.StatusCode = 403;
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync("BiRD Web Viewer is disabled on this Nest.", context.RequestAborted);
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }
            await HandleSessionAsync(context, appStopping);
        });
    }

    private void MapStaticAsset(WebApplication app, int port, string route, string resourceName, string contentType, bool noStore)
    {
        app.MapMethods(route, [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context))
            {
                context.Response.StatusCode = 403;
                return;
            }
            if (!isEnabled())
            {
                context.Response.StatusCode = 403;
                context.Response.Headers.CacheControl = "no-store";
                context.Response.ContentType = "text/plain; charset=utf-8";
                if (!HttpMethods.IsHead(context.Request.Method))
                {
                    await context.Response.WriteAsync(
                        "BiRD Web Viewer is disabled on this Nest. Enable it in Deployment / Emergency Controls.",
                        context.RequestAborted);
                }
                return;
            }

            await ServeStaticAssetAsync(context, resourceName, contentType, noStore);
        });
    }

    private static async Task ServeStaticAssetAsync(HttpContext context, string resourceName, string contentType, bool noStore)
    {
        byte[]? payload = LoadEmbeddedResource(resourceName);
        if (payload is null)
        {
            context.Response.StatusCode = 404;
            return;
        }

        context.Response.Headers["Content-Security-Policy"] = CspHeaderValue;
        context.Response.Headers["Permissions-Policy"] = PermissionsPolicyValue;
        context.Response.Headers.CacheControl = noStore ? "no-store" : "no-cache";
        context.Response.ContentType = contentType;
        context.Response.ContentLength = payload.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
            await context.Response.Body.WriteAsync(payload, context.RequestAborted);
    }

    private static byte[]? LoadEmbeddedResource(string resourceName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (stream is null) return null;
        using var ms = new MemoryStream((int)Math.Min(stream.Length, 2 * 1024 * 1024));
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    internal void StopAll(string reason)
    {
        int count = 0;
        foreach (var entry in sessions.ToArray())
        {
            if (sessions.TryRemove(entry.Key, out var active))
            {
                active.Cancel();
                count++;
            }
        }
        if (count > 0 || reason.Contains("Kill", StringComparison.OrdinalIgnoreCase))
            diag.Info(NestDiagnostics.CatRelay, "webviewer.stopped", $"Web Viewer gateway stopped {count} active session(s) ({reason}).");
    }

    internal void DisconnectHost(string hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return;
        foreach (var entry in sessions.ToArray())
        {
            if (string.Equals(entry.Value.HostId, hostId, StringComparison.Ordinal) &&
                sessions.TryRemove(entry.Key, out var active))
            {
                active.Cancel();
            }
        }
    }

    internal void DisconnectUnpermittedHosts(Func<string, bool> isPermitted)
    {
        foreach (var entry in sessions.ToArray())
        {
            if (!isPermitted(entry.Value.HostId) && sessions.TryRemove(entry.Key, out var active))
                active.Cancel();
        }
    }

    internal void DisconnectGrants(IReadOnlyCollection<Guid> grantIds)
    {
        if (grantIds.Count == 0) return;
        var revoked = grantIds is HashSet<Guid> set ? set : grantIds.ToHashSet();
        foreach (var entry in sessions.ToArray())
        {
            if (entry.Value.GrantId is { } g && revoked.Contains(g) && sessions.TryRemove(entry.Key, out var active))
                active.Cancel();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            StopAll("shutdown");
            slots.Dispose();
        }
    }

    private async Task HandleSessionAsync(HttpContext context, CancellationToken appStopping)
    {
        if (!slots.Wait(0))
        {
            context.Response.StatusCode = 503;
            return;
        }

        string sourceIp = DeploymentTickets.NormalizeSource(context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        WebSocket? ws = null;
        using var sendLock = new SemaphoreSlim(1, 1);
        using var controlLock = new SemaphoreSlim(1, 1);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(appStopping, context.RequestAborted);
        ActiveWebSession? activeSession = null;
        Remote? controlRemote = null;

        try
        {
            ws = await context.WebSockets.AcceptWebSocketAsync();
            var auth = await ReadAuthMessageAsync(ws, sessionCts.Token);
            if (auth is null || auth.Op != "web-auth")
            {
                await SendErrorAndCloseAsync(ws, sendLock, 400, "Send a valid web-auth handshake message.", sessionCts.Token);
                return;
            }

            if (!accounts.TryResolveWebTarget(auth.Token, auth.ProfileId, auth.HostId,
                    out var target, out string authError, out int authStatus) || target is null)
            {
                diag.Warn(NestDiagnostics.CatAuth, "webviewer.auth.rejected",
                    $"Web Viewer handshake denied ({authStatus}): {authError}", sourceIp: sourceIp, target: auth.HostId, statusCode: authStatus);
                await SendErrorAndCloseAsync(ws, sendLock, authStatus, authError, sessionCts.Token);
                return;
            }

            if (!isEnabled() || !isHostPermitted(target.HostId))
            {
                await SendErrorAndCloseAsync(ws, sendLock, 403, "Web Viewer or machine access is disabled on this Nest.", sessionCts.Token);
                return;
            }

            activeSession = new ActiveWebSession
            {
                Username = target.Username,
                HostId = target.HostId,
                GrantId = target.GrantId,
                Cts = sessionCts
            };
            sessions[activeSession.Id] = activeSession;

            var loopbackConn = new Connection(
                target.Connection.Host,
                target.Connection.Port,
                target.Connection.Fingerprint,
                target.Connection.Token)
            {
                Route = "cloud",
                Cloud = [new CloudEndpoint("Local Nest", $"ws://127.0.0.1:{relayPort()}/relay", target.HostId, target.ViewerKey)]
            };

            try
            {
                controlRemote = await Remote.OpenTransport(loopbackConn, sessionCts.Token, null, null, audio: false, allowQuic: false);
            }
            catch (Exception ex) when (!sessionCts.IsCancellationRequested)
            {
                await SendErrorAndCloseAsync(ws, sendLock, 502, $"Could not connect to host '{target.ProfileName}': {ex.Message}", sessionCts.Token);
                return;
            }

            NestControlProof? proof = controlRemote.ControlChallenge is { } ch
                ? NestControlProof.Issue(target.HostId, target.HostKey, target.Username, ch.Nonce, DateTimeOffset.UtcNow)
                : null;
            string registerText = $"{target.Username} (Web)";
            try
            {
                await controlRemote.Call(new Request(ViewerRegistry.Register, Text: registerText,
                    ViewerPlatform: "web", ClientVersion: ViewerClientMetadata.CurrentVersion, ControlProof: proof), sessionCts.Token);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("platform", StringComparison.OrdinalIgnoreCase))
            {
                // Older Host compatibility when ViewerPlatform == "web" is not yet recognized.
                await controlRemote.Call(new Request(ViewerRegistry.Register, Text: registerText,
                    ViewerPlatform: null, ClientVersion: ViewerClientMetadata.CurrentVersion, ControlProof: proof), sessionCts.Token);
            }

            JsonElement initialStatus = await controlRemote.Call(new Request("status"), sessionCts.Token);
            bool syntheticHost = initialStatus.TryGetProperty("synthetic", out var synthEl) && synthEl.ValueKind == JsonValueKind.True;

            diag.Info(NestDiagnostics.CatRelay, "webviewer.session.started",
                $"Web Viewer connected for '{target.Username}' -> '{target.ProfileName}' ({target.HostId}).",
                sourceIp: sourceIp, actor: target.Username, target: target.HostId, statusCode: 200);

            await SendJsonAsync(ws, sendLock, new
            {
                type = "ready",
                hostId = target.HostId,
                hostName = target.ProfileName,
                username = target.Username,
                display = initialStatus.TryGetProperty("display", out var disp) ? (JsonElement?)disp.Clone() : null,
                presence = initialStatus.TryGetProperty("presence", out var pres) ? (JsonElement?)pres.Clone() : null,
                supportsVideo = controlRemote.SupportsVideo && !syntheticHost,
                supportsAudio = controlRemote.SupportsAudio && controlRemote.SupportsAacLcAudio && !syntheticHost,
                synthetic = syntheticHost,
                playoutDelayMs = AudioPlayout.DelayMs,
                privacyNotice = PrivacyNoticeText
            }, sessionCts.Token);

            int requestedWidth = Math.Clamp(auth.Width is > 0 ? auth.Width : 1280, 320, VideoFormat.DetailWidth);
            string preferredCodec = string.Equals(auth.Codec, "jpeg", StringComparison.OrdinalIgnoreCase) || !controlRemote.SupportsVideo || syntheticHost
                ? "jpeg" : "h264";
            bool audioWanted = auth.Audio && controlRemote.SupportsAudio && controlRemote.SupportsAacLcAudio && !syntheticHost;

            var mediaGate = new object();
            CancellationTokenSource? videoModeCts = null;
            Task? videoModeTask = null;
            CancellationTokenSource? audioModeCts = null;
            Task? audioModeTask = null;

            void StartVideoMode(string mode, int width)
            {
                CancellationTokenSource? oldCts;
                Task? oldTask;
                var nextCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
                lock (mediaGate)
                {
                    oldCts = videoModeCts;
                    oldTask = videoModeTask;
                    videoModeCts = nextCts;
                    requestedWidth = Math.Clamp(width, 320, VideoFormat.DetailWidth);
                    preferredCodec = mode;
                    videoModeTask = RunVideoModeAsync(mode, requestedWidth, nextCts.Token);
                }
                if (oldCts is not null)
                {
                    try { oldCts.Cancel(); oldCts.Dispose(); } catch { }
                    if (oldTask is not null) _ = oldTask.ContinueWith(_ => { }, TaskScheduler.Default);
                }
            }

            void SetAudioEnabled(bool enable)
            {
                bool canAudio = enable && controlRemote.SupportsAudio && controlRemote.SupportsAacLcAudio && !syntheticHost;
                CancellationTokenSource? oldCts;
                Task? oldTask;
                CancellationTokenSource? nextCts = canAudio ? CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token) : null;
                lock (mediaGate)
                {
                    oldCts = audioModeCts;
                    oldTask = audioModeTask;
                    audioModeCts = nextCts;
                    audioWanted = canAudio;
                    audioModeTask = nextCts is not null ? RunAudioLoopAsync(loopbackConn, ws, sendLock, nextCts.Token) : null;
                }
                if (oldCts is not null)
                {
                    try { oldCts.Cancel(); oldCts.Dispose(); } catch { }
                    if (oldTask is not null) _ = oldTask.ContinueWith(_ => { }, TaskScheduler.Default);
                }
            }

            async Task RunVideoModeAsync(string mode, int width, CancellationToken modeCt)
            {
                if (mode == "h264")
                {
                    bool fallbackToJpeg = false;
                    try
                    {
                        await RunH264LoopAsync(loopbackConn, controlRemote, width, ws, sendLock, modeCt);
                    }
                    catch (Exception ex) when (!modeCt.IsCancellationRequested &&
                        ex is InvalidOperationException or InvalidDataException or IOException or OperationCanceledException)
                    {
                        fallbackToJpeg = true;
                    }
                    if (fallbackToJpeg && !modeCt.IsCancellationRequested && !sessionCts.IsCancellationRequested)
                        await RunJpegLoopAsync(controlRemote, controlLock, width, ws, sendLock, modeCt);
                }
                else
                {
                    await RunJpegLoopAsync(controlRemote, controlLock, width, ws, sendLock, modeCt);
                }
            }

            StartVideoMode(preferredCodec, requestedWidth);
            if (audioWanted) SetAudioEnabled(true);

            var watchdogTask = RunWatchdogAsync(ws, sendLock, controlRemote, controlLock, target.HostId, target.Username, auth.Token!, sessionCts);
            var receiveTask = RunReceiveLoopAsync(ws, sendLock, controlRemote, controlLock, StartVideoMode, SetAudioEnabled, () => requestedWidth, sessionCts);

            await Task.WhenAny(watchdogTask, receiveTask);
            sessionCts.Cancel();

            Task? activeVideo;
            Task? activeAudio;
            lock (mediaGate)
            {
                activeVideo = videoModeTask;
                activeAudio = audioModeTask;
                videoModeCts?.Cancel();
                videoModeCts?.Dispose();
                videoModeCts = null;
                audioModeCts?.Cancel();
                audioModeCts?.Dispose();
                audioModeCts = null;
            }
            try { await Task.WhenAll([watchdogTask, receiveTask, .. (activeVideo is null ? Array.Empty<Task>() : [activeVideo]), .. (activeAudio is null ? Array.Empty<Task>() : [activeAudio])]); }
            catch { }

            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Session ended", closeCts.Token);
                }
                catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception ex)
        {
            diag.Warn(NestDiagnostics.CatRelay, "webviewer.session.error", $"Web Viewer session ended unexpectedly: {ex.Message}", sourceIp: sourceIp);
        }
        finally
        {
            sessionCts.Cancel();
            if (activeSession is not null) sessions.TryRemove(activeSession.Id, out _);
            if (controlRemote is not null)
                try { await controlRemote.DisposeAsync(); } catch { }
            ws?.Dispose();
            slots.Release();
        }
    }

    private async Task RunWatchdogAsync(
        WebSocket ws,
        SemaphoreSlim sendLock,
        Remote controlRemote,
        SemaphoreSlim controlLock,
        string hostId,
        string username,
        string token,
        CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                if (!isEnabled() || !isHostPermitted(hostId) || !accounts.IsSessionValidForUser(token, username))
                {
                    sessionCts.Cancel();
                    return;
                }
                JsonElement status;
                await controlLock.WaitAsync(ct);
                try { status = await controlRemote.Call(new Request("status"), ct); }
                finally { controlLock.Release(); }

                await SendJsonAsync(ws, sendLock, new
                {
                    type = "status",
                    display = status.TryGetProperty("display", out var disp) ? (JsonElement?)disp.Clone() : null,
                    presence = status.TryGetProperty("presence", out var pres) ? (JsonElement?)pres.Clone() : null
                }, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            sessionCts.Cancel();
        }
    }

    private static async Task RunReceiveLoopAsync(
        WebSocket ws,
        SemaphoreSlim sendLock,
        Remote controlRemote,
        SemaphoreSlim controlLock,
        Action<string, int> startVideoMode,
        Action<bool> setAudioEnabled,
        Func<int> currentWidth,
        CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;
        byte[] buffer = new byte[MaxCommandBytes];
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (ms.Length + result.Count > MaxCommandBytes) return;
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0) continue;
                WebCommandMessage? cmd;
                try { cmd = JsonSerializer.Deserialize<WebCommandMessage>(ms.GetBuffer().AsSpan(0, (int)ms.Length), Wire.Json); }
                catch (JsonException) { continue; }
                if (cmd is null || string.IsNullOrWhiteSpace(cmd.Op)) continue;

                if (cmd.Op == "ping")
                {
                    await SendJsonAsync(ws, sendLock, new { type = "pong", ts = cmd.Ts }, ct);
                    continue;
                }
                if (cmd.Op == "switch-codec")
                {
                    string mode = string.Equals(cmd.Codec, "jpeg", StringComparison.OrdinalIgnoreCase) ? "jpeg" : "h264";
                    startVideoMode(mode, cmd.Width ?? currentWidth());
                    continue;
                }
                if (cmd.Op == "audio-toggle")
                {
                    setAudioEnabled(cmd.Enabled == true);
                    continue;
                }

                Request? hostReq = MapHostCommand(cmd);
                if (hostReq is null) continue;

                JsonElement reply;
                await controlLock.WaitAsync(ct);
                try { reply = await controlRemote.Call(hostReq, ct); }
                catch (InvalidOperationException ex)
                {
                    await SendJsonAsync(ws, sendLock, new { type = "error", status = 409, message = ex.Message }, ct);
                    continue;
                }
                finally { controlLock.Release(); }

                if (cmd.Op is "control-claim" or "control-release" or "control-poll")
                    await SendJsonAsync(ws, sendLock, new { type = "control", data = reply.Clone() }, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static Request? MapHostCommand(WebCommandMessage cmd)
    {
        string button = cmd.Button is "left" or "right" or "middle" ? cmd.Button : "left";
        string text = cmd.Text ?? "";
        return cmd.Op switch
        {
            "move" => new Request("move", X: cmd.X, Y: cmd.Y),
            "click" => new Request("click", X: cmd.X, Y: cmd.Y, Button: button),
            "scroll" => new Request("scroll", X: cmd.X, Y: cmd.Y, Delta: Math.Clamp(cmd.Delta, -2400, 2400)),
            "key" when !string.IsNullOrEmpty(text) && text.Length <= 64 => new Request("key", Text: text, Modifiers: SanitizeModifiers(cmd.Modifiers)),
            "text" when !string.IsNullOrEmpty(text) => new Request("text", Text: text.Length <= MaxTextInputLength ? text : text[..MaxTextInputLength]),
            "drag-start" => new Request(DragGesture.Start, X: cmd.X, Y: cmd.Y, Button: button),
            "drag-move" => new Request(DragGesture.Move, X: cmd.X, Y: cmd.Y, Button: button),
            "drag-end" => new Request(DragGesture.End, X: cmd.X, Y: cmd.Y, Button: button),
            "drag-cancel" => new Request(DragGesture.Cancel, X: cmd.X, Y: cmd.Y, Button: button),
            "control-claim" => new Request(ControlLease.Claim),
            "control-release" => new Request(ControlLease.Release),
            "control-poll" => new Request(ControlLease.Poll),
            "secure-attention" => new Request(SecureAttention.Operation),
            _ => null
        };
    }

    private static string[]? SanitizeModifiers(string[]? modifiers)
    {
        if (modifiers is null || modifiers.Length == 0) return null;
        var filtered = modifiers.Where(m => m is "ctrl" or "alt" or "shift" or "win" or "meta").Take(4).ToArray();
        return filtered.Length > 0 ? filtered : null;
    }

    private static async Task RunH264LoopAsync(
        Connection loopbackConn,
        Remote controlRemote,
        int width,
        WebSocket ws,
        SemaphoreSlim sendLock,
        CancellationToken ct)
    {
        await using var videoRemote = await Remote.OpenTransport(loopbackConn, ct, null, null, audio: false, allowQuic: false);
        var format = await videoRemote.BeginVideo(
            ct,
            width: Math.Clamp(width, 320, VideoFormat.DetailWidth),
            codecs: ["h264"],
            focusVideo: true,
            viewerLink: controlRemote.ViewerLink,
            allowRegionUpdates: false);

        if (format.RegionBatch)
            throw new InvalidDataException("Region batches are unsupported in the Web Viewer gateway.");

        await SendVideoFormatAsync(ws, sendLock, "h264", format, ct);

        long epoch = format.Epoch;
        int curWidth = format.Width;
        int curHeight = format.Height;
        bool sentFirstKeyframe = false;
        var randomAccess = new H264RandomAccess();
        long clockStarted = Stopwatch.GetTimestamp();
        long lastClockSyncAt = 0;

        async Task EmitClockSyncIfDue(bool force)
        {
            if (!videoRemote.SupportsMediaClock) return;
            long now = Stopwatch.GetTimestamp();
            if (!force && Stopwatch.GetElapsedTime(lastClockSyncAt, now).TotalSeconds < 30) return;
            try
            {
                if (await videoRemote.CheckMediaClock(ct) is { } sample)
                {
                    long hostTicksNow = sample.HostMinusViewerTicks + AudioStream.ClockNow;
                    lastClockSyncAt = now;
                    await SendJsonAsync(ws, sendLock, new
                    {
                        type = "clock-sync",
                        hostUs = hostTicksNow / 10,
                        playoutDelayMs = AudioPlayout.DelayMs
                    }, ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException or JsonException) { }
        }

        await EmitClockSyncIfDue(force: true);

        for (long sequence = 1; !ct.IsCancellationRequested; sequence++)
        {
            VideoFormat currentFormat = format;
            if (format.FocusVideo)
            {
                currentFormat = await videoRemote.ReadFocusFormat(ct);
                if (currentFormat.LiveSnapshotId is not null)
                {
                    var captured = await videoRemote.ReadLiveDesktopSnapshot(ct);
                    await videoRemote.AcknowledgeVideo(sequence, ct);
                    if (captured.Frame is { } frame)
                    {
                        byte[] jpeg = Convert.FromBase64String(frame.Jpeg);
                        long frameUs = Math.Max(0, (long)Stopwatch.GetElapsedTime(clockStarted).TotalMicroseconds);
                        uint dims = ((uint)frame.Width << 16) | (uint)(frame.Height & 0xFFFF);
                        await SendBinaryFrameAsync(ws, sendLock, FrameKindJpeg, frameUs, dims, jpeg, ct);
                    }
                    continue;
                }
                if (currentFormat.RegionBatch)
                    throw new InvalidDataException("Region batches are unsupported in the Web Viewer gateway.");
            }

            var (packet, _, timestamp) = await videoRemote.ReadVideoFrame(ct);
            await videoRemote.AcknowledgeVideo(sequence, ct);

            if (currentFormat.Epoch != epoch || currentFormat.Width != curWidth || currentFormat.Height != curHeight)
            {
                epoch = currentFormat.Epoch;
                curWidth = currentFormat.Width;
                curHeight = currentFormat.Height;
                sentFirstKeyframe = false;
                randomAccess.Reset();
                await SendVideoFormatAsync(ws, sendLock, "h264", currentFormat, ct);
            }

            var (prepared, isRandomAccess) = randomAccess.Prepare(packet, hevc: false);
            if (!sentFirstKeyframe)
            {
                if (!isRandomAccess) continue;
                sentFirstKeyframe = true;
            }

            long tsUs = timestamp > 0
                ? timestamp / 10
                : Math.Max(0, (long)Stopwatch.GetElapsedTime(clockStarted).TotalMicroseconds);
            uint flags = isRandomAccess ? 1u : 0u;
            await SendBinaryFrameAsync(ws, sendLock, FrameKindH264, tsUs, flags, prepared, ct);
            await EmitClockSyncIfDue(force: false);
        }
    }

    private static async Task RunJpegLoopAsync(
        Remote controlRemote,
        SemaphoreSlim controlLock,
        int width,
        WebSocket ws,
        SemaphoreSlim sendLock,
        CancellationToken ct)
    {
        int clampedWidth = Math.Clamp(width, 320, VideoFormat.DetailWidth);
        int lastSourceW = 0, lastSourceH = 0, lastOriginX = 0, lastOriginY = 0;
        long started = Stopwatch.GetTimestamp();

        while (!ct.IsCancellationRequested)
        {
            JsonElement frameData;
            await controlLock.WaitAsync(ct);
            try
            {
                frameData = await controlRemote.Call(
                    new Request("screenshot", Quality: 65, Width: clampedWidth), ct);
            }
            finally { controlLock.Release(); }

            var frame = frameData.Deserialize<Frame>(Wire.Json);
            if (frame is not null && !string.IsNullOrEmpty(frame.Jpeg))
            {
                if (frame.SourceWidth != lastSourceW || frame.SourceHeight != lastSourceH ||
                    frame.OriginX != lastOriginX || frame.OriginY != lastOriginY)
                {
                    lastSourceW = frame.SourceWidth;
                    lastSourceH = frame.SourceHeight;
                    lastOriginX = frame.OriginX;
                    lastOriginY = frame.OriginY;
                    await SendJsonAsync(ws, sendLock, new
                    {
                        type = "video-format",
                        codec = "jpeg",
                        width = frame.Width,
                        height = frame.Height,
                        sourceWidth = frame.SourceWidth,
                        sourceHeight = frame.SourceHeight,
                        originX = frame.OriginX,
                        originY = frame.OriginY,
                        fps = 10,
                        playoutDelayMs = AudioPlayout.DelayMs
                    }, ct);
                }

                byte[] jpeg = Convert.FromBase64String(frame.Jpeg);
                long tsUs = Math.Max(0, (long)Stopwatch.GetElapsedTime(started).TotalMicroseconds);
                uint dims = ((uint)Math.Clamp(frame.Width, 0, 65535) << 16) | (uint)Math.Clamp(frame.Height, 0, 65535);
                await SendBinaryFrameAsync(ws, sendLock, FrameKindJpeg, tsUs, dims, jpeg, ct);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(90), ct);
        }
    }

    private static async Task RunAudioLoopAsync(
        Connection loopbackConn,
        WebSocket ws,
        SemaphoreSlim sendLock,
        CancellationToken ct)
    {
        try
        {
            await using var audioRemote = await Remote.OpenTransport(loopbackConn, ct, null, null, audio: true, allowQuic: false);
            var (rate, _, _, codec, _) = await audioRemote.BeginAudio(ct);
            if (codec != AacAudio.Codec) return;

            await SendJsonAsync(ws, sendLock, new
            {
                type = "audio-format",
                codec = "aac-lc",
                sampleRate = rate,
                channels = AacAudio.Channels,
                frameSamples = AacAudio.Frames,
                playoutDelayMs = AudioPlayout.DelayMs
            }, ct);

            while (!ct.IsCancellationRequested)
            {
                var (timestamp, samples) = await audioRemote.ReadAudio(ct, AacAudio.Codec);
                if (samples.Length == 0) continue;
                await SendBinaryFrameAsync(ws, sendLock, FrameKindAudio, timestamp / 10, (uint)rate, samples, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static async Task<WebAuthMessage?> ReadAuthMessageAsync(WebSocket ws, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        byte[] buffer = new byte[MaxAuthBytes];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, deadline.Token);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (ms.Length + result.Count > MaxAuthBytes) return null;
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0) return null;
        try { return JsonSerializer.Deserialize<WebAuthMessage>(ms.GetBuffer().AsSpan(0, (int)ms.Length), Wire.Json); }
        catch (JsonException) { return null; }
    }

    private static async Task SendVideoFormatAsync(WebSocket ws, SemaphoreSlim sendLock, string codec, VideoFormat format, CancellationToken ct)
    {
        await SendJsonAsync(ws, sendLock, new
        {
            type = "video-format",
            codec,
            width = format.Width,
            height = format.Height,
            sourceWidth = format.SourceWidth,
            sourceHeight = format.SourceHeight,
            originX = format.OriginX,
            originY = format.OriginY,
            fps = format.FrameRate,
            playoutDelayMs = AudioPlayout.DelayMs
        }, ct);
    }

    private static async Task SendJsonAsync(WebSocket ws, SemaphoreSlim sendLock, object payload, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, Wire.Json);
        await sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(utf8, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally { sendLock.Release(); }
    }

    private static async Task SendBinaryFrameAsync(WebSocket ws, SemaphoreSlim sendLock, byte kind, long timestampUs, uint flags, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        int total = 13 + payload.Length;
        byte[] rented = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            rented[0] = kind;
            BinaryPrimitives.WriteInt64BigEndian(rented.AsSpan(1, 8), timestampUs);
            BinaryPrimitives.WriteUInt32BigEndian(rented.AsSpan(9, 4), flags);
            payload.Span.CopyTo(rented.AsSpan(13));

            await sendLock.WaitAsync(ct);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(rented.AsMemory(0, total), WebSocketMessageType.Binary, endOfMessage: true, ct);
            }
            finally { sendLock.Release(); }
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    private static async Task SendErrorAndCloseAsync(WebSocket ws, SemaphoreSlim sendLock, int status, string message, CancellationToken ct)
    {
        try
        {
            await SendJsonAsync(ws, sendLock, new { type = "error", status, message }, ct);
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, message.Length <= 100 ? message : message[..100], ct);
        }
        catch { }
    }
}
