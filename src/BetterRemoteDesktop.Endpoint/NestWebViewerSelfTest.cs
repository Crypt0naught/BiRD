using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestWebViewerSelfTest
{
    internal static async Task Run()
    {
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("FAIL: " + label);
            passed++;
            Console.WriteLine("PASS " + label);
        }

        string root = Path.Combine(Path.GetTempPath(), "brd-webviewer-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string nestDir = Path.Combine(root, "nest");
            string hostDir = Path.Combine(root, "host");
            Directory.CreateDirectory(nestDir);
            Directory.CreateDirectory(hostDir);
            Identity.ProtectDirectory(nestDir);
            Identity.ProtectDirectory(hostDir);

            int relayPort = FreePort();
            int adminPort = FreePort();
            int hostPort = FreePort();

            string relayUrl = $"ws://127.0.0.1:{relayPort}/relay";
            var enrollment = new Enrollment(Guid.NewGuid().ToString("N"), "WebTestHost",
                EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", relayUrl, DateTimeOffset.UtcNow);
            string cfgPath = Path.Combine(nestDir, "endpoint.json");
            var config = new EndpointConfig(EndpointConfig.NewKey(), [enrollment], [enrollment.Id], [], true, MaxConnections: 64)
            {
                WebViewerEnabled = false
            };
            config.Save(cfgPath);

            var hostIdentity = Identity.Create(hostDir, hostPort);
            var hostCloud = new CloudEndpoint("LocalNest", relayUrl, enrollment.Id, enrollment.HostKey);
            var viewerCloud = new CloudEndpoint("LocalNest", relayUrl, enrollment.Id, enrollment.ViewerKey);
            File.WriteAllText(CloudTransport.SettingsPath(hostDir),
                JsonSerializer.Serialize(new CloudHostSettings([hostCloud]), Wire.Json));

            var app = new RelayServer(cfgPath).Create("127.0.0.1", relayPort, adminPort);
            await app.StartAsync();
            try
            {
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                {
                    BaseAddress = new Uri($"http://127.0.0.1:{relayPort}"),
                    Timeout = TimeSpan.FromSeconds(10)
                };

                // 1. Default-deny gate (opt-in OFF by default)
                using (var statusDisabled = await http.GetAsync("/relay/web/status"))
                {
                    var json = await statusDisabled.Content.ReadFromJsonAsync<JsonElement>(Wire.Json);
                    Check(statusDisabled.StatusCode == HttpStatusCode.OK &&
                        json.GetProperty("enabled").GetBoolean() == false,
                        "/relay/web/status reports enabled=false by default");
                }
                using (var pageDisabled = await http.GetAsync("/relay/web/"))
                {
                    Check(pageDisabled.StatusCode == HttpStatusCode.Forbidden,
                        "/relay/web/ returns 403 Forbidden while Web Viewer is disabled");
                }
                bool wsDenied = false;
                try
                {
                    using var wsPre = new ClientWebSocket();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await wsPre.ConnectAsync(new Uri($"ws://127.0.0.1:{relayPort}/relay/web/session"), cts.Token);
                }
                catch (WebSocketException)
                {
                    wsDenied = true;
                }
                Check(wsDenied, "/relay/web/session refuses WebSocket upgrade while disabled");

                // 2. Enable Web Viewer via /admin/deployments & verify static assets + CSP
                using (var enableReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin/deployments")
                {
                    Content = JsonContent.Create(new DeploymentCommand("web-viewer", WebViewerEnabled: true), options: Wire.Json)
                })
                {
                    enableReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AdminKey);
                    using var enableResp = await http.SendAsync(enableReq);
                    var reply = await enableResp.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json);
                    Check(enableResp.IsSuccessStatusCode && reply?.WebViewerEnabled == true,
                        "Admin enables Web Viewer live via /admin/deployments");
                }

                foreach (string asset in new[]
                {
                    "/relay/web/",
                    "/relay/web/app.js",
                    "/relay/web/app.css",
                    "/relay/web/birdseye-row.js",
                    "/relay/web/birdseye-row.css",
                    "/relay/web/birdseye.json"
                })
                {
                    using var assetResp = await http.GetAsync(asset);
                    string csp = assetResp.Headers.TryGetValues("Content-Security-Policy", out var cspVals)
                        ? string.Join(" ", cspVals) : "";
                    string perm = assetResp.Headers.TryGetValues("Permissions-Policy", out var permVals)
                        ? string.Join(" ", permVals) : "";
                    Check(assetResp.IsSuccessStatusCode &&
                        csp.Contains("script-src 'self'", StringComparison.Ordinal) &&
                        csp.Contains("frame-ancestors 'none'", StringComparison.Ordinal) &&
                        perm.Contains("autoplay=(self)", StringComparison.Ordinal) &&
                        (await assetResp.Content.ReadAsByteArrayAsync()).Length > 0,
                        $"Static asset {asset} served with strict CSP and Permissions-Policy");
                }

                // 3. Register Nest user + add profile pointing to enrolled synthetic Host
                var regResp = await http.PostAsJsonAsync("/relay",
                    new NestCommand("register", "webalice", "Correct-Horse-Battery-Staple-99!"), Wire.Json);
                var regReply = await regResp.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
                Check(regResp.IsSuccessStatusCode && regReply?.Login?.Token is not null,
                    "Registered Nest user account for Web Viewer test");
                string userToken = regReply!.Login!.Token;

                var profileId = Guid.NewGuid();
                var profile = new NestProfile(profileId, "WebTestHost",
                    new Connection("127.0.0.1", hostPort, hostIdentity.Fingerprint, hostIdentity.Token)
                    {
                        Route = "cloud",
                        Cloud = [viewerCloud]
                    });
                using (var addReq = new HttpRequestMessage(HttpMethod.Post, "/relay")
                {
                    Content = JsonContent.Create(new NestCommand("add", Profile: profile), options: Wire.Json)
                })
                {
                    addReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userToken);
                    using var addResp = await http.SendAsync(addReq);
                    Check(addResp.IsSuccessStatusCode, "Saved enrolled machine profile for Web Viewer test user");
                }

                // Verify unauthenticated token & non-enrolled SSRF hostId rejection
                using (var badWs = new ClientWebSocket())
                using (var badCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    await badWs.ConnectAsync(new Uri($"ws://127.0.0.1:{relayPort}/relay/web/session"), badCts.Token);
                    await SendJson(badWs, new { op = "web-auth", token = "0000", profileId }, badCts.Token);
                    var errMsg = await ReceiveJsonUntil(badWs, m => m.GetProperty("type").GetString() == "error", badCts.Token);
                    Check(errMsg.GetProperty("status").GetInt32() == 401,
                        "Invalid Bearer token rejected cleanly with 401 error frame");
                }
                using (var ssrfWs = new ClientWebSocket())
                using (var ssrfCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    await ssrfWs.ConnectAsync(new Uri($"ws://127.0.0.1:{relayPort}/relay/web/session"), ssrfCts.Token);
                    await SendJson(ssrfWs, new { op = "web-auth", token = userToken, hostId = "non-enrolled-ssrf-target" }, ssrfCts.Token);
                    var errMsg = await ReceiveJsonUntil(ssrfWs, m => m.GetProperty("type").GetString() == "error", ssrfCts.Token);
                    Check(errMsg.GetProperty("status").GetInt32() == 403,
                        "Unauthorized or non-enrolled SSRF target rejected with 403 error frame");
                }

                // 4. Start live synthetic Host and open end-to-end Web Viewer WebSocket session
                using var hostStop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var host = new Host(hostDir, IPAddress.Loopback, synthetic: true, awake: false, jiggle: false)
                {
                    DesktopTestSource = () => "Default"
                };
                var hostTask = host.Run(hostStop.Token);
                try
                {
                    for (int w = 0; w < 40; w++)
                    {
                        using var hReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{adminPort}/admin/diagnostics/health");
                        hReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AdminKey);
                        using var hResp = await http.SendAsync(hReq, hostStop.Token);
                        var h = await hResp.Content.ReadFromJsonAsync<NestDiagnosticsHealth>(Wire.Json, hostStop.Token);
                        if (h is { HostSlots: >= 2 }) break;
                        await Task.Delay(150, hostStop.Token);
                    }

                    // 4a. Live session + ready + presence + binary JPEG + ping/control + Kill Switch drop
                    using (var sessionWs = new ClientWebSocket())
                    {
                        await sessionWs.ConnectAsync(new Uri($"ws://127.0.0.1:{relayPort}/relay/web/session"), hostStop.Token);
                        await SendJson(sessionWs, new
                        {
                            op = "web-auth",
                            token = userToken,
                            profileId,
                            hostId = enrollment.Id,
                            codec = "jpeg",
                            width = 640
                        }, hostStop.Token);

                        bool gotReady = false, gotValidJpeg = false, gotPresence = false, gotPong = false, gotControl = false;
                        byte[] buf = new byte[512 * 1024];
                        using var frameDeadline = CancellationTokenSource.CreateLinkedTokenSource(hostStop.Token);
                        frameDeadline.CancelAfter(TimeSpan.FromSeconds(12));
                        while (!(gotReady && gotValidJpeg && gotPong && gotControl) && !frameDeadline.IsCancellationRequested)
                        {
                            var (msgType, data) = await ReceiveFullMessage(sessionWs, buf, frameDeadline.Token);
                            if (msgType == WebSocketMessageType.Close) break;
                            if (msgType == WebSocketMessageType.Text)
                            {
                                using var doc = JsonDocument.Parse(data);
                                string? type = doc.RootElement.GetProperty("type").GetString();
                                if (type == "error")
                                {
                                    throw new InvalidOperationException("Unexpected session error: " + doc.RootElement.GetProperty("message").GetString());
                                }
                                if (type == "ready")
                                {
                                    gotReady = doc.RootElement.GetProperty("playoutDelayMs").GetInt32() == 400 &&
                                        !string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("privacyNotice").GetString()) &&
                                        doc.RootElement.GetProperty("hostId").GetString() == enrollment.Id;
                                    gotPresence = doc.RootElement.TryGetProperty("presence", out var pres) && pres.ValueKind == JsonValueKind.Object;
                                    await SendJson(sessionWs, new { op = "ping", ts = 12345L }, hostStop.Token);
                                    await SendJson(sessionWs, new { op = "control-claim" }, hostStop.Token);
                                }
                                else if (type == "pong")
                                {
                                    gotPong = doc.RootElement.GetProperty("ts").GetInt64() == 12345L;
                                }
                                else if (type == "control")
                                {
                                    gotControl = true;
                                }
                            }
                            else if (msgType == WebSocketMessageType.Binary && data.Length > 15 && data[0] == 0x03)
                            {
                                // Binary 13-byte header + JPEG SOI marker FF D8
                                gotValidJpeg = data[13] == 0xFF && data[14] == 0xD8;
                            }
                        }

                        Check(gotReady && gotPresence,
                            "Web Viewer receives ready (400 ms playout, privacy notice) and registers 'web' platform presence on Host");
                        Check(gotValidJpeg && gotPong && gotControl,
                            "Web Viewer receives valid binary JPEG frames (0x03) and round-trips ping & control-claim");

                        // 5. Emergency Kill Switch drops active Web Viewer session immediately
                        using (var killReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin/deployments")
                        {
                            Content = JsonContent.Create(new DeploymentCommand("emergency-kill", WebViewerEnabled: false), options: Wire.Json)
                        })
                        {
                            killReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AdminKey);
                            using var killResp = await http.SendAsync(killReq, hostStop.Token);
                            Check(killResp.IsSuccessStatusCode, "Emergency Kill Switch disabled Web Viewer live");
                        }

                        bool droppedOnKill = await WaitForWebSocketClose(sessionWs, buf, TimeSpan.FromSeconds(3), hostStop.Token);
                        Check(droppedOnKill, "Emergency Kill Switch immediately terminates active Web Viewer WebSocket session");
                    }

                    // 6. Re-enable Web Viewer, reconnect, then ban host and verify immediate termination
                    using (var reEnableReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin/deployments")
                    {
                        Content = JsonContent.Create(new DeploymentCommand("web-viewer", WebViewerEnabled: true), options: Wire.Json)
                    })
                    {
                        reEnableReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AdminKey);
                        await http.SendAsync(reEnableReq, hostStop.Token);
                    }

                    using (var banWs = new ClientWebSocket())
                    {
                        await banWs.ConnectAsync(new Uri($"ws://127.0.0.1:{relayPort}/relay/web/session"), hostStop.Token);
                        await SendJson(banWs, new { op = "web-auth", token = userToken, profileId, codec = "jpeg", width = 640 }, hostStop.Token);
                        _ = await ReceiveJsonUntil(banWs, m => m.GetProperty("type").GetString() == "ready", hostStop.Token);

                        using var banReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin")
                        {
                            Content = JsonContent.Create(new AdminCommand("ban", enrollment.Id), options: Wire.Json)
                        };
                        banReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AdminKey);
                        using var banResp = await http.SendAsync(banReq, hostStop.Token);
                        Check(banResp.IsSuccessStatusCode, "Admin banned host while Web Viewer session was live");

                        byte[] buf = new byte[64 * 1024];
                        bool droppedOnBan = await WaitForWebSocketClose(banWs, buf, TimeSpan.FromSeconds(3), hostStop.Token);
                        Check(droppedOnBan, "Host ban immediately terminates active Web Viewer WebSocket session");
                    }
                }
                finally
                {
                    hostStop.Cancel();
                    try { await hostTask; } catch { }
                }
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }

            Console.WriteLine($"Web Viewer gateway self-tests passed: {passed}.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static Task SendJson(WebSocket ws, object value, CancellationToken ct) =>
        ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, Wire.Json), WebSocketMessageType.Text, true, ct);

    private static async Task<(WebSocketMessageType Type, byte[] Bytes)> ReceiveFullMessage(WebSocket ws, byte[] buffer, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return (WebSocketMessageType.Close, []);
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return (result.MessageType, ms.ToArray());
    }

    private static async Task<JsonElement> ReceiveJsonUntil(WebSocket ws, Func<JsonElement, bool> predicate, CancellationToken ct)
    {
        byte[] buf = new byte[64 * 1024];
        while (!ct.IsCancellationRequested)
        {
            var (type, data) = await ReceiveFullMessage(ws, buf, ct);
            if (type == WebSocketMessageType.Close) throw new IOException("WebSocket closed early.");
            if (type != WebSocketMessageType.Text) continue;
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement.Clone();
            if (predicate(root)) return root;
        }
        throw new OperationCanceledException(ct);
    }

    private static async Task<bool> WaitForWebSocketClose(WebSocket ws, byte[] buf, TimeSpan timeout, CancellationToken parent)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(parent);
        deadline.CancelAfter(timeout);
        try
        {
            while (!deadline.IsCancellationRequested)
            {
                var res = await ws.ReceiveAsync(buf, deadline.Token);
                if (res.MessageType == WebSocketMessageType.Close) return true;
            }
            return false;
        }
        catch (WebSocketException)
        {
            return true;
        }
        catch (OperationCanceledException) when (!parent.IsCancellationRequested)
        {
            return ws.State != WebSocketState.Open;
        }
    }

    private static int FreePort()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        try { return ((IPEndPoint)socket.LocalEndpoint).Port; }
        finally { socket.Stop(); }
    }
}
