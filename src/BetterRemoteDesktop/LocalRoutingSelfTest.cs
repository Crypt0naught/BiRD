using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace BetterRemoteDesktop;

internal static class LocalRoutingSelfTest
{
    internal static async Task Run()
    {
        int passed = 0;
        void Check(bool value, string description) { if (!value) throw new Exception(description); passed++; Console.WriteLine("PASS " + description); }
        LocalSubnet N(string ip, int bits) => new(IPAddress.Parse(ip), bits);
        Check(LocalNetwork.Contains(N("172.21.4.107", 12), IPAddress.Parse("172.30.200.31")), "wide /12 uses actual mask across second and third octets");
        Check(!LocalNetwork.Contains(N("172.21.4.107", 12), IPAddress.Parse("172.32.0.1")), "wide /12 excludes its first neighboring subnet");
        Check(LocalNetwork.Contains(N("10.20.130.4", 23), IPAddress.Parse("10.20.131.230")), "non-byte /23 prefix includes adjacent final /24");
        Check(!LocalNetwork.Contains(N("10.20.130.4", 25), IPAddress.Parse("10.20.130.140")), "/25 excludes addresses outside its actual mask");
        Check(!LocalNetwork.Contains(N("10.20.130.4", 24), IPAddress.Parse("10.20.130.255")) &&
            !LocalNetwork.Contains(N("10.20.130.4", 24), IPAddress.Parse("10.20.130.0")), "network and broadcast addresses are not probe candidates");
        Check(LocalNetwork.Contains(N("10.20.130.4", 31), IPAddress.Parse("10.20.130.5")), "/31 point-to-point peer remains eligible");
        Check(LocalNetwork.Contains(N("fd12:3456:789a:1200::2", 56), IPAddress.Parse("fd12:3456:789a:12fe::3")) &&
            !LocalNetwork.Contains(N("fd12:3456:789a:1200::2", 56), IPAddress.Parse("fd12:3456:789a:1300::3")), "IPv6 prefix matching handles a non-/64 mask");
        Check(LocalNetwork.Candidates(["127.0.0.1", "224.0.0.1", "169.254.1.2", "some-host.invalid", "10.20.130.9"], [N("10.20.130.4", 24)]).Length == 1,
            "only advertised unicast numeric addresses qualify without DNS or scanning");
        Check(LocalNetwork.MutualCandidates([new("172.30.0.2", 24)], [N("172.21.4.107", 12)]).Length == 0,
            "one-sided wide-subnet overlap does not authorize a local probe");
        Check(LocalNetwork.MutualCandidates([new("172.30.0.2", 12)], [N("172.21.4.107", 12)]).Length == 1,
            "both reported masks authorize a wider local route");
        Check(!LocalNetwork.IsLocalPeer(IPAddress.Parse("10.21.0.1"), [N("10.20.0.2", 16)]), "private address alone is not LAN evidence");

        DateTimeOffset now = DateTimeOffset.UtcNow;
        LocalSubnet[] networks = [N("10.20.0.2", 16)];
        int pings = 0, tls = 0;
        bool answer = true, match = true, proxied = false;
        var probe = new QuietLocalProbe((ip, ct) => { pings++; return Task.FromResult<long?>(answer ? 7 : null); },
            (ip, port, pin, ct) => { tls++; return Task.FromResult(match); }, () => now, () => networks, () => proxied);
        var target = new LocalHostTarget([new("10.20.5.9", 16)], 47990, new string('A', 64));
        var first = await probe.Check(target, default);
        Check(first.Verified && pings == 1 && tls == 1, "one ping then one identity check establishes a verified LAN indicator");
        Check((await probe.Check(target with { Networks = [new("10.20.5.10", 16)] }, default)).State == "deferred" && pings == 1,
            "a shared aggregate rate limit prevents a second host probe in the same second");
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => probe.Check(target, default)));
        Check(pings == 1 && tls == 1, "concurrent and repeated inventory refreshes use the positive cache without packets");
        now += TimeSpan.FromMinutes(6); answer = false;
        Check((await probe.Check(target, default)).State == "unanswered" && pings == 2 && tls == 1, "unanswered ping never proceeds to TLS or application auth");
        for (int i = 0; i < 10; i++) await probe.Check(target, default);
        Check(pings == 2, "negative cache suppresses repeated failed probes");
        now += TimeSpan.FromSeconds(31); await probe.Check(target, default);
        now += TimeSpan.FromSeconds(31); await probe.Check(target, default);
        Check(pings == 3, "second failure doubles the retry delay");
        now += TimeSpan.FromMinutes(10); answer = true; match = false;
        Check((await probe.Check(target, default)).State == "mismatch" && tls == 2, "wrong machine certificate never becomes a verified host");
        now += TimeSpan.FromMinutes(20); await probe.Check(target, default);
        Check(pings == 4, "certificate mismatch backs off for thirty minutes");
        networks = [N("10.40.0.2", 16)];
        Check((await probe.Check(target, default)).State == "unavailable" && pings == 4, "adapter changes invalidate the prior network's cached identity without probing another subnet");
        proxied = true; networks = [N("10.20.0.2", 16)];
        Check((await probe.Check(target, default)).State == "proxy" && pings == 4, "proxy policy prevents all direct discovery packets");

        string root = Path.Combine(Path.GetTempPath(), "bird-local-routing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string bootstrapPath = Path.Combine(root, "bootstrap.exe");
            var bootstrap = new DownloadBootstrap("https://other-nest.example.invalid:9443/", "host");
            using (var output = File.Create(bootstrapPath)) { output.Write("MZ fixture"u8); bootstrap.Append(output); }
            Check(DownloadBootstrap.Read(bootstrapPath) == bootstrap, "download launcher retains its own Nest and package without publisher defaults");
            bool refused = false;
            try { new DownloadBootstrap("http://other-nest.example.invalid/", "host").Validate(); } catch (InvalidDataException) { refused = true; }
            Check(refused, "download launcher refuses an insecure nonloopback origin");
            refused = false;
            try { new DownloadBootstrap(bootstrap.Origin, "../state").Validate(); } catch (InvalidDataException) { refused = true; }
            Check(refused, "download launcher accepts only the four fixed package types");
            byte[] payload = "A bounded synthetic BiRD package"u8.ToArray();
            string hash = Convert.ToHexString(SHA256.HashData(payload));
            int gets = 0; bool corrupt = false, interrupted = false;
            Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct, Action<string> route, bool publicOnly)
            {
                route(publicOnly ? "Public" : "LAN");
                if (request.Method == HttpMethod.Get)
                {
                    gets++;
                    Check(request.Headers.IfMatch.Single().Tag == '"' + hash + '"', "download pins its GET to the HTTPS metadata ETag");
                }
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(corrupt ? new byte[payload.Length] : payload) };
                if (request.Method == HttpMethod.Get && interrupted && !publicOnly) response.Content = new StreamContent(new InterruptedBody(payload));
                response.Headers.ETag = new EntityTagHeaderValue('"' + hash + '"');
                response.Content.Headers.ContentLength = payload.Length;
                return Task.FromResult(response);
            }
            string outputPath = Path.Combine(root, "saved.exe");
            interrupted = true;
            Check(await NestPackageDownload.Save(bootstrap, outputPath, default, null, Send) == "Public" && gets == 2 && File.ReadAllBytes(outputPath).SequenceEqual(payload),
                "LAN interruption falls back once to the same public HTTPS package and verifies all bytes");
            interrupted = false; corrupt = true; refused = false;
            try { await NestPackageDownload.Save(bootstrap, outputPath, default, null, Send); } catch (InvalidDataException) { refused = true; }
            Check(refused && File.ReadAllBytes(outputPath).SequenceEqual(payload) && !Directory.EnumerateFiles(root, "*.partial").Any(),
                "checksum failure preserves the existing destination and removes incomplete bytes");

            using var rsa = RSA.Create(2048);
            var certRequest = new CertificateRequest("CN=BetterRemoteDesktop", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var generated = certRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
            using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                int applicationBytes = 0;
                async Task Serve()
                {
                    using var tcp = await listener.AcceptTcpClientAsync(deadline.Token);
                    using var ssl = new SslStream(tcp.GetStream(), false);
                    try
                    {
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, deadline.Token);
                        applicationBytes += await ssl.ReadAsync(new byte[1024], deadline.Token);
                    }
                    catch (Exception ex) when (ex is IOException or AuthenticationException) { }
                }
                var server = Serve();
                Check(await QuietLocalProbe.Identity(IPAddress.Loopback, port, certificate.GetCertHashString(HashAlgorithmName.SHA256), deadline.Token), "real TLS verifies the host's exact saved certificate");
                await server;
                server = Serve();
                Check(!await QuietLocalProbe.Identity(IPAddress.Loopback, port, new string('B', 64), deadline.Token), "real TLS rejects another machine's certificate");
                await server;
                Check(applicationBytes == 0, "identity-only probes send no application auth, status, capture, registration or input bytes");
                server = Serve(); bool rejected = false;
                using (var https = NestLocalHttp.CreateLocalClient(new Uri($"https://wrong-name.example.invalid:{port}/"), IPAddress.Loopback))
                {
                    try { using var response = await https.GetAsync($"https://wrong-name.example.invalid:{port}/download/", deadline.Token); }
                    catch (HttpRequestException) { rejected = true; }
                }
                await server;
                Check(rejected && applicationBytes == 0, "LAN downloader retains normal HTTPS name and certificate validation before sending a request");
            }
            finally { listener.Stop(); }
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine($"PASS local routing {passed} checks");
    }

    private sealed class InterruptedBody(byte[] data) : MemoryStream(data)
    {
        private bool first = true;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!first) throw new IOException("Synthetic mid-body LAN interruption.");
            first = false;
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 4)], cancellationToken);
        }
    }
}
