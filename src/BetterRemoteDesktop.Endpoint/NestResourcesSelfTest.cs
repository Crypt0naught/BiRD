using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestResourcesSelfTest
{
    internal static void Run()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bird-nest-res-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string storePath = Path.Combine(tempDir, "nest.bin");

        try
        {
            var host = new Enrollment(Guid.NewGuid().ToString("N"), "OfficePC", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "wss://nest.example/relay", DateTimeOffset.UtcNow);
            var secondHost = new Enrollment(Guid.NewGuid().ToString("N"), "MiniLab", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "wss://nest.example/relay", DateTimeOffset.UtcNow);
            var previewHost = new Enrollment(Guid.NewGuid().ToString("N"), "UnapprovedPE", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "wss://nest.example/relay", DateTimeOffset.UtcNow)
            { PreviewUntil = DateTimeOffset.UtcNow.AddMinutes(10) };

            Enrollment[] hosts = [host, secondHost, previewHost];
            using var nest = new NestAccounts(
                storePath,
                findHost: id => hosts.FirstOrDefault(h => h.Id == id),
                inventory: () => hosts,
                online: id => id == host.Id || id == secondHost.Id);

            var alice = Register(nest, "alice");
            var bob = Register(nest, "bob");
            var charlie = Register(nest, "charlie");

            // Host registers WireGuard so it gets 10.214.0.2; bob registers WireGuard (NO desktop grant on host!)
            string hostWgPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
            string bobWgPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
            var (hwgStatus, hwgReply) = nest.Execute(new NestCommand("host-wg-register", HostId: host.Id,
                WireGuard: new NestWireGuardCommand("register", hostWgPub, "192.168.1.50", 443)), host.HostKey, "127.0.0.1");
            if (hwgStatus != 200 || hwgReply.WireGuard?.AssignedIpv4 != "10.214.0.2")
                throw new InvalidOperationException("Host WG registration failed.");
            var (bwgStatus, _) = nest.Execute(new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("register", bobWgPub, DeviceId: "laptop")), bob.Token, "127.0.0.1");
            if (bwgStatus != 403)
                throw new InvalidOperationException("Bob must be denied WireGuard IPAM lease before resource share.");

            // Wrong HostKey and PreviewUntil host must be rejected (403)
            var (badKeyStatus, _) = nest.Execute(new NestCommand("host-resource-list", HostId: host.Id), "wrong-key", "127.0.0.1");
            var (previewStatus, _) = nest.Execute(new NestCommand("host-resource-list", HostId: previewHost.Id), previewHost.HostKey, "127.0.0.1");
            if (badKeyStatus != 403 || previewStatus != 403)
                throw new InvalidOperationException("Invalid host key or preview host was not rejected.");
            Console.WriteLine("PASS host resource auth rejects bad HostKey and PreviewUntil hosts");

            // Host publishes 3 resources: BiRD-managed SMB File Share (shared with alice+bob), Printer (bob), Local Web (alice)
            var smbId = Guid.NewGuid();
            var prnId = Guid.NewGuid();
            var webId = Guid.NewGuid();
            string aliceSam = HostSmbManager.FormatBridgeSamName("alice");
            string bobSam = HostSmbManager.FormatBridgeSamName("bob");
            string aliceSmbPw = HostSmbManager.GenerateRandomPassword();
            string bobSmbPw = HostSmbManager.GenerateRandomPassword();
            var (syncStatus, syncReply) = nest.Execute(new NestCommand("host-resource-sync", HostId: host.Id,
                Resource: new NestResourceCommand("sync", [
                    new NestResourceItem(smbId, HostResourceProtocol.KindFileShare, "SharedDocs", HostResourceProtocol.AccessReadWrite, HostResourceProtocol.ProtocolSmb, 0, "SharedDocs", ["alice", "bob"], "owner", ManagedSmb: true),
                    new NestResourceItem(prnId, HostResourceProtocol.KindPrinter, "OfficeLaser", HostResourceProtocol.AccessPrint, HostResourceProtocol.ProtocolIpp, 52101, "/ipp/print", ["bob"], "owner"),
                    new NestResourceItem(webId, HostResourceProtocol.KindWeb, "RouterUI", HostResourceProtocol.AccessWeb, HostResourceProtocol.ProtocolHttp, 52102, "/", ["alice"], "owner")
                ], SmbCredentials: [
                    new NestSmbCredential("alice", aliceSam, aliceSmbPw),
                    new NestSmbCredential("bob", bobSam, bobSmbPw)
                ])), host.HostKey, "127.0.0.1");
            if (syncStatus != 200 || syncReply.Resource?.Resources.Length != 3 || syncReply.Resource.WireGuardIpv4 != "10.214.0.2" ||
                !(syncReply.Resource.ShareableUsers?.Contains("bob") ?? false))
                throw new InvalidOperationException("Host resource sync did not return expected catalog and shareable users.");
            Console.WriteLine("PASS host-resource-sync publishes Managed SMB Share, Printer, and Local Web with WireGuard IP");

            // Verify per-user brokered SMB credentials via resource-smb-connect (strict isolation + backup redaction)
            var (aSmbStatus, aSmbReply) = nest.Execute(new NestCommand("resource-smb-connect",
                Resource: new NestResourceCommand("smb-connect", ResourceId: smbId, TargetHostId: host.Id)), alice.Token, "127.0.0.1");
            var (bSmbStatus, bSmbReply) = nest.Execute(new NestCommand("resource-smb-connect",
                Resource: new NestResourceCommand("smb-connect", ResourceId: smbId, TargetHostId: host.Id)), bob.Token, "127.0.0.1");
            var (cSmbStatus, _) = nest.Execute(new NestCommand("resource-smb-connect",
                Resource: new NestResourceCommand("smb-connect", ResourceId: smbId, TargetHostId: host.Id)), charlie.Token, "127.0.0.1");
            if (aSmbStatus != 200 || aSmbReply.Resource?.SmbConnect is not { WindowsUsername: var aWin, Password: var aPw, AccessUrl: @"\\10.214.0.2\SharedDocs" } ||
                aWin != aliceSam || aPw != aliceSmbPw)
                throw new InvalidOperationException("Alice did not receive her exact brokered SMB bridge credential.");
            if (bSmbStatus != 200 || bSmbReply.Resource?.SmbConnect is not { WindowsUsername: var bWin, Password: var bPw } ||
                bWin != bobSam || bPw != bobSmbPw || bWin == aWin || bPw == aPw)
                throw new InvalidOperationException("Bob did not receive his isolated brokered SMB bridge credential.");
            if (cSmbStatus != 403)
                throw new InvalidOperationException($"Unauthorized Charlie was not denied resource-smb-connect (got {cSmbStatus}).");
            string backupJson = nest.Backup().GetRawText();
            if (backupJson.Contains(aliceSmbPw, StringComparison.Ordinal) || backupJson.Contains(bobSmbPw, StringComparison.Ordinal))
                throw new InvalidOperationException("Unencrypted Nest backup leaked SMB bridge passwords.");
            Console.WriteLine("PASS resource-smb-connect enforces per-Nest-user credential isolation and excludes passwords from Backup()");

            // Check resources-shared-to-me isolation per account
            var (aStatus, aReply) = nest.Execute(new NestCommand("resources-shared-to-me"), alice.Token, "127.0.0.1");
            var (bStatus, bReply) = nest.Execute(new NestCommand("resources-shared-to-me"), bob.Token, "127.0.0.1");
            var (cStatus, cReply) = nest.Execute(new NestCommand("resources-shared-to-me"), charlie.Token, "127.0.0.1");
            if (aStatus != 200 || aReply.Resource?.Resources.Length != 2 ||
                !aReply.Resource.Resources.Any(r => r.Id == smbId && r.AccessUrl == @"\\10.214.0.2\SharedDocs" && r.Online) ||
                !aReply.Resource.Resources.Any(r => r.Id == webId && r.AccessUrl == "http://10.214.0.2:52102/"))
                throw new InvalidOperationException("Alice did not receive exact shared resources & WireGuard URLs.");
            if (bStatus != 200 || bReply.Resource?.Resources.Length != 2 ||
                !bReply.Resource.Resources.Any(r => r.Id == prnId && r.AccessUrl == "http://10.214.0.2:52101/ipp/print"))
                throw new InvalidOperationException("Bob did not receive exact shared resources & IPP WireGuard URL.");
            if (cStatus != 200 || cReply.Resource?.Resources.Length != 0)
                throw new InvalidOperationException("Charlie received resources not shared with him.");
            Console.WriteLine("PASS resources-shared-to-me enforces strict per-account isolation and WireGuard URLs");

            // Verify WireGuard Peer Auto-Authorization for bob (who only has resource access, no desktop grant!)
            var (bwgRegStatus, bwgAfter) = nest.Execute(new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("register", bobWgPub, DeviceId: "laptop")), bob.Token, "127.0.0.1");
            var (_, hwgAfter) = nest.Execute(new NestCommand("host-wg-register", HostId: host.Id,
                WireGuard: new NestWireGuardCommand("register", hostWgPub, "192.168.1.50", 443)), host.HostKey, "127.0.0.1");
            if (bwgRegStatus != 200 || bwgAfter.WireGuard?.Peers is not [{ AllowedIpv4: "10.214.0.2" }] ||
                hwgAfter.WireGuard?.Peers is not [{ Id: "user:bob:laptop" }])
                throw new InvalidOperationException("Sharing a resource did not auto-authorize WireGuard peer transport.");
            Console.WriteLine("PASS WireGuard peer auto-authorization activates when resource is shared");

            // Verify persistence across Nest restart (including DPAPI-encrypted SMB credentials)
            using (var reloaded = new NestAccounts(storePath, findHost: id => hosts.FirstOrDefault(h => h.Id == id), inventory: () => hosts, online: id => id == host.Id))
            {
                var (_, bReloaded) = reloaded.Execute(new NestCommand("resources-shared-to-me"), bob.Token, "127.0.0.1");
                if (bReloaded.Resource?.Resources.Length != 2)
                    throw new InvalidOperationException("Shared resources did not persist across Nest restart.");
                var (bSmbReloadStatus, bSmbReloadReply) = reloaded.Execute(new NestCommand("resource-smb-connect",
                    Resource: new NestResourceCommand("smb-connect", ResourceId: smbId, TargetHostId: host.Id)), bob.Token, "127.0.0.1");
                if (bSmbReloadStatus != 200 || bSmbReloadReply.Resource?.SmbConnect?.Password != bobSmbPw)
                    throw new InvalidOperationException("SMB bridge credentials did not persist across Nest restart.");
            }
            Console.WriteLine("PASS shared resources and encrypted SMB credentials persist across Nest restart");

            // Unshare from bob and verify WireGuard peer auto-authorization & SMB connect are revoked!
            var (unshareStatus, _) = nest.Execute(new NestCommand("host-resource-sync", HostId: host.Id,
                Resource: new NestResourceCommand("sync", [
                    new NestResourceItem(webId, HostResourceProtocol.KindWeb, "RouterUI", HostResourceProtocol.AccessWeb, HostResourceProtocol.ProtocolHttp, 52102, "/", ["alice"], "owner")
                ])), host.HostKey, "127.0.0.1");
            if (unshareStatus != 200) throw new InvalidOperationException("Unshare sync failed.");
            var (bSmbRevokedStatus, _) = nest.Execute(new NestCommand("resource-smb-connect",
                Resource: new NestResourceCommand("smb-connect", ResourceId: smbId, TargetHostId: host.Id)), bob.Token, "127.0.0.1");
            if (bSmbRevokedStatus != 404)
                throw new InvalidOperationException($"Removed SMB share was not denied after unshare (got {bSmbRevokedStatus}).");
            var (_, bwgRevoked) = nest.Execute(new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("peers", DeviceId: "laptop")), bob.Token, "127.0.0.1");
            if (bwgRevoked.WireGuard?.Peers?.Length != 0)
                throw new InvalidOperationException("Bob's WireGuard peer access was not revoked after unsharing.");
            Console.WriteLine("PASS unsharing revokes WireGuard peer auto-authorization and SMB brokering");

            // Dual-authenticated Host-to-Host peering: alice (who has RouterUI on OfficePC) binds on MiniLab!
            string secondHostWgPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
            var (h2RegStatus, h2RegReply) = nest.Execute(new NestCommand("host-wg-register", HostId: secondHost.Id,
                WireGuard: new NestWireGuardCommand("register", secondHostWgPub, "192.168.1.60", 443)), secondHost.HostKey, "127.0.0.1");
            if (h2RegStatus != 200 || string.IsNullOrWhiteSpace(h2RegReply.WireGuard?.AssignedIpv4) || (h2RegReply.WireGuard?.Peers?.Length ?? 0) != 0)
                throw new InvalidOperationException("Second host WG registration failed or leaked unexpected peers before user bind.");

            // Bad host key or bad user token must fail on host-wg-user-bind
            var (badBindHost, _) = nest.Execute(new NestCommand("host-wg-user-bind", HostId: secondHost.Id,
                WireGuard: new NestWireGuardCommand("bind-user", UserToken: alice.Token)), "wrong-host-key", "127.0.0.1");
            var (badBindUser, _) = nest.Execute(new NestCommand("host-wg-user-bind", HostId: secondHost.Id,
                WireGuard: new NestWireGuardCommand("bind-user", UserToken: "bad-user-token")), secondHost.HostKey, "127.0.0.1");
            if (badBindHost != 403 || badBindUser != 401)
                throw new InvalidOperationException("host-wg-user-bind did not enforce dual HostKey + UserToken authentication.");

            var (bindStatus, bindReply) = nest.Execute(new NestCommand("host-wg-user-bind", HostId: secondHost.Id,
                WireGuard: new NestWireGuardCommand("bind-user", UserToken: alice.Token)), secondHost.HostKey, "127.0.0.1");
            if (bindStatus != 200 || bindReply.WireGuard?.Peers is not [{ Id: var peerHostId, AllowedIpv4: "10.214.0.2", EndpointHost: "192.168.1.50", EndpointPort: 443 }] ||
                peerHostId != "host:" + host.Id)
                throw new InvalidOperationException("MiniLab did not receive OfficePC WireGuard peer after alice bound on MiniLab.");

            var (_, h1PeersAfterBind) = nest.Execute(new NestCommand("host-wg-register", HostId: host.Id,
                WireGuard: new NestWireGuardCommand("register", hostWgPub, "192.168.1.50", 443)), host.HostKey, "127.0.0.1");
            if (h1PeersAfterBind.WireGuard?.Peers is not [{ Id: var hostUserPeerId, EndpointHost: "192.168.1.60", EndpointPort: 443 }] ||
                hostUserPeerId != $"hostuser:{secondHost.Id}:alice")
                throw new InvalidOperationException("OfficePC did not receive MiniLab hostuser peer scoped exclusively to alice.");

            // Unbind revokes host-to-host peering immediately
            var (unbindStatus, unbindReply) = nest.Execute(new NestCommand("host-wg-user-unbind", HostId: secondHost.Id,
                WireGuard: new NestWireGuardCommand("unbind-user", UserToken: alice.Token)), secondHost.HostKey, "127.0.0.1");
            if (unbindStatus != 200 || (unbindReply.WireGuard?.Peers?.Length ?? 0) != 0)
                throw new InvalidOperationException("Unbinding alice did not revoke host-to-host WireGuard peering.");
            Console.WriteLine("PASS dual-authenticated host-to-host WireGuard user peering + immediate unbind revocation");

            Console.WriteLine("Nest resources self-test passed.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static NestLogin Register(NestAccounts nest, string username)
    {
        var (status, reply) = nest.Execute(new NestCommand("register", username, "StrongPassword1234!"), null, "127.0.0.1");
        if (status != 200 || reply.Login is null) throw new InvalidOperationException($"Register failed for {username}.");
        return reply.Login;
    }
}
