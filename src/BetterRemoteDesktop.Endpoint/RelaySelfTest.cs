using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class RelaySelfTest
{
    public static async Task Run(bool videoOnly = false)
    {
        if (!videoOnly) await NestRelayBudgetSelfTest.Run();
        string root = Path.Combine(Path.GetTempPath(), "brd-relay-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        Task? hosting = null;
        WebApplication? app = null;
        // Tests use only loopback; do not alter the process's configured proxy route.
        try
        {
            int relayPort = FreePort(), adminPort = FreePort(), hostPort = FreePort();
            string state = Path.Combine(root, "host");
            var identity = Identity.Create(state, hostPort);
            var hostEndpoint = new CloudEndpoint("Loopback test", $"ws://127.0.0.1:{relayPort}/relay", "test-host", EndpointConfig.NewKey());
            var viewerEndpoint = hostEndpoint with { Key = EndpointConfig.NewKey() };
            var rawHost = hostEndpoint with { HostId = "test-raw", Key = EndpointConfig.NewKey() };
            var rawViewer = rawHost with { Key = EndpointConfig.NewKey() };
            var nextHost = rawHost with { HostId = "test-next", Key = EndpointConfig.NewKey() };
            var config = new EndpointConfig(EndpointConfig.NewKey(),
                [new("test-host", "Test host", hostEndpoint.Key, viewerEndpoint.Key),
                    new("test-raw", "Raw test host", rawHost.Key, rawViewer.Key),
                    new("test-next", "Next test host", nextHost.Key, EndpointConfig.NewKey())],
                [], [], MaxConnections: videoOnly ? 40 : 16);
            string configPath = Path.Combine(root, "endpoint.json"); config.Save(configPath);
            File.WriteAllText(CloudTransport.SettingsPath(state), JsonSerializer.Serialize(new CloudHostSettings([hostEndpoint]), Wire.Json));
            app = new RelayServer(configPath).Create("127.0.0.1", relayPort, adminPort);
            await app.StartAsync(timeout.Token);
            hosting = new Host(state, IPAddress.Loopback, true, false, false).Run(stop.Token, Console.Error.WriteLine);
            var connection = new Connection("127.0.0.1", hostPort, identity.Fingerprint, identity.Token) { Cloud = [viewerEndpoint], Route = "cloud" };
            using var admin = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{adminPort}"), Timeout = TimeSpan.FromSeconds(5) };
            admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.AdminKey);
            async Task<JsonElement> Admin(string op, string? value = null)
            {
                using var response = await admin.PostAsJsonAsync("/admin", new AdminCommand(op, value), Wire.Json, timeout.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<JsonElement>(timeout.Token);
            }
            async Task WaitHosts()
            {
                for (int i = 0; i < 120; i++)
                {
                    var status = await Admin("status");
                    if (status.GetProperty("connections").EnumerateArray().Count(p => p.GetProperty("role").GetString() == "host" && p.GetProperty("state").GetString() == "Waiting") >= 2) return;
                    await Task.Delay(250, timeout.Token);
                }
                throw new Exception("Host registration did not become ready.");
            }

            string[] StandbyIds(JsonElement status, string id) => status.GetProperty("connections").EnumerateArray()
                .Where(p => p.GetProperty("host").GetString() == id && p.GetProperty("role").GetString() == "host" &&
                    p.GetProperty("state").GetString() == "Waiting")
                .Select(p => p.GetProperty("id").GetString()!).Order().ToArray();

            async Task<string[]> WaitStandbys(string id, int count, int attempts = 80)
            {
                for (int i = 0; i < attempts; i++)
                {
                    string[] current = StandbyIds(await Admin("status"), id);
                    if (current.Length == count) return current;
                    await Task.Delay(100, timeout.Token);
                }
                throw new Exception($"Expected {count} standby tunnels for {id}.");
            }

            int expectedStandbys = QuicTransport.IsSupported ? 3 : 2;
            var initial = await WaitStandbys("test-host", expectedStandbys);
            if (videoOnly)
            {
                await RunCloudVideo();
                Console.WriteLine("Cloud video self-tests passed.");
                return;
            }
            var idle = System.Diagnostics.Stopwatch.StartNew();
            int samples = 0;
            while (idle.Elapsed < TimeSpan.FromSeconds(95))
            {
                var current = StandbyIds(await Admin("status"), "test-host");
                if (!initial.SequenceEqual(current)) throw new Exception("Healthy standby tunnels changed during idle.");
                samples++;
                await Task.Delay(200, timeout.Token);
            }
            Check(samples >= 100, $"all {expectedStandbys} standby tunnels stay connected for 95 seconds ({samples} samples)");

            var relay = new Uri(hostEndpoint.Url);
            await using (var active = await Remote.Open(connection, timeout.Token))
            {
                using var standby1 = await OpenStandby(rawHost);
                using var standby2 = await OpenStandby(rawHost);
                using var standby3 = await OpenStandby(rawHost);
                await WaitStandbys(rawHost.HostId, 3);
                using var newcomer = await OpenStandby(nextHost);
                await WaitStandbys(nextHost.HostId, 1);
                Check(StandbyIds(await Admin("status"), hostEndpoint.HostId).Length <= expectedStandbys &&
                    (await active.Call(new Request("status"), timeout.Token)).GetProperty("synthetic").GetBoolean(),
                    "relay makes room for a new enrollment by trimming idle channels and keeping the active viewer");
            }
            await WaitStandbys(rawHost.HostId, 0);
            var pending = new List<ClientWebSocket>();
            try
            {
                // A cap of sixteen gives four legacy handshake slots. Leave them pending.
                for (int i = 0; i < 4; i++)
                {
                    var socket = new ClientWebSocket();
                    pending.Add(socket);
                    await socket.ConnectAsync(relay, timeout.Token);
                }
                await Fails(async () =>
                {
                    using var extra = new ClientWebSocket();
                    await extra.ConnectAsync(relay, timeout.Token);
                }, "legacy handshakes have their own bounded budget");
                await using var viewer = await Remote.Open(connection, timeout.Token);
                Check((await viewer.Call(new Request("status"), timeout.Token)).GetProperty("synthetic").GetBoolean(),
                    "authenticated upgrade works while the legacy budget is full");

                var legacy = pending[^1];
                pending.RemoveAt(pending.Count - 1);
                using var stream = new BetterRemoteDesktop.WebSocketStream(legacy);
                await Wire.Write(stream, new CloudHello("viewer", viewerEndpoint.HostId, viewerEndpoint.Key), timeout.Token);
                Check((await Wire.Read<Reply>(stream, 4096, timeout.Token)).Ok, "legacy framed enrollment still works");
            }
            finally { foreach (var socket in pending) socket.Dispose(); }

            using (var mismatch = new ClientWebSocket())
            {
                var admitted = new CloudHello("viewer", viewerEndpoint.HostId, viewerEndpoint.Key);
                mismatch.Options.SetRequestHeader("Authorization", CloudTransport.UpgradeScheme + " " +
                    Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(admitted, Wire.Json)));
                await mismatch.ConnectAsync(relay, timeout.Token);
                using var stream = new BetterRemoteDesktop.WebSocketStream(mismatch);
                await Wire.Write(stream, new CloudHello("host", hostEndpoint.HostId, hostEndpoint.Key), timeout.Token);
                await Fails(async () => { await Wire.Read<Reply>(stream, 4096, timeout.Token); },
                    "upgrade credentials cannot switch role in the framed hello");
            }

            using (var closed = new ClientWebSocket())
            {
                await closed.ConnectAsync(relay, timeout.Token);
                using var stream = new BetterRemoteDesktop.WebSocketStream(closed);
                await Wire.Write(stream, new CloudHello("host", rawHost.HostId, rawHost.Key), timeout.Token);
                await WaitStandbys(rawHost.HostId, 1);
                await closed.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
                await WaitStandbys(rawHost.HostId, 0);
                Check(true, "a graceful close removes a waiting host before the next viewer");

                using var rawDeadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                rawDeadline.CancelAfter(TimeSpan.FromSeconds(10));
                var registering = CloudTransport.Connect(rawHost, "host", rawDeadline.Token);
                try
                {
                    await WaitStandbys(rawHost.HostId, 1);
                    using var viewer = await CloudTransport.Connect(rawViewer, "viewer", rawDeadline.Token, audio: true);
                    var host = await registering;
                    async Task Transfer(Stream from, Stream to, int seed)
                    {
                        byte[] sent = new byte[100_003];
                        new Random(seed).NextBytes(sent);
                        byte[] received = new byte[sent.Length];
                        await Task.WhenAll(from.WriteAsync(sent, rawDeadline.Token).AsTask(),
                            to.ReadExactlyAsync(received, rawDeadline.Token).AsTask());
                        Check(sent.AsSpan().SequenceEqual(received), $"byte-for-byte relay handoff (stream {seed})");
                    }
                    await Task.WhenAll(Transfer(host, viewer, 1), Transfer(viewer, host, 2));
                    await ClipboardSelfTest.VerifyRelayScreenshot(host, viewer, rawDeadline.Token);
                }
                finally
                {
                    rawDeadline.Cancel();
                    try { (await registering).Dispose(); }
                    catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException) { }
                }
            }
            await WaitHosts();
            await using (var remote = await Remote.Open(connection, timeout.Token))
            {
                var result = await remote.Call(new Request("status"), timeout.Token);
                Check(result.GetProperty("synthetic").GetBoolean() && remote.UsesRelay, "end-to-end TLS status reports the relay route");
                long beforeClock = System.Diagnostics.Stopwatch.GetElapsedTime(0).Ticks;
                var clock = await remote.Call(new Request("media-clock-v1"), timeout.Token);
                long receivedClock = clock.GetProperty("receivedTicks").GetInt64(), sentClock = clock.GetProperty("sentTicks").GetInt64();
                Check(receivedClock >= beforeClock && sentClock >= receivedClock && sentClock <= System.Diagnostics.Stopwatch.GetElapsedTime(0).Ticks,
                    "an authenticated viewer measures the shared media clock over the actual relay route");
                var frame = await remote.Call(new Request("screenshot", Width: 640), timeout.Token);
                Check(frame.GetProperty("width").GetInt32() == 640, "binary screenshot through WebSocket tunnel");
                var status = await Admin("status");
                var peer = status.GetProperty("connections").EnumerateArray().First(p => p.GetProperty("role").GetString() == "viewer");
                await Admin("disconnect", peer.GetProperty("id").GetString());
                await Fails(async () => await remote.Call(new Request("status"), timeout.Token), "monitor disconnect closes active tunnel");
            }
            await WaitHosts();
            await using (var remote = await Remote.Open(connection with { Route = "local-first" }, timeout.Token))
                Check(!remote.UsesRelay && (await remote.Call(new Request("status"), timeout.Token)).GetProperty("synthetic").GetBoolean(),
                    "local-first uses the authenticated direct route when reachable");
            await using (var remote = await Remote.Open(connection with { Route = "local-first", Port = FreePort() }, timeout.Token))
                Check(remote.UsesRelay && (await remote.Call(new Request("status"), timeout.Token)).GetProperty("synthetic").GetBoolean(),
                    "local connection failure reports the cloud fallback route");
            await WaitHosts();
            await Fails(async () => { await using var remote = await Remote.Open(connection with { Fingerprint = new string('0', 64) }, timeout.Token); }, "host certificate pin enforced through relay");
            await WaitHosts();
            await Fails(async () => { await using var remote = await Remote.Open(connection with { Token = "incorrect" }, timeout.Token); }, "host authentication enforced through relay");
            await Fails(async () => { using var stream = await CloudTransport.Connect(hostEndpoint, "viewer", timeout.Token); }, "host key cannot act as viewer");
            await Fails(async () => { using var stream = await CloudTransport.Connect(viewerEndpoint, "host", timeout.Token); }, "viewer key cannot register host");
            await Admin("ban", "test-host");
            await Fails(async () => { await using var remote = await Remote.Open(connection, timeout.Token); }, "ban rejects relay traffic");
            Check(EndpointConfig.Load(configPath).Deny.Contains("test-host"), "ban persists");
            await Admin("unban", "test-host"); await Admin("allow-only", "true");
            await Fails(async () => { using var stream = await CloudTransport.Connect(viewerEndpoint, "viewer", timeout.Token); }, "empty allowlist rejects traffic");
            await Admin("allow", "test-host"); await WaitHosts();
            await using (var remote = await Remote.Open(connection, timeout.Token))
                Check((await remote.Call(new Request("status"), timeout.Token)).GetProperty("synthetic").GetBoolean(), "allowed host reconnects");
            using var publicAdmin = new HttpClient();
            using var denied = await publicAdmin.PostAsJsonAsync($"http://127.0.0.1:{relayPort}/admin", new AdminCommand("status"), timeout.Token);
            Check(denied.StatusCode == HttpStatusCode.Forbidden, "admin inaccessible on public listener");
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(shutdown.Token);
            await app.DisposeAsync();
            (EndpointConfig.Load(configPath) with { MaxConnections = 40 }).Save(configPath);
            app = new RelayServer(configPath).Create("127.0.0.1", relayPort, adminPort);
            await app.StartAsync(timeout.Token);
            await WaitHosts();
            await using (var remote = await Remote.Open(connection, timeout.Token))
                Check((await remote.Call(new Request("status"), timeout.Token)).GetProperty("synthetic").GetBoolean(), "host reconnects after endpoint restart");

            await RunCloudVideo();
            Console.WriteLine("Relay self-tests passed.");

            async Task RunCloudVideo()
            {
                int secondPort = FreePort();
                string secondState = Path.Combine(root, "second-host");
                var secondIdentity = Identity.Create(secondState, secondPort);
                File.WriteAllText(CloudTransport.SettingsPath(secondState), JsonSerializer.Serialize(new CloudHostSettings([rawHost]), Wire.Json));
                await Admin("allow", rawHost.HostId);
                hosting = Task.WhenAll(hosting, new Host(secondState, IPAddress.Loopback, true, false, false)
                    .Run(stop.Token, Console.Error.WriteLine));
                await WaitStandbys(rawHost.HostId, expectedStandbys);
                await WaitStandbys(hostEndpoint.HostId, expectedStandbys, attempts: 400);
                var second = new Connection("127.0.0.1", secondPort, secondIdentity.Fingerprint, secondIdentity.Token)
                    { Cloud = [rawViewer], Route = "cloud" };
                await VideoNetworkTest.RunCloud(connection, second, timeout.Token);
            }

            async Task<WebSocketStream> OpenStandby(CloudEndpoint endpoint)
            {
                var hello = new CloudHello("host", endpoint.HostId, endpoint.Key);
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    var socket = new ClientWebSocket();
                    socket.Options.CollectHttpResponseDetails = true;
                    socket.Options.SetRequestHeader("Authorization", CloudTransport.UpgradeScheme + " " +
                        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(hello, Wire.Json)));
                    try
                    {
                        await socket.ConnectAsync(relay, timeout.Token);
                        var stream = new WebSocketStream(socket);
                        await Wire.Write(stream, hello, timeout.Token);
                        return stream;
                    }
                    catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.TooManyRequests)
                    { socket.Dispose(); await Task.Delay(100, timeout.Token); }
                    catch { socket.Dispose(); throw; }
                }
                throw new InvalidOperationException("An essential standby channel was not admitted.");
            }
        }
        finally
        {
            stop.Cancel();
            if (hosting is not null) await hosting;
            if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
            Directory.Delete(root, true);
        }
    }

    private static int FreePort() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port; }
    private static void Check(bool condition, string label) { if (!condition) throw new Exception(label); Console.WriteLine("PASS " + label); }
    private static async Task Fails(Func<Task> action, string label)
    {
        try { await action(); }
        catch (Exception ex) when (ex is IOException or AuthenticationException or InvalidOperationException or System.Net.WebSockets.WebSocketException) { Console.WriteLine("PASS " + label); return; }
        throw new Exception("Expected failure: " + label);
    }
}
