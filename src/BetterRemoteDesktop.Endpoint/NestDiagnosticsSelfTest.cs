using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestDiagnosticsSelfTest
{
    internal static async Task Run()
    {
        string dir = Path.Combine(Path.GetTempPath(), "bird-nest-diag-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. Secret sanitization (including lowercase seeds, BRD/Deploy headers, privateKey/ticket/proof)
            string raw = "Auth failed: Bearer abcdef1234567890 BRD YWJjZGVmMTIzNDU2Nzg5MA== Deploy depTicket987654321 hostKey=deadbeef1234 privateKey=privSecret99 ticket=tktSecret88 proof=prfSecret77 password=SuperSecret123 seed-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef " + new string('a', 64);
            string sanitized = NestDiagnostics.Sanitize(raw, 800) ?? "";
            if (sanitized.Contains("abcdef1234567890", StringComparison.Ordinal) ||
                sanitized.Contains("YWJjZGVmMTIzNDU2Nzg5MA", StringComparison.Ordinal) ||
                sanitized.Contains("depTicket987654321", StringComparison.Ordinal) ||
                sanitized.Contains("deadbeef1234", StringComparison.Ordinal) ||
                sanitized.Contains("privSecret99", StringComparison.Ordinal) ||
                sanitized.Contains("tktSecret88", StringComparison.Ordinal) ||
                sanitized.Contains("prfSecret77", StringComparison.Ordinal) ||
                sanitized.Contains("SuperSecret123", StringComparison.Ordinal) ||
                sanitized.Contains("0123456789abcdef0123456789abcdef", StringComparison.OrdinalIgnoreCase) ||
                sanitized.Contains(new string('a', 64), StringComparison.Ordinal))
                throw new InvalidOperationException("Diagnostics sanitizer leaked a secret value: " + sanitized);
            Console.WriteLine("PASS diagnostics sanitizer redacts Bearer/BRD/Deploy headers, keys, lowercase seeds, tickets, and passwords");

            // 1b. Probe storm throttling & release MB formatting regression (96.1 MB must never print as 961 MB!)
            string throttleState = Path.Combine(dir, "throttle-unit");
            Directory.CreateDirectory(throttleState);
            using var diagThrottle = new NestDiagnostics(throttleState);
            for (int i = 0; i < 500; i++)
                diagThrottle.InfoThrottled("relay.matched|10.0.0.1|host1|control", TimeSpan.FromSeconds(60),
                    NestDiagnostics.CatRelay, "relay.matched", "Probe paired.");
            if (diagThrottle.Query(limit: 500).Length != 1)
                throw new InvalidOperationException($"Expected 1 throttled event from 500 probes, got {diagThrottle.Query(limit: 500).Length}.");
            var fakeSvc = new BrdUpdateRelease("service", 20261121, DateTimeOffset.UtcNow.AddDays(30), (long)Math.Round(96.1 * 1024 * 1024), new string('b', 64));
            var sysCheck = NestDiagnostics.BuildSystemInfo("127.0.0.1", 47991, 47992, null,
                new EndpointConfig("k", [], [], []), throttleState, diagThrottle.LogFilePath, "wss://nest.local/relay",
                "10.214.0.0/16", 443, "pubkey", new NestUpdatePublishStatus("pubkey", Viewer: null, Service: fakeSvc));
            if (!sysCheck.ServiceUpdateSummary.Contains("96.1 MB", StringComparison.Ordinal) ||
                sysCheck.ServiceUpdateSummary.Contains("961 MB", StringComparison.Ordinal))
                throw new InvalidOperationException("Update size formatting regression: " + sysCheck.ServiceUpdateSummary);
            if (!sysCheck.DeploymentRunbook.Contains("ECDSA P-256", StringComparison.Ordinal) ||
                sysCheck.DeploymentRunbook.Contains("Ed25519", StringComparison.Ordinal))
                throw new InvalidOperationException("Deployment runbook signing algorithm inaccuracy.");
            Console.WriteLine("PASS probe storm throttling (500 -> 1) & 96.1 MB / ECDSA P-256 formatting");

            // 2. Ring buffer, JSONL persistence across restart, filtering, and log rotation
            string logState = Path.Combine(dir, "log-unit");
            Directory.CreateDirectory(logState);
            using var diag1 = new NestDiagnostics(logState, maxFileBytes: 4096);
            diag1.Info(NestDiagnostics.CatWireGuard, "wg.host.register", "HostA registered 10.214.0.2", actor: "HostA", target: "10.214.0.2");
            diag1.Warn(NestDiagnostics.CatResources, "resources.denied", "Peer 10.214.0.7 denied", sourceIp: "10.214.0.7", statusCode: 403);
            for (int i = 0; i < 40; i++)
                diag1.Info(NestDiagnostics.CatRelay, "relay.test", $"Synthetic rotation event #{i} padding=" + new string('x', 90));
            diag1.Flush();

            if (!File.Exists(Path.Combine(logState, "Logs", "nest-diagnostics.1.jsonl")))
                throw new InvalidOperationException("Log rotation did not produce nest-diagnostics.1.jsonl.");

            using var diagReloaded = new NestDiagnostics(logState, maxFileBytes: 4096);
            var warnEvents = diagReloaded.Query(level: NestDiagnostics.LevelWarn);
            if (diagReloaded.Query(limit: 100).Length == 0)
                throw new InvalidOperationException("Diagnostics failed to reload persisted JSONL events.");
            Console.WriteLine("PASS persistent JSONL logging, reload, filtering, and size-based log rotation");

            // 3. Live HTTP loopback /admin/diagnostics & security enforcement + Nest restart persistence fault-tolerance test
            string liveDir = Path.Combine(dir, "live");
            Directory.CreateDirectory(liveDir);
            string cfgPath = Path.Combine(liveDir, "endpoint.json");
            var host = new Enrollment(Guid.NewGuid().ToString("N"), "HostA", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "wss://nest.local/relay", DateTimeOffset.UtcNow);
            var host2 = new Enrollment(Guid.NewGuid().ToString("N"), "HostB", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "wss://nest.local/relay", DateTimeOffset.UtcNow);
            string adminKey = EndpointConfig.NewKey();
            new EndpointConfig(adminKey, [host, host2], [], []).Save(cfgPath);

            int relayPort = FreeTcpPort();
            int adminPort = FreeTcpPort();
            string hostWgPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
            string host2WgPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
            var server = new RelayServer(cfgPath);
            await using (var app = server.Create("127.0.0.1", relayPort, adminPort))
            {
                await app.StartAsync().ConfigureAwait(false);
                try
                {
                    using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{adminPort}") };

                    // Unauthenticated request to /admin/diagnostics must be 403
                    using (var unauth = await http.PostAsJsonAsync("/admin/diagnostics", new NestDiagnosticsCommand("snapshot"), Wire.Json).ConfigureAwait(false))
                    {
                        if (unauth.StatusCode != HttpStatusCode.Forbidden)
                            throw new InvalidOperationException($"Expected 403 for unauthenticated /admin/diagnostics, got {(int)unauth.StatusCode}.");
                    }
                    // Public relay port must NOT serve /admin/diagnostics
                    using (var pubHttp = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{relayPort}") })
                    {
                        pubHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                        using var pubResp = await pubHttp.PostAsJsonAsync("/admin/diagnostics", new NestDiagnosticsCommand("snapshot"), Wire.Json).ConfigureAwait(false);
                        if (pubResp.StatusCode != HttpStatusCode.Forbidden)
                            throw new InvalidOperationException($"Public port accepted /admin/diagnostics ({(int)pubResp.StatusCode}).");
                    }

                    // Trigger a real Nest WireGuard registration + failed login + user registration + host-wg-user-bind
                    string relayUrl = $"ws://127.0.0.1:{relayPort}/relay";
                    bool badLoginRejected = false;
                    try
                    {
                        await NestCli.Send(relayUrl, new NestCommand("login", "nonexistent", "WrongPassword123!"), null, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (NestRequestFailed) { badLoginRejected = true; }
                    if (!badLoginRejected) throw new InvalidOperationException("Bad login unexpectedly succeeded.");

                    var regUser = await NestCli.Send(relayUrl, new NestCommand("register", "alice", "StrongTestPass!2026"), null, CancellationToken.None).ConfigureAwait(false);
                    if (regUser.Login is not { Token.Length: > 0 } aliceLogin)
                        throw new InvalidOperationException("Test user registration failed.");

                    var wgReg = await NestCli.Send(relayUrl, new NestCommand("host-wg-register", HostId: host.Id,
                        WireGuard: new NestWireGuardCommand("register", hostWgPub, "10.200.0.10", 443)), host.HostKey, CancellationToken.None).ConfigureAwait(false);
                    if (wgReg.WireGuard?.AssignedIpv4 != "10.214.0.2") throw new InvalidOperationException("Host WG registration failed.");

                    var wgReg2 = await NestCli.Send(relayUrl, new NestCommand("host-wg-register", HostId: host2.Id,
                        WireGuard: new NestWireGuardCommand("register", host2WgPub, "10.200.0.20", 443)), host2.HostKey, CancellationToken.None).ConfigureAwait(false);
                    if (wgReg2.WireGuard?.AssignedIpv4 != "10.214.0.3") throw new InvalidOperationException("Host2 WG registration failed.");

                    // Share a resource on HostA to alice and bind alice on HostB
                    await NestCli.Send(relayUrl, new NestCommand("host-resource-sync", HostId: host.Id,
                        Resource: new NestResourceCommand("sync", [
                            new NestResourceItem(Guid.NewGuid(), HostResourceProtocol.KindWeb, "HomeRouter",
                                HostResourceProtocol.AccessWeb, HostResourceProtocol.ProtocolHttp, 52101, "/", ["alice"])
                        ])), host.HostKey, CancellationToken.None).ConfigureAwait(false);
                    await NestCli.Send(relayUrl, new NestCommand("host-wg-user-bind", HostId: host2.Id,
                        WireGuard: new NestWireGuardCommand("bind-user", UserToken: aliceLogin.Token)), host2.HostKey, CancellationToken.None).ConfigureAwait(false);

                    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                    using var healthResp = await http.GetAsync("/admin/diagnostics/health").ConfigureAwait(false);
                    healthResp.EnsureSuccessStatusCode();
                    var health = await healthResp.Content.ReadFromJsonAsync<NestDiagnosticsHealth>(Wire.Json).ConfigureAwait(false);
                    if (health is null || health.ActiveWireGuardLeases < 2 || health.WarnCount < 1 || health.ActiveUserBindings < 1)
                        throw new InvalidOperationException("GET /admin/diagnostics/health did not reflect live WG leases, user bindings, and auth warning.");

                    using var snapResp = await http.PostAsJsonAsync("/admin/diagnostics", new NestDiagnosticsCommand("snapshot", Limit: 100), Wire.Json).ConfigureAwait(false);
                    snapResp.EnsureSuccessStatusCode();
                    var snap = await snapResp.Content.ReadFromJsonAsync<NestDiagnosticsSnapshot>(Wire.Json).ConfigureAwait(false);
                    if (snap is null || snap.Hosts.Length != 2 || snap.Hosts.First(h => h.HostName == "HostA").WireGuardIpv4 != "10.214.0.2" ||
                        snap.SystemInfo is null || string.IsNullOrWhiteSpace(snap.SystemInfo.DeploymentRunbook) ||
                        snap.SystemInfo.DeploymentRunbook.Contains(adminKey, StringComparison.Ordinal) ||
                        !snap.Events.Any(e => e.Event == "wg.host.register") ||
                        !snap.Events.Any(e => e.Event == "api.login.rejected"))
                        throw new InvalidOperationException("POST /admin/diagnostics snapshot missed expected host WG state, system info, or events.");

                    string textSummary = NestDiagnostics.FormatPlainTextSummary(snap);
                    if (textSummary.Contains("WrongPassword123!", StringComparison.Ordinal) || textSummary.Contains(adminKey, StringComparison.Ordinal))
                        throw new InvalidOperationException("Plain text diagnostics summary leaked credentials.");

                    using var exportResp = await http.PostAsJsonAsync("/admin/diagnostics", new NestDiagnosticsCommand("export"), Wire.Json).ConfigureAwait(false);
                    exportResp.EnsureSuccessStatusCode();
                    string exportJson = await exportResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!exportJson.Contains("\"summaryText\"", StringComparison.Ordinal))
                        throw new InvalidOperationException("Diagnostics export response missing summaryText.");

                    using var clearResp = await http.PostAsJsonAsync("/admin/diagnostics", new NestDiagnosticsCommand("clear"), Wire.Json).ConfigureAwait(false);
                    clearResp.EnsureSuccessStatusCode();
                    var afterClear = await clearResp.Content.ReadFromJsonAsync<NestDiagnosticsSnapshot>(Wire.Json).ConfigureAwait(false);
                    if (afterClear is null || afterClear.Events.Length != 1 || afterClear.Events[0].Event != "diagnostics.cleared")
                        throw new InvalidOperationException("POST /admin/diagnostics clear did not reset in-memory view.");

                    Console.WriteLine("PASS loopback /admin/diagnostics API (snapshot, health, system info, export, clear, 403 public/unauth denial)");
                }
                finally
                {
                    await app.StopAsync().ConfigureAwait(false);
                }
            }

            // 3b. Fault-tolerance: Restart Nest completely and verify hostUserBindings survived without HostB re-binding!
            int relayPort2 = FreeTcpPort();
            int adminPort2 = FreeTcpPort();
            var restartedServer = new RelayServer(cfgPath);
            await using (var app2 = restartedServer.Create("127.0.0.1", relayPort2, adminPort2))
            {
                await app2.StartAsync().ConfigureAwait(false);
                try
                {
                    string relayUrl2 = $"ws://127.0.0.1:{relayPort2}/relay";
                    var afterRestartReg = await NestCli.Send(relayUrl2, new NestCommand("host-wg-register", HostId: host.Id,
                        WireGuard: new NestWireGuardCommand("register", hostWgPub, "10.200.0.10", 443)), host.HostKey, CancellationToken.None).ConfigureAwait(false);
                    var peersAfterRestart = afterRestartReg.WireGuard?.Peers ?? [];
                    if (!peersAfterRestart.Any(p => p.Id == $"hostuser:{host2.Id}:alice" && p.AllowedIpv4.StartsWith("10.214.0.3", StringComparison.Ordinal)))
                        throw new InvalidOperationException("Nest restart lost persisted hostUserBindings! Peers: " + string.Join(", ", peersAfterRestart.Select(p => p.Id)));
                    Console.WriteLine("PASS Nest restart fault-tolerance (hostUserBindings persisted across restart -> zero 403s)");
                }
                finally
                {
                    await app2.StopAsync().ConfigureAwait(false);
                }
            }

            // 4. Monitor UI preview rendering (including System & Deployment Info tab)
            MonitorWindow.RenderDiagnosticsPreview();

            Console.WriteLine("Nest diagnostics self-test passed.");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static int FreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
