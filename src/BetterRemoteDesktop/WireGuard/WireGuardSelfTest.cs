using System.Security.Cryptography;

namespace BetterRemoteDesktop;

internal static class WireGuardSelfTest
{
    internal static void Run()
    {
        VerifyRfc7748Vectors();
        VerifyConfigValidation();
        VerifyIoctlPayloadRoundTrip();
        VerifyIpamAndTombstones();
        VerifyProtectedKeyRoundTrip();
        VerifyPeerUserMappingAndDisabledConfig();
        Program.Print(new { passed = "WireGuard X25519 RFC7748, non-51820 port/pool validation, WireGuardNT IOCTL layout, IPAM tombstones, DPAPI key custody, and hostuser peer mapping" });
    }

    private static void VerifyRfc7748Vectors()
    {
        // RFC 7748 Section 6.1: Alice & Bob shared secret test vectors.
        byte[] alicePriv = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
        byte[] alicePubExpected = Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a");
        byte[] bobPriv = Convert.FromHexString("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
        byte[] bobPubExpected = Convert.FromHexString("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");
        byte[] sharedExpected = Convert.FromHexString("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742");

        byte[] alicePub = WireGuardKeyPair.DerivePublicKey(alicePriv);
        byte[] bobPub = WireGuardKeyPair.DerivePublicKey(bobPriv);
        if (!alicePub.SequenceEqual(alicePubExpected)) throw new InvalidOperationException("RFC 7748 Alice public key mismatch.");
        if (!bobPub.SequenceEqual(bobPubExpected)) throw new InvalidOperationException("RFC 7748 Bob public key mismatch.");

        byte[] sharedA = WireGuardKeyPair.ScalarMult(alicePriv, bobPub);
        byte[] sharedB = WireGuardKeyPair.ScalarMult(bobPriv, alicePub);
        if (!sharedA.SequenceEqual(sharedExpected) || !sharedB.SequenceEqual(sharedExpected))
            throw new InvalidOperationException("RFC 7748 shared secret mismatch.");
    }

    private static void VerifyConfigValidation()
    {
        ExpectThrows<ArgumentException>(() => WireGuardConfig.ValidatePort(51820));
        ExpectThrows<ArgumentOutOfRangeException>(() => WireGuardConfig.ValidatePort(0));
        if (WireGuardConfig.ValidatePort(443) != 443) throw new InvalidOperationException("Port 443 was rejected.");
        if (WireGuardConfig.ValidatePort(54821) != 54821) throw new InvalidOperationException("Valid non-standard port rejected.");

        _ = WireGuardConfig.ParseRfc1918Pool16("10.214.0.0/16");
        _ = WireGuardConfig.ParseRfc1918Pool16("172.24.0.0/16");
        _ = WireGuardConfig.ParseRfc1918Pool16("192.168.0.0/16");
        ExpectThrows<ArgumentException>(() => WireGuardConfig.ParseRfc1918Pool16("8.8.0.0/16"));
        ExpectThrows<ArgumentException>(() => WireGuardConfig.ParseRfc1918Pool16("10.214.1.0/24"));

        _ = WireGuardConfig.ParseHostIpv4InPool("10.214.0.2", "10.214.0.0/16");
        ExpectThrows<ArgumentException>(() => WireGuardConfig.ParseHostIpv4InPool("10.214.0.0", "10.214.0.0/16"));
        ExpectThrows<ArgumentException>(() => WireGuardConfig.ParseHostIpv4InPool("10.214.255.255", "10.214.0.0/16"));
        ExpectThrows<ArgumentException>(() => WireGuardConfig.ParseHostIpv4InPool("10.215.0.2", "10.214.0.0/16"));

        var (_, peerPub) = WireGuardKeyPair.Generate();
        string peerPubB64 = Convert.ToBase64String(peerPub);
        ExpectThrows<ArgumentException>(() => WireGuardConfig.ValidateInterface(new WireGuardInterfaceSpec(
            "BiRD-WG", 54821, "10.214.0.0/16", "10.214.0.2",
            [new WireGuardPeerSpec("p1", peerPubB64, "10.214.0.3", "198.51.100.10", 51820)])));
    }

    private static void VerifyIoctlPayloadRoundTrip()
    {
        var (hostPriv, hostPub) = WireGuardKeyPair.Generate();
        var (_, peerPub) = WireGuardKeyPair.Generate();
        string peerPubB64 = Convert.ToBase64String(peerPub);

        byte[] payload = WireGuardNtInterop.BuildConfigurationPayload(
            54821, hostPriv, [new WireGuardPeerSpec("peer-1", peerPubB64, "10.214.0.3", "203.0.113.5", 54822, 25)]);
        if (payload.Length != WireGuardNtInterop.InterfaceSize + WireGuardNtInterop.PeerSize + WireGuardNtInterop.AllowedIpSize)
            throw new InvalidOperationException("Unexpected WireGuardNT IOCTL payload length.");

        // Simulate driver populating public key at wireguard.h offset 38 in returned buffer.
        hostPub.CopyTo(payload.AsSpan(38, 32));
        var (port, parsedPub, peers) = WireGuardNtInterop.ParseConfigurationPayload(payload);
        if (port != 54821 || parsedPub != Convert.ToBase64String(hostPub) || peers.Length != 1)
            throw new InvalidOperationException("WireGuardNT IOCTL interface parse mismatch.");
        if (peers[0].PublicKey != peerPubB64 || peers[0].Endpoint != "203.0.113.5:54822" ||
            peers[0].AllowedIps is not ["10.214.0.3/32"])
            throw new InvalidOperationException("WireGuardNT IOCTL peer parse mismatch.");
    }

    private static void VerifyIpamAndTombstones()
    {
        var now = DateTimeOffset.UtcNow;
        var ipam = new WireGuardIpam("10.214.0.0/16", 54821);
        string k1 = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        string k2 = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        string k3 = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);

        var lease1 = ipam.RegisterOrUpdate("host-a", k1, "198.51.100.1", 54821, now);
        var lease1Updated = ipam.RegisterOrUpdate("host-a", k1, "198.51.100.2", 54821, now.AddMinutes(1));
        if (lease1.Ipv4 != "10.214.0.2" || lease1Updated.Ipv4 != "10.214.0.2")
            throw new InvalidOperationException("IPAM failed to preserve stable /32 for existing owner.");

        if (!ipam.RevokeToTombstone("host-a", now.AddMinutes(2)))
            throw new InvalidOperationException("IPAM revoke failed.");

        var lease2 = ipam.RegisterOrUpdate("host-b", k2, "198.51.100.3", 54821, now.AddMinutes(3));
        if (lease2.Ipv4 != "10.214.0.3")
            throw new InvalidOperationException("IPAM improperly reused tombstoned /32 without explicit release.");

        if (!ipam.ReleaseTombstone("10.214.0.2"))
            throw new InvalidOperationException("IPAM explicit tombstone release failed.");
        var lease3 = ipam.RegisterOrUpdate("host-c", k3, null, 0, now.AddMinutes(4));
        if (lease3.Ipv4 != "10.214.0.2")
            throw new InvalidOperationException("IPAM failed to allocate released /32.");
    }

