using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.AccessControl;
using System.Security.Principal;

namespace BetterRemoteDesktop;

// The control connection owns the SSH authorization for the entire client lifetime.
internal static class SshClient
{
    internal static async Task<int> Run(string command, Options options, CancellationToken ct)
    {
        string key = Path.GetFullPath(options.Required("identity"));
        if (!File.Exists(key)) throw new FileNotFoundException("The enrolled agent private key is unavailable.");
        Guid agent = Guid.Parse(options.Required("agent"));
        string session = options.Required("session");
        return await RunAuthorized(await Program.ResolveRemoteConnection(options, ct, identitySession: true), agent, command, key,
            options.Get("command", ""), options.Get("batch", ""),
            (challenge, token) => NestCli.ControlProof(session, challenge, token), ct, session);
    }

    internal static async Task<int> RunAuthorized(Connection connection, Guid agent, string command, string key,
        string shellCommand, string batch, Func<NestControlChallenge, CancellationToken, Task<NestControlProof?>> proofProvider,
        CancellationToken ct, string? protectedSessionPath = null)
    {
        await using var remote = await Remote.Open(connection, ct);
        if (!remote.SupportsEmbeddedSsh || remote.ControlChallenge is not { } challenge)
            throw new InvalidOperationException("This Host does not offer embedded SSH.");
        var proof = await proofProvider(challenge, ct)
            ?? throw new UnauthorizedAccessException("Verified Nest access is required for SSH.");
        var reply = await remote.Call(new Request(EmbeddedSsh.Operation, ControlProof: proof,
            Ssh: new(agent, [command == "ssh-shell" ? "shell" : "sftp"])), ct);
        var endpoint = reply.Deserialize<EmbeddedSsh.Endpoint>(Wire.Json)
            ?? throw new InvalidDataException("Missing SSH endpoint.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var client = RunEndpoint(endpoint, command, key, shellCommand, batch, lifetime.Token, protectedSessionPath);
        var watch = Watch();
        try { return await client; }
        finally { lifetime.Cancel(); await watch; }

        async Task Watch()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
                while (await timer.WaitForNextTickAsync(lifetime.Token))
                    await remote.Call(new Request("status"), lifetime.Token);
            }
            catch (Exception) when (!lifetime.IsCancellationRequested) { lifetime.Cancel(); }
            catch (OperationCanceledException) { }
        }
    }

    internal static async Task<int> RunEndpoint(EmbeddedSsh.Endpoint endpoint, string command, string key,
        string shellCommand, string batch, CancellationToken ct, string? protectedSessionPath = null)
    {
        if (endpoint.Version != 1 || !IPAddress.TryParse(endpoint.Address, out var address) ||
            address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || endpoint.Port is < 49152 or > 65535 ||
            !Regex.IsMatch(endpoint.Username, "\\A[a-f0-9]{64}\\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(endpoint.HostKey.Trim(), "\\Assh-ed25519 [A-Za-z0-9+/]+={0,2}\\z", RegexOptions.CultureInvariant))
            throw new InvalidDataException("Invalid pinned SSH endpoint.");
        if (command is not ("ssh-shell" or "ssh-sftp")) throw new ArgumentException("Invalid SSH client operation.");
        string executable = Path.Combine(Environment.SystemDirectory, "OpenSSH", command == "ssh-shell" ? "ssh.exe" : "sftp.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Windows OpenSSH client is required.", executable);
        string known = Path.Combine(Path.GetTempPath(), "bird-ssh-host-" + Guid.NewGuid().ToString("N"));
        using var keyGuard = NestLocalFileGuard.ForRead(Path.GetFullPath(key), protectedSessionPath);
        ValidateKeyAccess(keyGuard.Source!);
        using var parentGuard = NestLocalFileGuard.ForWrite(known, protectedSessionPath);
        byte[] expected = Encoding.ASCII.GetBytes("bird-embedded " + endpoint.HostKey.Trim() + "\n");
        using (var file = new FileStream(known, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(expected);
        try
        {
            using var knownGuard = NestLocalFileGuard.ForRead(known, protectedSessionPath);
            byte[] observed = new byte[expected.Length];
            knownGuard.Source!.ReadExactly(observed);
            if (!observed.SequenceEqual(expected) || knownGuard.Source.Length != expected.Length)
                throw new IOException("SSH host-key file changed before use.");
            using var batchGuard = batch.Length == 0 ? null : NestLocalFileGuard.ForRead(Path.GetFullPath(batch), protectedSessionPath);
            // Inherit the caller's stdin handle for shell commands as well as interactive I/O.
            // A redirected caller pipe carries exact bytes and its real EOF without a text pump.
            // SFTP batch commands read their batch file and keep their private stdin closed.
            bool scripted = command == "ssh-shell" ? shellCommand.Length != 0 : batch.Length != 0;
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = scripted,
                RedirectStandardError = true, RedirectStandardOutput = scripted, RedirectStandardInput = command == "ssh-sftp" && scripted };
            void Arg(params string[] args) { foreach (string arg in args) start.ArgumentList.Add(arg); }
            Arg("-F", "none", "-i", Path.GetFullPath(key));
            foreach (string option in new[] { "BatchMode=yes", "IdentitiesOnly=yes", "IdentityAgent=none",
                "PreferredAuthentications=publickey", "PasswordAuthentication=no", "KbdInteractiveAuthentication=no",
                "StrictHostKeyChecking=yes", "GlobalKnownHostsFile=none", "UserKnownHostsFile=\"" + known.Replace('\\', '/') + "\"",
                "HostKeyAlias=bird-embedded", "UpdateHostKeys=no", "ForwardAgent=no", "ClearAllForwardings=yes",
                "PermitLocalCommand=no", "ProxyCommand=none", "ProxyJump=none", "ConnectTimeout=10" }) Arg("-o", option);
            if (command == "ssh-shell")
            {
                Arg("-p", endpoint.Port.ToString(), "-l", endpoint.Username, shellCommand.Length == 0 ? "-tt" : "-T", endpoint.Address);
                if (shellCommand.Length != 0) Arg(shellCommand);
            }
            else
            {
                Arg("-P", endpoint.Port.ToString());
                if (batch.Length != 0) Arg("-b", Path.GetFullPath(batch));
                Arg(endpoint.Username + "@" + (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + endpoint.Address + "]" : endpoint.Address));
            }
            using var launched = SshWorkerProcess.StartClient(start);
            var child = launched.Process;
            launched.Input.Close(); // Retire the unused private pipe; inherited shell stdin is a separate handle.
            Task output = scripted ? launched.Output.BaseStream.CopyToAsync(Console.OpenStandardOutput()) : Task.CompletedTask;
            var diagnostics = DrainDiagnostics();
            return await ObserveOriginalClient(launched, diagnostics, output, ct);

            async Task DrainDiagnostics()
            {
                // OpenSSH can print its username in errors. Do not expose ticket lookups.
                // Bound a line so malformed remote text cannot allocate indefinitely.
                var line = new StringBuilder(); var buffer = new char[1]; int count = 0;
                while (await launched.Error.ReadAsync(buffer) != 0)
                {
                    if (++count > 1024 * 1024) { launched.RequestStop(); throw new IOException("SSH diagnostics limit exceeded."); }
                    if (buffer[0] == '\n') { Console.Error.WriteLine(line.ToString().Replace(endpoint.Username, "[agent]")); line.Clear(); }
                    else if (line.Length < 8192) line.Append(buffer[0]);
                }
                if (line.Length != 0) Console.Error.Write(line.ToString().Replace(endpoint.Username, "[agent]"));
            }
        }
        finally { File.Delete(known); } // Only this invocation's new public host-key file.
    }

    internal static async Task ServeConfigured(string stateDir, Guid agentId, string nestUrl, string accountName, int durationSeconds, string outEndpointsFile, CancellationToken ct)
    {
        var config = SshConfigurationStore.ReadOptional(stateDir, [], serviceMode: false)
            ?? throw new IOException($"Could not read valid {SshConfigurationStore.FileName} in {stateDir}.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(durationSeconds, 10, 300)));
        await using var ssh = await EmbeddedSsh.Start(config, deadline.Token).ConfigureAwait(false);
        var account = new ControlAccount(new Uri(nestUrl), accountName);
        var shellEp = await ssh.Open(agentId, ["shell"], account, config.Host, deadline.Token).ConfigureAwait(false);
        var sftpEp = await ssh.Open(agentId, ["sftp"], account, config.Host, deadline.Token).ConfigureAwait(false);
        File.WriteAllText(outEndpointsFile, JsonSerializer.Serialize(new { shell = shellEp, sftp = sftpEp }, Wire.Json));
        Program.Print(new { listening = $"{config.Address}:{config.Port}", endpointsFile = Path.GetFullPath(outEndpointsFile) });
        try { await Task.Delay(Timeout.Infinite, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    internal static async Task<int> RunFromEndpointFile(string endpointFile, string kind, string keyPath, string shellCommand, string batch, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(endpointFile));
        string prop = kind == "ssh-shell" ? "shell" : "sftp";
        var ep = doc.RootElement.GetProperty(prop).Deserialize<EmbeddedSsh.Endpoint>(Wire.Json)
            ?? throw new InvalidDataException($"Missing '{prop}' endpoint in {endpointFile}.");
        return await RunEndpoint(ep, kind, keyPath, shellCommand, batch, ct).ConfigureAwait(false);
    }

    // Watch each original pump independently: WhenAll alone does not complete
    // while its other input is blocked on a live writing child.
    internal static async Task<int> ObserveOriginalClient(SshWorkerProcess original,
        Task diagnostics, Task output, CancellationToken ct)
    {
        var failureGate = new object();
        var failures = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        void Note(Exception failure) { lock (failureGate) failures.Add(failure); }
        void StopOriginal()
        {
            try { original.RequestStop(); } // Same original job, once-only native effect.
            catch (Exception failure) { Note(failure); }
        }
        using var cancellation = ct.Register(StopOriginal);
        int exitCode = 0;
        try
        {
            var exit = original.Process.WaitForExitAsync(ct);
            var observed = new List<Task> { exit, diagnostics, output };
            while (true)
            {
                var returned = await Task.WhenAny(observed).ConfigureAwait(false);
                if (ReferenceEquals(returned, exit)) break;
                observed.Remove(returned);
                if (returned.IsFaulted || returned.IsCanceled)
                {
                    StopOriginal(); // Do this BEFORE awaiting the child/other pump.
                    break;
                }
            }
            await exit.ConfigureAwait(false);
            await Task.WhenAll(diagnostics, output).ConfigureAwait(false);
            exitCode = original.Process.ExitCode;
        }
        catch (Exception failure) { Note(failure); }
        finally
        {
            StopOriginal();
            // Cancellation/fault is not a retirement substitute. Retain the
            // exact process and BOTH pump tasks until their actual returns.
            try { await original.Process.WaitForExitAsync().ConfigureAwait(false); }
            catch (Exception failure) { Note(failure); }
            try { await Task.WhenAll(diagnostics, output).ConfigureAwait(false); }
            catch (Exception failure) { Note(failure); }
            foreach (var pump in new[] { diagnostics, output })
                if (pump.Exception is { } errors)
                    foreach (var failure in errors.InnerExceptions) Note(failure);
        }
        Exception[] actual;
        lock (failureGate) actual = failures.ToArray();
        if (actual.Length == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(actual[0]).Throw();
        if (actual.Length != 0) throw new AggregateException("Original SSH client or cleanup failed.", actual);
        return exitCode;
    }
    private static void ValidateKeyAccess(FileStream file)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var trusted = new HashSet<string> { identity.User!.Value, "S-1-5-18", "S-1-5-32-544" };
        var acl = file.GetAccessControl();
        if (new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null ||
            acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !trusted.Contains(owner.Value))
            throw new UnauthorizedAccessException("The SSH private key requires a trusted owner and private DACL.");
        const FileSystemRights sensitive = FileSystemRights.ReadData | FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & sensitive) != 0 &&
                !trusted.Contains(((SecurityIdentifier)rule.IdentityReference).Value))
                throw new UnauthorizedAccessException("The SSH private key is accessible to another account.");
    }
}
