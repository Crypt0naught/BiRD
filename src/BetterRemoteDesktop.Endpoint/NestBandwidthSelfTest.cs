using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestBandwidthSelfTest
{
    internal static async Task Run()
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception(label);
            passed++;
            Console.WriteLine("PASS " + label);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var shared = new NestRelayBudget(() => 1000);
        var clock = Stopwatch.StartNew();
        async Task Transfer(bool download)
        {
            for (int i = 0; i < 8; i++)
                if (download) await shared.WaitDownload(16384, timeout.Token);
                else await shared.Wait(16384, timeout.Token);
        }
        await Task.WhenAll(Transfer(false), Transfer(true));
        Check(clock.Elapsed.TotalSeconds is > 1.8 and < 5,
            $"relay and download consume one 1 Mbps budget ({clock.Elapsed.TotalSeconds:F3}s for 256 KiB)");

        var congested = new NestRelayBudget(() => 128);
        await congested.Wait(4096, timeout.Token);
        var background = congested.WaitDownload(congested.ChunkSize, timeout.Token).AsTask();
        var foreground = Enumerable.Range(0, 20).Select(_ => congested.Wait(congested.ChunkSize, timeout.Token).AsTask()).ToArray();
        var audio = congested.WaitAudio(congested.ChunkSize, timeout.Token).AsTask();
        Check(await Task.WhenAny(background, foreground[0], audio) == audio, "audio precedes queued viewer and download traffic");
        await background;
        int completedForeground = foreground.Count(t => t.IsCompletedSuccessfully);
        Check(completedForeground is >= 1 and <= 17, "foreground viewers precede downloads without starving a waiting download");
        await Task.WhenAll(foreground);
        await audio;
        using var cancel = new CancellationTokenSource();
        await congested.Wait(4096, timeout.Token);
        var canceled = congested.WaitDownload(640, cancel.Token).AsTask();
        cancel.Cancel();
        try { await canceled; throw new Exception("Download cancellation was ignored."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        await congested.WaitDownload(1, timeout.Token);
        Check(true, "canceled download releases its queued reservation and the shared scheduler continues");

        var slowDownload = new NestRelayBudget(() => 900_000, () => 128);
        await slowDownload.WaitDownload(16384, timeout.Token);
        var waitingDownload = slowDownload.WaitDownload(16384, timeout.Token).AsTask();
        await Task.Delay(30, timeout.Token); // Drain is waiting on the one-second download slot.
        clock.Restart();
        await slowDownload.WaitAudio(1024, timeout.Token);
        await slowDownload.Wait(1024, timeout.Token);
        Check(clock.Elapsed < TimeSpan.FromMilliseconds(200) && !waitingDownload.IsCompleted,
            "new foreground/audio wakes a download-only wait without waiting for its separate low cap");
        await waitingDownload;

        string root = Path.Combine(Path.GetTempPath(), "brd-bandwidth-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        string configPath = Path.Combine(root, "endpoint.json");
        var config = new EndpointConfig(EndpointConfig.NewKey(), [], [], []) { UploadBudgetKbps = 1000,
            DeploymentSettings = new("Bandwidth test", "wss://configured.nest.example.test/relay") };
        config.Save(configPath);
        Check(EndpointConfig.Load(configPath).DownloadBudgetKbps is null && new EndpointConfig("", [], [], []).UploadBudgetKbps == 10_000,
            "existing configurations inherit upload for downloads and other installations retain the 10 Mbps default");
        string package = Path.Combine(root, "viewer.exe");
        // A real HTTP body large enough to distinguish 900 Mbps from the old
        // absolute 20 Mbps ceiling. This is transport data, not an executable.
        byte[] payload = new byte[32 * 1024 * 1024];
        RandomNumberGenerator.Fill(payload.AsSpan(0, 1024));
        File.WriteAllBytes(package, payload);
        byte[] digest = SHA256.HashData(payload);
        int port = FreePort(), adminPort;
        do { adminPort = FreePort(); } while (adminPort == port);
        var app = new RelayServer(configPath).Create("127.0.0.1", port, adminPort,
            accountProxy: IPAddress.Loopback, viewerDownloadPath: package, signViewer: () => { });
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            await app.StartAsync(timeout.Token);
            using (var publish = await Admin("/admin/downloads", new NestDownloadCommand("publish", $"ws://127.0.0.1:{port}/relay")))
                publish.EnsureSuccessStatusCode();

            // Trusted loopback proxy supplies an actual external client address;
            // this exercises production forwarding, routing and response pacing.
            using (var request = External())
            {
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 131071);
                clock.Restart();
                using var response = await http.SendAsync(request, timeout.Token);
                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                Check(response.StatusCode == HttpStatusCode.PartialContent && bytes.Length == 131072 &&
                    response.Headers.GetValues("X-BiRD-Route").Single() == "external", "trusted forwarded WAN request follows the external download path and preserves range bytes");
                Check(clock.Elapsed.TotalSeconds is > .85 and < 4,
                    $"external downloads obey 1 Mbps with no viewers ({clock.Elapsed.TotalSeconds:F3}s for 128 KiB)");
            }

            using (var set = await Admin("/admin/deployments", new DeploymentCommand("bandwidth", UploadKbps: 900_000, DownloadKbps: 900_000)))
            {
                set.EnsureSuccessStatusCode();
                var reply = await set.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json, timeout.Token);
                var saved = EndpointConfig.Load(configPath);
                Check(reply?.UploadKbps == 900_000 && reply.DownloadKbps == 900_000 && saved.UploadBudgetKbps == 900_000 && saved.DownloadBudgetKbps == 900_000,
                    "supported bandwidth operation stores and returns exactly 900000 Kbps upload and download");
                Check(MonitorWindow.ConfigurationDomain(reply!) == "configured.nest.example.test" && saved.DeploymentSettings == config.DeploymentSettings,
                    "configuration domain comes from saved canonical relay and bandwidth changes preserve it");
            }
            using (var request = External())
            {
                clock.Restart();
                using var response = await http.SendAsync(request, timeout.Token);
                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                Check(response.IsSuccessStatusCode && bytes.Length == payload.Length && SHA256.HashData(bytes).SequenceEqual(digest),
                    "900 Mbps external HTTP download preserves the complete 32 MiB payload hash");
                Check(clock.Elapsed.TotalSeconds is > .20 and < 5,
                    $"effective WAN pacing changes without restart and exceeds old 20 Mbps cap ({clock.Elapsed.TotalSeconds:F3}s for 32 MiB)");
            }
            using (var local = await http.GetAsync($"http://127.0.0.1:{port}/viewer/", timeout.Token))
                Check(local.Headers.GetValues("X-BiRD-Route").Single() == "local" &&
                    SHA256.HashData(await local.Content.ReadAsByteArrayAsync(timeout.Token)).SequenceEqual(digest),
                    "actual loopback request retains the local bypass and complete payload");

            using (var set = await Admin("/admin/deployments", new DeploymentCommand("bandwidth", UploadKbps: 900_000, DownloadKbps: 1000)))
                set.EnsureSuccessStatusCode();
            using (var request = External())
            {
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 131071);
                clock.Restart();
                using var response = await http.SendAsync(request, timeout.Token);
                Check(response.IsSuccessStatusCode && (await response.Content.ReadAsByteArrayAsync(timeout.Token)).Length == 131072 &&
                    clock.Elapsed.TotalSeconds is > .85 and < 4,
                    $"separate 1 Mbps download limit applies within the 900 Mbps shared total ({clock.Elapsed.TotalSeconds:F3}s)");
            }
            using (var legacy = await Admin("/admin/deployments", new DeploymentCommand("bandwidth", UploadKbps: 800_000)))
            {
                legacy.EnsureSuccessStatusCode();
                var reply = await legacy.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json, timeout.Token);
                Check(reply?.UploadKbps == 800_000 && reply.DownloadKbps == 1000, "older upload-only clients preserve the separate download setting");
            }
            foreach (var invalid in new[] {
                new DeploymentCommand("bandwidth", UploadKbps: 0, DownloadKbps: 900_000),
                new DeploymentCommand("bandwidth", UploadKbps: 900_000, DownloadKbps: 0),
                new DeploymentCommand("bandwidth", UploadKbps: 900_000, DownloadKbps: 1000, UseUploadForDownloads: true) })
            {
                using var response = await Admin("/admin/deployments", invalid);
                Check(response.StatusCode == HttpStatusCode.BadRequest && EndpointConfig.Load(configPath).UploadBudgetKbps == 800_000 &&
                    EndpointConfig.Load(configPath).DownloadBudgetKbps == 1000, "invalid or conflicting bandwidth settings are rejected without mutation");
            }
            using (var clear = await Admin("/admin/deployments", new DeploymentCommand("bandwidth", UploadKbps: 900_000, UseUploadForDownloads: true)))
            {
                clear.EnsureSuccessStatusCode();
                var reply = await clear.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json, timeout.Token);
                Check(reply?.UploadKbps == 900_000 && reply.DownloadKbps is null && EndpointConfig.Load(configPath).DownloadBudgetKbps is null,
                    "disabling the separate download option persists inheritance without changing the total limit");
            }
            Check(MonitorWindow.ConfigurationDomain(new(null, LocalOnly: true)) == "Local only" &&
                MonitorWindow.ConfigurationDomain(new()) == "Not configured", "domain readout distinguishes local-only and unconfigured Nest");
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            Directory.Delete(root, true);
        }
        Console.WriteLine($"PASS {passed} Nest bandwidth checks (isolated loopback server; no public Nest changed)");

        Task<HttpResponseMessage> Admin<T>(string path, T body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}" + path)
                { Content = JsonContent.Create(body, options: Wire.Json) };
            request.Headers.Authorization = new("Bearer", config.AdminKey);
            return Send();
            async Task<HttpResponseMessage> Send() { using (request) return await http.SendAsync(request, timeout.Token); }
        }
        HttpRequestMessage External()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/viewer/");
            request.Headers.Add("X-Forwarded-For", "203.0.113.7");
            request.Headers.Add("X-Forwarded-Proto", "https");
            return request;
        }
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }
}
