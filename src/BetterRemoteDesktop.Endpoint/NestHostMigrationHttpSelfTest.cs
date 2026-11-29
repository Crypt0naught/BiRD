using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestHostMigrationHttpSelfTest
{
    internal static async Task Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-host-migration-http-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        try
        {
            int relayPort = FreePort(), adminPort = FreePort();
            while (adminPort == relayPort) adminPort = FreePort();
            string relay = $"ws://127.0.0.1:{relayPort}/relay";
            var host = new Enrollment("fixture-host", "Fixture", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", relay);
            var config = new EndpointConfig(EndpointConfig.NewKey(), [host], [host.Id], []);
            string configPath = Path.Combine(root, "endpoint.json"); config.Save(configPath);
            var target = new BirdSeedTarget("192.0.2.44", 47990, new string('A', 64));
            string accountToken;
            using (var accounts = new NestAccounts(Path.Combine(root, "nest.bin"), findHost: id => id == host.Id ? host : null))
            {
                var login = accounts.Execute(new("register", "fixture-admin", "synthetic-http-password"), null, "fixture").Reply.Login!;
                accounts.Admin(new("role", login.Username, "Admin")); accountToken = login.Token;
                if (accounts.Execute(new("host-register", HostId: host.Id, HostKind: "desktop", Target: target), host.HostKey, "fixture").Status != 200)
                    throw new InvalidOperationException("Fixture registration failed.");
            }
            await using var app = new RelayServer(configPath).Create("127.0.0.1", relayPort, adminPort);
            await app.StartAsync();
            try
            {
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
                var command = new NestCommand("host-promote-service", HostId: host.Id, Target: target);
                string admin = $"http://127.0.0.1:{adminPort}/admin/seeds";
                await Expect($"http://127.0.0.1:{relayPort}/admin/seeds", config.AdminKey, command, HttpStatusCode.Forbidden, "public relay port cannot migrate a registration");
                await Expect(admin, "wrong-key", command, HttpStatusCode.Forbidden, "invalid local administrator credential cannot migrate");
                await Expect(admin, accountToken, command, HttpStatusCode.Forbidden, "an account Admin session is not local administrator authority");
                await Expect(admin, config.AdminKey, command with { Target = target with { Port = 47991 } }, HttpStatusCode.Conflict, "stale target is refused through the real HTTP handler");
                await Expect(admin, config.AdminKey, command, HttpStatusCode.OK, "authorized local administrator promotes the exact identity");
                await Expect(admin, config.AdminKey, command, HttpStatusCode.OK, "repeating the same HTTP migration is idempotent");
                var report = new NestHostReport("", "Fixture", "1.0.29+fixture", "fixture-build", [], [], null);
                await Expect(NestProtocol.AccountUri(relay).AbsoluteUri, host.HostKey,
                    new("host-register", HostId: host.Id, HostKind: "service", Target: target, Report: report), HttpStatusCode.OK,
                    "existing Host enrollment can submit its service report after migration");
                Console.WriteLine("Nest Host migration HTTP tests passed: 7; loopback synthetic state only.");

                async Task Expect(string url, string token, NestCommand body, HttpStatusCode expected, string message)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body, options: Wire.Json) };
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using var response = await http.SendAsync(request);
                    if (response.StatusCode != expected) throw new InvalidOperationException($"{message}: expected {(int)expected}, got {(int)response.StatusCode}");
                    Console.WriteLine("PASS " + message);
                }
            }
            finally { await app.StopAsync(); }
        }
        finally
        {
            var directory = new DirectoryInfo(root);
            if (directory.Parent!.FullName != Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar) || !directory.Name.StartsWith("bird-host-migration-http-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected fixture cleanup path.");
            directory.Delete(recursive: true);
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port;
    }
}