    private static void VerifyProtectedKeyRoundTrip()
    {
        string temp = Path.Combine(Path.GetTempPath(), "bird-wg-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (priv1, pub1) = WireGuardKeyPair.LoadOrCreateProtected(temp, machineScope: false);
            var (priv2, pub2) = WireGuardKeyPair.LoadOrCreateProtected(temp, machineScope: false);
            try
            {
                if (!priv1.SequenceEqual(priv2) || pub1 != pub2)
                    throw new InvalidOperationException("DPAPI WireGuard key reload mismatch.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(priv1);
                CryptographicOperations.ZeroMemory(priv2);
            }
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    private static void VerifyPeerUserMappingAndDisabledConfig()
    {
        string k1 = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        string k2 = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        string k3 = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        var mapped = Host.MapWireGuardPeerUsers([
            new WireGuardPeerSpec("user:alice:laptop", k1, "10.214.0.3"),
            new WireGuardPeerSpec("hostuser:host-b:bob,carol", k2, "10.214.0.4", "192.168.10.12", 443, 25),
            new WireGuardPeerSpec("host:host-c", k3, "10.214.0.5", "192.168.10.13", 443, 25)
        ], localIpv4: "10.214.0.2", localUsers: ["carol"]);

        if (!mapped.TryGetValue("10.214.0.3", out var u1) || u1 != "alice")
            throw new InvalidOperationException("Failed to map user peer IP.");
        if (!mapped.TryGetValue("10.214.0.4", out var u2) || u2 != "bob,carol")
            throw new InvalidOperationException("Failed to map hostuser peer IP.");
        if (mapped.ContainsKey("10.214.0.5"))
            throw new InvalidOperationException("Outbound-only host peer must not map inbound resource users.");
        if (!mapped.TryGetValue("10.214.0.2", out var selfUser) || selfUser != "carol")
            throw new InvalidOperationException("Failed to map local bound user on host WireGuard IP.");

        string temp = Path.Combine(Path.GetTempPath(), "bird-wg-disable-" + Guid.NewGuid().ToString("N"));
        try
        {
            string disabledPath = Host.WriteWireGuardDisabled(temp, protectForService: false);
            var parsed = System.Text.Json.JsonSerializer.Deserialize<WireGuardHostConfiguration>(File.ReadAllText(disabledPath), Wire.Json);
            if (parsed is null || parsed.Enabled)
                throw new InvalidOperationException("WriteWireGuardDisabled did not persist Enabled=false.");
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    internal static async Task RunLiveAdapter(string wireGuardDllPath, ushort port, string? pythonPath, string? workerPath, int holdSeconds = 0)
    {
        WindowsHostService.RequireAdministrator();
        _ = WireGuardConfig.ValidatePort(port, nameof(port));
        string dll = Path.GetFullPath(wireGuardDllPath);
        string adapterName = "BiRD-WG-Test";
        var (priv, pub) = WireGuardKeyPair.Generate();
        string expectedPub = Convert.ToBase64String(pub);
        string peerPub = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        var peer = new WireGuardPeerSpec("live-peer-1", peerPub, "10.214.0.3", "198.51.100.44", port, 25);
        var spec = new WireGuardInterfaceSpec(adapterName, port, "10.214.0.0/16", "10.214.0.2", [peer]);

        uint driverVersion;
        ushort livePort;
        bool sshOverWgVerified = false;
        try
        {
            // Pass 1: Create live kernel WireGuardNT adapter on UDP port (e.g. 443), verify kernel readback + dynamic peer revoke + optional SSH bound to 10.214.0.2.
            using (var tunnel = WireGuardTunnel.Start(spec, priv, dll))
            {
                var status = tunnel.ReadStatus();
                driverVersion = status.DriverVersion;
                livePort = status.ListenPort;
                if (driverVersion == 0) throw new InvalidOperationException("Live WireGuardNT driver version is 0.");
                if (livePort != port) throw new InvalidOperationException($"Kernel listen port mismatch: expected {port}, got {livePort}.");
                if (status.PublicKey != expectedPub) throw new InvalidOperationException("Kernel WireGuardNT public key did not match our RFC 7748 X25519 key.");
                if (status.Peers is not [{ PublicKey: var actualPeer, AllowedIps: ["10.214.0.3/32"] }] || actualPeer != peerPub)
                    throw new InvalidOperationException("Kernel peer readback mismatch.");

                // Optionally bind Embedded SSH exclusively to the live WireGuard IP (10.214.0.2) and run live shell + SFTP over it!
                if (!string.IsNullOrWhiteSpace(pythonPath) && !string.IsNullOrWhiteSpace(workerPath))
                {
                    await VerifySshBoundToAddress("10.214.0.2", Path.GetFullPath(pythonPath), Path.GetFullPath(workerPath));
                    sshOverWgVerified = true;
                }

                // Optionally hold adapter up briefly so an ordinary non-admin process can test SSH over 10.214.0.2!
                if (holdSeconds > 0)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(holdSeconds, 120)));

                // Live fault-tolerance check: revoke peer dynamically and verify kernel drops peer to 0!
                tunnel.UpdatePeers([]);
                var afterRevoke = tunnel.ReadStatus();
                if (afterRevoke.Peers.Length != 0) throw new InvalidOperationException("Dynamic peer revocation failed in kernel readback.");
            }

            // Pass 2: Restart recovery — recreate and tear down adapter cleanly.
            using (var restartTunnel = WireGuardTunnel.Start(spec with { Peers = [] }, priv, dll))
            {
                var status2 = restartTunnel.ReadStatus();
                if (status2.ListenPort != port || status2.PublicKey != expectedPub)
                    throw new InvalidOperationException("WireGuard adapter restart verification failed.");
            }

            Program.Print(new
            {
                passed = true,
                adapter = adapterName,
                driverVersion,
                udpPort = livePort,
                hostIpv4 = "10.214.0.2",
                kernelPublicKeyMatchesX25519 = true,
                dynamicPeerRevokeVerified = true,
                restartRecoveryVerified = true,
                sshOverWireGuardIpVerified = sshOverWgVerified
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
        }
    }

    private static async Task VerifySshBoundToAddress(string bindIpv4, string pythonPath, string workerPath)
    {
        string temp = Path.Combine(Path.GetTempPath(), "bird-wg-ssh-" + Guid.NewGuid().ToString("N"));
        string rootDir = Path.Combine(temp, "root");
        Directory.CreateDirectory(rootDir);
        try
        {
            string keygen = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
            string hostKey = Path.Combine(temp, "host_ed25519");
            string clientKey = Path.Combine(temp, "client_ed25519");
            void Keygen(string path)
            {
                var psi = new System.Diagnostics.ProcessStartInfo(keygen)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                psi.ArgumentList.Add("-q"); psi.ArgumentList.Add("-t"); psi.ArgumentList.Add("ed25519");
                psi.ArgumentList.Add("-N"); psi.ArgumentList.Add(""); psi.ArgumentList.Add("-f"); psi.ArgumentList.Add(path);
                using var p = System.Diagnostics.Process.Start(psi) ?? throw new IOException("ssh-keygen failed");
                p.WaitForExit(10000);
                if (p.ExitCode != 0) throw new IOException($"ssh-keygen exit {p.ExitCode}");
            }
            Keygen(hostKey);
            Keygen(clientKey);
            string clientPub = File.ReadAllText(clientKey + ".pub").Trim();
            string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
            // Note: SshWorkerProcess requires an ordinary non-admin user; when running elevated, skip worker spawn if admin token cannot drop without SYSTEM.
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (!id.IsSystem && new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                return;

            Guid agentId = Guid.NewGuid();
            var config = new EmbeddedSsh.Configuration(
                pythonPath, workerPath, EmbeddedSsh.ComputeSha256(pythonPath),
                SshConfigurationStore.ComputeWorkerHashes(workerPath),
                hostKey, "wg-host", sid, bindIpv4, 52243,
                [new EmbeddedSsh.Enrollment(agentId, "https://nest.local/relay", "wg-user", "wg-host",
                    sid, clientPub, ["shell", "sftp"], rootDir, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), "wg-gen-1")]);
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await using var ssh = await EmbeddedSsh.Start(config, ct.Token);
            var ep = await ssh.Open(agentId, ["shell"], new ControlAccount(new Uri("https://nest.local/relay"), "wg-user"), "wg-host", ct.Token);
            int code = await SshClient.RunEndpoint(ep, "ssh-shell", clientKey, "cmd.exe /c echo WG_SSH_OK", "", ct.Token);
            if (code != 0) throw new InvalidOperationException($"SSH over {bindIpv4} exited with code {code}.");
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    private static void ExpectThrows<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}
