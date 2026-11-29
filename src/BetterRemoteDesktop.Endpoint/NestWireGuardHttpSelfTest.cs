using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

// Real loopback HTTP + TLS + Embedded SSH + WireGuard control-plane end-to-end & fault-tolerance test.
internal static class NestWireGuardHttpSelfTest
{
    internal static async Task Run(string? pythonPath, string? workerPath)
    {
        string dir = Path.Combine(Path.GetTempPath(), "bird-e2e-wg-ssh-" + Guid.NewGuid().ToString("N"));
        string nestDir = Path.Combine(dir, "nest");
        string hostDir = Path.Combine(dir, "host");
        string sshRoot = Path.Combine(dir, "ssh-root");
        Directory.CreateDirectory(nestDir);
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(sshRoot);

        try
        {
            int relayPort = PickFreePort();
            int adminPort = PickFreePort();
            string relayUrl = $"ws://127.0.0.1:{relayPort}/relay";

            var hostEnrollment = new Enrollment(
                Guid.NewGuid().ToString("N"), "TestHost-E2E",
                EndpointConfig.NewKey(), EndpointConfig.NewKey(),
                "physical", relayUrl, DateTimeOffset.UtcNow);
            string endpointJson = Path.Combine(nestDir, "endpoint.json");
            var endpointConfig = new EndpointConfig(EndpointConfig.NewKey(), [hostEnrollment], [], []) { LocalOnly = true };
            endpointConfig.Save(endpointJson);

            using var serverStop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var app = new RelayServer(endpointJson).Create("127.0.0.1", relayPort, adminPort);
            await app.StartAsync(serverStop.Token);
            try
            {

            // 1. Register alice & bob over real HTTP against Nest.
            var aliceReply = await NestCli.Send(relayUrl, new NestCommand("register", "alice-e2e", "StrongPass1234!"), null, serverStop.Token);
            var bobReply = await NestCli.Send(relayUrl, new NestCommand("register", "bob-e2e", "StrongPass1234!"), null, serverStop.Token);
            string aliceToken = aliceReply.Login!.Token;
            string bobToken = bobReply.Login!.Token;

            // 2. Host registers WireGuard on UDP 443 over real HTTP; 51820 must fail with 400.
            string hostWgPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
            string aliceWgPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
            string bobWgPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);

            bool port51820Denied = false;
            try
            {
                await NestCli.Send(relayUrl, new NestCommand("host-wg-register", HostId: hostEnrollment.Id,
                    WireGuard: new NestWireGuardCommand("register", hostWgPub, "127.0.0.1", 51820)), hostEnrollment.HostKey, serverStop.Token);
            }
            catch (NestRequestFailed ex) when (ex.Status == HttpStatusCode.BadRequest) { port51820Denied = true; }
            if (!port51820Denied) throw new InvalidOperationException("Nest HTTP did not reject UDP 51820.");

            var hostWg = await NestCli.Send(relayUrl, new NestCommand("host-wg-register", HostId: hostEnrollment.Id,
                WireGuard: new NestWireGuardCommand("register", hostWgPub, "127.0.0.1", 443)), hostEnrollment.HostKey, serverStop.Token);
            if (hostWg.WireGuard?.AssignedIpv4 != "10.214.0.2" || hostWg.WireGuard.DefaultUdpPort != 443)
                throw new InvalidOperationException("Host HTTP WireGuard registration did not assign 10.214.0.2 on UDP 443.");

            // 3. Before grant: neither alice nor bob sees the Host peer.
            var alicePreGrant = await NestCli.Send(relayUrl, new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("register", aliceWgPub, DeviceId: "workstation")), aliceToken, serverStop.Token);
            var bobPreGrant = await NestCli.Send(relayUrl, new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("register", bobWgPub, DeviceId: "workstation")), bobToken, serverStop.Token);
            if (alicePreGrant.WireGuard?.Peers?.Length != 0 || bobPreGrant.WireGuard?.Peers?.Length != 0)
                throw new InvalidOperationException("Ungranted users saw WireGuard host peers over HTTP.");

