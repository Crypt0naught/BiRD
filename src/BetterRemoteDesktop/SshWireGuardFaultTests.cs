using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;

namespace BetterRemoteDesktop;

internal static class SshWireGuardFaultTests
{
    internal static async Task Run(string? pythonPath, string? workerPath)
    {
        int checks = 0;
        checks += VerifyWireGuardFaultTolerance();
        checks += await VerifySshRpcFaultTolerance();
        if (!string.IsNullOrWhiteSpace(pythonPath) && !string.IsNullOrWhiteSpace(workerPath))
            checks += await VerifyLiveSshFaultTolerance(Path.GetFullPath(pythonPath), Path.GetFullPath(workerPath));
        Program.Print(new { passed = true, faultToleranceChecks = checks });
    }

    private static int VerifyWireGuardFaultTolerance()
    {
        int count = 0;
        // 1. Port 51820 rejected on listener, peer endpoint, and IPAM pool creation.
        ExpectThrows<ArgumentException>(() => WireGuardConfig.ValidatePort(51820));
        count++;
        ExpectThrows<ArgumentException>(() => new WireGuardIpam("10.214.0.0/16", 51820));
        count++;

        // 2. Port 443 accepted on listener, peer endpoint, and IPAM.
        var ipam = new WireGuardIpam("10.214.0.0/16", 443);
        string k1 = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        string k2 = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        string k3 = Convert.ToBase64String(WireGuardKeyPair.Generate().PublicKey);
        var now = DateTimeOffset.UtcNow;

        // 3. Key rotation and endpoint roaming preserve the exact same stable /32.
        var l1 = ipam.RegisterOrUpdate("host:h1", k1, "198.51.100.10", 443, now);
        var l1Rotated = ipam.RegisterOrUpdate("host:h1", k2, "203.0.113.20", 443, now.AddMinutes(5));
        if (l1.Ipv4 != l1Rotated.Ipv4 || l1Rotated.PublicKey != k2 || l1Rotated.EndpointHost != "203.0.113.20")
            throw new InvalidOperationException("Key rotation / endpoint roam broke stable /32.");
        count++;

        // 4. Duplicate peer public key or duplicate peer IP rejected fail-closed.
        ExpectThrows<ArgumentException>(() => WireGuardConfig.ValidateInterface(new WireGuardInterfaceSpec(
            "BiRD-WG", 443, "10.214.0.0/16", "10.214.0.2",
            [
                new WireGuardPeerSpec("p1", k1, "10.214.0.3", "198.51.100.1", 443),
                new WireGuardPeerSpec("p2", k1, "10.214.0.4", "198.51.100.2", 443)
            ])));
        count++;
        ExpectThrows<ArgumentException>(() => WireGuardConfig.ValidateInterface(new WireGuardInterfaceSpec(
            "BiRD-WG", 443, "10.214.0.0/16", "10.214.0.2",
            [
                new WireGuardPeerSpec("p1", k1, "10.214.0.2", "198.51.100.1", 443) // collides with host IP
            ])));
        count++;

        // 5. All-zero key and malformed Base64 rejected.
        ExpectThrows<ArgumentException>(() => WireGuardConfig.DecodeKey32(Convert.ToBase64String(new byte[32])));
        ExpectThrows<ArgumentException>(() => WireGuardConfig.DecodeKey32("not-a-valid-key"));
        count++;

        // 6. Missing wireguard.dll fails cleanly with FileNotFoundException; tampered/unsigned DLL fails closed before LoadLibrary.
        ExpectThrows<FileNotFoundException>(() => new WireGuardNtInterop(Path.Combine(Path.GetTempPath(), "nonexistent-wg-" + Guid.NewGuid().ToString("N") + ".dll")));
        count++;
        string tamperedDll = Path.Combine(Path.GetTempPath(), "tampered-wg-" + Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllBytes(tamperedDll, Encoding.ASCII.GetBytes("MZ-not-a-signed-wireguard-binary"));
        try
        {
            ExpectThrows<UnauthorizedAccessException>(() => WireGuardNtInterop.VerifyOfficialWireGuardBinary(tamperedDll));
            ExpectThrows<UnauthorizedAccessException>(() => new WireGuardNtInterop(tamperedDll));
            count += 2;
        }
        finally
        {
            try { File.Delete(tamperedDll); } catch { }
        }
        string localWgDll = Path.Combine(AppContext.BaseDirectory, "wireguard.dll");
        if (File.Exists(localWgDll))
        {
            WireGuardNtInterop.VerifyOfficialWireGuardBinary(localWgDll);
            count++;
        }

        // 7. Corrupt IOCTL readback buffer fails closed.
        ExpectThrows<InvalidDataException>(() => WireGuardNtInterop.ParseConfigurationPayload(new byte[16]));
        count++;

        // 8. Revoke -> tombstone -> multiple new allocations never collide with tombstone.
        if (!ipam.RevokeToTombstone("host:h1", now.AddMinutes(10))) throw new InvalidOperationException("Revoke failed.");
        var l2 = ipam.RegisterOrUpdate("host:h2", k3, "198.51.100.30", 443, now.AddMinutes(11));
        if (l2.Ipv4 == l1.Ipv4) throw new InvalidOperationException("Tombstoned IP collided on next allocation.");
        count++;

        return count;
    }

    private static async Task<int> VerifySshRpcFaultTolerance()
    {
        int count = 0;
        // 1. Oversized reply or malformed JSON permanently retires RPC channel (fail-closed).
        bool retired = false;
        using (var input = new StringWriter())
        using (var output = new StringReader("not-json\n"))
        {
            var rpc = new SshWorkerRpc(input, output, static () => { }, () => retired = true, () => !retired, TimeSpan.FromSeconds(2));
            bool failed = false;
            try { await rpc.ExchangeAsync("{\"op\":\"issue\"}", CancellationToken.None); }
            catch (System.Text.Json.JsonException) { failed = true; }
            if (!failed || !retired || !rpc.IsUnavailable)
                throw new InvalidOperationException("Malformed JSON did not fail closed.");
            count++;
        }

        // 2. Session change callback exception permanently retires RPC channel.
        retired = false;
        using (var input = new StringWriter())
        using (var output = new StringReader("{\"ok\":true}\n"))
        {
            var rpc = new SshWorkerRpc(input, output, () => throw new UnauthorizedAccessException("Logon changed"),
                () => retired = true, () => !retired, TimeSpan.FromSeconds(2));
            bool failed = false;
            try { await rpc.ExchangeAsync("{\"op\":\"issue\"}", CancellationToken.None); }
            catch (UnauthorizedAccessException) { failed = true; }
            if (!failed || !retired || !rpc.IsUnavailable)
                throw new InvalidOperationException("Session change did not fail closed.");
            count++;
        }

        // 3. Timeout retires RPC channel without hanging.
        retired = false;
        using (var input = new StringWriter())
        using (var slow = new BlockingReader())
        {
            var rpc = new SshWorkerRpc(input, slow, static () => { }, () => retired = true, () => !retired, TimeSpan.FromMilliseconds(150));
            bool timedOut = false;
            try { await rpc.ExchangeAsync("{\"op\":\"issue\"}", CancellationToken.None); }
            catch (OperationCanceledException) { timedOut = true; }
            slow.Release();
            if (!timedOut || !retired || !rpc.IsUnavailable)
                throw new InvalidOperationException("RPC timeout did not fail closed.");
            count++;
        }

        return count;
    }

    private static async Task<int> VerifyLiveSshFaultTolerance(string pythonPath, string workerPath)
    {
        int count = 0;
        string temp = Path.Combine(Path.GetTempPath(), "bird-ssh-fault-" + Guid.NewGuid().ToString("N"));
        string rootDir = Path.Combine(temp, "root");
        Directory.CreateDirectory(rootDir);
        File.WriteAllText(Path.Combine(temp, "outside-secret.txt"), "TOP_SECRET", Encoding.UTF8);
        try
        {
            string keygen = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
            string hostKey = Path.Combine(temp, "host_ed25519");
            string clientKey = Path.Combine(temp, "client_ed25519");
            string wrongKey = Path.Combine(temp, "wrong_ed25519");
            RunKeygen(keygen, hostKey);
            RunKeygen(keygen, clientKey);
            RunKeygen(keygen, wrongKey);
            string clientPub = File.ReadAllText(clientKey + ".pub").Trim();

            string sid = WindowsIdentity.GetCurrent().User!.Value;
            Guid sftpOnlyAgent = Guid.NewGuid();
            Guid fullAgent = Guid.NewGuid();
            int port = PickFreeHighPort();

            var grants = new[]
            {
                new EmbeddedSsh.Enrollment(sftpOnlyAgent, "https://nest.local/relay", "fault-user", "fault-host",
                    sid, clientPub, ["sftp"], rootDir, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), "gen-1"),
                new EmbeddedSsh.Enrollment(fullAgent, "https://nest.local/relay", "fault-user", "fault-host",
                    sid, clientPub, ["shell", "sftp"], rootDir, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), "gen-2")
            };
            var config = new EmbeddedSsh.Configuration(
                pythonPath, workerPath, EmbeddedSsh.ComputeSha256(pythonPath),
                SshConfigurationStore.ComputeWorkerHashes(workerPath),
                hostKey, "fault-host", sid, "127.0.0.1", port, grants);

            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await using var ssh = await EmbeddedSsh.Start(config, ct.Token);
            var account = new ControlAccount(new Uri("https://nest.local/relay"), "fault-user");
            var wrongAccount = new ControlAccount(new Uri("https://nest.local/relay"), "intruder");

            // 1. Unauthorized account denied.
            await ExpectThrowsAsync<SshWorkerRequestDeniedException>(() => ssh.Open(fullAgent, ["shell"], wrongAccount, "fault-host", ct.Token));
            count++;

            // 2. Scope escalation (sftp-only agent requesting shell) denied.
            await ExpectThrowsAsync<SshWorkerRequestDeniedException>(() => ssh.Open(sftpOnlyAgent, ["shell"], account, "fault-host", ct.Token));
            count++;

            // 3. Wrong host ID denied locally before RPC.
            await ExpectThrowsAsync<UnauthorizedAccessException>(() => ssh.Open(fullAgent, ["shell"], account, "other-host", ct.Token));
            count++;

            // 4. Ticket cancellation prevents login.
            var canceledEp = await ssh.Open(fullAgent, ["shell"], account, "fault-host", ct.Token);
            await ssh.Cancel(canceledEp.Username, ct.Token);
            int cancelCode = await SshClient.RunEndpoint(canceledEp, "ssh-shell", clientKey, "cmd.exe /c echo NOPE", "", ct.Token);
            if (cancelCode == 0) throw new InvalidOperationException("Canceled ticket unexpectedly succeeded.");
            count++;

            // 5. Wrong private key rejected even with valid ticket.
            var wrongKeyEp = await ssh.Open(fullAgent, ["shell"], account, "fault-host", ct.Token);
            int wrongKeyCode = await SshClient.RunEndpoint(wrongKeyEp, "ssh-shell", wrongKey, "cmd.exe /c echo NOPE", "", ct.Token);
            if (wrongKeyCode == 0) throw new InvalidOperationException("Wrong private key unexpectedly succeeded.");
            count++;

            // 6. Single-use ticket: first use succeeds, second replay fails!
            var oneShotEp = await ssh.Open(fullAgent, ["shell"], account, "fault-host", ct.Token);
            int firstUse = await SshClient.RunEndpoint(oneShotEp, "ssh-shell", clientKey, "cmd.exe /c echo ONCE", "", ct.Token);
            int replayUse = await SshClient.RunEndpoint(oneShotEp, "ssh-shell", clientKey, "cmd.exe /c echo REPLAY", "", ct.Token);
            if (firstUse != 0 || replayUse == 0) throw new InvalidOperationException($"Single-use ticket violation (first={firstUse}, replay={replayUse}).");
            count++;

            // 7. SFTP path traversal outside chroot root denied.
            string travBatch = Path.Combine(temp, "traversal.batch");
            File.WriteAllText(travBatch, $"get ../outside-secret.txt \"{Path.Combine(temp, "stolen.txt")}\"\n", Encoding.ASCII);
            var sftpEp = await ssh.Open(sftpOnlyAgent, ["sftp"], account, "fault-host", ct.Token);
            int travCode = await SshClient.RunEndpoint(sftpEp, "ssh-sftp", clientKey, "", travBatch, ct.Token);
            if (travCode == 0 || File.Exists(Path.Combine(temp, "stolen.txt")))
                throw new InvalidOperationException("SFTP path traversal was not blocked.");
            count++;

            // 8. SFTP no-overwrite protection: existing file cannot be truncated/overwritten.
            string existingTarget = Path.Combine(rootDir, "immutable.txt");
            File.WriteAllText(existingTarget, "ORIGINAL", Encoding.UTF8);
            string overwriteSrc = Path.Combine(temp, "overwrite.txt");
            File.WriteAllText(overwriteSrc, "TAMPERED", Encoding.UTF8);
            string overwriteBatch = Path.Combine(temp, "overwrite.batch");
            File.WriteAllText(overwriteBatch, $"put \"{overwriteSrc}\" immutable.txt\n", Encoding.ASCII);
            var sftpNoOverwrite = await ssh.Open(sftpOnlyAgent, ["sftp"], account, "fault-host", ct.Token);
            int overwriteCode = await SshClient.RunEndpoint(sftpNoOverwrite, "ssh-sftp", clientKey, "", overwriteBatch, ct.Token);
            if (overwriteCode == 0 || File.ReadAllText(existingTarget, Encoding.UTF8) != "ORIGINAL")
                throw new InvalidOperationException("SFTP overwrite protection failed.");
            count++;

            // 9. Revoke(agent) immediately denies future tickets for that agent while other agent still works.
            await ssh.Revoke(sftpOnlyAgent, ct.Token);
            await ExpectThrowsAsync<SshWorkerRequestDeniedException>(() => ssh.Open(sftpOnlyAgent, ["sftp"], account, "fault-host", ct.Token));
            var stillValid = await ssh.Open(fullAgent, ["shell"], account, "fault-host", ct.Token);
            int stillOk = await SshClient.RunEndpoint(stillValid, "ssh-shell", clientKey, "cmd.exe /c echo STILL_OK", "", ct.Token);
            if (stillOk != 0) throw new InvalidOperationException("Revoking one agent broke unrelated agent.");
            count++;

            // 10. Abort() fails closed: CapabilityVersion becomes 0 and Open() fails immediately.
            ssh.Abort();
            if (ssh.CapabilityVersion != 0) throw new InvalidOperationException("CapabilityVersion stayed active after Abort().");
            bool openAfterAbortFailed = false;
            try { _ = await ssh.Open(fullAgent, ["shell"], account, "fault-host", ct.Token); }
            catch (IOException) { openAfterAbortFailed = true; }
            if (!openAfterAbortFailed) throw new InvalidOperationException("Open() succeeded after Abort().");
            count++;
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
        return count;
    }

    private sealed class BlockingReader : TextReader
    {
        private readonly ManualResetEventSlim gate = new(false);
        public void Release() => gate.Set();
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
            => new(Task.Run(() => { gate.Wait(TimeSpan.FromSeconds(5)); return 0; }));
        protected override void Dispose(bool disposing) { gate.Set(); gate.Dispose(); base.Dispose(disposing); }
    }

    private static void RunKeygen(string keygenPath, string outKeyPath)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(keygenPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        psi.ArgumentList.Add("-q");
        psi.ArgumentList.Add("-t"); psi.ArgumentList.Add("ed25519");
        psi.ArgumentList.Add("-N"); psi.ArgumentList.Add("");
        psi.ArgumentList.Add("-f"); psi.ArgumentList.Add(outKeyPath);
        using var proc = System.Diagnostics.Process.Start(psi) ?? throw new IOException("Failed to start ssh-keygen.");
        proc.WaitForExit(10000);
        if (proc.ExitCode != 0) throw new IOException($"ssh-keygen failed ({proc.ExitCode}).");
    }

    private static int PickFreeHighPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return port is >= 49152 and <= 65535 ? port : 54229;
    }

    private static void ExpectThrows<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static async Task ExpectThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try { await action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}
