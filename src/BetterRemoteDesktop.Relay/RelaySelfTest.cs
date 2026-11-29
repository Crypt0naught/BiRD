using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop.Relay;

public static class RelaySelfTest
{
    public static async Task RunAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bird-relay-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string stateFile = Path.Combine(tempDir, "hosts.json");
            string keyFile = Path.Combine(tempDir, "control.key");
            string controlKey = WireCompat.NewHexKey(32);
            await File.WriteAllTextAsync(keyFile, controlKey);

            int relayPort = FreePort();
            int controlPort = FreePort();
            using var app = RelayHostBuilder.Build(new RelayOptions(
                Listen: "127.0.0.1",
                Port: relayPort,
                ControlPort: controlPort,
                StateFile: stateFile,
                ControlKey: controlKey,
                TrustedProxies: [],
                AllowInsecureRelay: false,
                MaxConnections: 64));

            await app.StartAsync();
            try
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{controlPort}") };

                // 1. Control API rejects unauthenticated & wrong-bearer requests
                using (var noAuth = await http.GetAsync("/control/health"))
                    Check(noAuth.StatusCode == HttpStatusCode.Unauthorized, "Unauthenticated control API rejected with 401");

                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-key-value-0000000000000000");
                using (var badAuth = await http.GetAsync("/control/health"))
                    Check(badAuth.StatusCode == HttpStatusCode.Forbidden, "Wrong control Bearer key rejected with 403");

                // 2. Authenticated health check succeeds
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", controlKey);
                var health = await http.GetFromJsonAsync<JsonElement>("/control/health", WireCompat.Json);
                Check(health.GetProperty("ok").GetBoolean(), "Authenticated health check succeeded");

                // 3. Control endpoints are NOT exposed on public relay port
                using var publicHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{relayPort}") };
                publicHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", controlKey);
                using (var publicControl = await publicHttp.GetAsync("/control/health"))
                    Check(publicControl.StatusCode == HttpStatusCode.NotFound, "Control routes unreachable on public relay port");

                // 4. Enroll host & verify plaintext hostKey is NOT persisted to hosts.json
                using var enrollResp = await http.PostAsJsonAsync("/control/hosts/enroll", new { label = "CRS-PC-01" }, WireCompat.Json);
                Check(enrollResp.IsSuccessStatusCode, "Host enroll returned 200");
                var enrolled = await enrollResp.Content.ReadFromJsonAsync<JsonElement>(WireCompat.Json);
                string hostId = enrolled.GetProperty("hostId").GetString()!;
                string hostKey = enrolled.GetProperty("hostKey").GetString()!;
                Check(hostId.Length == 32 && hostKey.Length == 64, "Host enroll returned valid ID and 64-hex key");
                string persistedJson = await File.ReadAllTextAsync(stateFile);
                Check(!persistedJson.Contains(hostKey, StringComparison.OrdinalIgnoreCase), "Plaintext hostKey is never persisted on disk");

                // 5. Reject viewer using hostKey and host using unknown key
                var relayUri = new Uri($"ws://127.0.0.1:{relayPort}/relay");
                await ExpectUpgradeReject(relayUri, new CloudHello("viewer", hostId, hostKey), HttpStatusCode.Forbidden, "Host key rejected for viewer role");
                await ExpectUpgradeReject(relayUri, new CloudHello("host", hostId, WireCompat.NewHexKey(32)), HttpStatusCode.Forbidden, "Wrong host key rejected");

                // 6. Connect two standby host channels (control + audio)
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var hostControlTask = ConnectRelay(relayUri, new CloudHello("host", hostId, hostKey), cts.Token);
                var hostAudioTask = ConnectRelay(relayUri, new CloudHello("host", hostId, hostKey), cts.Token);

                // Wait until relay reports host online with 2 standby channels
                bool online = false;
                for (int i = 0; i < 40; i++)
                {
                    var hs = await http.GetFromJsonAsync<JsonElement>($"/control/hosts/{hostId}", WireCompat.Json);
                    if (hs.GetProperty("host").GetProperty("online").GetBoolean() &&
                        hs.GetProperty("host").GetProperty("standbyChannels").GetInt32() == 2)
                    {
                        online = true;
                        break;
                    }
                    await Task.Delay(50);
                }
                Check(online, "Enrolled host reported online with 2 standby channels");

                // 7. Mint viewer ticket
                using var ticketResp = await http.PostAsJsonAsync("/control/tickets",
                    new { hostId, actor = "tech@city.gov", conversationId = "sup-42", ttlSeconds = 120, maxSessionSeconds = 600 }, WireCompat.Json);
                Check(ticketResp.IsSuccessStatusCode, "Ticket mint returned 200");
                var ticket = await ticketResp.Content.ReadFromJsonAsync<JsonElement>(WireCompat.Json);
                string ticketId = ticket.GetProperty("ticketId").GetString()!;
                string ticketKey = ticket.GetProperty("ticketKey").GetString()!;
                Check(ticket.GetProperty("hostOnline").GetBoolean(), "Ticket mint reports hostOnline=true");

