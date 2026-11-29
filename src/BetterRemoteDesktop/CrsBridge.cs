using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class CrsBridge
{
    public const int MaxStdinConnectionBytes = 16_384;

    public sealed record EnrollStdinInput(
        string State,
        string Relay,
        string HostId,
        string HostKey,
        string? Name = null,
        int? Port = null);

    public sealed record EnrollOutput(
        string HostId,
        string Relay,
        string Fingerprint,
        string HostToken,
        string ResourceToken,
        string MachineName,
        string StateDir);

    public static EnrollOutput Enroll(Options options)
    {
        string stateDir, relay, hostId, hostKey, name;
        int port;
        if (options.Flag("enroll-stdin"))
        {
            var req = ReadEnrollFromStdin();
            stateDir = Path.GetFullPath(req.State);
            relay = req.Relay.Trim();
            hostId = req.HostId.Trim();
            hostKey = req.HostKey.Trim();
            name = string.IsNullOrWhiteSpace(req.Name) ? "CRS" : req.Name.Trim();
            port = req.Port is > 0 and <= 65535 ? req.Port.Value : 47990;
        }
        else
        {
            stateDir = Path.GetFullPath(options.Required("state"));
            relay = options.Required("relay").Trim();
            hostId = options.Required("host-id").Trim();
            hostKey = options.Required("host-key").Trim();
            name = options.Get("name", "CRS").Trim();
            port = options.Int("port", 47990);
        }
        if (name.Length == 0 || name.Length > 80 || name.Any(char.IsControl))
            throw new ArgumentException("Invalid relay display name.");

        var endpoint = new CloudEndpoint(name, relay, hostId, hostKey);
        endpoint.Validate();

        Identity.ProtectDirectory(stateDir, machine: false);
        var identity = Identity.Create(stateDir, port, machine: false);
        string resourceToken = CrsResourceSecretStore.GetOrCreateToken(stateDir);

        string cloudPath = CloudTransport.SettingsPath(stateDir);
        string staged = cloudPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, new CloudHostSettings([endpoint]), Wire.Json);
                fs.Flush(flushToDisk: true);
            }
            File.Move(staged, cloudPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged)) try { File.Delete(staged); } catch { }
        }

        return new EnrollOutput(
            HostId: hostId,
            Relay: relay,
            Fingerprint: identity.Fingerprint,
            HostToken: identity.Token,
            ResourceToken: resourceToken,
            MachineName: Environment.MachineName,
            StateDir: stateDir);
    }

    public static async Task<int> RunHostAsync(Options options)
    {
        string stateDir = Path.GetFullPath(options.Required("state"));
        if (!File.Exists(Path.Combine(stateDir, "host.json")) || !File.Exists(CloudTransport.SettingsPath(stateDir)))
            throw new InvalidOperationException("CRS host state is not enrolled. Run brd crs-enroll first.");

        string resourceToken = CrsResourceSecretStore.GetOrCreateToken(stateDir);

        using var stop = new CancellationTokenSource();
        try { Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); }; }
        catch (IOException) { }

        Task? parentWatch = null;
        int parentPid = 0;
        if (options.Has("parent-pid"))
        {
            parentPid = options.RequiredInt("parent-pid");
            parentWatch = CrsSupportBridge.WatchParentAsync(parentPid, stop);
        }

        var host = new Host(
            stateDir,
            IPAddress.Loopback,
            synthetic: options.Flag("test-pattern"),
            awake: options.Flag("keep-awake"),
            jiggle: false,
            shareFiles: options.Flag("share-files"),
            lockLocalInput: !options.Flag("allow-local-input"))
        {
            EphemeralLoopbackPort = true,
            HeadlessRelayOnly = true
        };

        using var resourceTunnel = new CrsResourceTunnelServer(stateDir, resourceToken, parentCrsPid: parentPid);
        var hostTask = host.Run(stop.Token, Console.Error.WriteLine);
        var resourceTask = resourceTunnel.RunAsync(stop.Token, Console.Error.WriteLine, connectRelay: !options.Flag("test-pattern"));
        await Task.WhenAny(hostTask, resourceTask);
        try { stop.Cancel(); } catch { }
        await Task.WhenAll(hostTask, resourceTask);
        if (parentWatch is not null)
        {
            try { await parentWatch; } catch { }
        }
        return 0;
    }

    public static EnrollStdinInput ReadEnrollFromStdin()
    {
        string json = ReadBoundedStdin("Expected CRS enrollment JSON on stdin.");
        var parsed = JsonSerializer.Deserialize<EnrollStdinInput>(json, Wire.Json)
            ?? throw new ArgumentException("Invalid CRS enrollment JSON.");
        if (string.IsNullOrWhiteSpace(parsed.State) || string.IsNullOrWhiteSpace(parsed.Relay) ||
            string.IsNullOrWhiteSpace(parsed.HostId) || string.IsNullOrWhiteSpace(parsed.HostKey))
            throw new ArgumentException("CRS enrollment JSON must include state, relay, hostId, and hostKey.");
        return parsed;
    }

    private static string ReadBoundedStdin(string emptyMessage)
    {
        using var stdin = Console.OpenStandardInput();
        using var ms = new MemoryStream();
        byte[] buffer = new byte[4096];
        int total = 0;
        while (true)
        {
            int read = stdin.Read(buffer, 0, Math.Min(buffer.Length, MaxStdinConnectionBytes + 1 - total));
            if (read == 0) break;
            total += read;
            if (total > MaxStdinConnectionBytes)
                throw new InvalidDataException("JSON on stdin exceeded maximum allowed size.");
            ms.Write(buffer, 0, read);
        }
        string json = Encoding.UTF8.GetString(ms.ToArray()).Trim();
        if (json.Length == 0)
            throw new ArgumentException(emptyMessage);
        return json;
    }

    public static CrsPanelSession ReadCrsPanelSessionFromStdin()
    {
        string json = ReadBoundedStdin("Expected CRS session JSON on stdin.");
        var session = JsonSerializer.Deserialize<CrsPanelSession>(json, Wire.Json)
            ?? throw new ArgumentException("Invalid CRS session JSON.");
        if (string.IsNullOrWhiteSpace(session.CrsUrl) || string.IsNullOrWhiteSpace(session.Token) ||
            string.IsNullOrWhiteSpace(session.Email))
            throw new ArgumentException("CRS session JSON must include crsUrl, token, and email.");
        return session;
    }

    public static (Connection Connection, string? Title) ReadConnectionAndTitleFromStdin()
    {
        string json = ReadBoundedStdin("Expected BiRD connection JSON on stdin.");
        string? title = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("title", out var titleProp) &&
                titleProp.ValueKind == JsonValueKind.String)
            {
                string? raw = titleProp.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(raw) && raw.Length <= 120 && !raw.Any(char.IsControl))
                    title = raw;
            }
        }
        catch { }
        var connection = Program.ParseConnection(json);
        if (string.IsNullOrWhiteSpace(connection.Fingerprint) || string.IsNullOrWhiteSpace(connection.Token))
            throw new ArgumentException("Connection JSON must include fingerprint and token.");
        foreach (var ep in connection.Cloud) ep.Validate();
        return (connection, title);
    }

    public static async Task RunSelfTestAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bird-crs-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string hostId = Guid.NewGuid().ToString("N");
            string hostKey = new string('a', 64);
            var enrollOpts = Options.Parse([
                "--state", tempDir,
                "--relay", "ws://127.0.0.1:47991/relay",
                "--host-id", hostId,
                "--host-key", hostKey,
                "--name", "CRS"
            ]);
            var enrolled = Enroll(enrollOpts);
            if (enrolled.HostId != hostId) throw new Exception("Enroll hostId mismatch.");
            if (enrolled.Fingerprint.Length != 64) throw new Exception("Enroll fingerprint invalid.");
            if (enrolled.HostToken.Length < 32) throw new Exception("Enroll hostToken invalid.");
            if (enrolled.ResourceToken.Length != 64 || enrolled.ResourceToken == enrolled.HostToken)
                throw new Exception("Enroll resourceToken must be a distinct 64-hex secret.");
            var endpoints = CloudTransport.ReadHostEndpoints(tempDir);
            if (endpoints.Length != 1 || endpoints[0].HostId != hostId || endpoints[0].Url != "ws://127.0.0.1:47991/relay")
                throw new Exception("cloud.json did not persist CRS endpoint.");

            // Verify ephemeral Connection JSON round-trip (as passed over stdin by CRS.ITMessenger.exe)
            var conn = new Connection("127.0.0.1", 47990, enrolled.Fingerprint, enrolled.HostToken)
            {
                Cloud = [new CloudEndpoint("CRS", "wss://crs.example.invalid/relay", hostId, new string('b', 64))],
                Route = "cloud"
            };
            var parsed = Program.ParseConnection(JsonSerializer.Serialize(conn, Wire.Json));
            if (parsed.Route != "cloud" || parsed.Cloud.Length != 1 || parsed.Fingerprint != enrolled.Fingerprint)
                throw new Exception("Ephemeral CRS connection JSON round-trip failed.");

            // Verify HMAC resource capability verification, fail-closed ACLs, and kind normalization
            Guid testResId = Guid.NewGuid();
            long expOk = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
            var goodCap = new CrsResourceCapability(1, hostId, testResId.ToString("D"), "alice@city.gov", IsOwner: false, ReadWrite: false, TicketId: "t1", Exp: expOk);
            string signed = CrsResourceCapabilitySigner.Sign(goodCap, enrolled.ResourceToken);
            if (!CrsResourceCapabilitySigner.TryVerify(signed, enrolled.ResourceToken, hostId, out var verified, out _) || verified is null || verified.CallerEmail != "alice@city.gov")
                throw new Exception("Valid HMAC resource capability failed verification.");
            if (CrsResourceCapabilitySigner.TryVerify(signed + "0", enrolled.ResourceToken, hostId, out _, out _))
                throw new Exception("Tampered HMAC resource capability was accepted.");
            if (CrsResourceCapabilitySigner.TryVerify(signed, enrolled.ResourceToken, "other-host-id", out _, out _))
                throw new Exception("Cross-host HMAC resource capability was accepted.");
            string expiredSigned = CrsResourceCapabilitySigner.Sign(goodCap with { Exp = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds() }, enrolled.ResourceToken);
            if (CrsResourceCapabilitySigner.TryVerify(expiredSigned, enrolled.ResourceToken, hostId, out _, out _))
                throw new Exception("Expired HMAC resource capability was accepted.");

            var unsharedRes = new LocalWorkstationResource(testResId, HostResourceProtocol.KindFileShare, "Private", tempDir, HostResourceProtocol.AccessReadWrite, HostResourceProtocol.ProtocolWebDav, 0, []);
            if (CrsResourceTunnelServer.IsCallerAuthorized(unsharedRes, "alice@city.gov", isOwner: false))
                throw new Exception("Non-owner passed empty SharedWith ACL check (fail-open regression).");
            if (!CrsResourceTunnelServer.IsCallerAuthorized(unsharedRes, "owner@city.gov", isOwner: true))
                throw new Exception("Owner was rejected on empty SharedWith ACL check.");
            var wildcardRes = unsharedRes with { SharedWith = ["*"] };
            if (CrsResourceTunnelServer.IsCallerAuthorized(wildcardRes, "alice@city.gov", isOwner: false))
                throw new Exception("Wildcard '*' in SharedWith bypassed ACL check.");
            if (CrsResourceSecretStore.ToCrsKind(HostResourceProtocol.KindFileShare) != "folder" ||
                CrsResourceSecretStore.ToCrsKind(HostResourceProtocol.KindWeb) != "service" ||
                CrsResourceSecretStore.FromCrsKind("folder") != HostResourceProtocol.KindFileShare ||
                CrsResourceSecretStore.FromCrsKind("service") != HostResourceProtocol.KindWeb)
                throw new Exception("CRS resource kind mapping mismatch.");

            // Verify non-admin Host starts on ephemeral loopback port cleanly (20s timeout handles cold MF probe)
            using var cts = new CancellationTokenSource();
            int boundPort = 0;
            var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new Host(tempDir, IPAddress.Loopback, synthetic: true, awake: false, jiggle: false, shareFiles: false, lockLocalInput: false)
            {
                EphemeralLoopbackPort = true,
                HeadlessRelayOnly = true
            };
            var hostTask = host.Run(cts.Token, msg =>
            {
                const string marker = "Listening on 127.0.0.1:";
                int idx = msg.IndexOf(marker, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    int end = msg.IndexOf(';', idx);
                    if (end > idx && int.TryParse(msg[(idx + marker.Length)..end], out int p))
                        started.TrySetResult(p);
                }
            });
            boundPort = await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (boundPort <= 0) throw new Exception("Host did not bind an ephemeral loopback port.");

            var directConn = new Connection("127.0.0.1", boundPort, enrolled.Fingerprint, enrolled.HostToken) { Route = "direct" };
            using var openCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using (var remote = await Remote.Open(directConn, openCts.Token))
            {
                var data = await remote.Call(new Request("screenshot", Quality: 75, Width: 640), openCts.Token);
                var frame = JsonSerializer.Deserialize<Frame>(data, Wire.Json) ?? throw new Exception("Empty frame response.");
                if (frame.Width <= 0 || frame.Height <= 0) throw new Exception("Host frame capture failed.");
            }
            cts.Cancel();
            await hostTask.WaitAsync(TimeSpan.FromSeconds(5));

            // S4 regression: verify CrsResourceTunnelServer serves resources directly over pinned TLS
            // with zero unauthenticated 127.0.0.1 HTTP listeners, and terminates tunnels when cap.Exp expires.
            if (typeof(CrsResourceTunnelServer).GetField("rwServer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) is not null ||
                typeof(CrsResourceTunnelServer).GetField("roServer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) is not null)
                throw new Exception("CrsResourceTunnelServer must not retain loopback rwServer/roServer HTTP listeners.");

            string shareRoot = Path.Combine(tempDir, "direct-share");
            Directory.CreateDirectory(shareRoot);
            File.WriteAllText(Path.Combine(shareRoot, "note.txt"), "direct-stream-ok");
            string catalogFile = Path.Combine(tempDir, "crs-catalog.json");
            var sharedItem = new LocalWorkstationResource(testResId, HostResourceProtocol.KindFileShare, "DirectShare", shareRoot,
                HostResourceProtocol.AccessReadOnly, HostResourceProtocol.ProtocolWebDav, 0, ["alice@city.gov"]);
            WorkstationResourceCatalog.Save([sharedItem], catalogFile);

            using (var tunnelCts = new CancellationTokenSource())
            using (var tunnelServer = new CrsResourceTunnelServer(tempDir, enrolled.ResourceToken, catalogPath: catalogFile, expectedHostId: hostId))
            {
                var tunnelReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var tunnelTask = tunnelServer.RunAsync(tunnelCts.Token, msg =>
                {
                    const string marker = "CRS resource tunnel listening on 127.0.0.1:";
                    int idx = msg.IndexOf(marker, StringComparison.Ordinal);
                    if (idx >= 0 && int.TryParse(msg[(idx + marker.Length)..].Trim(), out int p))
                        tunnelReady.TrySetResult(p);
                }, connectRelay: false);
                int tunnelPort = await tunnelReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // 1) Serve file over direct pinned TLS stream
                using (var tcp = new System.Net.Sockets.TcpClient { NoDelay = true })
                {
                    await tcp.ConnectAsync(IPAddress.Loopback, tunnelPort);
                    using var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
                        cert is not null && Wire.SecretEquals(cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256), enrolled.Fingerprint));
                    await ssl.AuthenticateAsClientAsync("BetterRemoteDesktop");
                    await Wire.Write(ssl, new CrsResourceHello(signed), CancellationToken.None);
                    var reply = await Wire.Read<Reply>(ssl, 4096, CancellationToken.None);
                    if (!reply.Ok) throw new Exception("Valid resource capability rejected: " + reply.Error);
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes("GET /note.txt HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n"));
                    await ssl.FlushAsync();
                    using var ms = new MemoryStream();
                    await ssl.CopyToAsync(ms);
                    string body = Encoding.UTF8.GetString(ms.ToArray());
                    if (!body.StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal) || !body.Contains("direct-stream-ok", StringComparison.Ordinal))
                        throw new Exception("Direct TLS resource tunnel returned unexpected HTTP response: " + body);
                }

                // 2) Short-lived capability (Exp = now + 2s) must terminate post-handshake upon expiry
                long shortExp = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeSeconds();
                string shortSigned = CrsResourceCapabilitySigner.Sign(goodCap with { Exp = shortExp }, enrolled.ResourceToken);
                using (var tcp = new System.Net.Sockets.TcpClient { NoDelay = true })
                {
                    await tcp.ConnectAsync(IPAddress.Loopback, tunnelPort);
                    using var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
                        cert is not null && Wire.SecretEquals(cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256), enrolled.Fingerprint));
                    await ssl.AuthenticateAsClientAsync("BetterRemoteDesktop");
                    await Wire.Write(ssl, new CrsResourceHello(shortSigned), CancellationToken.None);
                    var reply = await Wire.Read<Reply>(ssl, 4096, CancellationToken.None);
                    if (!reply.Ok) throw new Exception("Short-lived capability rejected prematurely: " + reply.Error);
                    byte[] drain = new byte[16];
                    int eofRead = await ssl.ReadAsync(drain).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    if (eofRead != 0) throw new Exception("Expired tunnel did not terminate cleanly.");
                }

                tunnelCts.Cancel();
                await tunnelTask.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Console.WriteLine("CRS_BRIDGE_SELFTEST_PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static async Task RunCloudDriveRefreshSelfTestAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bird-clouddrive-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string fileA = Path.Combine(tempDir, "notes.txt");
        string fileB = Path.Combine(tempDir, "added.txt");
        File.WriteAllText(fileA, "VERSION-1-INITIAL-CONTENT");

        using var server = new WorkstationResourceServer();
        server.UpdateAuthorization("127.0.0.1", new Dictionary<string, string>(StringComparer.Ordinal) { ["127.0.0.1"] = "test@city.gov" }, "test@city.gov");
        Guid resId = Guid.NewGuid();
        var res = new LocalWorkstationResource(
            Id: resId,
            Kind: HostResourceProtocol.KindFileShare,
            Name: "TestShare",
            Target: tempDir,
            AccessMode: HostResourceProtocol.AccessReadOnly,
            Protocol: HostResourceProtocol.ProtocolWebDav,
            Port: WorkstationResourceCatalog.PickAvailablePort([], 52400),
            SharedWith: ["test@city.gov"]);
        var ports = server.ApplyResources([res]);
        if (!ports.TryGetValue(resId, out ushort port)) throw new Exception("WorkstationResourceServer failed to bind test share.");

        char letter = CloudDriveMount.GetAvailableDriveLetters().FirstOrDefault();
        if (letter == '\0') throw new Exception("No free drive letters for CloudDriveMount test.");

        try
        {
            using var mount = CloudDriveMount.Mount(resId, "LocalTest", "TestShare", $"http://127.0.0.1:{port}/", readWrite: false, letter);
            string mappedA = Path.Combine(mount.DriveRoot, "notes.txt");
            string mappedB = Path.Combine(mount.DriveRoot, "added.txt");

            // 1. Hydrate fileA by reading it from the mapped drive
            string read1 = File.ReadAllText(mappedA);
            if (read1 != "VERSION-1-INITIAL-CONTENT") throw new Exception($"Initial read mismatch: '{read1}'");
            Console.WriteLine("PASS: Initial mapped drive read hydrated notes.txt");

            // 2. Overwrite original source file with DIFFERENT content & size, bump LastWriteTimeUtc
            File.WriteAllText(fileA, "VERSION-2-OVERWRITTEN-LONGER-FRESH-CONTENT-1234567890");
            File.SetLastWriteTimeUtc(fileA, DateTime.UtcNow.AddSeconds(5));
            await mount.RefreshNowAsync();

            string read2 = File.ReadAllText(mappedA);
            if (read2 != "VERSION-2-OVERWRITTEN-LONGER-FRESH-CONTENT-1234567890")
                throw new Exception($"Overwritten file stayed stale! Got '{read2}'");
            Console.WriteLine("PASS: Overwritten source file refreshed & dehydrated cleanly in mapped drive");

            // 3. Add a brand-new file in the original folder and verify it appears
            File.WriteAllText(fileB, "NEW-REMOTE-FILE");
            await mount.RefreshNowAsync();
            if (!File.Exists(mappedB) || File.ReadAllText(mappedB) != "NEW-REMOTE-FILE")
                throw new Exception("Newly added remote file did not appear in mapped drive.");
            Console.WriteLine("PASS: Newly added remote file appeared in mapped drive");

            // 4. Delete the added file from the original folder and verify it disappears
            File.Delete(fileB);
            await mount.RefreshNowAsync();
            if (File.Exists(mappedB))
                throw new Exception("Deleted remote file remained in mapped drive.");
            Console.WriteLine("PASS: Deleted remote file removed from mapped drive");

            Console.WriteLine("CLOUDDRIVE_REFRESH_SELFTEST_PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
