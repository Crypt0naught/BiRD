using System.Security.Principal;
using System.Text;

namespace BetterRemoteDesktop;

internal static class SshSelfTest
{
    internal static async Task Run(string? pythonPath, string? workerPath, string bindAddress = "127.0.0.1")
    {
        VerifyConfigStoreAndValidation();
        await VerifyWorkerRpcBehavior();
        if (!string.IsNullOrWhiteSpace(pythonPath) && !string.IsNullOrWhiteSpace(workerPath))
            await VerifyLiveLoopbackWorker(Path.GetFullPath(pythonPath), Path.GetFullPath(workerPath), bindAddress);
        Program.Print(new
        {
            passed = string.IsNullOrWhiteSpace(pythonPath)
                ? "Embedded SSH configuration validation, store roundtrip, and SshWorkerRpc protocol checks"
                : $"Embedded SSH configuration, store, RPC, and live AsyncSSH worker + OpenSSH shell/SFTP roundtrip on {bindAddress}"
        });
    }

    private static void VerifyConfigStoreAndValidation()
    {
        string temp = Path.Combine(Path.GetTempPath(), "bird-ssh-selftest-" + Guid.NewGuid().ToString("N"));
        string workerDir = Path.Combine(temp, "worker");
        string rootDir = Path.Combine(temp, "root");
        Directory.CreateDirectory(workerDir);
        Directory.CreateDirectory(rootDir);
        try
        {
            string fakePython = Path.Combine(temp, "python.exe");
            string fakeKey = Path.Combine(temp, "host_ed25519");
            File.WriteAllText(fakePython, "python");
            File.WriteAllText(fakeKey, "key");
            foreach (string f in EmbeddedSsh.RequiredWorkerFiles)
                File.WriteAllText(Path.Combine(workerDir, f), f);

            string workerScript = Path.Combine(workerDir, "worker.py");
            string sid = WindowsIdentity.GetCurrent().User!.Value;
            var grant = new EmbeddedSsh.Enrollment(
                Guid.NewGuid(), "https://nest.example.invalid/relay", "agent-fixture", "host-1",
                sid, "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIMockKeyForUnitValidationOnly000000000000000",
                ["shell", "sftp"], rootDir, DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds(), "gen-1");
            var config = new EmbeddedSsh.Configuration(
                fakePython, workerScript, EmbeddedSsh.ComputeSha256(fakePython),
                SshConfigurationStore.ComputeWorkerHashes(workerScript),
                fakeKey, "host-1", sid, "127.0.0.1", 52222, [grant]);

            SshConfigurationStore.WriteConfiguration(temp, config, protectForService: false);
            var loaded = SshConfigurationStore.ReadOptional(temp, [], serviceMode: false)
                ?? throw new InvalidOperationException("Failed to reload embedded-ssh.json.");
            if (loaded.Port != 52222 || loaded.Grants.Length != 1 || loaded.Grants[0].Agent != grant.Agent)
                throw new InvalidOperationException("Reloaded embedded-ssh.json mismatch.");

            // Reject incomplete config and bad operation names.
            var badGrant = grant with { Operations = ["invalid"] };
            bool rejected = false;
            try { EmbeddedSsh.ValidateConfiguration(config with { Grants = [badGrant] }); }
            catch (InvalidDataException) { rejected = true; }
            if (!rejected) throw new InvalidOperationException("Invalid SSH operation was not rejected.");
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    private static async Task VerifyWorkerRpcBehavior()
    {
        bool retired = false;
        using var input = new StringWriter();
        using var output = new StringReader("{\"ok\":true,\"ticket\":\"abc\"}\n{\"ok\":false,\"error\":\"denied\"}\n");
        var rpc = new SshWorkerRpc(input, output, static () => { }, () => retired = true, () => !retired, TimeSpan.FromSeconds(2));

        var ok = await rpc.ExchangeAsync("{\"op\":\"issue\"}", CancellationToken.None);
        if (ok.GetProperty("ticket").GetString() != "abc" || retired)
            throw new InvalidOperationException("SshWorkerRpc failed normal exchange.");

        bool denied = false;
        try { await rpc.ExchangeAsync("{\"op\":\"issue\"}", CancellationToken.None); }
        catch (SshWorkerRequestDeniedException) { denied = true; }
        if (!denied || retired)
            throw new InvalidOperationException("SshWorkerRpc reusable denial should not retire worker.");

        // EOF must fail closed and retire worker.
        bool eofFailed = false;
        try { await rpc.ExchangeAsync("{\"op\":\"issue\"}", CancellationToken.None); }
        catch (EndOfStreamException) { eofFailed = true; }
        if (!eofFailed || !retired || !rpc.IsUnavailable)
            throw new InvalidOperationException("SshWorkerRpc failed to retire on EOF.");
    }

    private static async Task VerifyLiveLoopbackWorker(string pythonPath, string workerPath, string bindAddress)
    {
        string temp = Path.Combine(Path.GetTempPath(), "bird-ssh-live-" + Guid.NewGuid().ToString("N"));
        string rootDir = Path.Combine(temp, "root");
        Directory.CreateDirectory(rootDir);
        try
        {
            string keygen = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
            string hostKey = Path.Combine(temp, "host_ed25519");
            string clientKey = Path.Combine(temp, "client_ed25519");
            RunKeygen(keygen, hostKey);
            RunKeygen(keygen, clientKey);
            string clientPub = File.ReadAllText(clientKey + ".pub").Trim();

            string sid = WindowsIdentity.GetCurrent().User!.Value;
            Guid agentId = Guid.NewGuid();
            int port = PickFreeHighPort();
            var grant = new EmbeddedSsh.Enrollment(
                agentId, "https://nest.local/relay", "selftest-user", "selftest-host",
                sid, clientPub, ["shell", "sftp"], rootDir,
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), "gen-live");
            var config = new EmbeddedSsh.Configuration(
                pythonPath, workerPath, EmbeddedSsh.ComputeSha256(pythonPath),
                SshConfigurationStore.ComputeWorkerHashes(workerPath),
                hostKey, "selftest-host", sid, bindAddress, port, [grant]);

            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            string phase = "start";
            try
            {
                await using var ssh = await EmbeddedSsh.Start(config, ct.Token);
                if (ssh.CapabilityVersion != 1)
                    throw new InvalidOperationException("Embedded SSH worker did not report ready capability.");

                phase = "open-shell";
                var account = new ControlAccount(new Uri("https://nest.local/relay"), "selftest-user");
                var endpoint = await ssh.Open(agentId, ["shell"], account, "selftest-host", ct.Token);
                phase = "run-shell";
                int code = await SshClient.RunEndpoint(endpoint, "ssh-shell", clientKey, "cmd.exe /c echo BIRD_SSH_OK", "", ct.Token);
                if (code != 0) throw new InvalidOperationException($"Loopback ssh-shell exited with code {code}.");

                phase = "open-sftp";
                string uploadSrc = Path.Combine(temp, "upload.txt");
                File.WriteAllText(uploadSrc, "hello-bird-sftp", Encoding.UTF8);
                string batchFile = Path.Combine(temp, "sftp.batch");
                File.WriteAllText(batchFile, $"put \"{uploadSrc}\" uploaded.txt\n", Encoding.ASCII);
                var sftpEndpoint = await ssh.Open(agentId, ["sftp"], account, "selftest-host", ct.Token);
                phase = "run-sftp";
                int sftpCode = await SshClient.RunEndpoint(sftpEndpoint, "ssh-sftp", clientKey, "", batchFile, ct.Token);
                if (sftpCode != 0) throw new InvalidOperationException($"Loopback ssh-sftp exited with code {sftpCode}.");
                string received = File.ReadAllText(Path.Combine(rootDir, "uploaded.txt"), Encoding.UTF8);
                if (received != "hello-bird-sftp")
                    throw new InvalidOperationException("Loopback SFTP uploaded content mismatch.");
            }
            catch (Exception ex)
            {
                throw new IOException($"SSH loopback failed at phase '{phase}': {ex.GetType().Name}: {ex.Message}", ex);
            }
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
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
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        if (port is >= 49152 and <= 65535) return port;
        return 54221;
    }
}