            // 4. Start real Host with enrollment + optional Embedded SSH, check in with Nest, and grant ONLY alice!
            var hostSettings = Identity.Create(hostDir, PickFreePort());
            var cloudEndpoint = new CloudEndpoint("TestNest", relayUrl, hostEnrollment.Id, hostEnrollment.HostKey);
            var viewerEndpoint = cloudEndpoint with { Key = hostEnrollment.ViewerKey };
            File.WriteAllText(CloudTransport.SettingsPath(hostDir),
                System.Text.Json.JsonSerializer.Serialize(new CloudHostSettings([cloudEndpoint]), Wire.Json));
            File.WriteAllText(Path.Combine(hostDir, "cloud-viewers.json"),
                System.Text.Json.JsonSerializer.Serialize(new CloudHostSettings([viewerEndpoint]), Wire.Json));

            var target = new BirdSeedTarget("127.0.0.1", hostSettings.Port, hostSettings.Fingerprint);
            await NestCli.Send(relayUrl, new NestCommand("host-register", HostId: hostEnrollment.Id,
                Target: target, HostKind: "desktop", RelayUrl: relayUrl), hostEnrollment.HostKey, serverStop.Token);

            // Grant alice access via Nest Admin HTTP API.
            using (var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }))
            {
                string adminKey = EndpointConfig.Load(endpointJson).AdminKey;
                using var grantReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin/seeds")
                {
                    Content = System.Net.Http.Json.JsonContent.Create(new NestCommand("grant-access", Username: "alice-e2e", HostId: hostEnrollment.Id), options: Wire.Json)
                };
                grantReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminKey);
                using var grantRes = await http.SendAsync(grantReq, serverStop.Token);
                grantRes.EnsureSuccessStatusCode();
            }

            // 5. After grant: alice sees Host peer on UDP 443, bob still sees 0, Host sees ONLY alice!
            var alicePeers = await NestCli.Send(relayUrl, new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("peers", DeviceId: "workstation")), aliceToken, serverStop.Token);
            var bobPeers = await NestCli.Send(relayUrl, new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("peers", DeviceId: "workstation")), bobToken, serverStop.Token);
            var hostPeers = await NestCli.Send(relayUrl, new NestCommand("host-wg-register", HostId: hostEnrollment.Id,
                WireGuard: new NestWireGuardCommand("register", hostWgPub, "127.0.0.1", 443)), hostEnrollment.HostKey, serverStop.Token);

            if (alicePeers.WireGuard?.Peers is not [{ AllowedIpv4: "10.214.0.2", EndpointPort: 443 }])
                throw new InvalidOperationException("Granted alice did not receive WireGuard host peer over HTTP.");
            if (bobPeers.WireGuard?.Peers?.Length != 0)
                throw new InvalidOperationException("Ungranted bob unexpectedly saw WireGuard host peer.");
            if (hostPeers.WireGuard?.Peers is not [{ Id: "user:alice-e2e:workstation", AllowedIpv4: "10.214.0.3" }])
                throw new InvalidOperationException("Host did not receive exact granted alice peer.");

            // 6. Full live Host + Embedded SSH + real Nest ControlProof end-to-end (when Python worker provided).
            bool sshVerified = false;
            if (!string.IsNullOrWhiteSpace(pythonPath) && !string.IsNullOrWhiteSpace(workerPath))
            {
                string keygen = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
                string hostSshKey = Path.Combine(dir, "host_ed25519");
                string aliceSshKey = Path.Combine(dir, "alice_ed25519");
                RunKeygen(keygen, hostSshKey);
                RunKeygen(keygen, aliceSshKey);
                string alicePub = File.ReadAllText(aliceSshKey + ".pub").Trim();

                string sid = WindowsIdentity.GetCurrent().User!.Value;
                Guid agentId = Guid.NewGuid();
                int sshPort = PickFreeHighPort();
                var sshConfig = new EmbeddedSsh.Configuration(
                    Path.GetFullPath(pythonPath), Path.GetFullPath(workerPath),
                    EmbeddedSsh.ComputeSha256(Path.GetFullPath(pythonPath)),
                    SshConfigurationStore.ComputeWorkerHashes(Path.GetFullPath(workerPath)),
                    hostSshKey, hostEnrollment.Id, sid, "127.0.0.1", sshPort,
                    [new EmbeddedSsh.Enrollment(agentId, new Uri(NestProtocol.AccountUri(relayUrl).AbsoluteUri).AbsoluteUri,
                        "alice-e2e", hostEnrollment.Id, sid, alicePub, ["shell", "sftp"], sshRoot,
                        DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), "e2e-gen-1")]);

                using var hostStop = CancellationTokenSource.CreateLinkedTokenSource(serverStop.Token);
                var host = new Host(hostDir, IPAddress.Loopback, true, false, false, false)
                {
                    SshConfiguration = sshConfig
                };
                var hostTask = host.Run(hostStop.Token);
                try
                {
                    // Wait briefly for Host TLS + Embedded SSH startup.
                    var conn = new Connection("127.0.0.1", hostSettings.Port, hostSettings.Fingerprint, hostSettings.Token);
                    await WaitForEmbeddedSshReady(conn, hostStop.Token);

                    // Alice runs real ssh-shell using REAL Nest ControlProof issued by Nest HTTP!
                    int shellCode = await SshClient.RunAuthorized(
                        conn, agentId, "ssh-shell", aliceSshKey, "cmd.exe /c echo E2E_NEST_SSH_OK", "",
                        async (challenge, token) =>
                        {
                            var res = await NestCli.Send(relayUrl, new NestCommand("control-proof",
                                HostId: hostEnrollment.Id, Challenge: challenge.Nonce), aliceToken, token);
                            return res.ControlProof;
                        }, hostStop.Token);
                    if (shellCode != 0) throw new InvalidOperationException($"E2E Nest-authenticated ssh-shell failed ({shellCode}).");

                    // Bob (different Nest account) MUST be denied by Host/worker even with valid Nest ControlProof!
                    bool bobDenied = false;
                    try
                    {
                        _ = await SshClient.RunAuthorized(
                            conn, agentId, "ssh-shell", aliceSshKey, "cmd.exe /c echo INTRUDER", "",
                            async (challenge, token) =>
                            {
                                var res = await NestCli.Send(relayUrl, new NestCommand("control-proof",
                                    HostId: hostEnrollment.Id, Challenge: challenge.Nonce), bobToken, token);
                                return res.ControlProof;
                            }, hostStop.Token);
                    }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("SSH_GRANT_DENIED", StringComparison.Ordinal))
                    { bobDenied = true; }
                    if (!bobDenied) throw new InvalidOperationException("Unauthorized Nest user bob was not denied SSH_GRANT_DENIED.");

                    // Alice runs real SFTP upload via REAL Nest ControlProof!
                    string uploadSrc = Path.Combine(dir, "e2e-payload.txt");
                    File.WriteAllText(uploadSrc, "BIRD_E2E_SFTP_VERIFIED", Encoding.UTF8);
                    string batchFile = Path.Combine(dir, "e2e.batch");
                    File.WriteAllText(batchFile, $"put \"{uploadSrc}\" e2e-received.txt\n", Encoding.ASCII);
                    int sftpCode = await SshClient.RunAuthorized(
                        conn, agentId, "ssh-sftp", aliceSshKey, "", batchFile,
                        async (challenge, token) =>
                        {
                            var res = await NestCli.Send(relayUrl, new NestCommand("control-proof",
                                HostId: hostEnrollment.Id, Challenge: challenge.Nonce), aliceToken, token);
                            return res.ControlProof;
                        }, hostStop.Token);
                    if (sftpCode != 0 || File.ReadAllText(Path.Combine(sshRoot, "e2e-received.txt"), Encoding.UTF8) != "BIRD_E2E_SFTP_VERIFIED")
                        throw new InvalidOperationException("E2E Nest-authenticated SFTP verification failed.");

                    sshVerified = true;
                }
                finally
                {
                    hostStop.Cancel();
                    try { await hostTask; } catch (OperationCanceledException) { }
                }
            }

            // 7. Fault test: Revoke alice's WireGuard lease -> Host peer list immediately drops to 0!
            await NestCli.Send(relayUrl, new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("revoke", DeviceId: "workstation")), aliceToken, serverStop.Token);
            var postRevokeHost = await NestCli.Send(relayUrl, new NestCommand("host-wg-register", HostId: hostEnrollment.Id,
                WireGuard: new NestWireGuardCommand("register", hostWgPub, "127.0.0.1", 443)), hostEnrollment.HostKey, serverStop.Token);
            if (postRevokeHost.WireGuard?.Peers?.Length != 0)
                throw new InvalidOperationException("Revoked WireGuard peer was not stripped from Host peer list.");

            // 8. Verify /admin/wireguard HTTP endpoint (unauthenticated -> 403, authenticated list + 51820 rejection).
            using (var adminHttp = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }))
            {
                using var unauthResp = await adminHttp.PostAsync($"http://127.0.0.1:{adminPort}/admin/wireguard",
                    System.Net.Http.Json.JsonContent.Create(new NestWireGuardCommand("list"), options: Wire.Json), serverStop.Token);
                if ((int)unauthResp.StatusCode != 403)
                    throw new InvalidOperationException($"Expected 403 on unauthenticated /admin/wireguard, got {(int)unauthResp.StatusCode}.");

                adminHttp.DefaultRequestHeaders.Authorization = new("Bearer", endpointConfig.AdminKey);
                using var listResp = await adminHttp.PostAsync($"http://127.0.0.1:{adminPort}/admin/wireguard",
                    System.Net.Http.Json.JsonContent.Create(new NestWireGuardCommand("list"), options: Wire.Json), serverStop.Token);
                listResp.EnsureSuccessStatusCode();
                var listReply = await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<NestReply>(listResp.Content, Wire.Json, serverStop.Token);
                if (listReply?.WireGuard?.DefaultUdpPort != 443 || (listReply.WireGuard.Leases?.Length ?? 0) < 2)
                    throw new InvalidOperationException("/admin/wireguard list did not return active/tombstoned leases.");

                using var badPortResp = await adminHttp.PostAsync($"http://127.0.0.1:{adminPort}/admin/wireguard",
                    System.Net.Http.Json.JsonContent.Create(new NestWireGuardCommand("pool-set", PrivatePool: "10.214.0.0/16", DefaultUdpPort: 51820), options: Wire.Json), serverStop.Token);
                if ((int)badPortResp.StatusCode != 400)
                    throw new InvalidOperationException($"Expected 400 for prohibited UDP 51820 on /admin/wireguard, got {(int)badPortResp.StatusCode}.");
            }

            // 9. Verify ShouldPreferRelay routing matrix + full end-to-end WireGuard-over-Nest WebSocket datagram relay!
            VerifyRelaySelectionMatrix();
            await VerifyWireGuardRelayEndToEndAsync(nestDir, endpointJson, relayUrl, adminPort, aliceToken, serverStop.Token);

            serverStop.Cancel();
            Console.WriteLine($"{{\"ok\":true,\"httpWireGuard\":true,\"adminWireGuard\":true,\"wgRelay\":true,\"nestAuthenticatedSsh\":{sshVerified.ToString().ToLowerInvariant()},\"udpPort\":443}}");
            }
            finally
            {
                try { await app.StopAsync(); } catch { }
                await app.DisposeAsync();
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static void VerifyRelaySelectionMatrix()
    {
        // Same local LAN (both observed private) -> direct
        if (NestAccounts.ShouldPreferRelay("10.200.0.10", "10.200.0.10", "10.200.0.20", "10.200.0.20"))
            throw new InvalidOperationException("Same-LAN peers should not prefer relay.");
        // Home LAN <-> Remote WAN -> MUST prefer relay immediately
        if (!NestAccounts.ShouldPreferRelay("10.200.0.10", "10.200.0.10", "172.21.4.107", "198.51.100.10"))
            throw new InvalidOperationException("LAN<->WAN peers must prefer relay.");
        if (!NestAccounts.ShouldPreferRelay("172.21.4.107", "198.51.100.10", "10.200.0.10", "10.200.0.10"))
            throw new InvalidOperationException("WAN<->LAN peers must prefer relay symmetrically.");
        // Two different remote WANs -> MUST prefer relay
        if (!NestAccounts.ShouldPreferRelay("172.21.4.107", "198.51.100.10", "192.168.1.50", "203.0.113.9"))
            throw new InvalidOperationException("Cross-WAN peers must prefer relay.");
        // Two hosts behind the exact same remote NAT/WAN IP -> try direct first
        if (NestAccounts.ShouldPreferRelay("172.21.4.107", "198.51.100.10", "172.21.4.108", "198.51.100.10"))
            throw new InvalidOperationException("Same-WAN-NAT peers should try direct first.");
        // Explicit public DNS or public IP -> direct first
        if (NestAccounts.ShouldPreferRelay("172.21.4.107", "198.51.100.10", "wg.example.com", "203.0.113.9"))
            throw new InvalidOperationException("Explicit public DNS peer should try direct first.");
        // Missing peer endpoint -> relay
        if (!NestAccounts.ShouldPreferRelay("10.200.0.10", "10.200.0.10", null, "198.51.100.10"))
            throw new InvalidOperationException("Peer with null endpoint must prefer relay.");
    }

    private static async Task VerifyWireGuardRelayEndToEndAsync(
        string nestDir, string endpointJson, string relayUrl, int adminPort, string aliceToken, CancellationToken ct)
    {
        // Enroll 3 additional hosts (HostA, HostB authorized via alice; HostC unauthorized!)
        var hostA = new Enrollment(Guid.NewGuid().ToString("N"), "RelayHostA", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", relayUrl, DateTimeOffset.UtcNow);
        var hostB = new Enrollment(Guid.NewGuid().ToString("N"), "RelayHostB", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", relayUrl, DateTimeOffset.UtcNow);
        var hostC = new Enrollment(Guid.NewGuid().ToString("N"), "RelayHostC", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", relayUrl, DateTimeOffset.UtcNow);

        string adminKey = EndpointConfig.Load(endpointJson).AdminKey;
        EndpointConfig.Update(endpointJson, current => current with { Hosts = [.. current.Hosts, hostA, hostB, hostC] });

        // Refresh RelayServer config via /admin/enrollments and grant alice access ONLY to hostA and hostB.
        using (var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }))
        {
            http.DefaultRequestHeaders.Authorization = new("Bearer", adminKey);
            using (var refresh = await http.PostAsync($"http://127.0.0.1:{adminPort}/admin/enrollments",
                System.Net.Http.Json.JsonContent.Create(new { op = "list" }, options: Wire.Json), ct))
                refresh.EnsureSuccessStatusCode();

            foreach (var h in new[] { hostA, hostB })
            {
                await NestCli.Send(relayUrl, new NestCommand("host-register", HostId: h.Id,
                    Target: new BirdSeedTarget("127.0.0.1", 47990, new string('A', 64)), HostKind: "service", RelayUrl: relayUrl), h.HostKey, ct);
                using var grantRes = await http.PostAsync($"http://127.0.0.1:{adminPort}/admin/seeds",
                    System.Net.Http.Json.JsonContent.Create(new NestCommand("grant-access", Username: "alice-e2e", HostId: h.Id), options: Wire.Json), ct);
                grantRes.EnsureSuccessStatusCode();
            }
        }

        string pubA = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        string pubB = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        string pubC = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);

        await NestCli.Send(relayUrl, new NestCommand("host-wg-register", HostId: hostA.Id,
            WireGuard: new NestWireGuardCommand("register", pubA, "10.200.0.10", 443)), hostA.HostKey, ct);
        await NestCli.Send(relayUrl, new NestCommand("host-wg-register", HostId: hostB.Id,
            WireGuard: new NestWireGuardCommand("register", pubB, "172.21.4.107", 443)), hostB.HostKey, ct);
        await NestCli.Send(relayUrl, new NestCommand("host-wg-register", HostId: hostC.Id,
            WireGuard: new NestWireGuardCommand("register", pubC, "192.168.50.10", 443)), hostC.HostKey, ct);

        // Bind alice on HostA and HostB (NOT HostC!).
        var bindA = await NestCli.Send(relayUrl, new NestCommand("host-wg-user-bind", HostId: hostA.Id,
            WireGuard: new NestWireGuardCommand("bind-user", UserToken: aliceToken)), hostA.HostKey, ct);
        var bindB = await NestCli.Send(relayUrl, new NestCommand("host-wg-user-bind", HostId: hostB.Id,
            WireGuard: new NestWireGuardCommand("bind-user", UserToken: aliceToken)), hostB.HostKey, ct);

        var peersA = bindA.WireGuard?.Peers ?? [];
        var peersB = bindB.WireGuard?.Peers ?? [];
        if (!peersA.Any(p => p.PublicKey == pubB) || !peersB.Any(p => p.PublicKey == pubA))
            throw new InvalidOperationException("Bound hosts A and B did not receive each other as WireGuard peers.");

        // Simulated kernel WireGuard UDP sockets for HostA, HostB, HostC.
        using var wgSockA = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var wgSockB = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var wgSockC = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        ushort portA = (ushort)((IPEndPoint)wgSockA.Client.LocalEndPoint!).Port;
        ushort portB = (ushort)((IPEndPoint)wgSockB.Client.LocalEndPoint!).Port;
        ushort portC = (ushort)((IPEndPoint)wgSockC.Client.LocalEndPoint!).Port;

        using var clientA = new WireGuardRelayClient(new CloudEndpoint("Test", relayUrl, hostA.Id, hostA.HostKey), portA);
        using var clientB = new WireGuardRelayClient(new CloudEndpoint("Test", relayUrl, hostB.Id, hostB.HostKey), portB);
        using var clientC = new WireGuardRelayClient(new CloudEndpoint("Test", relayUrl, hostC.Id, hostC.HostKey), portC);

        clientA.SyncAuthorizedPeers(peersA);
        clientB.SyncAuthorizedPeers(peersB);
        // HostC attempts to claim HostB as an authorized peer locally to test Nest server-side enforcement!
        clientC.SyncAuthorizedPeers([new WireGuardPeerSpec("host:" + hostB.Id, pubB, "10.214.0.9/32")]);

        // Wait for all 3 relay clients to connect to Nest /relay (Role="wg-relay").
        for (int i = 0; i < 40 && (!clientA.IsConnected || !clientB.IsConnected || !clientC.IsConnected); i++)
            await Task.Delay(50, ct);
        if (!clientA.IsConnected || !clientB.IsConnected || !clientC.IsConnected)
            throw new TimeoutException("WireGuardRelayClient did not connect to Nest /relay.");

        // 1. Bidirectional datagram delivery A -> B and B -> A!
        var bridgeAtoB = clientA.GetOrCreatePeerEndpoint(pubB);
        if (!bridgeAtoB.Address.Equals(IPAddress.Loopback) || bridgeAtoB.Port == WireGuardConfig.ForbiddenStandardPort)
            throw new InvalidOperationException($"Invalid bridge endpoint: {bridgeAtoB}");

        byte[] ping = new byte[64];
        Encoding.ASCII.GetBytes("BIRD-WG-RELAY-PING-A-TO-B").CopyTo(ping, 0);
        await wgSockA.SendAsync(ping, bridgeAtoB, ct);

        using var recvTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        recvTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        var gotAtB = await wgSockB.ReceiveAsync(recvTimeout.Token);
        if (!gotAtB.Buffer.SequenceEqual(ping))
            throw new InvalidOperationException("HostB did not receive exact relayed datagram from HostA.");

        // Reply back to the EXACT loopback bridge source port that delivered the packet to wgSockB (simulating WG roaming)!
        byte[] pong = new byte[64];
        Encoding.ASCII.GetBytes("BIRD-WG-RELAY-PONG-B-TO-A").CopyTo(pong, 0);
        await wgSockB.SendAsync(pong, gotAtB.RemoteEndPoint, ct);

        var gotAtA = await wgSockA.ReceiveAsync(recvTimeout.Token);
        if (!gotAtA.Buffer.SequenceEqual(pong) || !gotAtA.RemoteEndPoint.Equals(bridgeAtoB))
            throw new InvalidOperationException("HostA did not receive exact reply datagram from HostB on stable bridge port.");

        // 2. Unauthorized HostC -> HostB must be DROPPED by Nest server-side authorization!
        var bridgeCtoB = clientC.GetOrCreatePeerEndpoint(pubB);
        byte[] rogue = new byte[48];
        Encoding.ASCII.GetBytes("ROGUE-PACKET-FROM-C").CopyTo(rogue, 0);
        await wgSockC.SendAsync(rogue, bridgeCtoB, ct);

        // 3. Spoofed local UDP packet from wrong port -> HostA bridge must be DROPPED by clientA!
        using var spoofer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await spoofer.SendAsync(rogue, bridgeAtoB, ct);

        using var silentWindow = CancellationTokenSource.CreateLinkedTokenSource(ct);
        silentWindow.CancelAfter(TimeSpan.FromMilliseconds(350));
        try
        {
            var unexpected = await wgSockB.ReceiveAsync(silentWindow.Token);
            throw new InvalidOperationException($"HostB unexpectedly received unauthorized/spoofed packet ({unexpected.Buffer.Length} bytes)!");
        }
        catch (OperationCanceledException) { /* Expected: zero unauthorized packets delivered! */ }
    }

    private static async Task WaitForEmbeddedSshReady(Connection conn, CancellationToken ct)
    {
        for (int i = 0; i < 30; i++)
        {
            try
            {
                await using var remote = await Remote.Open(conn, ct);
                if (remote.SupportsEmbeddedSsh) return;
            }
            catch { }
            await Task.Delay(250, ct);
        }
        throw new TimeoutException("Host did not advertise Embedded SSH within startup window.");
    }

    private static void RunKeygen(string keygenPath, string outKeyPath)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(keygenPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        psi.ArgumentList.Add("-q");
        psi.ArgumentList.Add("-t"); psi.ArgumentList.Add("ed25519");
        psi.ArgumentList.Add("-N"); psi.ArgumentList.Add("");
        psi.ArgumentList.Add("-f"); psi.ArgumentList.Add(outKeyPath);
        using var proc = System.Diagnostics.Process.Start(psi) ?? throw new IOException("Failed to start ssh-keygen.");
        proc.WaitForExit(10000);
        if (proc.ExitCode != 0) throw new IOException($"ssh-keygen failed ({proc.ExitCode}).");
    }

    private static int PickFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static int PickFreeHighPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return port is >= 49152 and <= 65535 ? port : 54241;
    }
}
