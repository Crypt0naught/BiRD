using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestWireGuardSelfTest
{
    internal static void Run()
    {
        string dir = Path.Combine(Path.GetTempPath(), "bird-nest-wg-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string accountsPath = Path.Combine(dir, "accounts.bin");
            var host = new Enrollment("host-alpha-01", "HPclanker", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical",
                "wss://nest.local/relay", DateTimeOffset.UtcNow);
            var hosts = new[] { host };

            using (var nest = new NestAccounts(accountsPath, findHost: id => hosts.FirstOrDefault(h => h.Id == id), inventory: () => hosts))
            {
                // Register admin, granted user, and ungranted user.
                var adminLogin = RegisterAndSignIn(nest, "adminuser");
                var aliceLogin = RegisterAndSignIn(nest, "alice");
                var bobLogin = RegisterAndSignIn(nest, "bob");
                nest.Admin(new NestAdminCommand("role", "adminuser", "Admin"));

                // Grant host-alpha-01 only to alice (via host check-in + AddGrant).
                var target = new BirdSeedTarget("192.168.1.50", 47990, new string('A', 64));
                var (regHostStatus, _) = nest.Execute(new NestCommand("host-register", HostId: host.Id, Target: target,
                    HostKind: "service", RelayUrl: "wss://nest.local/relay"), host.HostKey, "127.0.0.1");
                if (regHostStatus != 200) throw new InvalidOperationException("Host check-in failed.");
                var (grantStatus, _) = nest.GrantAccess(new NestCommand("grant", Username: "alice", HostId: host.Id), host);
                if (grantStatus != 200) throw new InvalidOperationException("Granting alice access failed.");

                string hostPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
                string alicePub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
                string bobPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);

                // Standard port 51820 must be rejected.
                var (badPortStatus, _) = nest.Execute(new NestCommand("host-wg-register", HostId: host.Id,
                    WireGuard: new NestWireGuardCommand("register", hostPub, "192.168.1.50", 51820)), host.HostKey, "127.0.0.1");
                if (badPortStatus != 400) throw new InvalidOperationException("Port 51820 was not rejected by Nest.");

                // Host registers on default port 443.
                var (wgHostStatus, wgHostReply) = nest.Execute(new NestCommand("host-wg-register", HostId: host.Id,
                    WireGuard: new NestWireGuardCommand("register", hostPub, "192.168.1.50", 443)), host.HostKey, "127.0.0.1");
                if (wgHostStatus != 200 || wgHostReply.WireGuard?.AssignedIpv4 != "10.214.0.2" || wgHostReply.WireGuard.DefaultUdpPort != 443)
                    throw new InvalidOperationException("Host WireGuard registration failed.");

                // Alice (granted) sees HPclanker on UDP 443; Bob (ungranted) sees 0 peers.
                var (aliceStatus, aliceReply) = nest.Execute(new NestCommand("wireguard",
                    WireGuard: new NestWireGuardCommand("register", alicePub, DeviceId: "laptop")), aliceLogin.Token, "127.0.0.1");
                if (aliceStatus != 200 || aliceReply.WireGuard?.AssignedIpv4 != "10.214.0.3" ||
                    aliceReply.WireGuard.Peers is not [{ Id: "host-alpha-01", AllowedIpv4: "10.214.0.2", EndpointPort: 443 }])
                    throw new InvalidOperationException("Granted user did not receive expected WireGuard host peer.");

                var (bobStatus, bobReply) = nest.Execute(new NestCommand("wireguard",
                    WireGuard: new NestWireGuardCommand("register", bobPub, DeviceId: "desktop")), bobLogin.Token, "127.0.0.1");
                if (bobStatus != 403)
                    throw new InvalidOperationException("Ungranted user must be refused WireGuard IPAM lease allocation.");

                // Host re-registering now sees ONLY Alice (not Bob).
                var (_, hostRefresh) = nest.Execute(new NestCommand("host-wg-register", HostId: host.Id,
                    WireGuard: new NestWireGuardCommand("register", hostPub, "192.168.1.50", 443)), host.HostKey, "127.0.0.1");
                if (hostRefresh.WireGuard?.AssignedIpv4 != "10.214.0.2" ||
                    hostRefresh.WireGuard.Peers is not [{ Id: "user:alice:laptop", AllowedIpv4: "10.214.0.3" }])
                    throw new InvalidOperationException("Host did not receive exact granted user peer.");

                // Revoke Alice -> tombstone (IP 10.214.0.3 must NOT be reused automatically).
                var (revStatus, _) = nest.Execute(new NestCommand("wireguard",
                    WireGuard: new NestWireGuardCommand("revoke", DeviceId: "laptop")), aliceLogin.Token, "127.0.0.1");
                if (revStatus != 200) throw new InvalidOperationException("User WireGuard revoke failed.");

                string newDevicePub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
                var (_, aliceNew) = nest.Execute(new NestCommand("wireguard",
                    WireGuard: new NestWireGuardCommand("register", newDevicePub, DeviceId: "tablet")), aliceLogin.Token, "127.0.0.1");
                if (aliceNew.WireGuard?.AssignedIpv4 == "10.214.0.3")
                    throw new InvalidOperationException("Tombstoned IPv4 was auto-reused without explicit release.");

                // Admin can release tombstone.
                var (relStatus, _) = nest.Execute(new NestCommand("wireguard",
                    WireGuard: new NestWireGuardCommand("tombstone-release", ReleaseIpv4: "10.214.0.3")), adminLogin.Token, "127.0.0.1");
                if (relStatus != 200) throw new InvalidOperationException("Admin tombstone release failed.");
            }

                // Reload from DPAPI store to prove persistence across Nest restart + admin API.
            using (var reloaded = new NestAccounts(accountsPath, findHost: id => hosts.FirstOrDefault(h => h.Id == id), inventory: () => hosts))
            {
                var (reStatus, reReply) = reloaded.Execute(new NestCommand("host-wg-register", HostId: host.Id,
                    WireGuard: new NestWireGuardCommand("register", Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey), "192.168.1.50", 443)),
                    host.HostKey, "127.0.0.1");
                if (reStatus != 200 || reReply.WireGuard?.AssignedIpv4 != "10.214.0.2")
                    throw new InvalidOperationException("Stable Host /32 did not persist across Nest reload.");

                var (admListStatus, admList) = reloaded.AdminWireGuard(new NestWireGuardCommand("list"));
                if (admListStatus != 200 || (admList.WireGuard?.Leases?.Length ?? 0) < 1)
                    throw new InvalidOperationException("AdminWireGuard list failed.");
                var (admBadPort, _) = reloaded.AdminWireGuard(new NestWireGuardCommand("pool-set", PrivatePool: "10.214.0.0/16", DefaultUdpPort: 51820));
                if (admBadPort == 200) throw new InvalidOperationException("AdminWireGuard accepted prohibited port 51820.");
            }

            MonitorWindow.RenderWireGuardPreview();

            Console.WriteLine("{\"ok\":true,\"passed\":\"Nest WireGuard IPAM, UDP 443 default, 51820 denial, grant-scoped peers, tombstones, persistence, Admin API, and Monitor UI\"}");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static NestLogin RegisterAndSignIn(NestAccounts nest, string username)
    {
        var (status, reply) = nest.Execute(new NestCommand("register", username, "StrongPassword1234!"), null, "127.0.0.1");
        if (status != 200 || reply.Login is null) throw new InvalidOperationException($"Failed to register {username}.");
        return reply.Login;
    }
}
