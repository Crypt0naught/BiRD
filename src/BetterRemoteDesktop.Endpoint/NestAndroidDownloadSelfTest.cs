using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestAndroidDownloadSelfTest
{
    internal static async Task Run()
    {
        await Run(television: false);
        await Run(television: true);
    }

    private static async Task Run(bool television)
    {
        string routeRoot = television ? NestAndroidDownloads.TvRoute : NestAndroidDownloads.Route;
        string otherRoute = television ? NestAndroidDownloads.Route : NestAndroidDownloads.TvRoute;
        string package = television ? AndroidPayload.TvPackageName : AndroidPayload.PackageName;
        string apkName = television ? "BiRD-Watcher-TV.apk" : "BiRD-Watcher.apk";
        string otherApkName = television ? "BiRD-Watcher.apk" : "BiRD-Watcher-TV.apk";
        string root = Path.Combine(Path.GetTempPath(), "brd-android-http-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        string configPath = Path.Combine(root, "endpoint.json"), bundled = AndroidUsbSelfTest.Fixture(Path.Combine(root, "Android"));
        AndroidTvStoreSelfTest.Fixture(bundled, "0.1.3", 4);
        var config = new EndpointConfig(EndpointConfig.NewKey(), [], [], []); config.Save(configPath);
        string viewer = Path.Combine(root, "viewer.exe"); File.WriteAllBytes(viewer, "synthetic viewer"u8.ToArray());
        int port = FreePort(), admin;
        do { admin = FreePort(); } while (admin == port);
        var app = new RelayServer(configPath).Create("127.0.0.1", port, admin, viewerDownloadPath: viewer, signViewer: () => { }, androidPayloadPath: bundled);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        async Task Publish(string op, string? relay = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{admin}/admin/downloads")
            { Content = JsonContent.Create(new NestDownloadCommand(op, relay ?? $"ws://127.0.0.1:{port}/relay"), options: Wire.Json) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AdminKey);
            using var response = await http.SendAsync(request); response.EnsureSuccessStatusCode();
        }
        async Task<AndroidRelease> Metadata() => await http.GetFromJsonAsync<AndroidRelease>(routeRoot + "/manifest.json", Wire.Json) ?? throw new Exception("Missing Android metadata.");
        try
        {
            await app.StartAsync();
            using (var response = await http.GetAsync(routeRoot)) Check(response.StatusCode == HttpStatusCode.NotFound, "unpublished Android setup is unavailable");
            using (var response = await http.GetAsync(routeRoot + "/manifest.json")) Check(response.StatusCode == HttpStatusCode.NotFound, "unpublished Android metadata is unavailable");
            await Publish("publish");
            var first = await Metadata();
            byte[] original = File.ReadAllBytes(Path.Combine(bundled, apkName));
            Check(first.Format == 1 && first.Package == package && first.VersionCode == 4 && first.MinSdk == 29 && first.Length == original.Length &&
                first.Sha256 == Convert.ToHexString(SHA256.HashData(original)) && first.ApkUrl == routeRoot + "/" + first.Sha256 + "/" + apkName,
                "public metadata binds exact APK identity, version, size, hash and same-origin immutable path");
            Check(!(await http.GetStringAsync(routeRoot)).Contains("intent://", StringComparison.Ordinal), "loopback downloads offer the APK without a public setup link");
            const string relayA = "wss://first.example.com/relay", relayB = "wss://second.example.com:8443/custom/relay";
            string scheme = television ? "bird-perch" : "bird-watcher";
            await Publish("publish", relayA);
            string setup = await http.GetStringAsync(routeRoot + "?relay=wss://untrusted.example.com/relay");
            Check(setup.Contains($"intent://setup?relay={Uri.EscapeDataString(relayA)}#Intent;scheme={scheme};package={package};end", StringComparison.Ordinal) &&
                setup.Contains($"href=\"{first.ApkUrl}\"", StringComparison.Ordinal) && !setup.Contains("untrusted.example.com", StringComparison.Ordinal),
                "Android setup uses the published Nest relay and verified APK path");
            await Publish("publish", relayB);
            setup = await http.GetStringAsync(routeRoot);
            Check(setup.Contains(Uri.EscapeDataString(relayB), StringComparison.Ordinal) && !setup.Contains(relayA, StringComparison.Ordinal) && await Metadata() == first,
                "relay reconfiguration updates setup without modifying APK metadata or identity");
            using (var response = await http.GetAsync($"http://127.0.0.1:{admin}" + routeRoot))
                Check(response.StatusCode == HttpStatusCode.NotFound, "Android setup is excluded from the administration listener");
            using (var head = new HttpRequestMessage(HttpMethod.Head, routeRoot + "/manifest.json"))
            using (var response = await http.SendAsync(head))
            {
                Check(response.IsSuccessStatusCode && response.Content.Headers.ContentLength > 0 && (await response.Content.ReadAsByteArrayAsync()).Length == 0 && response.Headers.ETag is not null,
                    "Android metadata HEAD reports a bounded body length and strong ETag");
                using var conditional = new HttpRequestMessage(HttpMethod.Get, routeRoot + "/manifest.json");
                conditional.Headers.IfNoneMatch.Add(response.Headers.ETag!);
                using var unchanged = await http.SendAsync(conditional);
                Check(unchanged.StatusCode == HttpStatusCode.NotModified && (await unchanged.Content.ReadAsByteArrayAsync()).Length == 0, "unchanged Android metadata supports a low-noise conditional request");
            }
            using (var response = await http.GetAsync(first.ApkUrl)) Check(response.IsSuccessStatusCode && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(original) &&
                response.Headers.ETag?.Tag == '"' + first.Sha256 + '"' && response.Content.Headers.ContentType?.MediaType == "application/vnd.android.package-archive", "anonymous APK download matches complete advertised bytes and ETag");
            using (var request = new HttpRequestMessage(HttpMethod.Head, first.ApkUrl))
            using (var response = await http.SendAsync(request)) Check(response.Content.Headers.ContentLength == original.Length && (await response.Content.ReadAsByteArrayAsync()).Length == 0, "APK HEAD reports length without a response body");
            using (var request = new HttpRequestMessage(HttpMethod.Get, first.ApkUrl))
            {
                request.Headers.Range = new RangeHeaderValue(1, 4);
                using var response = await http.SendAsync(request); Check(response.StatusCode == HttpStatusCode.PartialContent && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(original[1..5]), "immutable APK supports verified resumable ranges");
            }
            foreach (string route in new[] { routeRoot + "/manifest.json", first.ApkUrl })
            { using var response = await http.GetAsync($"http://127.0.0.1:{admin}" + route); Check(response.StatusCode == HttpStatusCode.NotFound, "Android downloads excluded from administration listener"); }
            using (var response = await http.GetAsync(routeRoot + "/" + new string('0', 64) + "/" + apkName)) Check(response.StatusCode == HttpStatusCode.NotFound, "unknown APK hash cannot select arbitrary files");
            using (var response = await http.GetAsync(routeRoot + "/" + first.Sha256 + "/manifest.json")) Check(response.StatusCode == HttpStatusCode.NotFound, "APK route cannot expose private generation manifests or tools");
            using (var response = await http.GetAsync(otherRoute + "/" + first.Sha256 + "/" + otherApkName)) Check(response.StatusCode == HttpStatusCode.NotFound, "a phone or TV hash cannot select an APK from the other channel");
            var otherBefore = await http.GetFromJsonAsync<AndroidRelease>(otherRoute + "/manifest.json", Wire.Json);
            string update = Path.Combine(root, "update.apk"); AndroidUsbSelfTest.CreateApk(update, package, "0.1.4", 5);
            AndroidClientStore.Publish(update, bundled, root, default, television);
            var second = await Metadata();
            Check(second.VersionCode == 5 && second.Version == "0.1.4" && second.Sha256 != first.Sha256, "independent APK publication updates live metadata without a Nest restart");
            Check(await http.GetFromJsonAsync<AndroidRelease>(otherRoute + "/manifest.json", Wire.Json) == otherBefore, "publishing one channel leaves the other channel's metadata unchanged");
            using (var response = await http.GetAsync(first.ApkUrl)) Check((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(original), "previous advertised APK remains immutable after publication");
            using (var response = await http.GetAsync(second.ApkUrl)) Check(Convert.ToHexString(SHA256.HashData(await response.Content.ReadAsByteArrayAsync())) == second.Sha256, "new APK URL serves its complete advertised hash");
            AndroidUsbSelfTest.CreateApk(Path.Combine(bundled, apkName), package, "0.1.5", 6);
            byte[] upgraded = File.ReadAllBytes(Path.Combine(bundled, apkName));
            var nextBundle = AndroidPayload.Load(bundled, television) with { Version = "0.1.5", VersionCode = 6 };
            nextBundle = nextBundle with { Files = nextBundle.Files.Select(f => f.Name == nextBundle.Apk ? new AndroidPayloadFile(f.Name, upgraded.Length, Convert.ToHexString(SHA256.HashData(upgraded))) : f).ToArray() };
            File.WriteAllBytes(Path.Combine(bundled, AndroidPayload.ManifestName(television)), JsonSerializer.SerializeToUtf8Bytes(nextBundle, Wire.Json));
            Check((await Metadata()).VersionCode == 6, "newer bundled client supersedes an older independent selection");
            using (var response = await http.GetAsync(first.ApkUrl)) Check((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(original), "bundled APK remains available after a later Nest payload replaces it");
            using (var response = await http.GetAsync(second.ApkUrl)) Check(Convert.ToHexString(SHA256.HashData(await response.Content.ReadAsByteArrayAsync())) == second.Sha256, "independently published APK survives a later Nest payload");
            await Publish("unpublish");
            foreach (string route in new[] { routeRoot, routeRoot + "/manifest.json", first.ApkUrl })
            { using var response = await http.GetAsync(route); Check(response.StatusCode == HttpStatusCode.NotFound, "unpublish withdraws Android release metadata and APKs"); }
            Console.WriteLine($"Android {(television ? "TV" : "phone")} download HTTP tests passed: {passed}.");
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); Directory.Delete(root, true); }
    }
    private static int FreePort() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); try { return ((IPEndPoint)listener.LocalEndpoint).Port; } finally { listener.Stop(); } }
}
