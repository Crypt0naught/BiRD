using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace BetterRemoteDesktop;

internal static class HostResourcesSelfTest
{
    internal static async Task Run()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "bird-res-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string shareDir = Path.Combine(tempRoot, "Docs");
        Directory.CreateDirectory(shareDir);
        string secretOutside = Path.Combine(tempRoot, "secret.txt");
        File.WriteAllText(secretOutside, "TOP-SECRET");
        File.WriteAllText(Path.Combine(shareDir, "hello.txt"), "hello-bird-resource");

        try
        {
            // 1. Confined path traversal check
            if (!WorkstationResourceServer.TryResolveConfinedPath(shareDir, "hello.txt", out var okPath) ||
                !string.Equals(okPath, Path.Combine(shareDir, "hello.txt"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Valid share path was rejected.");
            if (WorkstationResourceServer.TryResolveConfinedPath(shareDir, "../secret.txt", out _) ||
                WorkstationResourceServer.TryResolveConfinedPath(shareDir, "..\\secret.txt", out _) ||
                WorkstationResourceServer.TryResolveConfinedPath(shareDir, "hello.txt\0.png", out _))
                throw new InvalidOperationException("Path traversal was not blocked.");
            Console.WriteLine("PASS confined path traversal rejection");

            // 1b. Custom web port builder & parser checks
            if (!HostResourceProtocol.TryBuildLocalWebTarget("https", "192.168.1.1", 8443, "/ui/caddy", out var builtUri, out _) ||
                builtUri?.AbsoluteUri != "https://192.168.1.1:8443/ui/caddy")
                throw new InvalidOperationException("Custom web port URL builder failed.");
            var parsedParts = HostResourceProtocol.ParseLocalWebParts("http://localhost:3000/dashboard");
            if (parsedParts.Scheme != "http" || parsedParts.Host != "localhost" || parsedParts.Port != 3000 || parsedParts.Path != "/dashboard")
                throw new InvalidOperationException("Custom web port URL parser failed.");
            if (HostResourceProtocol.TryBuildLocalWebTarget("http", "localhost", 0, "/", out _, out _) ||
                HostResourceProtocol.TryBuildLocalWebTarget("http", "localhost", 70000, "/", out _, out _))
                throw new InvalidOperationException("Invalid custom web ports were not rejected.");
            var portItem80 = new NestResourceItem(Guid.NewGuid(), HostResourceProtocol.KindWeb, "Web80",
                HostResourceProtocol.AccessWeb, HostResourceProtocol.ProtocolHttp, 80, "/", ["alice"]);
            if (!HostResourceProtocol.ValidItem(portItem80))
                throw new InvalidOperationException("Custom web port 80 was unexpectedly rejected.");
            Console.WriteLine("PASS custom web page port builder, parser & validation");

            // 2. Local IPC pipe security denies NetworkSid & round-trips JSON
            var pipeSec = HostResourceBridge.CreateLocalInteractivePipeSecurity();
            var rules = pipeSec.GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<PipeAccessRule>().ToArray();
            var netSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
            if (!rules.Any(r => r.IdentityReference.Equals(netSid) && r.AccessControlType == AccessControlType.Deny))
                throw new InvalidOperationException("Named pipe ACL did not explicitly deny NetworkSid.");

            string testPipe = "BiRD.HostResources.SelfTest." + Guid.NewGuid().ToString("N");
            using var bridgeCts = new CancellationTokenSource();
            var bridgeTask = HostResourceBridge.RunServerAsync((req, _) => Task.FromResult(
                new HostResourceBridgeResponse(true, HostId: "host-1", HostName: "TEST-PC", WireGuardIpv4: "10.214.0.2",
                    WireGuardActive: true, ShareableUsers: ["alice", "bob"])), bridgeCts.Token, testPipe);
            await Task.Delay(150);
            var bridgeReply = await HostResourceBridge.CallAsync(new HostResourceBridgeRequest("status"), CancellationToken.None, testPipe);
            if (!bridgeReply.Ok || bridgeReply.WireGuardIpv4 != "10.214.0.2" || bridgeReply.ShareableUsers is not ["alice", "bob"])
                throw new InvalidOperationException("Named pipe bridge status round-trip failed.");
            bridgeCts.Cancel();
            try { await bridgeTask; } catch { }
            Console.WriteLine("PASS local-only named pipe IPC bridge & NetworkSid deny ACL");

            // 3. Start local test upstream web server for Local Web Proxy check
            using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
            upstreamListener.Start();
            int upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;
            using var upstreamCts = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                while (!upstreamCts.IsCancellationRequested)
                {
                    try
                    {
                        using var c = await upstreamListener.AcceptTcpClientAsync(upstreamCts.Token);
                        using var s = c.GetStream();
                        byte[] buf = new byte[4096];
                        int n = await s.ReadAsync(buf, upstreamCts.Token);
                        if (n <= 0) continue;
                        byte[] body = Encoding.UTF8.GetBytes("{\"localWeb\":\"ok\"}");
                        string resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                        await s.WriteAsync(Encoding.ASCII.GetBytes(resp), upstreamCts.Token);
                        await s.WriteAsync(body, upstreamCts.Token);
                    }
                    catch { break; }
                }
            });

            // 4. Start WorkstationResourceServer on 127.0.0.1 with File Share, Printer, and Local Web Proxy
            var shareRes = new LocalWorkstationResource(Guid.NewGuid(), HostResourceProtocol.KindFileShare, "Docs", shareDir,
                HostResourceProtocol.AccessReadOnly, HostResourceProtocol.ProtocolWebDav, 0, ["alice"]);
            var printerRes = new LocalWorkstationResource(Guid.NewGuid(), HostResourceProtocol.KindPrinter, "DeskJet", "Microsoft Print to PDF",
                HostResourceProtocol.AccessPrint, HostResourceProtocol.ProtocolIpp, 0, ["alice"]);
            var webRes = new LocalWorkstationResource(Guid.NewGuid(), HostResourceProtocol.KindWeb, "LocalApp", $"http://127.0.0.1:{upstreamPort}/",
                HostResourceProtocol.AccessWeb, HostResourceProtocol.ProtocolHttp, 0, ["alice"]);

            using var server = new WorkstationResourceServer();
            // Initially map 127.0.0.1 to "mallory" (NOT in SharedWith: ["alice"]) -> must return 403!
            server.UpdateAuthorization("127.0.0.1", new Dictionary<string, string> { ["127.0.0.1"] = "mallory" });
            var ports = server.ApplyResources([shareRes, printerRes, webRes]);
            ushort sharePort = ports[shareRes.Id];
            ushort printerPort = ports[printerRes.Id];
            ushort webPort = ports[webRes.Id];

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var deniedResp = await http.GetAsync($"http://127.0.0.1:{sharePort}/hello.txt");
            if (deniedResp.StatusCode != HttpStatusCode.Forbidden)
                throw new InvalidOperationException($"Expected 403 for unauthorized WireGuard peer, got {(int)deniedResp.StatusCode}.");
            Console.WriteLine("PASS unauthorized WireGuard peer IP rejected with 403 Forbidden");

            // Now authorize 127.0.0.1 as "alice"
            server.UpdateAuthorization("127.0.0.1", new Dictionary<string, string> { ["127.0.0.1"] = "alice" });

            // File share GET + HTML listing + WebDAV PROPFIND + read-only PUT denial
            string hello = await http.GetStringAsync($"http://127.0.0.1:{sharePort}/hello.txt");
            if (hello != "hello-bird-resource") throw new InvalidOperationException("File share download content mismatch.");
            string html = await http.GetStringAsync($"http://127.0.0.1:{sharePort}/");
            if (!html.Contains("hello.txt", StringComparison.Ordinal)) throw new InvalidOperationException("HTML directory listing missing hello.txt.");
            using (var propReq = new HttpRequestMessage(new HttpMethod("PROPFIND"), $"http://127.0.0.1:{sharePort}/"))
            {
                var propResp = await http.SendAsync(propReq);
                string xml = await propResp.Content.ReadAsStringAsync();
                if ((int)propResp.StatusCode != 207 || !xml.Contains("hello.txt", StringComparison.Ordinal))
                    throw new InvalidOperationException("WebDAV PROPFIND failed.");
            }
            var roPut = await http.PutAsync($"http://127.0.0.1:{sharePort}/blocked.txt", new StringContent("nope"));
            if (roPut.StatusCode != HttpStatusCode.Forbidden)
                throw new InvalidOperationException("Read-only file share allowed PUT.");

            // Upgrade share to read-write and verify PUT succeeds!
            shareRes = shareRes with { AccessMode = HostResourceProtocol.AccessReadWrite, Port = sharePort };
            server.ApplyResources([shareRes, printerRes, webRes]);
            var rwPut = await http.PutAsync($"http://127.0.0.1:{sharePort}/uploaded.txt", new StringContent("written-via-webdav"));
            if (rwPut.StatusCode != HttpStatusCode.Created || File.ReadAllText(Path.Combine(shareDir, "uploaded.txt")) != "written-via-webdav")
                throw new InvalidOperationException("Read-write file share PUT failed.");

            // WebDAV Depth: 0, LOCK/UNLOCK/PROPPATCH/MOVE & path-traversal rejection for Windows Explorer WebClient
            using (var prop0 = new HttpRequestMessage(new HttpMethod("PROPFIND"), $"http://127.0.0.1:{sharePort}/DavWWWRoot/"))
            {
                prop0.Headers.Add("Depth", "0");
                using var prop0Resp = await http.SendAsync(prop0);
                string prop0Xml = await prop0Resp.Content.ReadAsStringAsync();
                if ((int)prop0Resp.StatusCode != 207 || prop0Xml.Contains("hello.txt", StringComparison.Ordinal) || !prop0Xml.Contains("D:creationdate", StringComparison.Ordinal))
                    throw new InvalidOperationException("WebDAV PROPFIND Depth: 0 unexpectedly enumerated children or lacked creationdate.");
            }
            using (var lockReq = new HttpRequestMessage(new HttpMethod("LOCK"), $"http://127.0.0.1:{sharePort}/uploaded.txt"))
            using (var lockResp = await http.SendAsync(lockReq))
            {
                if (lockResp.StatusCode != HttpStatusCode.OK || !lockResp.Headers.Contains("Lock-Token"))
                    throw new InvalidOperationException("WebDAV LOCK did not return 200 with Lock-Token.");
            }
            using (var moveReq = new HttpRequestMessage(new HttpMethod("MOVE"), $"http://127.0.0.1:{sharePort}/uploaded.txt"))
            {
                moveReq.Headers.Add("Destination", $"http://127.0.0.1:{sharePort}/DavWWWRoot/renamed.txt");
                using var moveResp = await http.SendAsync(moveReq);
                if (moveResp.StatusCode != HttpStatusCode.Created || !File.Exists(Path.Combine(shareDir, "renamed.txt")))
                    throw new InvalidOperationException("WebDAV MOVE rename failed.");
            }
            using (var badMoveReq = new HttpRequestMessage(new HttpMethod("MOVE"), $"http://127.0.0.1:{sharePort}/renamed.txt"))
            {
                badMoveReq.Headers.Add("Destination", $"http://127.0.0.1:{sharePort}/%2e%2e/%2e%2e/escape.txt");
                using var badMoveResp = await http.SendAsync(badMoveReq);
                if (badMoveResp.StatusCode != HttpStatusCode.Forbidden)
                    throw new InvalidOperationException($"WebDAV MOVE path traversal was not rejected with 403 (got {(int)badMoveResp.StatusCode}).");
            }
            Console.WriteLine("PASS File Share WebDAV/HTML GET, PROPFIND Depth:0/1, LOCK, MOVE, read-only block & read-write PUT");

            // Unlimited 64-bit File Share API (?format=json, HTTP Range 206, streaming PUT, BiRDShareClient & live CfApi CloudDriveMount)
            byte[] bigPayload = new byte[2 * 1024 * 1024 + 1337]; // >2 MiB multi-chunk payload
            new Random(42).NextBytes(bigPayload);
            File.WriteAllBytes(Path.Combine(shareDir, "big-test.bin"), bigPayload);
            Directory.CreateDirectory(Path.Combine(shareDir, "sub"));
            File.WriteAllText(Path.Combine(shareDir, "sub", "nested.txt"), "nested-ok");

            using (var shareClient = new BiRDShareClient($"http://127.0.0.1:{sharePort}/", "TestShare", readWrite: true))
            {
                var listing = await shareClient.ListDirectoryAsync("", CancellationToken.None);
                if (!listing.Entries.Any(e => e.Name == "big-test.bin" && e.Size == bigPayload.Length) ||
                    !listing.Entries.Any(e => e.Name == "sub" && e.IsDirectory))
                    throw new InvalidOperationException("JSON directory listing did not return expected files/folders.");

                // Range read check (middle slice across chunk boundary)
                byte[] slice = new byte[12345];
                int readN = await shareClient.ReadRangeAsync("big-test.bin", 1048576 + 17, slice, slice.Length, CancellationToken.None);
                if (readN != slice.Length || !slice.AsSpan().SequenceEqual(bigPayload.AsSpan(1048576 + 17, slice.Length)))
                    throw new InvalidOperationException("HTTP Range 206 partial read mismatch.");

                // Streaming download & upload check
                string dlFile = Path.Combine(tempRoot, "downloaded-big.bin");
                await shareClient.DownloadFileAsync("big-test.bin", dlFile, null, CancellationToken.None);
                if (!File.ReadAllBytes(dlFile).AsSpan().SequenceEqual(bigPayload))
                    throw new InvalidOperationException("BiRDShareClient streaming download mismatch.");

                await shareClient.UploadFileAsync(dlFile, "sub/uploaded-big.bin", null, CancellationToken.None);
                if (!File.ReadAllBytes(Path.Combine(shareDir, "sub", "uploaded-big.bin")).AsSpan().SequenceEqual(bigPayload))
                    throw new InvalidOperationException("BiRDShareClient streaming PUT upload mismatch.");
            }
            Console.WriteLine("PASS BiRDShareClient JSON listing, HTTP Range 206 & 64-bit streaming download/upload");

            // Live Windows Cloud Files API (CfApi) virtual drive mount test (real drive letter, no WebClient!)
            char testDrive = CloudDriveMount.GetAvailableDriveLetters().FirstOrDefault();
            if (testDrive != '\0')
            {
                using (var mount = CloudDriveMount.Mount(Guid.NewGuid(), "LocalTest", "TestShare", $"http://127.0.0.1:{sharePort}/", readWrite: true, testDrive))
                {
                    string[] rootFiles = Directory.GetFiles(mount.DriveRoot);
                    if (!rootFiles.Any(p => Path.GetFileName(p).Equals("big-test.bin", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"CfApi drive {mount.DriveRoot} did not list big-test.bin.");

                    // Hydrate multi-MiB file directly through Windows Explorer/Win32 File API on the mounted drive!
                    byte[] hydrated = File.ReadAllBytes(Path.Combine(mount.DriveRoot, "big-test.bin"));
                    if (!hydrated.AsSpan().SequenceEqual(bigPayload))
                        throw new InvalidOperationException($"CfApi drive {mount.DriveRoot} hydrated bytes mismatch.");

                    // Nested folder lazy population + hydration check from an external process (cldflt.sys suppresses
                    // FETCH_PLACEHOLDERS for the provider's own PID to prevent recursion; real apps/Explorer are external).
                    var dirPsi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c dir /b \"{Path.Combine(mount.DriveRoot, "sub")}\"")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true
                    };
                    using (var dirProc = System.Diagnostics.Process.Start(dirPsi)!)
                    {
                        string dirOut = await dirProc.StandardOutput.ReadToEndAsync();
                        await dirProc.WaitForExitAsync();
                        if (!dirOut.Contains("nested.txt", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException($"CfApi drive {mount.DriveRoot}sub\\ did not populate nested.txt (cmd output: '{dirOut.Trim()}').");
                    }
                    string nestedText = File.ReadAllText(Path.Combine(mount.DriveRoot, "sub", "nested.txt"));
                    if (nestedText != "nested-ok")
                        throw new InvalidOperationException($"CfApi drive {mount.DriveRoot} nested file content mismatch: {nestedText}");

                    // Write-back sync check from mounted drive back to host share
                    File.WriteAllText(Path.Combine(mount.DriveRoot, "from-drive.txt"), "synced-from-cfapi");
                    string hostSyncedPath = Path.Combine(shareDir, "from-drive.txt");
                    var syncDeadline = DateTime.UtcNow.AddSeconds(5);
                    while (DateTime.UtcNow < syncDeadline && (!File.Exists(hostSyncedPath) || File.ReadAllText(hostSyncedPath) != "synced-from-cfapi"))
                        await Task.Delay(100);
                    if (!File.Exists(hostSyncedPath) || File.ReadAllText(hostSyncedPath) != "synced-from-cfapi")
                        throw new InvalidOperationException($"CfApi drive {mount.DriveRoot} write-back did not sync from-drive.txt to host.");
                }
                if (Directory.Exists($"{testDrive}:\\"))
                    throw new InvalidOperationException($"CfApi unmount left drive {testDrive}:\\ mapped.");
                Console.WriteLine($"PASS Live Windows CfApi unlimited drive mount ({testDrive}:\\ list, 2+ MiB hydrate, nested read, write-back & clean unmount)");
            }

            // Web reverse-proxy header rewriting for HTTPS-behind-HTTP-WireGuard targets (e.g. OPNsense router UI)
            string rewrittenCookie = WorkstationResourceServer.RewriteSetCookieForHttpProxy("PHPSESSID=abc123; path=/; secure; HttpOnly; SameSite=Lax");
            if (rewrittenCookie.Contains("secure", StringComparison.OrdinalIgnoreCase) || !rewrittenCookie.Contains("PHPSESSID=abc123", StringComparison.Ordinal) || !rewrittenCookie.Contains("HttpOnly", StringComparison.Ordinal))
                throw new InvalidOperationException($"RewriteSetCookieForHttpProxy failed: {rewrittenCookie}");
            var routerUri = new Uri("https://192.168.10.1/");
            if (WorkstationResourceServer.RewriteLocationForProxy("https://192.168.10.1/ui/core/dashboard?tab=1", routerUri) != "/ui/core/dashboard?tab=1")
                throw new InvalidOperationException("RewriteLocationForProxy did not rewrite same-origin upstream Location.");
            if (WorkstationResourceServer.RewriteLocationForProxy("https://example.org/help", routerUri) != "https://example.org/help")
                throw new InvalidOperationException("RewriteLocationForProxy altered unrelated external Location.");
            if (WorkstationResourceServer.RewriteOriginOrRefererForUpstream("http://10.214.0.2:52101/index.php", "10.214.0.2:52101", routerUri) != "https://192.168.10.1/index.php")
                throw new InvalidOperationException("RewriteOriginOrRefererForUpstream did not rewrite proxy Referer for upstream CSRF.");
            Console.WriteLine("PASS Local Web reverse-proxy Set-Cookie/Location/Referer rewriting");

            // Local Web Reverse Proxy check
            string proxied = await http.GetStringAsync($"http://127.0.0.1:{webPort}/status");
            if (proxied != "{\"localWeb\":\"ok\"}") throw new InvalidOperationException("Local web reverse proxy response mismatch.");
            Console.WriteLine("PASS Local Web Page reverse proxy over WireGuard listener");

            // Upstream HTTPS certificate validation (strict by default, explicit per-target SHA-256 pin for self-signed targets)
            using (var rsa = System.Security.Cryptography.RSA.Create(2048))
            {
                var certReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                    "CN=127.0.0.1", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
                using var selfSigned = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
                using var serverCert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
                    selfSigned.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
                string exactPin = Convert.ToHexString(serverCert.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256));
                string wrongPin = new string(exactPin[0] == 'A' ? 'B' : 'A', 64);

                using var httpsListener = new TcpListener(IPAddress.Loopback, 0);
                httpsListener.Start();
                int httpsPort = ((IPEndPoint)httpsListener.LocalEndpoint).Port;
                using var httpsStop = new CancellationTokenSource();
                var httpsLoop = Task.Run(async () =>
                {
                    while (!httpsStop.IsCancellationRequested)
                    {
                        TcpClient c;
                        try { c = await httpsListener.AcceptTcpClientAsync(httpsStop.Token); }
                        catch { break; }
                        _ = Task.Run(async () =>
                        {
                            using (c)
                            using (var ssl = new System.Net.Security.SslStream(c.GetStream(), false))
                            {
                                try
                                {
                                    await ssl.AuthenticateAsServerAsync(serverCert, false, false);
                                    byte[] buf = new byte[1024];
                                    _ = await ssl.ReadAsync(buf);
                                    byte[] resp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 16\r\nConnection: close\r\n\r\n{\"tls\":\"pinned\"}");
                                    await ssl.WriteAsync(resp);
                                    await ssl.FlushAsync();
                                }
                                catch { }
                            }
                        });
                    }
                });

                try
                {
                    using var tlsProxyServer = new WorkstationResourceServer();
                    tlsProxyServer.UpdateAuthorization("127.0.0.1", new Dictionary<string, string> { ["127.0.0.1"] = "alice" });
                    var unpinnedRes = new LocalWorkstationResource(Guid.NewGuid(), HostResourceProtocol.KindWeb, "UnpinnedTLS", $"https://127.0.0.1:{httpsPort}/", HostResourceProtocol.AccessWeb, HostResourceProtocol.ProtocolHttp, 0, ["alice"]);
                    var wrongPinRes = new LocalWorkstationResource(Guid.NewGuid(), HostResourceProtocol.KindWeb, "WrongPinTLS", $"https://127.0.0.1:{httpsPort}/", HostResourceProtocol.AccessWeb, HostResourceProtocol.ProtocolHttp, 0, ["alice"], TlsCertSha256: wrongPin);
                    var pinnedRes = new LocalWorkstationResource(Guid.NewGuid(), HostResourceProtocol.KindWeb, "PinnedTLS", $"https://127.0.0.1:{httpsPort}/", HostResourceProtocol.AccessWeb, HostResourceProtocol.ProtocolHttp, 0, ["alice"], TlsCertSha256: exactPin);
                    var tlsPorts = tlsProxyServer.ApplyResources([unpinnedRes, wrongPinRes, pinnedRes]);

                    var unpinnedPort = tlsPorts[unpinnedRes.Id];
                    var wrongPinPort = tlsPorts[wrongPinRes.Id];
                    var pinnedPort = tlsPorts[pinnedRes.Id];

                    using var r1 = await http.GetAsync($"http://127.0.0.1:{unpinnedPort}/");
                    if (r1.StatusCode == HttpStatusCode.OK)
                        throw new InvalidOperationException("Unpinned self-signed upstream HTTPS target was accepted!");
                    using var r2 = await http.GetAsync($"http://127.0.0.1:{wrongPinPort}/");
                    if (r2.StatusCode == HttpStatusCode.OK)
                        throw new InvalidOperationException("Mismatched TLS pin upstream HTTPS target was accepted!");
                    string r3 = await http.GetStringAsync($"http://127.0.0.1:{pinnedPort}/");
                    if (r3 != "{\"tls\":\"pinned\"}")
                        throw new InvalidOperationException($"Pinned HTTPS upstream returned unexpected body: {r3}");
                    Console.WriteLine("PASS Upstream HTTPS proxy validates TLS by default and enforces exact per-target SHA-256 pinning");
                }
                finally
                {
                    httpsStop.Cancel();
                    httpsListener.Stop();
                    try { await httpsLoop; } catch { }
                }
            }

            // Printer Web Print UI + RFC 8011 IPP/2.0 Get-Printer-Attributes + Create-Job + PWG Raster decoder check
            string printerHtml = await http.GetStringAsync($"http://127.0.0.1:{printerPort}/");
            if (!printerHtml.Contains("DeskJet", StringComparison.Ordinal))
                throw new InvalidOperationException("Printer web page did not render printer name.");
            byte[] fakeIpp = [2, 0, 0, 0x0B, 0x12, 0x34, 0x56, 0x78, 0x03];
            var ippContent = new ByteArrayContent(fakeIpp);
            ippContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/ipp");
            var ippResp = await http.PostAsync($"http://127.0.0.1:{printerPort}/ipp/print", ippContent);
            byte[] ippBytes = await ippResp.Content.ReadAsByteArrayAsync();
            string ippAscii = Encoding.UTF8.GetString(ippBytes);
            if (ippResp.StatusCode != HttpStatusCode.OK || ippBytes.Length < 100 ||
                ippBytes[0] != 2 || ippBytes[1] != 0 || ippBytes[2] != 0 || ippBytes[3] != 0 ||
                ippBytes[4] != 0x12 || ippBytes[7] != 0x78 ||
                !ippAscii.Contains("image/pwg-raster", StringComparison.Ordinal) ||
                !ippAscii.Contains("printer-uri-supported", StringComparison.Ordinal))
                throw new InvalidOperationException("IPP Get-Printer-Attributes did not return valid IPP/2.0 PWG Raster capabilities.");

            // Test chunked Transfer-Encoding on IPP Create-Job (how Windows Print Spooler streams IPP jobs!)
            byte[] createJob = [2, 0, 0, 0x05, 0x00, 0x00, 0x00, 0x2A, 0x03];
            using (var chunkedReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{printerPort}/ipp/print"))
            {
                chunkedReq.Headers.TransferEncodingChunked = true;
                chunkedReq.Content = new StreamContent(new MemoryStream(createJob));
                chunkedReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/ipp");
                using var cjResp = await http.SendAsync(chunkedReq);
                byte[] cjBytes = await cjResp.Content.ReadAsByteArrayAsync();
                if (cjResp.StatusCode != HttpStatusCode.OK || cjBytes.Length < 20 || cjBytes[7] != 0x2A ||
                    !Encoding.UTF8.GetString(cjBytes).Contains("job-id", StringComparison.Ordinal))
                    throw new InvalidOperationException("Chunked IPP Create-Job failed.");
            }

            // Test PWG 5102.4 Raster ("RaS2") sRGB8 decoding into exact RGB pixel values
            byte[] pwg = new byte[4 + 1796 + 1 + 1 + 3]; // 2x1 red pixel repeated via PackBits (lineRepeat=0, count=+1 -> repeat 2x)
            Encoding.ASCII.GetBytes("RaS2").CopyTo(pwg, 0);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pwg.AsSpan(4 + 372, 4), 2);  // Width=2
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pwg.AsSpan(4 + 376, 4), 1);  // Height=1
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pwg.AsSpan(4 + 384, 4), 8);  // BitsPerColor=8
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pwg.AsSpan(4 + 388, 4), 24); // BitsPerPixel=24
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pwg.AsSpan(4 + 392, 4), 6);  // BytesPerLine=6
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pwg.AsSpan(4 + 400, 4), 19); // ColorSpace=sRGB
            pwg[4 + 1796] = 0;    // lineRepeat = 0 (1 line)
            pwg[4 + 1797] = 1;    // count = +1 (repeat pixel 2 times)
            pwg[4 + 1798] = 0xAA; // R
            pwg[4 + 1799] = 0x33; // G
            pwg[4 + 1800] = 0x55; // B
            var decodedPages = IppPrintServer.DecodePwgRasterPages(pwg);
            try
            {
                if (decodedPages.Count != 1 || decodedPages[0].Width != 2 || decodedPages[0].Height != 1)
                    throw new InvalidOperationException("PWG Raster decoder returned wrong dimensions.");
                var px = decodedPages[0].GetPixel(1, 0);
                if (px.R != 0xAA || px.G != 0x33 || px.B != 0x55)
                    throw new InvalidOperationException($"PWG Raster pixel mismatch: got ({px.R},{px.G},{px.B}).");
            }
            finally { foreach (var p in decodedPages) p.Dispose(); }

            if (IppPrintServer.FormatLocalInstalledPrinterName("HostA;calc", "HP \"DeskJet\"") != "BiRD - HostAcalc - HP DeskJet")
                throw new InvalidOperationException("Local installed printer name sanitizer failed.");
            Console.WriteLine("PASS Printer Web Print UI, IPP/2.0 Get-Printer-Attributes, chunked Create-Job & PWG Raster decoder");

            // 5. Fault-tolerance: Single-flight parallel peer-miss storm (8 concurrent connections on cold cache -> ALL 200 OK, only 1 refresh!)
            int refreshCalls = 0;
            server.UpdateAuthorization("127.0.0.1", new Dictionary<string, string>(), localUser: null, tunnelGeneration: 1);
            server.SetPeerMissRefreshCallback(async ct =>
            {
                Interlocked.Increment(ref refreshCalls);
                await Task.Delay(200, ct);
                server.UpdateAuthorization("127.0.0.1", new Dictionary<string, string> { ["127.0.0.1"] = "alice" }, localUser: null, tunnelGeneration: 1);
            });
            var stormTasks = Enumerable.Range(0, 8)
                .Select(_ => http.GetAsync($"http://127.0.0.1:{sharePort}/hello.txt"))
                .ToArray();
            var stormResults = await Task.WhenAll(stormTasks);
            if (stormResults.Any(r => r.StatusCode != HttpStatusCode.OK))
                throw new InvalidOperationException("Parallel peer-miss storm had failed responses: " + string.Join(",", stormResults.Select(r => (int)r.StatusCode)));
            if (refreshCalls != 1)
                throw new InvalidOperationException($"Expected single-flight refreshCalls==1, got {refreshCalls}.");
            Console.WriteLine("PASS single-flight peer-miss storm (8 parallel requests -> 8x 200 OK, 1 refresh)");

            // 6. Unauthorized peer still gets 403 with diagnostic peer IP after refresh
            server.UpdateAuthorization("127.0.0.1", new Dictionary<string, string>(), localUser: null, tunnelGeneration: 1);
            server.SetPeerMissRefreshCallback(ct =>
            {
                server.UpdateAuthorization("127.0.0.1", new Dictionary<string, string> { ["127.0.0.1"] = "mallory" }, localUser: null, tunnelGeneration: 1);
                return Task.CompletedTask;
            });
            var deniedDiag = await http.GetAsync($"http://127.0.0.1:{sharePort}/hello.txt");
            string deniedBody = await deniedDiag.Content.ReadAsStringAsync();
            if (deniedDiag.StatusCode != HttpStatusCode.Forbidden || !deniedBody.Contains("(peer 127.0.0.1)", StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected 403 with peer IP detail, got {(int)deniedDiag.StatusCode}: {deniedBody}");
            Console.WriteLine("PASS unauthorized peer rejected with 403 + diagnostic peer IP");

            // 7. TunnelGeneration change cleanly rebinds listeners on same IP
            server.SetPeerMissRefreshCallback(null);
            server.UpdateAuthorization("127.0.0.1", new Dictionary<string, string> { ["127.0.0.1"] = "alice" }, localUser: "alice", tunnelGeneration: 2);
            string afterRebind = await http.GetStringAsync($"http://127.0.0.1:{sharePort}/hello.txt");
            if (afterRebind != "hello-bird-resource")
                throw new InvalidOperationException("Listener did not survive TunnelGeneration rebind.");
            Console.WriteLine("PASS TunnelGeneration listener rebind");

            // 8. Incremental WireGuard peer diff (no InterfaceFlagReplacePeers / handshake teardown on user bind/unbind)
            string keyA = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
            string keyB = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
            var peerABefore = new WireGuardPeerSpec("host:host2", keyA, "10.214.0.5/32", "192.168.10.20", 443, 25);
            var peerAAfterBind = new WireGuardPeerSpec("hostuser:host2:alice,bob", keyA, "10.214.0.5/32", "192.168.10.20", 443, 25);
            if (!WireGuardTunnel.SameKernelPeer(peerABefore, peerAAfterBind) ||
                !Host.SameKernelPeerList([peerABefore], [peerAAfterBind]))
                throw new InvalidOperationException("User bind/unbind falsely detected as kernel WireGuard peer change.");
            var currentMap = new Dictionary<string, WireGuardPeerSpec>(StringComparer.Ordinal) { [keyA] = peerABefore };
            var (upsertsNoop, removalsNoop) = WireGuardTunnel.DiffKernelPeers(currentMap, [peerAAfterBind]);
            if (upsertsNoop.Length != 0 || removalsNoop.Length != 0)
                throw new InvalidOperationException("DiffKernelPeers emitted kernel updates for metadata-only user bind.");

            var peerB = new WireGuardPeerSpec("hostuser:host3:alice", keyB, "10.214.0.8/32", "172.21.4.107", 443, 25);
            var (upsertsAddRm, removalsAddRm) = WireGuardTunnel.DiffKernelPeers(currentMap, [peerB]);
            if (upsertsAddRm.Length != 1 || !upsertsAddRm[0].IncludeEndpoint || removalsAddRm.Length != 1 || removalsAddRm[0] != keyA)
                throw new InvalidOperationException("DiffKernelPeers failed to compute exact incremental add/remove.");
            byte[] incPayload = WireGuardNtInterop.BuildIncrementalPeersPayload(upsertsAddRm, removalsAddRm);
            uint ifaceFlags = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(incPayload.AsSpan(0, 4));
            uint peerCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(incPayload.AsSpan(72, 4));
            uint rmFlags = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(incPayload.AsSpan(WireGuardNtInterop.InterfaceSize, 4));
            if (ifaceFlags != 0 || peerCount != 2 || (rmFlags & (1u << 6)) == 0)
                throw new InvalidOperationException($"Incremental WG IOCTL header mismatch (flags={ifaceFlags}, count={peerCount}, rmFlags={rmFlags}).");

            var mapB = new Dictionary<string, WireGuardPeerSpec>(StringComparer.Ordinal) { [keyB] = peerB };
            var (upsertsKeepalive, removalsKeepalive) = WireGuardTunnel.DiffKernelPeers(mapB, [peerB with { PersistentKeepaliveSeconds = 15 }]);
            if (upsertsKeepalive.Length != 1 || upsertsKeepalive[0].IncludeEndpoint || removalsKeepalive.Length != 0)
                throw new InvalidOperationException("DiffKernelPeers unexpectedly overwrote roamed endpoint when endpoint was unchanged.");
            Console.WriteLine("PASS incremental WireGuard peer diff & IOCTL payload (zero handshake teardown)");

            // 9. VideoCapture HardwareMinimum clamp regression test
            using (var vc = new VideoCapture(synthetic: true, maxWidth: 1920, maxHeight: 1080, minimumSize: new Size(1280, 720)))
            {
                if (vc.Format.Width > 1920 || vc.Format.Height > 1088)
                    throw new InvalidOperationException($"VideoCapture exceeded hardware limits: {vc.Format.Width}x{vc.Format.Height}.");
            }
            Console.WriteLine("PASS VideoCapture HardwareMinimum clamp regression");

            // 10. SessionBinaryElection: newest binary always wins control (ServiceTray vs Viewer vs crash recovery)
            string electionFile = Path.Combine(tempRoot, "session-leader.json");
            string electionMutex = @"Local\BiRD.ElectionSelfTest." + Guid.NewGuid().ToString("N");
            long t0 = DateTimeOffset.UtcNow.UtcTicks;
            var livePids = new HashSet<int> { 1001, 1002 };
            bool CheckAlive(int pid, long _) => livePids.Contains(pid);

            // Older Viewer (1.0.83.8) starts first and becomes leader
            if (!SessionBinaryElection.RefreshLeadershipCore(SessionBinaryElection.RoleViewer, electionFile, electionMutex,
                1001, t0, "1.0.83.8", 1000000830008, t0, CheckAlive))
                throw new InvalidOperationException("Initial Viewer failed to claim session leadership.");
            // Newer ServiceTray (1.0.83.12) starts -> MUST displace older Viewer!
            if (!SessionBinaryElection.RefreshLeadershipCore(SessionBinaryElection.RoleServiceTray, electionFile, electionMutex,
                1002, t0, "1.0.83.12", 1000000830012, t0 + TimeSpan.FromSeconds(1).Ticks, CheckAlive))
                throw new InvalidOperationException("Newer ServiceTray did not displace older Viewer.");
            // Older Viewer re-checks -> MUST yield (return false)!
            if (SessionBinaryElection.RefreshLeadershipCore(SessionBinaryElection.RoleViewer, electionFile, electionMutex,
                1001, t0, "1.0.83.8", 1000000830008, t0 + TimeSpan.FromSeconds(2).Ticks, CheckAlive))
                throw new InvalidOperationException("Older Viewer failed to yield to newer ServiceTray.");
            // Viewer upgrades to same version (1.0.83.12) -> Viewer wins equal-version tie-breaker!
            if (!SessionBinaryElection.RefreshLeadershipCore(SessionBinaryElection.RoleViewer, electionFile, electionMutex,
                1001, t0, "1.0.83.12", 1000000830012, t0 + TimeSpan.FromSeconds(3).Ticks, CheckAlive))
                throw new InvalidOperationException("Same-version Viewer did not win tie-breaker over ServiceTray.");
            // Viewer exits/crashes -> ServiceTray immediately reclaims!
            livePids.Remove(1001);
            if (!SessionBinaryElection.RefreshLeadershipCore(SessionBinaryElection.RoleServiceTray, electionFile, electionMutex,
                1002, t0, "1.0.83.12", 1000000830012, t0 + TimeSpan.FromSeconds(4).Ticks, CheckAlive))
                throw new InvalidOperationException("ServiceTray did not reclaim leadership after Viewer exited.");
            // Relinquish cleanly removes leader record
            SessionBinaryElection.RelinquishCore(electionFile, electionMutex, 1002);
            if (File.Exists(electionFile))
                throw new InvalidOperationException("RelinquishCore did not clean up leader file.");
            Console.WriteLine("PASS SessionBinaryElection (newest binary wins, equal-version tie-break, crash recovery)");

            // 11. Native SMB Bridge Manager & Client unit checks (per-user SAM naming, password policy, non-colliding share names, LPE guards)
            string samAlice = HostSmbManager.FormatBridgeSamName("alice");
            string samLong = HostSmbManager.FormatBridgeSamName("very.long.nest.username.2026@example.com");
            if (!HostSmbManager.IsManagedBridgeSamName(samAlice) || samAlice.Length > 20 ||
                !HostSmbManager.IsManagedBridgeSamName(samLong) || samLong.Length > 20 ||
                samAlice == samLong)
                throw new InvalidOperationException($"Invalid SMB bridge SAM name generation: '{samAlice}', '{samLong}'.");
            if (HostSmbManager.IsManagedBridgeSamName("Administrator") || HostSmbManager.IsManagedBridgeSamName("BS_bad"))
                throw new InvalidOperationException("IsManagedBridgeSamName accepted non-bridge account name.");

            string pw1 = HostSmbManager.GenerateRandomPassword();
            string pw2 = HostSmbManager.GenerateRandomPassword();
            if (pw1.Length != 30 || pw1 == pw2 || !pw1.Any(char.IsUpper) || !pw1.Any(char.IsLower) || !pw1.Any(char.IsDigit))
                throw new InvalidOperationException("Generated SMB bridge password failed strength checks.");

            string picked1 = HostSmbManager.PickNonCollidingShareName("Projects", ["Users", "Media"]);
            string picked2 = HostSmbManager.PickNonCollidingShareName("Projects", ["Projects"]);
            string picked3 = HostSmbManager.PickNonCollidingShareName("Projects", ["Projects", "Projects (BiRD)"]);
            if (picked1 != "Projects" || picked2 != "Projects (BiRD)" || picked3 != "Projects (BiRD 2)")
                throw new InvalidOperationException($"Non-colliding SMB share naming failed: '{picked1}', '{picked2}', '{picked3}'.");

            if (!HostSmbManager.IsProtectedSystemPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ||
                !HostSmbManager.IsProtectedSystemPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
                HostSmbManager.IsProtectedSystemPath(shareDir))
                throw new InvalidOperationException("Protected system path filter failed.");

            var (uncOk, _, _) = HostSmbManager.InspectAndAuthorizeCaller(@"\\otherhost\share", HostResourceProtocol.AccessReadOnly);
            var (winOk, _, _) = HostSmbManager.InspectAndAuthorizeCaller(Environment.GetFolderPath(Environment.SpecialFolder.Windows), HostResourceProtocol.AccessReadOnly);
            var (ownOk, ownCaller, ownErr) = HostSmbManager.InspectAndAuthorizeCaller(shareDir, HostResourceProtocol.AccessReadWrite);
            if (uncOk || winOk || !ownOk || ownCaller is null)
                throw new InvalidOperationException($"Caller SMB folder authorization check failed (unc={uncOk}, win={winOk}, own={ownOk}, err={ownErr}).");

            // Leaf NTFS junction must be rejected by both RejectReparseAncestors and InspectAndAuthorizeCaller (anti-TOCTOU).
            string junctionPath = Path.Combine(tempRoot, "LeafJunction");
            using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{shareDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }))
            {
                mklink?.WaitForExit(5000);
            }
            if (Directory.Exists(junctionPath))
            {
                bool reparseRejected = false;
                try { EmbeddedSsh.RejectReparseAncestors(junctionPath); }
                catch (IOException) { reparseRejected = true; }
                var (juncAuthOk, _, _) = HostSmbManager.InspectAndAuthorizeCaller(junctionPath, HostResourceProtocol.AccessReadOnly);
                try { Directory.Delete(junctionPath, recursive: false); } catch { }
                if (!reparseRejected || juncAuthOk)
                    throw new InvalidOperationException($"Leaf junction was not rejected (reparseRejected={reparseRejected}, juncAuthOk={juncAuthOk}).");
            }

            if (SmbShareClient.FormatQualifiedUsername("10.214.0.2", samAlice) != $"10.214.0.2\\{samAlice}" ||
                SmbShareClient.NormalizeUncPath(@"\\10.214.0.2\Projects\") != @"\\10.214.0.2\Projects")
                throw new InvalidOperationException("SmbShareClient UNC/username formatting failed.");
            Console.WriteLine("PASS HostSmbManager & SmbShareClient (per-user SAM naming, password policy, non-colliding share names, LPE guards)");

            // 12. S1 & S4 regression checks: sync requires Nest UserToken, and HandleDirectStreamAsync serves HTTP in-memory without a loopback port.
            if (Host.HasSyncUserToken(new HostResourceBridgeRequest("sync", Resources: []), out _, out _) ||
                Host.HasSyncUserToken(new HostResourceBridgeRequest("sync", Resources: [], UserToken: "   "), out _, out _) ||
                !Host.HasSyncUserToken(new HostResourceBridgeRequest("sync", Resources: [], UserToken: "valid-token"), out _, out _))
                throw new InvalidOperationException("Host sync UserToken gate check failed.");

            using (var directListener = new TcpListener(IPAddress.Loopback, 0))
            {
                directListener.Start();
                int directPort = ((IPEndPoint)directListener.LocalEndpoint).Port;
                var acceptDirect = directListener.AcceptTcpClientAsync();
                using var directClient = new TcpClient { NoDelay = true };
                await directClient.ConnectAsync(IPAddress.Loopback, directPort);
                using var directServerTcp = await acceptDirect;
                using var directResServer = new WorkstationResourceServer();
                var directTask = Task.Run(async () =>
                {
                    using (directServerTcp)
                        await directResServer.HandleDirectStreamAsync(shareRes, directServerTcp.GetStream(), CancellationToken.None);
                });
                await directClient.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET /hello.txt HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n"));
                using var ms = new MemoryStream();
                await directClient.GetStream().CopyToAsync(ms);
                await directTask;
                string directResp = Encoding.UTF8.GetString(ms.ToArray());
                if (!directResp.StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal) || !directResp.Contains("hello-bird-resource", StringComparison.Ordinal))
                    throw new InvalidOperationException($"HandleDirectStreamAsync failed: {directResp}");
            }
            Console.WriteLine("PASS S1 sync UserToken gate & S4 in-memory HandleDirectStreamAsync (zero loopback HTTP ports)");

            upstreamCts.Cancel();
            Console.WriteLine("Host workstation resources self-test passed.");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