                // Reject ticketKey for host role
                await ExpectUpgradeReject(relayUri, new CloudHello("host", hostId, ticketKey), HttpStatusCode.Forbidden, "Ticket key rejected for host role");

                // 8. Pair viewer control + audio channels and verify bidirectional bytes
                using var viewerControl = await ConnectRelay(relayUri, new CloudHello("viewer", hostId, ticketKey), cts.Token);
                var firstHostTask = await Task.WhenAny(hostControlTask, hostAudioTask);
                using var pairedControlHost = await firstHostTask;
                var secondHostTask = ReferenceEquals(firstHostTask, hostControlTask) ? hostAudioTask : hostControlTask;

                using var viewerAudio = await ConnectRelay(relayUri, new CloudHello("viewer", hostId, ticketKey, "audio"), cts.Token);
                using var pairedAudioHost = await secondHostTask;

                byte[] ping = Encoding.UTF8.GetBytes("CRS-CONTROL-PING");
                await viewerControl.WriteAsync(ping, cts.Token);
                byte[] buf = new byte[ping.Length];
                await ReadExact(pairedControlHost, buf, cts.Token);
                Check(buf.SequenceEqual(ping), "Control tunnel forwarded bytes viewer->host");

                byte[] pong = Encoding.UTF8.GetBytes("CRS-AUDIO-PONG");
                await pairedAudioHost.WriteAsync(pong, cts.Token);
                byte[] abuf = new byte[pong.Length];
                await ReadExact(viewerAudio, abuf, cts.Token);
                Check(abuf.SequenceEqual(pong), "Audio tunnel forwarded bytes host->viewer");

                // 9. Immediate ticket revocation severs live tunnels and blocks reconnect
                using var revokeResp = await http.DeleteAsync($"/control/tickets/{ticketId}");
                Check(revokeResp.IsSuccessStatusCode, "Ticket delete returned 200");
                var revokeBody = await revokeResp.Content.ReadFromJsonAsync<JsonElement>(WireCompat.Json);
                Check(revokeBody.GetProperty("disconnectedTunnels").GetInt32() >= 2, "Revoking ticket immediately cancelled both active tunnels");

                bool severed = false;
                try
                {
                    using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    int n = await viewerControl.ReadAsync(new byte[16], readCts.Token);
                    severed = n == 0;
                }
                catch (IOException) { severed = true; }
                Check(severed, "Active viewer tunnel closed immediately after revocation");
                await ExpectUpgradeReject(relayUri, new CloudHello("viewer", hostId, ticketKey), HttpStatusCode.Forbidden, "Revoked ticket rejected on reconnect");

                // 10. Revoke-by-actor (suspended IT staff invariant)
                var host3Task = ConnectRelay(relayUri, new CloudHello("host", hostId, hostKey), cts.Token);
                await Task.Delay(100);
                using var t2Resp = await http.PostAsJsonAsync("/control/tickets",
                    new { hostId, actor = "suspended@city.gov", conversationId = "sup-99", ttlSeconds = 120, maxSessionSeconds = 600 }, WireCompat.Json);
                var t2 = await t2Resp.Content.ReadFromJsonAsync<JsonElement>(WireCompat.Json);
                string t2Key = t2.GetProperty("ticketKey").GetString()!;
                using var v2 = await ConnectRelay(relayUri, new CloudHello("viewer", hostId, t2Key), cts.Token);
                using var h3 = await host3Task;

                using var actorRevoke = await http.PostAsJsonAsync("/control/tickets/revoke-by-actor", new { actor = "suspended@city.gov" }, WireCompat.Json);
                Check(actorRevoke.IsSuccessStatusCode, "Revoke-by-actor returned 200");
                var actorBody = await actorRevoke.Content.ReadFromJsonAsync<JsonElement>(WireCompat.Json);
                Check(actorBody.GetProperty("revokedTickets").GetInt32() == 1 && actorBody.GetProperty("disconnectedTunnels").GetInt32() >= 1,
                    "Revoke-by-actor revoked ticket and disconnected active tunnel");
                await ExpectUpgradeReject(relayUri, new CloudHello("viewer", hostId, t2Key), HttpStatusCode.Forbidden, "Actor-revoked ticket rejected on reconnect");

                // 11. Strict scope:resource vs scope:desktop isolation
                var hostResTask = ConnectRelay(relayUri, new CloudHello("host", hostId, hostKey, "resource"), cts.Token);
                bool resStandbyReady = false;
                for (int i = 0; i < 40; i++)
                {
                    var hs = await http.GetFromJsonAsync<JsonElement>($"/control/hosts/{hostId}", WireCompat.Json);
                    if (hs.GetProperty("host").GetProperty("resourceStandbyChannels").GetInt32() >= 1)
                    {
                        resStandbyReady = true;
                        break;
                    }
                    await Task.Delay(50);
                }
                Check(resStandbyReady, "Host registered resource standby channel");

