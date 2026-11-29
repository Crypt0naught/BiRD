using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestQuicRelaySelfTest
{
    internal static async Task Run()
    {
        if (!QuicTransport.IsSupported)
            throw new PlatformNotSupportedException("MsQuic is not supported on this machine.");

        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("FAIL: " + label);
            passed++;
            Console.WriteLine("PASS " + label);
        }

        string root = Path.Combine(Path.GetTempPath(), "brd-quic-relay-test-" + Guid.NewGuid().ToString("N"));
        string hostDir = Path.Combine(root, "host");
        Identity.ProtectDirectory(root);
        Identity.ProtectDirectory(hostDir);
        try
        {
            int relayPort = FreePort(), adminPort, hostPort;
            do { adminPort = FreePort(); } while (adminPort == relayPort);
            do { hostPort = FreePort(); } while (hostPort == relayPort || hostPort == adminPort);

            string configPath = Path.Combine(root, "endpoint.json");
            var enrollment = new Enrollment("quic-relay-host", "Desktop-QUIC", EndpointConfig.NewKey(), EndpointConfig.NewKey(),
                MachineKind: "physical", EnrolledAt: DateTimeOffset.UtcNow);
            var config = new EndpointConfig(EndpointConfig.NewKey(), [enrollment], [], []);
            config.Save(configPath);

            var app = new RelayServer(configPath).Create("127.0.0.1", relayPort, adminPort);
            await app.StartAsync();
            try
            {
                // 1. Verify /relay/quic-info advertises enabled QUIC relay + pinned SHA-256 fingerprint
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
                var info = await http.GetFromJsonAsync<QuicRelayInfo>($"http://127.0.0.1:{relayPort}/relay/quic-info", Wire.Json);
                Check(info is { Enabled: true, Fingerprint.Length: 64 } && info.Port == relayPort && info.Alpn == "bird-quic-relay-v1",
                    "/relay/quic-info advertises enabled Nest QUIC relay with pinned SHA-256");

                // 2. Start real Host punching OUTBOUND to Nest Relay (ZERO inbound UDP ports on Host!)
                var hostSettings = Identity.Create(hostDir, hostPort);
                string relayWsUrl = $"ws://127.0.0.1:{relayPort}/relay";
                var hostEndpoint = new CloudEndpoint("TestNest", relayWsUrl, enrollment.Id, enrollment.HostKey);
                var viewerEndpoint = hostEndpoint with { Key = enrollment.ViewerKey };
                File.WriteAllText(CloudTransport.SettingsPath(hostDir),
                    JsonSerializer.Serialize(new CloudHostSettings([hostEndpoint]), Wire.Json));

                var host = new Host(hostDir, IPAddress.Loopback, synthetic: true, awake: false, jiggle: false) { HeadlessRelayOnly = true };
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                bool hostQuicConnected = false;
                var hostTask = host.Run(stop.Token, msg =>
                {
                    if (msg.Contains("QUIC relay outbound connected", StringComparison.Ordinal))
                        hostQuicConnected = true;
                });

                // Wait up to 8s for Host to punch outbound QUIC to Nest Relay
                var waitSw = Stopwatch.StartNew();
                while (!hostQuicConnected && waitSw.Elapsed < TimeSpan.FromSeconds(8))
                    await Task.Delay(100, stop.Token);
                Check(hostQuicConnected, "Host punched outbound QUIC to Nest Relay (ephemeral UDP port; zero host inbound UDP)");
                await Task.Delay(250, stop.Token);

                // 3. Viewer connects via Cloud route -> meets Host at Nest Relay over QUIC (MsQuic) with end-to-end pinned TLS!
                CloudTransport.ClearQuicRelayInfoCache();
                var cloudConn = new Connection("127.0.0.1", hostPort, hostSettings.Fingerprint, hostSettings.Token)
                {
                    Cloud = [viewerEndpoint],
                    Route = "cloud"
                };

                var connSw = Stopwatch.StartNew();
                await using (var remote = await Remote.Open(cloudConn, stop.Token))
                {
                    connSw.Stop();
                    Check(remote.UsesRelay && remote.UsesQuic,
                        $"Viewer met Host at Nest Relay over QUIC ({connSw.Elapsed.TotalMilliseconds:F1} ms)");
                    var st = await remote.Call(new Request("status"), stop.Token);
                    Check(st.TryGetProperty("synthetic", out var syn) && syn.ValueKind == JsonValueKind.True,
                        "End-to-end pinned TLS RPC succeeded over Nest QUIC Relay");
                }

                // 4. Mismatched Host TLS fingerprint MUST still fail closed over QUIC Relay
                bool badPinRejected = false;
                try
                {
                    await using var _ = await Remote.Open(cloudConn with { Fingerprint = new string('E', 64) }, stop.Token);
                }
                catch (HostIdentityException) { badPinRejected = true; }
                Check(badPinRejected, "Mismatched Host certificate fingerprint rejected end-to-end over QUIC Relay");

                // 5. WebSocket fallback (Android Phone / Perch TV / portable viewer) works simultaneously on the same Nest + Host!
                await using (var wsRemote = await Remote.OpenTcpOnlyForTest(cloudConn, stop.Token))
                {
                    Check(wsRemote.UsesRelay && !wsRemote.UsesQuic,
                        "WebSocket TCP fallback works seamlessly alongside QUIC Relay (Android/Perch TV safe)");
                    var st = await wsRemote.Call(new Request("status"), stop.Token);
                    Check(st.TryGetProperty("synthetic", out var syn) && syn.ValueKind == JsonValueKind.True,
                        "RPC over WebSocket fallback succeeded simultaneously");
                }

                // 6. WireGuard-mesh-only admission filter rejects WAN and non-WG LAN IPs while allowing 10.214.0.0/16 & loopback
                Check(RelayServer.IsAllowedQuicPeerAddress(IPAddress.Parse("10.214.0.5"), "10.214.0.0/16"),
                    "QUIC admission accepts authenticated WireGuard mesh IP (10.214.0.5)");
                Check(RelayServer.IsAllowedQuicPeerAddress(IPAddress.Loopback, "10.214.0.0/16"),
                    "QUIC admission accepts loopback");
                Check(!RelayServer.IsAllowedQuicPeerAddress(IPAddress.Parse("198.51.100.42"), "10.214.0.0/16"),
                    "QUIC admission rejects public WAN IP");
                Check(!RelayServer.IsAllowedQuicPeerAddress(IPAddress.Parse("192.168.10.99"), "10.214.0.0/16"),
                    "QUIC admission rejects non-WireGuard LAN IP");
                Check(RelayServer.ResolveQuicBindAddress("127.0.0.1").Equals(IPAddress.Loopback),
                    "QUIC listener preserves loopback bind for local-only endpoints");
                Check(RelayServer.ResolveQuicBindAddress("192.168.10.174").Equals(IPAddress.Any),
                    "QUIC listener binds IPAddress.Any when TCP listen IP is a LAN proxy IP so WireGuard mesh traffic is received");

                // 7. Emergency Kill Switch disables QUIC Relay immediately (while keeping WebSocket fallback online), then restores cleanly
                using (var killReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin/deployments")
                {
                    Content = JsonContent.Create(new DeploymentCommand("quic-relay", QuicRelayEnabled: false), options: Wire.Json)
                })
                {
                    killReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.AdminKey);
                    using var killResp = await http.SendAsync(killReq);
                    var dep = await killResp.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json);
                    Check(killResp.IsSuccessStatusCode && dep?.QuicRelayEnabled == false,
                        "Emergency Kill Switch disables QUIC Relay live via /admin/deployments");
                }
                var infoOff = await http.GetFromJsonAsync<QuicRelayInfo>($"http://127.0.0.1:{relayPort}/relay/quic-info", Wire.Json);
                Check(infoOff is { Enabled: false }, "/relay/quic-info reports Enabled=false after QUIC Kill Switch");
                CloudTransport.ClearQuicRelayInfoCache();
                await using (var wsFallbackAfterKill = await Remote.Open(cloudConn, stop.Token))
                {
                    Check(wsFallbackAfterKill.UsesRelay && !wsFallbackAfterKill.UsesQuic,
                        "Viewer automatically falls back to WebSocket TCP while QUIC Relay is killed");
                }

                using (var restoreReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin/deployments")
                {
                    Content = JsonContent.Create(new DeploymentCommand("quic-relay", QuicRelayEnabled: true), options: Wire.Json)
                })
                {
                    restoreReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.AdminKey);
                    using var restoreResp = await http.SendAsync(restoreReq);
                    var dep = await restoreResp.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json);
                    Check(restoreResp.IsSuccessStatusCode && dep?.QuicRelayEnabled == true,
                        "Emergency Kill Switch restores QUIC Relay live");
                }
                var infoOn = await http.GetFromJsonAsync<QuicRelayInfo>($"http://127.0.0.1:{relayPort}/relay/quic-info", Wire.Json);
                Check(infoOn is { Enabled: true, Fingerprint.Length: 64 }, "/relay/quic-info reports Enabled=true again after restore");

                // 8. Excess QUIC host standby slots beyond per-host fairShare+2 return explicit Reply(false) cleanly (no spin / no self-ban)
                await using (var capConn = await QuicTransport.ConnectConnectionAsync("127.0.0.1", relayPort, infoOn!.Fingerprint, stop.Token, QuicTransport.RelayProtocol))
                {
                    var heldStreams = new List<QuicTransportStream>();
                    bool sawCleanDeferredReply = false;
                    try
                    {
                        for (int attempt = 0; attempt < 20; attempt++)
                        {
                            var raw = await capConn.OpenOutboundStreamAsync(System.Net.Quic.QuicStreamType.Bidirectional, stop.Token);
                            var qs = new QuicTransportStream(capConn, raw, ownsConnection: false);
                            await Wire.Write(qs, new CloudHello("host", enrollment.Id, enrollment.HostKey), stop.Token);
                            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                            probeCts.CancelAfter(TimeSpan.FromMilliseconds(250));
                            try
                            {
                                var reply = await Wire.Read<Reply>(qs, CloudTransport.MaxHelloSize, probeCts.Token);
                                if (!reply.Ok)
                                {
                                    sawCleanDeferredReply = true;
                                    await qs.DisposeAsync();
                                    break;
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                // Accepted as standby (waiting for viewer match)
                                heldStreams.Add(qs);
                            }
                        }
                    }
                    finally
                    {
                        foreach (var qs in heldStreams)
                        {
                            try { await qs.DisposeAsync(); } catch { }
                        }
                    }
                    Check(sawCleanDeferredReply, "Excess QUIC standby slot returns explicit Reply(false) instead of abrupt EOF spin");
                }

                stop.Cancel();
                try { await hostTask; } catch (OperationCanceledException) { }
            }
            finally { await app.StopAsync(); await app.DisposeAsync(); }

            Console.WriteLine($"Nest outbound QUIC relay self-test passed: {passed} checks.");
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
