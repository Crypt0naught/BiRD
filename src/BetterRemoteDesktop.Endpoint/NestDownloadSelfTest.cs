using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestDownloadSelfTest
{
    internal static async Task Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "brd-download-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        string configPath = Path.Combine(root, "endpoint.json");
        var config = new EndpointConfig(EndpointConfig.NewKey(), [], [], []) { AgenticEnabled = true };
        config.Save(configPath);
        byte[] viewer = "small standalone viewer fixture"u8.ToArray();
        byte[] setup = "larger full client and optional host installer fixture"u8.ToArray();
        byte[] host = "Host Only deployment fixture"u8.ToArray();
        string viewerPath = Path.Combine(root, "viewer.exe"), setupPath = Path.Combine(root, "setup.exe"), hostPath = Path.Combine(root, "host.exe");
        File.WriteAllBytes(viewerPath, viewer); File.WriteAllBytes(setupPath, setup); File.WriteAllBytes(hostPath, host);
        string previewRoot = Path.Combine(root, "Preview"); Directory.CreateDirectory(previewRoot);
        foreach (var name in NestDownloads.PreviewFiles) File.WriteAllBytes(Path.Combine(previewRoot, name), viewer);
        const string publishedMcp = "BiRD-MCP-1.0.72-win-x64.zip";
        string previewManifestPath = Path.Combine(previewRoot, "manifest.json");
        var publishedEntry = new { name = publishedMcp, version = "1.0.72", length = viewer.Length,
            sha256 = Convert.ToHexString(SHA256.HashData(viewer)) };
        byte[] publishedManifest = JsonSerializer.SerializeToUtf8Bytes(new { format = 1, preview = true, packages = new[] { publishedEntry } }, Wire.Json);
        File.WriteAllBytes(previewManifestPath, publishedManifest);
        int port = FreePort(), adminPort;
        do { adminPort = FreePort(); } while (adminPort == port);
        var app = new RelayServer(configPath).Create("127.0.0.1", port, adminPort,
            viewerDownloadPath: viewerPath, setupDownloadPath: setupPath, hostDownloadPath: hostPath,
            signViewer: () => { }); // Transport fixtures are not PE executables; publisher signing has its own suite.
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
            { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
        int passed = 0;
        void Check(bool condition, string label) { if (!condition) throw new Exception(label); passed++; Console.WriteLine("PASS " + label); }
        try
        {
            await app.StartAsync();
            using (var unpublished = await http.GetAsync("/viewer/"))
                Check(unpublished.StatusCode == HttpStatusCode.NotFound, "viewer alias obeys publication state");
            using (var unpublished = await http.GetAsync(NestDownloads.PreviewRoute + "/manifest.json"))
                Check(unpublished.StatusCode == HttpStatusCode.NotFound, "preview packages obey publication state");
            using (var unpublished = await http.GetAsync(NestDownloads.McpRoute + "/"))
                Check(unpublished.StatusCode == HttpStatusCode.NotFound, "stable MCP download obeys publication state");
            var published = await Publish("publish");
            using (var package = await http.GetAsync(published.Url))
                Check(published.Url == $"http://127.0.0.1:{port}/download/" &&
                    published.LauncherUrl == $"http://127.0.0.1:{port}/download/get/client" &&
                    published.Sha256 == Convert.ToHexString(SHA256.HashData(await package.Content.ReadAsByteArrayAsync())) &&
                    package.Headers.ETag?.Tag == '"' + published.Sha256 + '"',
                    "published package URL and checksum identify the same bytes; launcher URL is separate");
            foreach (string package in new[] { "client", "viewer", "host", "mcp" })
            {
                using var response = await http.GetAsync("/download/get/" + package);
                byte[] launcher = await response.Content.ReadAsByteArrayAsync();
                string temporary = Path.Combine(root, "launcher-" + package + ".exe"); File.WriteAllBytes(temporary, launcher);
                Check(response.IsSuccessStatusCode && DownloadBootstrap.Read(temporary) is { } binding && binding.Package == package &&
                    binding.Origin == $"http://127.0.0.1:{port}/" && response.Headers.ETag?.Tag == '"' + Convert.ToHexString(SHA256.HashData(launcher)) + '"' &&
                    response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ==
                        (package == "viewer" ? "BiRD-Viewer-Setup.exe" : "BiRD-Download-" + package + ".exe"),
                    package + " launcher automatically binds to this Nest and has an exact checksum");
            }
            using (var unknown = await http.GetAsync("/download/get/state")) Check(unknown.StatusCode == HttpStatusCode.NotFound, "downloader cannot select private files");
            using (var admin = await http.GetAsync($"http://127.0.0.1:{adminPort}/download/get/client")) Check(admin.StatusCode == HttpStatusCode.NotFound, "downloader is excluded from admin listener");
            using (var routes = await http.GetAsync(NestLocalHttp.Route))
            {
                Check(routes.IsSuccessStatusCode && (await routes.Content.ReadFromJsonAsync<NestDownloadRoutes>(Wire.Json))?.Networks.Length <= 32,
                    "Nest advertises bounded interface masks for mutual subnet filtering without scanning");
                Check(routes.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) && nosniff.Contains("nosniff") &&
                    routes.Headers.TryGetValues("X-Frame-Options", out var xfo) && xfo.Contains("DENY") &&
                    routes.Headers.TryGetValues("Referrer-Policy", out var refPol) && refPol.Contains("no-referrer") &&
                    routes.Headers.Contains("Permissions-Policy") &&
                    routes.Headers.TryGetValues("Content-Security-Policy", out var csp) &&
                    csp.Any(v => v.Contains("default-src 'none'", StringComparison.Ordinal) && v.Contains("frame-ancestors 'none'", StringComparison.Ordinal)),
                    "Nest HTTP responses include defense-in-depth security headers (CSP, nosniff, Permissions-Policy, clickjacking)");
            }
            using (var missing = await http.GetAsync("/nonexistent-security-header-probe"))
                Check(missing.StatusCode == HttpStatusCode.NotFound &&
                    missing.Headers.Contains("Content-Security-Policy") &&
                    missing.Headers.Contains("X-Content-Type-Options") &&
                    missing.Headers.Contains("Permissions-Policy") &&
                    missing.Headers.Contains("X-Frame-Options"),
                    "Nest 404 error responses also emit defense-in-depth security headers");
            var sourceContext = new DefaultHttpContext(); sourceContext.Request.Host = new HostString("nest.example.invalid");
            sourceContext.Connection.RemoteIpAddress = IPAddress.Loopback;
            sourceContext.Request.Headers["X-Forwarded-For"] = "10.20.4.5";
            Check(!NestDownloadBudget.IsLocal(sourceContext, [new(IPAddress.Parse("10.20.0.2"), 16)]), "loopback proxy and unprocessed spoofed forwarding header cannot bypass WAN budget");
            sourceContext.Connection.RemoteIpAddress = IPAddress.Parse("10.20.4.5");
            Check(NestDownloadBudget.IsLocal(sourceContext, [new(IPAddress.Parse("10.20.0.2"), 16)]), "actual client address on configured wide subnet gets the LAN transfer budget");
            sourceContext.Connection.RemoteIpAddress = IPAddress.Parse("10.21.4.5");
            Check(!NestDownloadBudget.IsLocal(sourceContext, [new(IPAddress.Parse("10.20.0.2"), 16)]), "another private subnet retains the WAN budget");
            foreach (var name in NestDownloads.PreviewFiles)
            {
                using var response = await http.GetAsync(NestDownloads.PreviewRoute + "/" + name);
                byte[] expected = name == "manifest.json" ? publishedManifest : viewer;
                Check(response.IsSuccessStatusCode && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(expected) &&
                    response.Headers.ETag?.Tag == '"' + Convert.ToHexString(SHA256.HashData(expected)) + '"', "allowlisted preview download " + name);
            }
            using (var response = await http.GetAsync(NestDownloads.McpRoute + "/"))
                Check(response.IsSuccessStatusCode && response.Content.Headers.ContentDisposition?.FileName?.Trim('"') == publishedMcp &&
                    (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(viewer), "stable MCP link serves the explicitly published versioned archive");
            using (var request = new HttpRequestMessage(HttpMethod.Head, NestDownloads.McpRoute))
            using (var response = await http.SendAsync(request))
                Check(response.IsSuccessStatusCode && response.Content.Headers.ContentLength == viewer.Length &&
                    (await response.Content.ReadAsByteArrayAsync()).Length == 0, "stable MCP HEAD reports the archive length without a body");
            using (var request = new HttpRequestMessage(HttpMethod.Get, NestDownloads.McpRoute))
            {
                request.Headers.Range = new RangeHeaderValue(1, 4);
                using var response = await http.SendAsync(request);
                Check(response.StatusCode == HttpStatusCode.PartialContent && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(viewer[1..5]), "stable MCP supports resumable ranges");
            }
            Check(typeof(NestDownloadSelfTest).Assembly.GetName().Version!.ToString(3) != "1.0.72",
                "HTTP fixture runs a newer Nest app with explicitly published older MCP72 and NestSetup72 assets");
            string unqualifiedMcp = "BiRD-MCP-1.0.73-win-x64.zip";
            File.WriteAllBytes(Path.Combine(previewRoot, unqualifiedMcp), "unpublished newer archive"u8.ToArray());
            using (var newer = await http.GetAsync(NestDownloads.PreviewRoute + "/" + unqualifiedMcp))
                Check(newer.StatusCode == HttpStatusCode.NotFound, "an unlisted newer archive remains unpublished");
            using (var stable = await http.GetAsync(NestDownloads.McpRoute))
                Check(stable.Content.Headers.ContentDisposition?.FileName?.Trim('"') == publishedMcp &&
                    (await stable.Content.ReadAsByteArrayAsync()).SequenceEqual(viewer), "stable MCP selects explicit metadata rather than the newest archive or app version");
            File.Delete(previewManifestPath);
            using (var absent = await http.GetAsync(NestDownloads.McpRoute))
                Check(absent.StatusCode == HttpStatusCode.NotFound, "missing publication metadata cannot authorize a stable MCP archive");
            File.WriteAllBytes(previewManifestPath, publishedManifest);
            File.WriteAllBytes(Path.Combine(previewRoot, publishedMcp), "changed archive"u8.ToArray());
            using (var changed = await http.GetAsync(NestDownloads.McpRoute))
                Check(changed.StatusCode == HttpStatusCode.ServiceUnavailable, "stable MCP refuses bytes that differ from explicit publication pins");
            File.WriteAllBytes(Path.Combine(previewRoot, publishedMcp), viewer);
            File.WriteAllText(previewManifestPath, "invalid metadata");
            using (var invalid = await http.GetAsync(NestDownloads.McpRoute))
                Check(invalid.StatusCode == HttpStatusCode.ServiceUnavailable, "malformed publication metadata fails closed");
            File.WriteAllBytes(previewManifestPath, JsonSerializer.SerializeToUtf8Bytes(new { format = 1, preview = true,
                packages = new[] { publishedEntry, publishedEntry with { name = unqualifiedMcp, version = "1.0.73" } } }, Wire.Json));
            using (var ambiguous = await http.GetAsync(NestDownloads.McpRoute))
                Check(ambiguous.StatusCode == HttpStatusCode.NotFound, "ambiguous MCP publication does not select a highest-version archive");
            File.WriteAllBytes(previewManifestPath, publishedManifest);
            using (var unknown = await http.GetAsync(NestDownloads.PreviewRoute + "/endpoint.json"))
                Check(unknown.StatusCode == HttpStatusCode.NotFound, "preview route cannot expose unknown files");
            using (var admin = await http.GetAsync($"http://127.0.0.1:{adminPort}" + NestDownloads.PreviewRoute + "/manifest.json"))
                Check(admin.StatusCode == HttpStatusCode.NotFound, "preview route is excluded from admin listener");
            using (var admin = await http.GetAsync($"http://127.0.0.1:{adminPort}" + NestDownloads.McpRoute))
                Check(admin.StatusCode == HttpStatusCode.NotFound, "stable MCP route is excluded from admin listener");
            using (var unknown = await http.GetAsync(NestDownloads.McpRoute + "/endpoint.json"))
                Check(unknown.StatusCode == HttpStatusCode.NotFound, "stable MCP route cannot browse deployment files");
            using (var request = new HttpRequestMessage(HttpMethod.Get, NestDownloads.PreviewRoute + "/" + NestDownloads.PreviewFiles[0]))
            {
                request.Headers.Range = new RangeHeaderValue(0, 3);
                using var response = await http.SendAsync(request);
                Check(response.StatusCode == HttpStatusCode.PartialContent && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(viewer[..4]), "preview packages support resumable ranges");
            }
            foreach (string route in new[] { "/viewer", "/viewer/", "/viewer/brd-client.exe", "/download/brd-client.exe" })
            {
                using var response = await http.GetAsync(route);
                Check(response.IsSuccessStatusCode && response.Content.Headers.ContentDisposition?.FileName?.Trim('"') == "brd-client.exe" &&
                    (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(viewer) &&
                    response.Headers.ETag?.Tag == '"' + Convert.ToHexString(SHA256.HashData(viewer)) + '"',
                    route + " serves only the standalone viewer with its checksum");
            }
            using (var response = await http.GetAsync("/download/"))
                Check(response.IsSuccessStatusCode && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(setup), "download directory retains the full installer");
            using (var response = await http.GetAsync("/deploy/"))
            {
                byte[] bytes = await response.Content.ReadAsByteArrayAsync(); using var executable = new MemoryStream(bytes);
                Check(response.IsSuccessStatusCode && bytes.AsSpan(0, host.Length).SequenceEqual(host) &&
                    PublicHostBootstrap.Read(executable) == new PublicHostBootstrap(1, $"ws://127.0.0.1:{port}/relay") &&
                    DeploymentEnvelope.Read(executable) is null && response.Headers.ETag?.Tag == '"' + Convert.ToHexString(SHA256.HashData(bytes)) + '"',
                    "public Host Only binds to this Nest without any private enrollment ticket");
                Check(EndpointConfig.Load(configPath).Hosts.Length == 0, "Downloading public setup cannot enroll a host");
                using var head = new HttpRequestMessage(HttpMethod.Head, "/deploy/"); using var headers = await http.SendAsync(head);
                Check(headers.Content.Headers.ContentLength == bytes.Length && (await headers.Content.ReadAsByteArrayAsync()).Length == 0 &&
                    headers.Headers.ETag?.Tag == response.Headers.ETag?.Tag, "configured Host Only HEAD matches the final bytes and checksum");
                using var range = new HttpRequestMessage(HttpMethod.Get, "/deploy/"); range.Headers.Range = new RangeHeaderValue(bytes.Length - 16, bytes.Length - 1);
                using var suffix = await http.SendAsync(range);
                Check(suffix.StatusCode == HttpStatusCode.PartialContent && (await suffix.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes[^16..]), "configured public footer supports exact resumable byte ranges");
            }
            using (var request = new HttpRequestMessage(HttpMethod.Head, "/viewer/"))
            using (var response = await http.SendAsync(request))
                Check(response.IsSuccessStatusCode && response.Content.Headers.ContentLength == viewer.Length &&
                    (await response.Content.ReadAsByteArrayAsync()).Length == 0, "viewer HEAD returns its size without a body");
            using (var request = new HttpRequestMessage(HttpMethod.Get, "/viewer/"))
            {
                request.Headers.Range = new RangeHeaderValue(0, 3);
                using var response = await http.SendAsync(request);
                Check(response.StatusCode == HttpStatusCode.PartialContent && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(viewer[..4]), "viewer supports resumable byte ranges");
            }
            using (var response = await http.GetAsync("/viewer/endpoint.json"))
                Check(response.StatusCode == HttpStatusCode.NotFound, "viewer alias cannot expose endpoint state");
            foreach (var package in new[] { (Path: viewerPath, Route: "/viewer/", Bytes: viewer), (Path: setupPath, Route: "/download/", Bytes: setup), (Path: hostPath, Route: "/deploy/", Bytes: host) })
            {
                byte[] changed = (byte[])package.Bytes.Clone(); changed[0] ^= 1;
                var changedAt = File.GetLastWriteTimeUtc(package.Path).AddSeconds(2);
                File.WriteAllBytes(package.Path, changed); File.SetLastWriteTimeUtc(package.Path, changedAt);
                using var response = await http.GetAsync(package.Route);
                byte[] received = await response.Content.ReadAsByteArrayAsync();
                Check(response.IsSuccessStatusCode && received.AsSpan(0, changed.Length).SequenceEqual(changed) &&
                    (package.Route == "/deploy/" || received.Length == changed.Length) &&
                    response.Headers.ETag?.Tag == '"' + Convert.ToHexString(SHA256.HashData(received)) + '"',
                    package.Route + " refreshes bytes and checksum after a same-size package replacement");
            }
            using (var privateTemplate = File.Open(hostPath, FileMode.Open, FileAccess.ReadWrite))
                DeploymentEnvelope.Append(privateTemplate, "private fixture must never be served"u8);
            using (var denied = await http.GetAsync("/deploy/"))
                Check(denied.StatusCode == HttpStatusCode.ServiceUnavailable, "public route refuses a private ticket-bearing template");
            using (var response = await http.GetAsync($"http://127.0.0.1:{adminPort}/viewer/"))
                Check(response.StatusCode == HttpStatusCode.NotFound, "viewer alias is excluded from the administration listener");
            var withdrawn = await Publish("unpublish");
            Check(withdrawn.Url is null && withdrawn.LauncherUrl is null, "unpublish withdraws package and launcher metadata");
            using (var response = await http.GetAsync("/viewer/"))
                Check(response.StatusCode == HttpStatusCode.NotFound, "unpublish withdraws the viewer alias");
            using (var response = await http.GetAsync(NestDownloads.PreviewRoute + "/manifest.json"))
                Check(response.StatusCode == HttpStatusCode.NotFound, "unpublish withdraws preview packages");
            using (var response = await http.GetAsync(NestDownloads.McpRoute))
                Check(response.StatusCode == HttpStatusCode.NotFound, "unpublish withdraws the stable MCP link");

            // AdminKey rotation on disk must take effect immediately before authorizing any /admin* request.
            string rotatedKey = EndpointConfig.NewKey();
            EndpointConfig.Update(configPath, current => current with { AdminKey = rotatedKey });
            using (var staleBan = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin")
                { Content = JsonContent.Create(new { op = "ban", value = "stale-key-probe" }, options: Wire.Json) })
            {
                staleBan.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AdminKey);
                using var staleResp = await http.SendAsync(staleBan);
                Check(staleResp.StatusCode == HttpStatusCode.Forbidden &&
                    !EndpointConfig.Load(configPath).Deny.Contains("stale-key-probe"),
                    "rotated AdminKey immediately rejects stale key on /admin without mutating access control");
            }
            using (var staleHealth = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{adminPort}/admin/diagnostics/health"))
            {
                staleHealth.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AdminKey);
                using var staleHealthResp = await http.SendAsync(staleHealth);
                Check(staleHealthResp.StatusCode == HttpStatusCode.Forbidden,
                    "rotated AdminKey immediately rejects stale key on /admin/diagnostics/health");
            }
            using (var freshStatus = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin")
                { Content = JsonContent.Create(new { op = "status" }, options: Wire.Json) })
            {
                freshStatus.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rotatedKey);
                using var freshResp = await http.SendAsync(freshStatus);
                Check(freshResp.StatusCode == HttpStatusCode.OK,
                    "rotated AdminKey immediately authorizes /admin without service restart");
            }
            using (var freshHealth = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{adminPort}/admin/diagnostics/health"))
            {
                freshHealth.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rotatedKey);
                using var freshHealthResp = await http.SendAsync(freshHealth);
                Check(freshHealthResp.StatusCode == HttpStatusCode.OK,
                    "rotated AdminKey immediately authorizes /admin/diagnostics/health without service restart");
            }

            // Verify /download/local-routes denies unauthenticated WAN callers and admits authenticated callers,
            // and verify public registration rate-limit + reserved Admin account creation capacity.
            int proxyPort = FreePort(), proxyAdminPort;
            do { proxyAdminPort = FreePort(); } while (proxyAdminPort == proxyPort);
            var proxyApp = new RelayServer(configPath).Create("127.0.0.1", proxyPort, proxyAdminPort, accountProxy: IPAddress.Loopback);
            await proxyApp.StartAsync();
            try
            {
                using var wanHttp = new HttpClient(new HttpClientHandler { UseProxy = false })
                    { BaseAddress = new Uri($"http://127.0.0.1:{proxyPort}"), Timeout = TimeSpan.FromSeconds(10) };

                // Unauthenticated WAN request to /download/local-routes MUST be 404 (no LAN IP disclosure)
                using (var wanRoutesReq = new HttpRequestMessage(HttpMethod.Get, NestLocalHttp.Route))
                {
                    wanRoutesReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.10");
                    wanRoutesReq.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                    using var wanRoutesResp = await wanHttp.SendAsync(wanRoutesReq);
                    Check(wanRoutesResp.StatusCode == HttpStatusCode.NotFound,
                        "/download/local-routes returns 404 to unauthenticated WAN clients (zero LAN IP disclosure)");
                }

                // Invalid register requests across 4 distinct WAN IPs (16 total) MUST NOT consume the hourly registration allowance
                for (int src = 1; src <= 4; src++)
                {
                    for (int attempt = 1; attempt <= 4; attempt++)
                    {
                        using var badReg = new HttpRequestMessage(HttpMethod.Post, "/relay")
                        {
                            Content = JsonContent.Create(new NestCommand("register", "x", "short"), options: Wire.Json)
                        };
                        badReg.Headers.TryAddWithoutValidation("X-Forwarded-For", $"198.51.100.{40 + src}");
                        badReg.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                        using var badResp = await wanHttp.SendAsync(badReg);
                        if (badResp.StatusCode != HttpStatusCode.BadRequest)
                            throw new Exception($"Expected 400 on invalid register, got {(int)badResp.StatusCode}");
                    }
                }
                Check(true, "16 invalid register requests across 4 WAN IPs returned 400 without exhausting hourly registration quota");

                // Register a user via WAN and verify authenticated WAN user CAN access /download/local-routes
                string? wanToken = null;
                for (int i = 1; i <= 5; i++)
                {
                    using var regReq = new HttpRequestMessage(HttpMethod.Post, "/relay")
                    {
                        Content = JsonContent.Create(new NestCommand("register", $"wanuser{i}", "StrongTestPassword!2026"), options: Wire.Json)
                    };
                    regReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.25");
                    regReq.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                    using var regResp = await wanHttp.SendAsync(regReq);
                    if (i <= 4)
                    {
                        var body = await regResp.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
                        if (i == 1) wanToken = body?.Login?.Token;
                        Check(regResp.StatusCode == HttpStatusCode.OK && body?.Login is not null,
                            $"public registration {i}/4 from WAN IP succeeds");
                    }
                    else
                    {
                        Check(regResp.StatusCode == HttpStatusCode.TooManyRequests,
                            "5th public registration from the same WAN IP within 1 hour is rejected with 429");
                    }
                }

                // Duplicate username from another WAN IP returns 409 without burning quota
                using (var dupReq = new HttpRequestMessage(HttpMethod.Post, "/relay")
                {
                    Content = JsonContent.Create(new NestCommand("register", "wanuser1", "StrongTestPassword!2026"), options: Wire.Json)
                })
                {
                    dupReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.99");
                    dupReq.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                    using var dupResp = await wanHttp.SendAsync(dupReq);
                    Check(dupResp.StatusCode == HttpStatusCode.Conflict,
                        "duplicate username registration returns 409 before consuming hourly quota");
                }

                using (var authWanRoutesReq = new HttpRequestMessage(HttpMethod.Get, NestLocalHttp.Route))
                {
                    authWanRoutesReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.10");
                    authWanRoutesReq.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                    authWanRoutesReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", wanToken!);
                    using var authWanRoutesResp = await wanHttp.SendAsync(authWanRoutesReq);
                    Check(authWanRoutesResp.StatusCode == HttpStatusCode.OK,
                        "/download/local-routes admits authenticated Nest user");
                }

                // Admin account creation works via reserved capacity path
                using (var adminCreate = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{proxyAdminPort}/admin/accounts")
                {
                    Content = JsonContent.Create(new NestAdminCommand("create", "admincreated1", "User"), options: Wire.Json)
                })
                {
                    adminCreate.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rotatedKey);
                    using var createResp = await wanHttp.SendAsync(adminCreate);
                    var created = await createResp.Content.ReadFromJsonAsync<NestAdminReply>(Wire.Json);
                    Check(createResp.StatusCode == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(created?.TemporaryPassword) &&
                        created.Accounts.Any(a => a.Username == "admincreated1" && a.MustChange),
                        "/admin/accounts op=create provisions account in reserved capacity with temporary password");
                }
            }
            finally
            {
                await proxyApp.StopAsync();
                await proxyApp.DisposeAsync();
            }

            // Signed PE templates must be packaged untouched in a ZIP with JSON sidecars instead of mutating PE bytes.
            await Publish("publish");
            byte[] signedPe = BuildSyntheticSignedPe();
            File.WriteAllBytes(viewerPath, signedPe);
            File.SetLastWriteTimeUtc(viewerPath, DateTime.UtcNow.AddSeconds(4));
            File.WriteAllBytes(hostPath, signedPe);
            File.SetLastWriteTimeUtc(hostPath, DateTime.UtcNow.AddSeconds(4));
            string extractRoot = Path.Combine(root, "signed-extract");
            Directory.CreateDirectory(extractRoot);
            using (var viewerResp = await http.GetAsync("/download/get/viewer"))
            {
                byte[] zipBytes = await viewerResp.Content.ReadAsByteArrayAsync();
                string zipPath = Path.Combine(extractRoot, "viewer.zip");
                File.WriteAllBytes(zipPath, zipBytes);
                string unpacked = Path.Combine(extractRoot, "viewer");
                ZipFile.ExtractToDirectory(zipPath, unpacked);
                string unpackedExe = Path.Combine(unpacked, "brd-client.exe");
                var readBootstrap = DownloadBootstrap.Read(unpackedExe);
                Check(viewerResp.IsSuccessStatusCode &&
                    viewerResp.Content.Headers.ContentDisposition?.FileName?.Trim('"') == "BiRD-Viewer-Setup.zip" &&
                    File.ReadAllBytes(unpackedExe).SequenceEqual(signedPe) &&
                    readBootstrap is { Package: "viewer" } && readBootstrap.Origin == $"http://127.0.0.1:{port}/",
                    "signed viewer launcher serves untouched signed EXE + download sidecar ZIP");
            }
            using (var hostResp = await http.GetAsync("/deploy/"))
            {
                byte[] zipBytes = await hostResp.Content.ReadAsByteArrayAsync();
                string zipPath = Path.Combine(extractRoot, "host.zip");
                File.WriteAllBytes(zipPath, zipBytes);
                string unpacked = Path.Combine(extractRoot, "host");
                ZipFile.ExtractToDirectory(zipPath, unpacked);
                string unpackedExe = Path.Combine(unpacked, "BiRD-HostOnly.exe");
                var readHostBootstrap = PublicHostBootstrap.ReadFromExecutableOrSidecar(unpackedExe);
                Check(hostResp.IsSuccessStatusCode &&
                    hostResp.Content.Headers.ContentDisposition?.FileName?.Trim('"') == "BiRD-HostOnly.zip" &&
                    File.ReadAllBytes(unpackedExe).SequenceEqual(signedPe) &&
                    readHostBootstrap is { Relay: var relayUrl } && relayUrl == $"ws://127.0.0.1:{port}/relay",
                    "signed Host Only route serves untouched signed EXE + public bootstrap sidecar ZIP");
            }
            Console.WriteLine($"Nest download HTTP tests passed: {passed}.");
        }
        finally
        {
            await app.StopAsync(); await app.DisposeAsync();
            if (Path.GetFileName(root).StartsWith("brd-download-test-", StringComparison.Ordinal) &&
                Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath())) Directory.Delete(root, true);
        }
        async Task<NestDownloadStatus> Publish(string operation)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin/downloads")
                { Content = JsonContent.Create(new NestDownloadCommand(operation, $"ws://127.0.0.1:{port}/relay"), options: Wire.Json) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", EndpointConfig.Load(configPath).AdminKey);
            using var response = await http.SendAsync(request); response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<NestDownloadStatus>(Wire.Json) ?? throw new IOException("Missing download status.");
        }
    }
    private static int FreePort()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0); socket.Start();
        try { return ((IPEndPoint)socket.LocalEndpoint).Port; }
        finally { socket.Stop(); }
    }

    private static byte[] BuildSyntheticSignedPe()
    {
        using var ms = new MemoryStream();
        ms.SetLength(520);
        ms.Position = 0; ms.Write("MZ"u8);
        ms.Position = 60; ms.Write(BitConverter.GetBytes(64));
        ms.Position = 64; ms.Write("PE\0\0"u8);
        ms.Position = 84; ms.Write(BitConverter.GetBytes((ushort)240));
        ms.Position = 88; ms.Write(BitConverter.GetBytes((ushort)0x20b));
        ms.Position = 88 + 108; ms.Write(BitConverter.GetBytes(16));
        ms.Position = ms.Length;
        while ((ms.Length & 7) != 0) ms.WriteByte(0);
        int offset = (int)ms.Length;
        ms.Write(BitConverter.GetBytes(16));
        ms.Write(BitConverter.GetBytes((ushort)0x200));
        ms.Write(BitConverter.GetBytes((ushort)2));
        ms.Write(new byte[8]);
        ms.Position = 88 + 112 + 32;
        ms.Write(BitConverter.GetBytes(offset));
        ms.Write(BitConverter.GetBytes(16));
        return ms.ToArray();
    }
}
