using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestAgenticSelfTest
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

        // 1. Fresh Nest defaults to AgenticEnabled = false (opt-in like Caddy)
        string root = Path.Combine(Path.GetTempPath(), "brd-agentic-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        try
        {
            string configPath = Path.Combine(root, "endpoint.json");
            var host = new Enrollment("agentic-test-host", "Desktop-A", EndpointConfig.NewKey(), EndpointConfig.NewKey(),
                MachineKind: "physical", EnrolledAt: DateTimeOffset.UtcNow);
            var config = new EndpointConfig(EndpointConfig.NewKey(), [host], [], []) { AgenticEnabled = false };
            config.Save(configPath);

            byte[] viewerBytes = "viewer fixture"u8.ToArray();
            string viewerPath = Path.Combine(root, "viewer.exe");
            string setupPath = Path.Combine(root, "setup.exe");
            string hostPath = Path.Combine(root, "host.exe");
            File.WriteAllBytes(viewerPath, viewerBytes);
            File.WriteAllBytes(setupPath, viewerBytes);
            File.WriteAllBytes(hostPath, viewerBytes);
            string previewRoot = Path.Combine(root, "Preview");
            Directory.CreateDirectory(previewRoot);
            const string publishedMcp = "BiRD-MCP-1.0.72-win-x64.zip";
            File.WriteAllBytes(Path.Combine(previewRoot, publishedMcp), viewerBytes);
            File.WriteAllBytes(Path.Combine(previewRoot, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                format = 1,
                preview = true,
                packages = new[] { new { name = publishedMcp, version = "1.0.72", length = viewerBytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(viewerBytes)) } }
            }, Wire.Json));

            int relayPort = FreePort(), adminPort;
            do { adminPort = FreePort(); } while (adminPort == relayPort);

            var app = new RelayServer(configPath).Create("127.0.0.1", relayPort, adminPort,
                viewerDownloadPath: viewerPath, setupDownloadPath: setupPath, hostDownloadPath: hostPath, signViewer: () => { });
            await app.StartAsync();
            try
            {
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
                string relayUrl = $"http://127.0.0.1:{relayPort}/relay";
                string adminBase = $"http://127.0.0.1:{adminPort}";

                async Task<HttpResponseMessage> PostAdmin(string path, object body)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, adminBase + path)
                    {
                        Content = JsonContent.Create(body, options: Wire.Json)
                    };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AdminKey);
                    return await http.SendAsync(req);
                }

                async Task<HttpResponseMessage> PostRelay(NestCommand cmd, string? bearer = null)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, relayUrl)
                    {
                        Content = JsonContent.Create(cmd, options: Wire.Json)
                    };
                    if (bearer is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                    return await http.SendAsync(req);
                }

                // Publish downloads so /download/ works while /download/mcp stays 404 when Agentic is off
                using (var pub = await PostAdmin("/admin/downloads", new NestDownloadCommand("publish", $"ws://127.0.0.1:{relayPort}/relay")))
                    Check(pub.StatusCode == HttpStatusCode.OK, "admin publishes downloads on non-Agentic Nest");

                // Public registration and normal login still work when Agentic is disabled
                using var regResp = await PostRelay(new NestCommand("register", "normaluser", "long-valid-password-1"));
                var regReply = await regResp.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
                Check(regResp.StatusCode == HttpStatusCode.OK && regReply?.Login is not null && regReply.AgenticEnabled == false,
                    "public registration succeeds and reports AgenticEnabled=false when disabled");
                string userToken = regReply!.Login!.Token;

                using var listResp = await PostRelay(new NestCommand("list"), userToken);
                var listReply = await listResp.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
                Check(listResp.StatusCode == HttpStatusCode.OK && listReply?.AgenticEnabled == false,
                    "list succeeds and reports AgenticEnabled=false when disabled");

                // MCP download routes must return 404 while normal viewer download returns 200
                using (var viewerDl = await http.GetAsync($"http://127.0.0.1:{relayPort}/download/brd-client.exe"))
                    Check(viewerDl.StatusCode == HttpStatusCode.OK, "normal viewer download works when Agentic is disabled");
                using (var mcpDl = await http.GetAsync($"http://127.0.0.1:{relayPort}/download/mcp"))
                    Check(mcpDl.StatusCode == HttpStatusCode.NotFound, "/download/mcp returns 404 when Agentic is disabled");
                using (var mcpGet = await http.GetAsync($"http://127.0.0.1:{relayPort}/download/get/mcp"))
                    Check(mcpGet.StatusCode == HttpStatusCode.NotFound, "/download/get/mcp returns 404 when Agentic is disabled");
                using (var mcpPreview = await http.GetAsync($"http://127.0.0.1:{relayPort}/download/preview/{publishedMcp}"))
                    Check(mcpPreview.StatusCode == HttpStatusCode.NotFound, "/download/preview/BiRD-MCP-* returns 404 when Agentic is disabled");

                // Agentic API endpoints must be rejected with 403 while Agentic is disabled
                foreach (var blockedOp in new[] { "message-feed", "activity-feed", "collaboration", "admin-panel-open", "machines" })
                {
                    using var r = await PostRelay(new NestCommand(blockedOp), userToken);
                    Check(r.StatusCode == HttpStatusCode.Forbidden, $"op '{blockedOp}' returns 403 when Agentic is disabled");
                }
                using (var seedBlocked = await PostRelay(new NestCommand("codex-seed-create", HostId: host.Id, Target: new("127.0.0.1", 47990, new string('A', 64))), host.HostKey))
                    Check(seedBlocked.StatusCode == HttpStatusCode.Forbidden, "codex-seed-create returns 403 when Agentic is disabled");

                // Admin cannot assign Agentic role or enable collaboration while Agentic is disabled
                using (var roleBlocked = await PostAdmin("/admin/accounts", new NestAdminCommand("role", "normaluser", "Agentic")))
                    Check(roleBlocked.StatusCode == HttpStatusCode.BadRequest, "setting Agentic role is rejected while Agentic is disabled");
                using (var collabBlocked = await PostAdmin("/admin/accounts", new NestAdminCommand("collaboration-enable", "normaluser")))
                    Check(collabBlocked.StatusCode == HttpStatusCode.BadRequest, "enabling collaboration is rejected while Agentic is disabled");

                // Live toggle Agentic ON via /admin/deployments
                using (var enableResp = await PostAdmin("/admin/deployments", new DeploymentCommand("agentic", AgenticEnabled: true)))
                {
                    var depReply = await enableResp.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json);
                    Check(enableResp.StatusCode == HttpStatusCode.OK && depReply?.AgenticEnabled == true,
                        "admin can enable Agentic live via /admin/deployments");
                }

                // Now MCP download, Agentic role alias, collaboration, and feeds all work immediately
                using (var mcpOn = await http.GetAsync($"http://127.0.0.1:{relayPort}/download/mcp"))
                    Check(mcpOn.StatusCode == HttpStatusCode.OK, "/download/mcp serves archive after enabling Agentic");
                using (var roleOn = await PostAdmin("/admin/accounts", new NestAdminCommand("role", "normaluser", "Agentic")))
                {
                    var adminReply = await roleOn.Content.ReadFromJsonAsync<NestAdminReply>(Wire.Json);
                    Check(roleOn.StatusCode == HttpStatusCode.OK && adminReply?.Accounts.Single().Role == "Codex",
                        "Agentic role alias is accepted and stored compatibly when enabled");
                }
                using (var listOn = await PostRelay(new NestCommand("list"), userToken))
                {
                    var lr = await listOn.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
                    Check(listOn.StatusCode == HttpStatusCode.OK && lr?.AgenticEnabled == true,
                        "list reports AgenticEnabled=true after live enable");
                }
                using (var feedOn = await PostRelay(new NestCommand("message-feed"), userToken))
                    Check(feedOn.StatusCode == HttpStatusCode.OK, "message-feed succeeds after enabling Agentic");

                // Register a second human account to verify human remote desktop stays online during Emergency Kill Switch
                using var humanRegResp = await PostRelay(new NestCommand("register", "humanuser", "long-valid-password-2"));
                var humanRegReply = await humanRegResp.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
                Check(humanRegResp.StatusCode == HttpStatusCode.OK && humanRegReply?.Login is not null,
                    "human account registration succeeds");
                string humanToken = humanRegReply!.Login!.Token;

                // WireGuard host registration works normally before Emergency Kill Switch
                string hostWgPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
                string wgAssignedIp;
                using (var wgBefore = await PostRelay(new NestCommand("host-wg-register", HostId: host.Id,
                    WireGuard: new NestWireGuardCommand("register", hostWgPub, "10.0.0.5", 443)), host.HostKey))
                {
                    var wgReply = await wgBefore.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
                    wgAssignedIp = wgReply?.WireGuard?.AssignedIpv4 ?? "";
                    Check(wgBefore.StatusCode == HttpStatusCode.OK && wgReply?.WireGuard?.Enabled == true && wgAssignedIp.Length > 0,
                        "host-wg-register succeeds and reports Enabled=true before kill switch");
                }

                // Live engage Emergency Kill Switch (kills BOTH WireGuardNT + Agentic atomically)
                using (var killResp = await PostAdmin("/admin/deployments",
                    new DeploymentCommand("emergency-kill", AgenticEnabled: false, WireGuardEnabled: false)))
                {
                    var depReply = await killResp.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json);
                    Check(killResp.StatusCode == HttpStatusCode.OK && depReply?.AgenticEnabled == false && depReply?.WireGuardEnabled == false,
                        "emergency-kill disables both Agentic and WireGuardNT live via /admin/deployments");
                }
                using (var mcpOff = await http.GetAsync($"http://127.0.0.1:{relayPort}/download/mcp"))
                    Check(mcpOff.StatusCode == HttpStatusCode.NotFound, "/download/mcp returns 404 again after Emergency Kill Switch");
                using (var agentSessionRevoked = await PostRelay(new NestCommand("list"), userToken))
                    Check(agentSessionRevoked.StatusCode == HttpStatusCode.Unauthorized,
                        "active Agentic session token is immediately revoked by Emergency Kill Switch");
                using (var agentLoginBlocked = await PostRelay(new NestCommand("login", "normaluser", "long-valid-password-1")))
                    Check(agentLoginBlocked.StatusCode == HttpStatusCode.Forbidden,
                        "Agentic account login is blocked with 403 while Emergency Kill Switch is active");
                using (var feedOff = await PostRelay(new NestCommand("message-feed"), humanToken))
                    Check(feedOff.StatusCode == HttpStatusCode.Forbidden,
                        "message-feed returns 403 for human user after disabling Agentic");
                using (var humanListStillOk = await PostRelay(new NestCommand("list"), humanToken))
                    Check(humanListStillOk.StatusCode == HttpStatusCode.OK,
                        "human remote desktop session stays 200 OK while Emergency Kill Switch is active");
                using (var wgKilled = await PostRelay(new NestCommand("host-wg-register", HostId: host.Id,
                    WireGuard: new NestWireGuardCommand("register", hostWgPub, "10.0.0.5", 443)), host.HostKey))
                {
                    var wgReply = await wgKilled.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
                    Check(wgKilled.StatusCode == HttpStatusCode.OK && wgReply?.WireGuard?.Enabled == false &&
                          wgReply.WireGuard.AssignedIpv4 is null && (wgReply.WireGuard.Peers?.Length ?? 0) == 0,
                        "host-wg-register instructs Host to tear down WireGuardNT (Enabled=false, empty peers)");
                }
                using (var wgUserBlocked = await PostRelay(new NestCommand("wireguard",
                    WireGuard: new NestWireGuardCommand("register", Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey))), humanToken))
                    Check(wgUserBlocked.StatusCode == HttpStatusCode.Forbidden,
                        "user WireGuard registration is blocked with 403 while WireGuardNT kill switch is active");
                using (var wgAdminList = await PostAdmin("/admin/wireguard", new NestWireGuardCommand("list")))
                {
                    var wgReply = await wgAdminList.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
                    Check(wgAdminList.StatusCode == HttpStatusCode.OK && wgReply?.WireGuard?.Enabled == false,
                        "admin WireGuard list stays readable during kill switch and reports Enabled=false");
                }

                // Restore normal operations via Emergency Kill Switch and verify recovery
                using (var restoreResp = await PostAdmin("/admin/deployments",
                    new DeploymentCommand("emergency-kill", AgenticEnabled: true, WireGuardEnabled: true)))
                {
                    var depReply = await restoreResp.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json);
                    Check(restoreResp.StatusCode == HttpStatusCode.OK && depReply?.AgenticEnabled == true && depReply?.WireGuardEnabled == true,
                        "emergency-kill restores WireGuardNT and Agentic cleanly");
                }
                using (var wgRestored = await PostRelay(new NestCommand("host-wg-register", HostId: host.Id,
                    WireGuard: new NestWireGuardCommand("register", hostWgPub, "10.0.0.5", 443)), host.HostKey))
                {
                    var wgReply = await wgRestored.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
                    Check(wgRestored.StatusCode == HttpStatusCode.OK && wgReply?.WireGuard?.Enabled == true &&
                          wgReply.WireGuard.AssignedIpv4 == wgAssignedIp,
                        "host-wg-register restores Enabled=true with the same stable IPv4 after kill switch reset");
                }
                using (var agentLoginRestored = await PostRelay(new NestCommand("login", "normaluser", "long-valid-password-1")))
                    Check(agentLoginRestored.StatusCode == HttpStatusCode.OK,
                        "Agentic account can sign in again after normal operations are restored");

                // Leave Agentic OFF before legacy check below
                using (var disableResp = await PostAdmin("/admin/deployments", new DeploymentCommand("agentic", AgenticEnabled: false)))
                    Check(disableResp.StatusCode == HttpStatusCode.OK, "disable Agentic before legacy test");
            }
            finally { await app.StopAsync(); await app.DisposeAsync(); }

            // 2. Existing legacy Nest upgrade (AgenticEnabled == null) auto-preserves ON when Codex/Collaboration account exists
            var legacyConfig = EndpointConfig.Load(configPath) with { AgenticEnabled = null };
            legacyConfig.Save(configPath);
            int legacyRelay = FreePort(), legacyAdmin;
            do { legacyAdmin = FreePort(); } while (legacyAdmin == legacyRelay);
            var legacyApp = new RelayServer(configPath).Create("127.0.0.1", legacyRelay, legacyAdmin,
                viewerDownloadPath: viewerPath, setupDownloadPath: setupPath, hostDownloadPath: hostPath, signViewer: () => { });
            await legacyApp.StartAsync();
            try
            {
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{legacyAdmin}/admin/deployments")
                {
                    Content = JsonContent.Create(new DeploymentCommand("status"), options: Wire.Json)
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", legacyConfig.AdminKey);
                using var resp = await http.SendAsync(req);
                var status = await resp.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json);
                Check(resp.StatusCode == HttpStatusCode.OK && status?.AgenticEnabled == true,
                    "existing Nest with legacy Agentic/Codex account auto-preserves AgenticEnabled=true on upgrade");
            }
            finally { await legacyApp.StopAsync(); await legacyApp.DisposeAsync(); }

            Console.WriteLine($"Nest Agentic optional component self-test passed: {passed} checks.");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