                using var resTicketResp = await http.PostAsJsonAsync("/control/tickets",
                    new { hostId, actor = "coworker@city.gov", scope = "resource", resourceId = "res-001", ttlSeconds = 120, maxSessionSeconds = 600 }, WireCompat.Json);
                Check(resTicketResp.IsSuccessStatusCode, "Resource ticket mint returned 200");
                var resTicket = await resTicketResp.Content.ReadFromJsonAsync<JsonElement>(WireCompat.Json);
                string resTicketId = resTicket.GetProperty("ticketId").GetString()!;
                string resTicketKey = resTicket.GetProperty("ticketKey").GetString()!;
                Check(resTicket.GetProperty("scope").GetString() == "resource", "Resource ticket reports scope=resource");

                // Resource ticket MUST be rejected for desktop & audio!
                await ExpectUpgradeReject(relayUri, new CloudHello("viewer", hostId, resTicketKey), HttpStatusCode.Forbidden, "Resource ticket rejected for desktop control");
                await ExpectUpgradeReject(relayUri, new CloudHello("viewer", hostId, resTicketKey, "audio"), HttpStatusCode.Forbidden, "Resource ticket rejected for desktop audio");

                // Desktop ticket MUST be rejected for resource!
                using var dtResp = await http.PostAsJsonAsync("/control/tickets",
                    new { hostId, actor = "it@city.gov", scope = "desktop", ttlSeconds = 120, maxSessionSeconds = 600 }, WireCompat.Json);
                var dt = await dtResp.Content.ReadFromJsonAsync<JsonElement>(WireCompat.Json);
                string dtKey = dt.GetProperty("ticketKey").GetString()!;
                await ExpectUpgradeReject(relayUri, new CloudHello("viewer", hostId, dtKey, "resource"), HttpStatusCode.Forbidden, "Desktop ticket rejected for resource channel");

                // Resource ticket pairs cleanly with host resource standby and transfers bytes
                using var viewerRes = await ConnectRelay(relayUri, new CloudHello("viewer", hostId, resTicketKey, "resource"), cts.Token);
                using var hostRes = await hostResTask;
                byte[] resMsg = Encoding.UTF8.GetBytes("CRS-RESOURCE-HTTP-PING");
                await viewerRes.WriteAsync(resMsg, cts.Token);
                byte[] resBuf = new byte[resMsg.Length];
                await ReadExact(hostRes, resBuf, cts.Token);
                Check(resBuf.SequenceEqual(resMsg), "Resource tunnel forwarded bytes viewer->host");

                using var delResTkt = await http.DeleteAsync($"/control/tickets/{resTicketId}");
                Check(delResTkt.IsSuccessStatusCode, "Resource ticket revoked cleanly");
                await ExpectUpgradeReject(relayUri, new CloudHello("viewer", hostId, resTicketKey, "resource"), HttpStatusCode.Forbidden, "Revoked resource ticket rejected");

                // 12. Host revocation disconnects host and blocks future connections
                var host4Task = ConnectRelay(relayUri, new CloudHello("host", hostId, hostKey), cts.Token);
                await Task.Delay(100);
                using var delHost = await http.DeleteAsync($"/control/hosts/{hostId}");
                Check(delHost.IsSuccessStatusCode, "Host delete returned 200");
                await ExpectUpgradeReject(relayUri, new CloudHello("host", hostId, hostKey), HttpStatusCode.Forbidden, "Removed host rejected");
                try { (await host4Task).Dispose(); } catch { }

                Console.WriteLine("ALL_RELAY_SELFTESTS_PASSED (12/12)");
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<RelayWebSocketStream> ConnectRelay(Uri uri, CloudHello hello, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", WireCompat.UpgradeScheme + " " +
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(hello, WireCompat.Json)));
        await ws.ConnectAsync(uri, ct);
        var stream = new RelayWebSocketStream(ws);
        await WireCompat.WriteFrame(stream, hello, ct);
        var reply = await WireCompat.ReadFrame<RelayReply>(stream, WireCompat.MaxHelloSize, ct);
        if (!reply.Ok) throw new IOException("Relay refused handshake.");
        return stream;
    }

    private static async Task ExpectUpgradeReject(Uri uri, CloudHello hello, HttpStatusCode expected, string label)
    {
        using var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        ws.Options.SetRequestHeader("Authorization", WireCompat.UpgradeScheme + " " +
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(hello, WireCompat.Json)));
        try
        {
            await ws.ConnectAsync(uri, CancellationToken.None);
            throw new Exception($"FAIL: {label} (unexpectedly succeeded)");
        }
        catch (WebSocketException) when (ws.HttpStatusCode == expected)
        {
            Console.WriteLine($"PASS: {label}");
        }
    }

    private static async Task ReadExact(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int off = 0;
        while (off < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(off), ct);
            if (n == 0) throw new EndOfStreamException();
            off += n;
        }
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception("FAIL: " + label);
        Console.WriteLine("PASS: " + label);
    }
}
