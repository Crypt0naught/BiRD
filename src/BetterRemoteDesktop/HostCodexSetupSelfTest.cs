using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class HostCodexSetupSelfTest
{
    internal static async Task Run(string codex)
    {
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        string root = Path.Combine(temp, "bird-host-codex-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        try
        {
            string npm = Path.Combine(root, "npm");
            string npmExe = Path.Combine(npm, "node_modules", "@openai", "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "bin", "codex.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(npmExe)!);
            File.WriteAllText(Path.Combine(npm, "codex.cmd"), "fixture");
            File.WriteAllText(npmExe, "fixture");
            Check(HostCodexConfiguration.FindCliInDirectory(npm) == npmExe,
                "npm discovery finds the native Codex executable behind the shim");

            string home = Path.Combine(root, "codex");
            Directory.CreateDirectory(home);
            string config = Path.Combine(home, "config.toml");
            string runtime = Path.Combine(root, "CodexRuntime");
            string first = Path.Combine(runtime, new string('a', 64), "brd.exe");
            string second = Path.Combine(runtime, new string('b', 64), "brd.exe");
            foreach (string fixtureExecutable in new[] { first, second })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fixtureExecutable)!);
                File.WriteAllText(fixtureExecutable, "fixture executable bytes; rule/config checks never execute this file");
            }
            string session = Path.Combine(root, "Nest 'account'", "session.bin");
            string machine = Guid.NewGuid().ToString("N");
            string server = "bird-host-" + machine[..16];
            string rule = Path.Combine(home, "rules", server + ".rules");
            File.WriteAllText(config, """
                [mcp_servers.bird]
                command = 'C:\other\bird.exe'
                enabled = false
                """);
            var setup = new HostCodexConfiguration(codex, root, runtime, first, machine, home);
            Check(await setup.ConfiguredSession(ct) is null, "fresh setup leaves an unrelated MCP entry available");
            await VerifyNestSignIn(setup, session, machine, rule, ct);
            Check(await setup.ConfiguredSession(ct) == session && File.ReadAllText(rule) == HostCodexConfiguration.Rule(first, session),
                "Codex reads the protected session path and only the direct CLI rule");
            string originalConfig = File.ReadAllText(config);
            string hooks = Path.Combine(home, "hooks.json");
            Check(File.Exists(hooks) && File.ReadAllText(hooks).Contains("Checking BiRD Call freshness", StringComparison.Ordinal),
                "Host setup automatically prepares the guard alongside verified MCP and CLI rules");
            Check(originalConfig.Contains("[mcp_servers.bird]", StringComparison.Ordinal) &&
                originalConfig.Contains("C:\\other\\bird.exe", StringComparison.Ordinal),
                "the existing BiRD MCP is preserved");
            Check(!await setup.Install(session, ct) && File.ReadAllText(config) == originalConfig,
                "repeat setup is idempotent");
            File.Delete(hooks);
            Check(await setup.Install(session, ct) && File.Exists(hooks) && File.ReadAllText(config) == originalConfig &&
                !await setup.Install(session, ct), "an already-configured Host repairs only the missing guard and reports the change accurately");
            await Reject(() => setup.Install(session + ".other", ct), "different local Nest sign-in");
            Check(await RuleDecision(first, "nest-session-status", "--session", session) == "allow",
                "direct status for this session is allowed");
            Check(await RuleDecision(first, "nest-assigned", "--session", session) == "allow",
                "direct inventory for this session is allowed");
            Check(await RuleDecision(first, "nest-login", "--session", session) is null &&
                await RuleDecision(first, "nest-assigned", "--session", session + ".other") is null &&
                await RuleDecision("powershell.exe", "-Command", $"& '{first}' nest-assigned --session '{session}'") is null,
                "sign-in, a different session, and PowerShell wrappers have no persistent rule");

            File.AppendAllText(config, $"\n[mcp_servers.{server}.tools.bird_agents]\napproval_mode = 'prompt'\n");
            var upgrade = new HostCodexConfiguration(codex, root, runtime, second, machine, home);
            Check(await upgrade.Install(session, ct) && File.ReadAllText(rule) == HostCodexConfiguration.Rule(second, session),
                "runtime upgrade replaces the managed direct rule");
            Check(File.ReadAllText(config).Contains("approval_mode = 'prompt'", StringComparison.Ordinal),
                "runtime upgrade keeps per-tool approval settings");
            using (var prepared = JsonDocument.Parse(File.ReadAllText(hooks)))
                Check(prepared.RootElement.GetProperty("hooks").GetProperty("UserPromptSubmit")[0].GetProperty("hooks")[0]
                    .GetProperty("command").GetString() == BirdboxGuardSetup.Command(second),
                    "Host runtime upgrade updates the prepared guard to the complete new runtime");

            string savedRule = File.ReadAllText(rule);
            File.WriteAllText(rule, "# Operator rule\n");
            await Reject(() => upgrade.Install(session, ct), "custom rule");
            Check(File.ReadAllText(rule) == "# Operator rule\n", "setup keeps a conflicting custom rule");
            File.WriteAllText(rule, savedRule);
            string current = File.ReadAllText(config);
            File.WriteAllText(config, current.Replace($"[mcp_servers.{server}]", $"[mcp_servers.{server}]\nenabled = false", StringComparison.Ordinal));
            await Reject(() => upgrade.Install(session, ct), "disabled in Codex");
            Check(File.ReadAllText(rule) == savedRule, "setup honors an explicitly disabled MCP");

            async Task<string?> RuleDecision(params string[] tokens)
            {
                var launch = new ProcessStartInfo(codex)
                {
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                launch.Environment["CODEX_HOME"] = home;
                foreach (string arg in new[] { "execpolicy", "check", "--rules", rule, "--" }.Concat(tokens))
                    launch.ArgumentList.Add(arg);
                using var process = Process.Start(launch)!;
                var output = process.StandardOutput.ReadToEndAsync(ct);
                var error = process.StandardError.ReadToEndAsync(ct);
                try { await process.WaitForExitAsync(ct); }
                finally { if (!process.HasExited) process.Kill(); }
                _ = await error;
                if (process.ExitCode != 0) throw new InvalidOperationException("Codex did not evaluate the fixture rule.");
                using var result = JsonDocument.Parse(await output);
                return result.RootElement.TryGetProperty("decision", out var decision) ? decision.GetString() : null;
            }
        }
        finally
        {
            var fixture = new DirectoryInfo(root);
            if (fixture.Exists && fixture.Parent?.FullName.Equals(temp, StringComparison.OrdinalIgnoreCase) == true &&
                !fixture.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                for (int attempt = 0; ; attempt++)
                {
                    try { fixture.Delete(recursive: true); break; }
                    catch (IOException) when (attempt < 10) { await Task.Delay(100); }
                }
            }
        }
    }

    private static async Task VerifyNestSignIn(HostCodexConfiguration setup, string session, string machine, string rule, CancellationToken ct)
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        string relay = $"ws://127.0.0.1:{port}/relay";
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        int logins = 0;
        int adminConnections = 0;
        bool granted = false;
        string role = "User";
        var login = new NestLogin("fixture-user", new string('A', 64), DateTimeOffset.UtcNow.AddHours(1), false, Role: "Admin");
        var profile = new NestProfile(Guid.NewGuid(), "Fixture host", new Connection("127.0.0.1", port, new string('B', 64), "fixture")
            { Cloud = [new("Fixture", relay, machine, new string('C', 64))] }, Managed: true);
        var requests = Serve();
        try
        {
            await NestCli.SignInHostCodex(session, relay, "fixture-user", "fixture-password", ct);
            Check(File.Exists(session) && Volatile.Read(ref logins) == 1, "explicit Nest sign-in creates one protected session");
            await Reject(() => NestCli.SignInHostCodex(session, relay, "other-user", "fixture-password", ct), "different Nest account");
            Check(Volatile.Read(ref logins) == 1, "an existing protected session cannot be switched to another account");
            await Reject(() => HostOnlyCodexSetup.Configure(setup, (relay, machine), session, ct), "grant this account access");
            Check(!File.Exists(rule) && await setup.ConfiguredSession(ct) is null, "no Codex setup occurs before the Nest machine grant");
            Check(Volatile.Read(ref adminConnections) == 0, "the current ordinary account never uses a cached admin role");
            Volatile.Write(ref granted, true);
            Check(await HostOnlyCodexSetup.Configure(setup, (relay, machine), session, ct),
                "valid granted Nest sign-in writes the machine-bound MCP and CLI rule");
            Check(Volatile.Read(ref logins) == 1, "setup reuses the verified session without signing in again");

            Volatile.Write(ref granted, false);
            Volatile.Write(ref role, "Admin");
            Check(!await HostOnlyCodexSetup.Configure(setup, (relay, machine), session, ct) &&
                Volatile.Read(ref adminConnections) == 1,
                "the current Nest admin role automatically adds the exact host to the existing account");
            Check(!await HostOnlyCodexSetup.Configure(setup, (relay, machine), session, ct) &&
                Volatile.Read(ref adminConnections) == 1,
                "repeating admin setup reuses the host connection");

            string viewer = Path.Combine(Path.GetDirectoryName(session)!, "viewer");
            Identity.ProtectDirectory(viewer);
            string pointer = Path.Combine(viewer, "last.bin");
            string savedPath = NestSavedAccount.FilePath(viewer, relay, login.Username);
            var saved = new NestSavedAccount(relay, login.Username, login with { Expires = DateTimeOffset.UtcNow.AddDays(-1) }, [profile], []);
            PrivateNestFile.Write(savedPath, saved, NestSavedAccount.MaximumBytes);
            PrivateNestFile.Write(pointer, new NestAccountReference(relay, login.Username), 8192);
            string reused = Path.Combine(Path.GetDirectoryName(session)!, "viewer-session.bin");
            Check(await NestCli.ReuseViewerHostCodexSession(reused, relay, ct, viewer) && Volatile.Read(ref logins) == 1,
                "the active Viewer sign-in is verified and reused without another password or login");
            await NestCli.CheckHostCodexSession(reused, relay, machine, ct);
            byte[] existingSession = File.ReadAllBytes(session);
            Check(!await NestCli.ReuseViewerHostCodexSession(session, relay, ct, viewer) &&
                File.ReadAllBytes(session).SequenceEqual(existingSession),
                "Viewer reuse preserves an existing managed session");
            string absent = reused + ".other";
            Check(!await NestCli.ReuseViewerHostCodexSession(absent, "wss://other-nest.invalid/relay", ct, viewer) && !File.Exists(absent),
                "another Nest cannot reuse the active Viewer sign-in");
            PrivateNestFile.Write(savedPath, saved with { Login = login with { Token = new string('D', 64) } }, NestSavedAccount.MaximumBytes);
            Check(!await NestCli.ReuseViewerHostCodexSession(absent, relay, ct, viewer) && !File.Exists(absent),
                "a rejected Viewer session falls back to sign-in without creating a managed session");
            PrivateNestFile.Write(savedPath, saved with { Login = null }, NestSavedAccount.MaximumBytes);
            Check(!await NestCli.ReuseViewerHostCodexSession(absent, relay, ct, viewer), "a signed-out Viewer account is not reused");
            File.Delete(pointer);
            Check(!await NestCli.ReuseViewerHostCodexSession(absent, relay, ct, viewer), "Viewer logout prevents cached account discovery");
        }
        finally
        {
            listener.Close();
            await requests;
        }

        async Task Serve()
        {
            try
            {
                while (listener.IsListening)
                {
                    var context = await listener.GetContextAsync().WaitAsync(ct);
                    using var response = context.Response;
                    var command = await JsonSerializer.DeserializeAsync<NestCommand>(context.Request.InputStream, Wire.Json, ct);
                    NestReply reply;
                    if (command is { Op: "login", Username: "fixture-user", Password: "fixture-password" })
                    {
                        Interlocked.Increment(ref logins);
                        reply = new(Login: login);
                    }
                    else if (command is { Op: "list" } && context.Request.Headers["Authorization"] == "Bearer " + login.Token)
                        reply = new(Profiles: Volatile.Read(ref granted) ? [profile] : [], Role: Volatile.Read(ref role));
                    else if (command is { Op: "admin-connect" } && command.HostId == machine &&
                        Volatile.Read(ref role) == "Admin" && context.Request.Headers["Authorization"] == "Bearer " + login.Token)
                    {
                        Interlocked.Increment(ref adminConnections);
                        Volatile.Write(ref granted, true);
                        reply = new(Profiles: [profile]);
                    }
                    else
                    {
                        response.StatusCode = 401;
                        reply = new(Error: "Fixture rejected the request.");
                    }
                    response.ContentType = "application/json";
                    await JsonSerializer.SerializeAsync(response.OutputStream, reply, Wire.Json, ct);
                }
            }
            catch (HttpListenerException) when (!listener.IsListening) { }
            catch (ObjectDisposedException) when (!listener.IsListening) { }
        }
    }

    private static async Task Reject(Func<Task> action, string message)
    {
        try { await action(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidOperationException("Expected setup to refuse " + message);
    }

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
