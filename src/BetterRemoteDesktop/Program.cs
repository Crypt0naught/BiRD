using System.Net;
using System.Security.Principal;
using System.Text.Json;

namespace BetterRemoteDesktop;

public static partial class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // A console/ConPTY rewrites terminal output (wrapping, cursor escapes,
        // code pages). Refuse it before parsing options or opening any account
        // or Host connection; MCP requires byte-clean redirected UTF-8 pipes.
        if (args.FirstOrDefault() == "mcp" && (!Console.IsInputRedirected || !Console.IsOutputRedirected))
        {
            Console.Error.WriteLine("BiRD MCP requires redirected stdin and stdout. Configure it as a STDIO server; do not launch MCP through a terminal or PTY.");
            return 2;
        }
        try
        {
            // Hook protocol must emit only its decision; ordinary prompts and failures pass.
            if (args is ["nest-birdbox-alert-guard"])
                return BirdboxAlertGuard.Run().GetAwaiter().GetResult();
            if (args is ["--update-probe", var sequence]) return BrdUpdate.Probe(sequence) ? 0 : 1;
            if (args is ["--service-sharing-on"] or ["--service-sharing-off"] or ["--service-sharing-toggle"])
            {
                bool enable = args[0] == "--service-sharing-on" ||
                    (args[0] == "--service-sharing-toggle" && !ServerAccess.ServiceFileSharingEnabled);
                ServerAccess.SetServiceFileSharing(enable);
                return 0;
            }
            if (args.Length > 0 && args[0] is "service-run" or "service-worker" or "service-init" or "service-export" or
                "service-file-sharing" or "service-stage-deployment" or "service-secure-attention" or
                "service-local-input-lock" or "service-audio-compare" or "service-audio-diagnostics" or "service-video-native-trial" or
                "service-smb-cleanup")
            {
                WindowsHostService.RequireInstalledBinary();
                try { return RunService(args[0], Options.Parse(args.Skip(1).ToArray())).GetAwaiter().GetResult(); }
                catch (Exception ex) when (args[0] == "service-worker")
                {
                    WindowsHostService.Log("Console worker: " + ex.Message);
                    throw;
                }
            }
            if (args is ["ssh-gateway", "--config", var config])
                return SshGateway.Run(config, Environment.GetEnvironmentVariable("SSH_ORIGINAL_COMMAND"));
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            if (args is ["--host-only-codex-setup"] or ["--host-only-codex-setup", "--automatic"])
            {
                Application.EnableVisualStyles();
                return HostOnlyCodexSetup.Run(args.Length == 2);
            }
            if (args.Length >= 1 && args[0] == "--resources-panel")
            {
                AppAppearance.EnableClientTheme();
                Application.EnableVisualStyles();
                int supervisorPid = 0;
                bool startHidden = false;
                bool crsSessionStdin = false;
                for (int i = 1; i < args.Length; i++)
                {
                    if (args[i] == "--hidden") startHidden = true;
                    else if (args[i] == "--crs-session-stdin") crsSessionStdin = true;
                    else if (args[i] == "--supervisor" && i + 1 < args.Length && int.TryParse(args[i + 1], out int pid))
                    {
                        supervisorPid = pid;
                        i++;
                    }
                }
                if (crsSessionStdin)
                {
                    var crsSession = CrsBridge.ReadCrsPanelSessionFromStdin();
                    DetachConsoleForGui();
                    return RunCrsResourcesPanelApp(crsSession, supervisorPid, startHidden);
                }
                DetachConsoleForGui();
                return RunResourcesPanelApp(supervisorPid, startHidden);
            }
#if INCLUDE_SELF_TESTS
            if (args is ["clouddriveselftest"])
            {
                CrsBridge.RunCloudDriveRefreshSelfTestAsync().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["resourceselftest"])
            {
                HostResourcesSelfTest.Run().GetAwaiter().GetResult();
                return 0;
            }
#endif
            if (args is ["--service-codex-seed"])
            {
                WindowsHostService.RequireInstalledBinary();
                WindowsHostService.RequireAdministrator();
                AppAppearance.EnableClientTheme();
                Application.EnableVisualStyles();
                Application.Run(new CodexSeedDialog());
                return 0;
            }
            if (args is ["--server-admin"])
            {
                WindowsHostService.RequireAdministrator();
                AppAppearance.EnableClientTheme();
                Application.EnableVisualStyles();
                Application.Run(new HostPanel(showViewer: false));
                return 0;
            }
            if (args.Length == 0 || args[0] == "ui")
            {
                AppAppearance.EnableClientTheme();
                Application.EnableVisualStyles();
                Application.Run(new HostPanel(args.Contains("--autostart"), args.Contains("--show-handoff"),
                    args.Contains("--share-files"), !args.Contains("--no-jiggle")));
                return 0;
            }
            if (args[0] is "help" or "--help" or "-h") { Console.WriteLine(Help); return 0; }
            var options = Options.Parse(args.Skip(1).ToArray());
            if (args[0] == "install-birdbox-guard")
            {
                bool changed = BirdboxGuardSetup.Install(options.Required("path"), options.Required("out"));
                Print(new { installed = true, changed, reviewRequired = true });
                return 0;
            }
            if (args[0] == "time-check" && args.Length == 1)
            {
                Print(PublicTimeCheck.Run(CancellationToken.None).GetAwaiter().GetResult());
                return 0;
            }
#if INCLUDE_SELF_TESTS
            if (args[0] == "birdboxguardsetupselftest") { BirdboxGuardSetupSelfTest.Run(); return 0; }
            if (args[0] == "controlrequestselftest") { ControlRequestSelfTest.Run(options.Required("out"), options.Flag("native")); return 0; }
            if (args[0] == "hostonlycodexsetupselftest") { HostCodexSetupSelfTest.Run(options.Required("path")).GetAwaiter().GetResult(); return 0; }
            if (args[0] == "host-connection-diagnostics-selftest") { HostConnectionDiagnosticsSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (args[0] == "publictimeselftest") { PublicTimeCheckSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (args[0] == "opusaudioselftest") { OpusAudioSelfTest.Run(options.Has("out") ? options.Required("out") : null).GetAwaiter().GetResult(); return 0; }
            if (args[0] == "aacaudioselftest") { AacAudioSelfTest.Run(options.Has("out") ? options.Required("out") : null).GetAwaiter().GetResult(); return 0; }
            if (args[0] == "audiorestartselftest") { AudioRestartSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (args[0] == "audio-render-clock-selftest") { AudioRenderClockSelfTest.Run(); return 0; }
            if (args[0] == "processloopbackselftest") { ProcessLoopbackSelfTest.Run(); return 0; }
            if (args[0] == "gpunv12selftest") { Print(DesktopDuplication.RunGpuNv12SelfTest()); return 0; }
            if (args[0] == "d3d11presenterselftest") { Print(D3D11VideoPresenter.RunSelfTest()); return 0; }
            if (args[0] == "presentationselftest") { Presentation.PresentationSelfTest.Run().GetAwaiter().GetResult(); return 0; }
#endif
            if (args[0] is "--presentation-dialog" or "--presentation-ui")
            {
                DetachConsoleForGui();
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                if (!Presentation.PresentationControlClient.TryGetStatus(out var st, timeoutMs: 600) || st is null)
                {
                    MessageBox.Show("The local presentation host is not currently running.", "Presentation", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 1;
                }
                using var dialog = new Presentation.PresentationDialog(st);
                dialog.ShowDialog();
                return 0;
            }
            if (args[0] == "presentation-control")
            {
                string op = options.Has("op") ? options.Required("op") : "status";
                Presentation.PresentationStatusInfo result = op switch
                {
                    "status" => Presentation.PresentationControlClient.TryGetStatus(out var st, timeoutMs: 500) && st is not null
                        ? st : throw new InvalidOperationException("Local BiRD host is not running."),
                    "enable" => Presentation.PresentationControlClient.Enable(options.Flag("require-pin"), options.Has("pin") ? options.Required("pin") : null),
                    "disable" => Presentation.PresentationControlClient.Disable(),
                    _ => throw new InvalidOperationException("Unknown presentation-control operation.")
                };
                Print(result);
                return 0;
            }
            if (args[0] == "audio-probe") { Print(WindowsProcessLoopback.RunComparisonProbe(options.Int("duration", 6))); return 0; }
            if (args[0] == "nest-session-file-diagnostic")
            {
                var diagnostic = NestCli.DiagnoseSessionFile(options.Required("session"));
                Console.WriteLine(JsonSerializer.Serialize(diagnostic, Wire.Json));
                return diagnostic.LocalReadable ? 0 : 2;
            }
#if INCLUDE_SELF_TESTS
            if (args[0] == "vieweraudiointentselftest") { Viewer.TestAudioIntent(); return 0; }
            if (args[0] == "host-connection-trace-selftest") { HostConnectionTraceSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (args[0] == "session-read-diagnostic-selftest") { NestSessionReadDiagnosticSelfTest.Run(); return 0; }
            if (args[0] == "reminder-client-selftest") { NestReminderClientSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (args[0] == "artifacttransferselftest") { NestArtifactTransferSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (args[0] == "file-mcp-selftest") { NestFileMcpSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (args[0] == "local-file-guard-selftest") { NestLocalFileGuardSelfTest.Run(); return 0; }
            if (args[0] == "session-read-diagnostic-fixture") { NestSessionReadDiagnosticSelfTest.DisposableFixture(); return 0; }
            if (args[0] == "birdseye-header-dpi-selftest") { BirdsEyeHeaderDpiSelfTest.Run(options.Required("out")); return 0; }
            if (args[0] == "workspace-feed-selftest") { WorkspaceFeedUiSelfTest.Run(options.Required("out")); return 0; }
            if (args[0] == "birdboxreadableselftest") { BirdBoxReadableSelfTest.Run(options.Required("out")); return 0; }
            if (args[0] == "workspace-selftest") { WorkspaceInteractionSelfTest.Run(options.Required("out")); return 0; }
            if (args[0] == "birdseye-ui-selftest")
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (_, failure) => { Console.Error.WriteLine(failure.Exception); Environment.Exit(1); };
                Directory.CreateDirectory(options.Required("out")); Application.EnableVisualStyles();
                BirdsEyeIndicatorSelfTest.Run(options.Required("out")); return 0;
            }
            if (args[0] == "viewer-versions-preview")
            { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); Application.EnableVisualStyles(); AppAppearance.EnableClientTheme(); ViewerVersionUiSelfTest.Run(options.Required("out")); return 0; }
            if (args[0] == "agentpanel-preview")
            {
                AppAppearance.EnableClientTheme(); Application.EnableVisualStyles();
                AgentActivityPanel.RenderPreview(options.Required("out")); return 0;
            }
            if (args[0] == "fwznativetest") return Host.TestNativeFocus(options.Required("out"));
            if (args[0] == "connection-preview") { ConnectionDialog.RenderPreview(options.Required("out")); return 0; }
#endif
            if (args[0] == "view")
            {
                AppAppearance.EnableClientTheme();
                Application.EnableVisualStyles();
                Connection connection;
                string? stdinTitle = null;
                if (options.Flag("connection-stdin"))
                {
                    (connection, stdinTitle) = CrsBridge.ReadConnectionAndTitleFromStdin();
                }
                else
                {
                    connection = ResolveRemoteConnection(options, CancellationToken.None).GetAwaiter().GetResult();
                }
                DetachConsoleForGui();
                string? effectiveTitle = options.Has("title") ? options.Required("title") : stdinTitle;
                var viewer = !string.IsNullOrWhiteSpace(effectiveTitle)
                    ? new Viewer(connection, effectiveTitle)
                    : new Viewer(connection);
                Application.Run(viewer);
                return 0;
            }
            if (args[0] == "crs-enroll")
            {
                Print(CrsBridge.Enroll(options));
                return 0;
            }
            if (args[0] == "crs-host")
            {
                return CrsBridge.RunHostAsync(options).GetAwaiter().GetResult();
            }
            if (args[0] == "crs-support-bridge")
            {
                return CrsSupportBridge.RunCliAsync(options).GetAwaiter().GetResult();
            }
#if INCLUDE_SELF_TESTS
            if (args[0] == "crs-support-selftest")
            {
                CrsSupportBridge.RunSelfTestAsync().GetAwaiter().GetResult();
                return 0;
            }
            if (args[0] == "crs-selftest")
            {
                CrsBridge.RunSelfTestAsync().GetAwaiter().GetResult();
                return 0;
            }
#endif
            return Run(args[0], options).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            if (ex is NestSessionProblem problem)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = problem.Message, code = problem.Code,
                    nextAction = problem.Action, nativeErrorCode = problem.NativeErrorCode }, Wire.Json));
                return 2;
            }
            Console.WriteLine(JsonSerializer.Serialize(new Reply(false, ex.Message), Wire.Json));
            return 1;
        }
    }
    public static Connection LoadConnection(string path) => ParseConnection(File.ReadAllText(path));

    public static Connection ParseConnection(string json) => JsonSerializer.Deserialize<Connection>(json, Wire.Json)
        ?? throw new ArgumentException("Invalid connection JSON.");

    private static async Task<int> RunService(string command, Options options)
    {
        switch (command)
        {
            case "service-run":
                new WindowsHostService(IPAddress.Parse(options.Get("listen", "127.0.0.1"))).Run();
                break;
            case "service-worker":
                await ConsoleWorker.Run(IPAddress.Parse(options.Get("listen", "127.0.0.1")),
                    options.RequiredInt("supervisor"), options.Required("signal"));
                break;
            case "service-init":
                WindowsHostService.RequireAdministrator();
                int port = options.Int("port", 47990);
                var identity = Identity.Create(WindowsHostService.StateDirectory, port, machine: true);
                if (identity.Port != port) throw new InvalidOperationException($"The existing service identity uses port {identity.Port}.");
                SecureAttention.ConfigureServicePolicy();
                Print(new { port = identity.Port, fingerprint = identity.Fingerprint });
                break;
            case "service-secure-attention":
                SecureAttention.ConfigureServicePolicy();
                Print(new { secureAttention = SecureAttention.PolicyAllowsService });
                break;
            case "service-apply-update":
                ServiceSelfUpdater.Apply(
                    options.Required("stage"),
                    long.Parse(options.Get("sequence", "0"), System.Globalization.CultureInfo.InvariantCulture),
                    options.Int("supervisor", 0));
                Print(new { updated = true });
                break;
            case "service-export":
                WindowsHostService.RequireAdministrator();
                Identity.ExportService(WindowsHostService.StateDirectory, options.Required("address"), options.Required("out"),
                    options.Flag("replace-token"));
                Print(new { connectionFile = Path.GetFullPath(options.Required("out")) });
                break;
            case "service-file-sharing":
                if (!bool.TryParse(options.Required("enabled"), out bool enabled))
                    throw new ArgumentException("Use --enabled true or --enabled false.");
                ServerAccess.SetServiceFileSharing(enabled);
                Print(new { fileSharing = enabled });
                break;
            case "service-smb-cleanup":
                WindowsHostService.RequireAdministrator();
                new HostSmbManager(WindowsHostService.StateDirectory, protectForService: true, log: Console.WriteLine).CleanupAllOnUninstall();
                Print(new { smbCleaned = true });
                break;
            case "service-local-input-lock":
                if (!bool.TryParse(options.Required("enabled"), out bool lockInput))
                    throw new ArgumentException("Use --enabled true or --enabled false.");
                ServerAccess.SetServiceLocalInputLock(lockInput);
                Print(new { lockLocalInput = lockInput });
                break;
            case "host-media-hub":
                if (options.Flag("allow") && options.Flag("deny"))
                    throw new ArgumentException("Specify either --allow or --deny, not both.");
                if (options.Flag("allow") || options.Flag("deny"))
                {
                    bool allowHub = options.Flag("allow");
                    if (options.Flag("service")) ServerAccess.SetServiceMediaHubAllowed(allowHub);
                    else ServerAccess.SetDesktopMediaHubAllowed(allowHub);
                }
                Print(new
                {
                    desktopMediaHubAllowed = ServerAccess.DesktopMediaHubAllowed,
                    serviceMediaHubAllowed = ServerAccess.ServiceMediaHubAllowed
                });
                break;
            case "service-audio-compare":
                WindowsHostService.RequireAdministrator();
                string output = options.Required("out");
                await AudioComparison.Request(WindowsHostService.StateDirectory, output);
                Print(new { comparisonFile = Path.GetFullPath(output) });
                break;
            case "service-video-native-trial":
                WindowsHostService.RequireAdministrator();
                switch (options.Get("op", "status"))
                {
                    case "arm": Print(NativeVideoTrial.Arm(WindowsHostService.StateDirectory, options.Int("minutes", 60))); break;
                    case "disarm": NativeVideoTrial.Disarm(WindowsHostService.StateDirectory); Print(new { armed = false }); break;
                    case "status": Print(new { trial = NativeVideoTrial.Read(WindowsHostService.StateDirectory, DateTimeOffset.UtcNow) }); break;
                    default: throw new ArgumentException("Use --op arm, status or disarm.");
                }
                break;
            case "service-audio-diagnostics":
                WindowsHostService.RequireAdministrator();
                string state = WindowsHostService.StateDirectory;
                var now = DateTimeOffset.UtcNow;
                switch (options.Get("op", "status"))
                {
                    case "arm":
                        Print(AudioDiagnosticsGrant.Arm(state, options.Required("username"),
                            options.Has("machine") ? options.Required("machine") : null, options.Int("minutes", 120), now));
                        break;
                    case "disarm":
                        AudioDiagnosticsGrant.Disarm(state);
                        Print(new { armed = false });
                        break;
                    case "status":
                        Print(new { grant = AudioDiagnosticsGrant.Read(state, now) });
                        break;
                    default: throw new ArgumentException("Use --op arm, status or disarm.");
                }
                break;
            case "service-stage-deployment":
                WindowsHostService.RequireAdministrator();
                var approvalCode = HostDeployment.Stage(WindowsHostService.StateDirectory,
                    options.Has("enrollment") ? options.Required("enrollment") : null, options.Get("machine-kind", "physical"),
                    options.Has("nest-url") ? options.Required("nest-url") : null);
                if (approvalCode is not null) Console.WriteLine($"Nest approval code for {Environment.MachineName}: {approvalCode}");
                break;
        }
        return 0;
    }

    static async Task<int> Run(string command, Options o)
    {
        using var activity = CodexToolScope.Begin("cli", command);
        if (Guid.TryParse(o.Get("codex-thread", Environment.GetEnvironmentVariable("CODEX_THREAD_ID") ?? ""), out var toolThread))
            activity.Thread(toolThread.ToString());
        if (command is "wg-init" or "wg-configure" or "wg-register" or "wg-peers" or "wg-revoke" or "wg-up" or "wg-p2p")
        {
            using var stop = command is "wg-up" or "wg-p2p"
                ? new CancellationTokenSource()
                : new CancellationTokenSource(TimeSpan.FromSeconds(o.Int("timeout", 15)));
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            try { await NestCli.RunWireGuard(command, o, stop.Token); return 0; }
            finally { Console.CancelKeyPress -= cancel; }
        }
        if (command is "ssh-shell" or "ssh-sftp")
        {
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                if (o.Has("request-file"))
                    return await SshClient.RunFromEndpointFile(o.Required("request-file"), command,
                        Path.GetFullPath(o.Required("identity")), o.Get("command", ""), o.Get("batch", ""), stop.Token);
                return await SshClient.Run(command, o, stop.Token);
            }
            finally { Console.CancelKeyPress -= cancel; }
        }
        if (command == "ssh-serve")
        {
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                await SshClient.ServeConfigured(o.Get("state", Identity.DefaultDirectory),
                    Guid.Parse(o.Required("agent")), o.Required("nest-url"), o.Required("username"),
                    o.Int("duration", 60), Path.GetFullPath(o.Required("out")), stop.Token);
                return 0;
            }
            finally { Console.CancelKeyPress -= cancel; }
        }
        if (command == "ssh-configure")
        {
            bool service = o.Flag("service");
            if (service) WindowsHostService.RequireAdministrator();
            string stateDir = service ? WindowsHostService.StateDirectory : o.Get("state", Identity.DefaultDirectory);
            string pythonPath = Path.GetFullPath(o.Required("python"));
            string workerPath = Path.GetFullPath(o.Required("worker"));
            string hostKeyPath = Path.GetFullPath(o.Required("host-key"));
            string hostId = o.Required("machine");
            string sid = o.Has("user-sid") ? o.Required("user-sid") : WindowsIdentity.GetCurrent().User!.Value;
            string address = o.Get("address", "127.0.0.1");
            int port = o.Int("port", 52222);
            var existing = File.Exists(Path.Combine(stateDir, SshConfigurationStore.FileName))
                ? System.Text.Json.JsonSerializer.Deserialize<EmbeddedSsh.Configuration>(
                    File.ReadAllText(Path.Combine(stateDir, SshConfigurationStore.FileName)), Wire.Json)
                : null;
            var grants = new List<EmbeddedSsh.Enrollment>(existing?.Grants ?? []);
            if (o.Has("agent"))
            {
                Guid sshAgent = Guid.Parse(o.Required("agent"));
                string nest = o.Required("nest-url");
                string account = o.Required("username");
                string pubKey = File.Exists(o.Required("public-key"))
                    ? File.ReadAllText(o.Required("public-key")).Trim()
                    : o.Required("public-key").Trim();
                string[] ops = o.Get("operations", "shell,sftp").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                string rootPath = Path.GetFullPath(o.Required("root"));
                long expires = DateTimeOffset.UtcNow.AddDays(o.Int("days", 30)).ToUnixTimeSeconds();
                grants.RemoveAll(g => g.Agent == sshAgent);
                grants.Add(new EmbeddedSsh.Enrollment(sshAgent, nest, account, hostId, sid, pubKey, ops, rootPath, expires, Guid.NewGuid().ToString("N")));
            }
            var config = new EmbeddedSsh.Configuration(
                pythonPath, workerPath, EmbeddedSsh.ComputeSha256(pythonPath),
                SshConfigurationStore.ComputeWorkerHashes(workerPath),
                hostKeyPath, hostId, sid, address, port, grants.ToArray());
            SshConfigurationStore.WriteConfiguration(stateDir, config, protectForService: service);
            Print(new { path = Path.Combine(Path.GetFullPath(stateDir), SshConfigurationStore.FileName), config.Address, config.Port, config.Host, config.Sid, grantCount = config.Grants.Length });
            return 0;
        }
        if (command is "jobs-init" or "jobs-export" or "jobs-host")
        {
            await RunJobHost(command, o);
            return 0;
        }
        string dir = o.Get("state", Identity.DefaultDirectory);
        if (command == "seed-create")
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(o.Int("timeout", 15)));
            Print(await NestCli.CreateSeed(dir, o.Get("address", "127.0.0.1"), o.Get("nest-url", NestProtocol.DefaultRelay), deadline.Token));
            return 0;
        }
        if (command == "init")
        {
            WindowsHostService.RequireAdministrator();
            var config = Identity.Create(dir, o.Int("port", 47990));
            Print(new { state = Path.GetFullPath(dir), port = config.Port, fingerprint = config.Fingerprint }); return 0;
        }
        if (command == "export")
        {
            Identity.Export(dir, o.Required("address"), o.Required("out"));
            Print(new { connectionFile = Path.GetFullPath(o.Required("out")) }); return 0;
        }
        if (command == "host")
        {
            if (!o.Flag("test-pattern")) WindowsHostService.RequireAdministrator();
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            Identity.Create(dir, o.Int("port", 47990));
            var host = new Host(dir, IPAddress.Parse(o.Get("listen", "127.0.0.1")), o.Flag("test-pattern"),
                o.Flag("keep-awake") || o.Flag("jiggle"), o.Flag("jiggle"), o.Flag("share-files"),
                lockLocalInput: !o.Flag("allow-local-input") && ServerAccess.DesktopLocalInputLockEnabled);
            await host.Run(stop.Token, Console.Error.WriteLine); return 0;
        }
        if (command == "video-benchmark")
        {
            var support = await VideoCodecSupport.Encoders;
            Print(await HostVideoBenchmark.Run(support, CancellationToken.None));
            return 0;
        }
        if (command == "video-check")
        {
            if (o.Flag("hardware-profiles")) { Print(VideoCodecDiagnostics.HardwareProfiles()); return 0; }
            if (o.Flag("native")) { Print(VideoCodecDiagnostics.Native()); return 0; }
            if (o.Flag("diagnostics")) { Print(VideoCodecDiagnostics.Run()); return 0; }
            var encoderProbe = VideoCodecSupport.Encoders;
            var decoderProbe = VideoCodecSupport.Decoders;
            var encoders = await encoderProbe;
            var decoders = await decoderProbe;
            Print(new { encoders = encoders.Names, decoders = decoders.Names,
                hardwareEncoders = encoders.HardwareNames, hardwareDecoders = decoders.HardwareNames,
                hardwareEncoderMinimum = encoders.HardwareMinimum.IsEmpty ? null :
                    new { width = encoders.HardwareMinimum.Width, height = encoders.HardwareMinimum.Height } });
            return 0;
        }
        if (command == "capture-check")
        {
            Print(o.Flag("native") ? CaptureDiagnostics.CompareNative() : CaptureDiagnostics.Run());
            return 0;
        }
#if INCLUDE_SELF_TESTS
        if (command == "secureattentionselftest") { SecureAttentionSelfTest.Run(); return 0; }
        if (command == "serviceupdateselftest") { ServiceSelfUpdaterSelfTest.Run(); return 0; }
        if (command == "wireguardselftest") { WireGuardSelfTest.Run(); return 0; }
        if (command == "quicselftest") { await QuicSelfTest.Run(); return 0; }
        if (command == "wg-live-selftest")
        {
            await WireGuardSelfTest.RunLiveAdapter(
                o.Required("wireguard-dll"),
                WireGuardConfig.ValidatePort(o.Int("port", WireGuardConfig.SuggestedDefaultPort)),
                o.Has("python") ? o.Required("python") : null,
                o.Has("worker") ? o.Required("worker") : null,
                o.Int("duration", 0));
            return 0;
        }
        if (command == "sshselftest")
        {
            await SshSelfTest.Run(
                o.Has("python") ? o.Required("python") : null,
                o.Has("worker") ? o.Required("worker") : null,
                o.Get("address", "127.0.0.1"));
            return 0;
        }
        if (command == "sshwireguardfaulttest")
        {
            await SshWireGuardFaultTests.Run(o.Has("python") ? o.Required("python") : null, o.Has("worker") ? o.Required("worker") : null);
            return 0;
        }
        if (command == "localinputlockselftest") {
            if (!o.Flag("hook-only")) await Host.TestLocalInputBlock();
            else if (!o.Flag("native")) throw new ArgumentException("Hook-only requires --native.");
            if (o.Flag("native")) LocalInputBlock.TestHookReady(); return 0;
        }
        if (command == "birdseyedesignselftest") { BirdsEyeIndicatorSelfTest.RunDesignChecks(); return 0; }
        if (command == "hostupdateselftest") { HostUpdateSelfTest.Run(); return 0; }
        if (command == "publichostselftest") { PublicHostBootstrapSelfTest.Run(); return 0; }
        if (command == "viewerreconnectselftest") { Viewer.TestReconnectControl(); return 0; }
        if (command == "viewermediaselftest") { await Host.TestViewerMediaLifecycle(); return 0; }
        if (command == "routemigrationselftest") { await ViewerRouteMigrationSelfTest.Run(); return 0; }
        if (command == "routeswitchselftest") { Viewer.TestManualRouteUi(); await ViewerManualRouteSelfTest.Run(); return 0; }
        if (command == "preparedvideoselftest") { await PreparedVideoSelfTest.Run(); return 0; }
        if (command == "localroutingselftest") { await LocalRoutingSelfTest.Run(); return 0; }
        if (command == "nesthandoffselftest") { NestHandoffSelfTest.Run(); return 0; }
        if (command == "nesthandoffdeploymentselftest") { WindowsHostService.RequireAdministrator(); NestHandoffSelfTest.RunDeployment(); return 0; }
        if (command == "routinguiselftest") { BirdsEyeRoutingSelfTest.Run(o.Get("out", Path.Combine(Path.GetTempPath(), "bird-routing-preview"))); return 0; }
        if (command == "updateprogressselftest") { await UpdateProgressSelfTest.Run(); Host.TestManualUpdateControl(); return 0; }
        if (command == "clipboardselftest") { await ClipboardSelfTest.Run(o.Flag("native")); return 0; }
        if (command == "handoffselftest")
        {
            if (o.Flag("guard-probe")) Host.TestColdHandoffGuard();
            else await Host.TestUserHandoff(o.Flag("native"));
            return 0;
        }
        if (command == "resumeselftest") { await TransferResumeSelfTest.Run(); return 0; }
        if (command == "fwzselftest") { FocusVideoSelfTest.RunLocal(); await Host.TestSharedFocus(); await Host.TestSharedPresence(); Print(new { passed = "FWZ transitions, crop mapping, permissions, shared encoding, decoder resets, and desktop fallback" }); return 0; }
        if (command == "typingsharedselftest") { await Host.TestTypingSharedFocus(); return 0; }
        if (command == "desktopcontinuityselftest") { await Host.TestDesktopContinuity(); return 0; }
        if (command == "typingpreviewselftest") { await Host.TestTypingPreview(); return 0; }
        if (command == "typingmanualselftest") { await Host.TestTypingManual(); return 0; }
        if (command == "h264randomaccessselftest") { H264RandomAccessSelfTest.Run(); return 0; }
        if (command == "sharedcatchupselftest") { await Host.TestSharedCatchupWire(); return 0; }
        if (command == "fwzjoinselftest") { await Host.TestFocusJoins(o.Required("out")); return 0; }
        if (command == "proxyselftest") { await ProxySelfTest.Run(); return 0; }
        if (command == "capturerecoveryselftest") { CaptureRecoverySelfTest.Run(); return 0; }
        if (command == "nativevideoselftest") { NativeVideoTrialSelfTest.Run(); return 0; }
        if (command == "videoqualityselftest") { await Host.TestVideoQuality(); return 0; }
        if (command == "selftest") { await ClipboardSelfTest.Run(); await ProxySelfTest.Run(); await SelfTest.Run(o.Flag("network")); return 0; }
        if (command == "agentselftest") { await AgentSelfTest.Run(); return 0; }
        if (command == "mcp-connect-selftest") { await McpConnectSelfTest.Run(); return 0; }
        if (command == "mcp-stdio-selftest") { await McpStdioSelfTest.Run(o.Required("out")); return 0; }
        if (command == "mcp-native-tty-fixture") return McpStdioSelfTest.InTerminal();
        if (command == "remotecallselftest") { await RemoteCallSelfTest.Run(); return 0; }
        if (command == "collaborationdiagnosticselftest") { await NestCollaborationDiagnosticSelfTest.Run(); return 0; }
        if (command == "inboxalertenrollmentselftest") { await NestInboxAlertEnrollmentSelfTest.Run(); return 0; }
        if (command == "inboxalerthealthselftest") { await NestInboxAlertHealthSelfTest.Run(); return 0; }
        if (command == "nativeinboxqueueselftest") { await NativeCodexQueueAlertSelfTest.Run(); return 0; }
        if (command == "birdboxalertguardselftest") { await BirdboxAlertGuardSelfTest.Run(); return 0; }
        if (command == "inboxalertfreshnessselftest") { await NestInboxAlertFreshnessSelfTest.Run(); return 0; }
        if (command == "viewermetadataselftest") { ViewerMetadataSelfTest.Run(o.Required("out")); return 0; }
        if (command == "nestagentbridgeselftest") { await NestAgentBridgeSelfTest.Run(o.Required("session"), o.Required("path"), Guid.Parse(o.Required("agent-id"))); return 0; }
#endif
        if (command is "nest-codex-agent" or "nest-codex-alerts" or "nest-birdbox-alerts" or "nest-birdbox-call")
        {
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            try
            {
                if (command == "nest-codex-agent") await NestAgentBridge.Run(o, stop.Token);
                else
                {
                    string thread = o.Get("codex-thread", Environment.GetEnvironmentVariable("CODEX_THREAD_ID") ?? "");
                    using var startup = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    startup.CancelAfter(TimeSpan.FromSeconds(20));
                    var inboxAgent = Guid.Parse(o.Required("agent-id"));
                    await using var alerts = command == "nest-birdbox-call"
                        ? await NestInboxAlerts.StartNativeQueue(o, inboxAgent, thread, startup.Token)
                        : command == "nest-birdbox-alerts"
                        ? await NestInboxAlerts.StartWindows(o, inboxAgent, thread, startup.Token)
                        : await NestInboxAlerts.Start(o, inboxAgent, thread, startup.Token);
                    Print(alerts.Status);
                    if (!o.Has("alert-health-file")) await alerts.Completion.WaitAsync(stop.Token);
                    else
                    {
                        string healthFile = Path.GetFullPath(o.Required("alert-health-file"));
                        try
                        {
                            while (!alerts.Completion.IsCompleted)
                            {
                                alerts.WriteHealth(healthFile);
                                await Task.WhenAny(alerts.Completion, Task.Delay(TimeSpan.FromSeconds(2), stop.Token));
                                stop.Token.ThrowIfCancellationRequested();
                            }
                            await alerts.Completion;
                        }
                        finally { alerts.WriteHealth(healthFile); }
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            return 0;
        }
        if (command == "mcp") { await BirdMcp.Run(o); return 0; }
#if INCLUDE_SELF_TESTS
        if (command == "livedesktopselftest") { await Host.TestLiveDesktopView(o.Flag("native")); return 0; }
        if (command == "livedesktopframeselftest") { await Host.TestLiveDesktopFrames(); return 0; }
#endif
        if (command == "live-view") return await RunLiveDesktop(o);
        if (command == "codex-check")
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var endpoint = CodexAgentBridge.Endpoint(o);
            string thread = o.Get("codex-thread", Environment.GetEnvironmentVariable("CODEX_THREAD_ID") ?? "");
            await using var bridge = new CodexAgentBridge(thread);
            bool alerts = o.Flag("inbox-alerts");
            await bridge.Connect(endpoint, CodexAgentBridge.Token(o), deadline.Token, inspectOnly: true, inboxAlerts: alerts);
            if (alerts)
            {
                var state = await bridge.InspectInboxReadState(deadline.Token);
                Print(new { thread, durableReadState = true, unread = state.Unread,
                    loadedInSelectedServer = state.LoadedInSelectedServer, transport = endpoint.Scheme });
            }
            else Print(new { thread, loadedInSelectedServer = true, hostConnected = false, controlAcquired = false });
            return 0;
        }
        if (command == "agent-session")
        {
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            try { await AgentSessionCli.Run(await ResolveRemoteConnection(o, stop.Token), o, stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            return 0;
        }
        if (command == "audio-compare")
        {
            string session = o.Required("session"), output = o.Required("out");
            _ = o.Required("machine");
            using var capture = new CancellationTokenSource(TimeSpan.FromSeconds(o.Int("timeout", 60)));
            await using var target = await Remote.Open(await ResolveRemoteConnection(o, capture.Token), capture.Token);
            if (target.ControlChallenge is not { } challenge)
                throw new InvalidOperationException("The Host must support verified Nest access for audio diagnostics.");
            var proof = await NestCli.ControlProof(session, challenge, capture.Token)
                ?? throw new InvalidOperationException("Nest could not verify this account for the selected Host.");
            if (target.SupportsCliActivity) await target.Call(new Request(ViewerRegistry.Register,
                Text: Environment.UserName, ClientKind: "cli", ControlProof: proof), capture.Token);
            await target.SaveAudioComparison(output, proof, capture.Token);
            Print(new { comparisonFile = Path.GetFullPath(output) });
            return 0;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(o.Int("timeout",
            o.Flag("request-control") ? 45 : command is "send-file" or "save-file" or "handoff-file" or "nest-agent-send-file" or "nest-agent-save-file" or "nest-agent-watch" ? 3600 : 15)));
        if (command == "time-check")
        {
            await using var target = await Remote.Open(await ResolveRemoteConnection(o, timeout.Token), timeout.Token);
            if (target.SupportsViewerPresence && target.SupportsCliActivity) await RegisterCli(target, o, "cli", timeout.Token);
            var mediaClock = await target.CheckMediaClock(timeout.Token);
            var host = await target.CheckPublicTime(timeout.Token);
            Print(new { viewer = await PublicTimeCheck.Run(timeout.Token), host, hostSupported = target.SupportsPublicTimeCheck,
                mediaRoundTripMs = mediaClock is null ? (double?)null : TimeSpan.FromTicks(mediaClock.RoundTripTicks).TotalMilliseconds });
            return 0;
        }
        if (command.StartsWith("nest-", StringComparison.Ordinal))
        {
            await NestCli.Run(command, o, timeout.Token);
            return 0;
        }
        if (JobRunner.IsJobOperation(command))
        {
            var lease = NestCli.ReadLease(o.Required("lease-file"));
            var connection = await ResolveRemoteConnection(o, timeout.Token, lease.HostId);
            if (!connection.Cloud.Any(endpoint => endpoint.HostId == lease.HostId))
                throw new ArgumentException("The reservation and pairing identify different machines.");
            var job = new JobRequest(lease.Id, command == "job-tasks" ? Guid.Empty : Guid.Parse(o.Required("id")),
                command == "job-start" ? o.Required("name") : null);
            await using var runner = await Remote.Open(connection, timeout.Token);
            var result = await runner.Call(new Request(command, Job: job), timeout.Token);
            if (command == "job-status" && o.Has("out"))
                await File.WriteAllTextAsync(o.Required("out"), result.GetRawText(), timeout.Token);
            Print(result);
            return 0;
        }
        if (command is UserHandoff.Info or UserHandoff.Send or UserHandoff.Status)
        {
            try
            {
                await using var handoff = await Remote.Open(await ResolveRemoteConnection(o, timeout.Token), timeout.Token);
                if (handoff.SupportsCliActivity) await RegisterCli(handoff, o, "cli", timeout.Token);
                if (command == UserHandoff.Info) Print(await handoff.GetHandoffTarget(timeout.Token));
                else
                {
                    string? path = command == UserHandoff.Send ? Path.GetFullPath(o.Required("path")) : null;
                    var offer = new UserHandoffRequest(o.Required("target"), uint.Parse(o.Required("user-session")),
                        o.Required("user-sid"), o.Required("destination"), path is null ? o.Required("name") : Path.GetFileName(path),
                        long.Parse(o.Required("length")), o.Required("sha256"), Guid.Parse(o.Required("id")));
                    if (command == UserHandoff.Status) Print(await handoff.GetHandoffStatus(offer, timeout.Token));
                    else
                    {
                        var progress = new HandoffCliProgress(offer.Id, offer.Length);
                        progress.Stage("validating_source", 0);
                        Print(await handoff.SendHandoffFile(path!, offer, progress, timeout.Token));
                    }
                }
                return 0;
            }
            catch (HandoffException ex)
            {
                Console.WriteLine(JsonSerializer.Serialize(new Reply(false, ex.Message, new { code = ex.Code, delivery = ex.Delivery }), Wire.Json));
                return 1;
            }
        }
        if (command is "files" or "send-file" or "save-file")
        {
            await using var files = await Remote.Open(await ResolveRemoteConnection(o, timeout.Token), timeout.Token);
            if (files.SupportsCliActivity) await RegisterCli(files, o, "cli", timeout.Token);
            switch (command)
            {
                case "files": Print(await files.ListFiles(timeout.Token)); break;
                case "send-file":
                    await files.UploadFile(o.Required("path"), null, timeout.Token);
                    Print(new { sent = true }); break;
                case "save-file":
                    await files.DownloadFile(o.Required("name"), o.Required("out"), null, timeout.Token);
                    Print(new { saved = true }); break;
            }
            return 0;
        }
        if (command == "audio-restart-baseline")
        {
            await AudioRestartBaseline(o, timeout.Token);
            return 0;
        }
        if (command == "audio-restart-check")
        {
            await AudioRestartLiveCheck(o, timeout.Token);
            return 0;
        }
        if (command == "text-focus")
        {
            await using var observer = await Remote.Open(await ResolveRemoteConnection(o, timeout.Token), timeout.Token);
            if (observer.SupportsCliActivity) await RegisterCli(observer, o, "cli", timeout.Token);
            Print(new { supported = observer.SupportsTextFocus, textFocus = await observer.InspectTextFocus(timeout.Token) });
            return 0;
        }
        var request = command switch
        {
            "status" => new Request("status"),
            "secure-attention" => new Request(SecureAttention.Operation),
            "update-host" => new Request(BrdHostAbout.UpdateOperation),
            "restart-host" => new Request(BrdHostAbout.RestartOperation),
            "audio-restart" => new Request(AudioCapture.RestartOperation),
            "screenshot" => new Request(o.Flag("focused-window") ? "screenshot-focused" : "screenshot",
                Quality: o.Int("quality", 65), Width: o.Int("width", 1600)),
            "move" => new Request("move", X: o.RequiredInt("x"), Y: o.RequiredInt("y")),
            "click" => new Request("click", X: o.RequiredInt("x"), Y: o.RequiredInt("y"), Button: o.Get("button", "left")),
            "drag" => new Request(DragGesture.Start, X: o.RequiredInt("x"), Y: o.RequiredInt("y")),
            "scroll" => new Request("scroll", Delta: o.RequiredInt("delta")),
            "key" => new Request("key", Text: o.Required("keys")),
            "text" => new Request("text", Text: o.Has("text-file") ? File.ReadAllText(o.Required("text-file")) : o.Required("text")),
            _ => throw new ArgumentException("Unknown command. Run brd help.")
        };
        if (command == "screenshot") o.Required("out");
        if (o.Flag("request-control") && command is not ("move" or "click" or "drag" or "scroll" or "key" or "text"))
            throw new ArgumentException("Use --request-control with a desktop input command.");
        if (o.Has("modifiers"))
            request = ModifiedClick.Apply(request, o.Required("modifiers").Split(['+', ','], StringSplitOptions.TrimEntries));
        var dragEnd = command == "drag" ? new Point(o.RequiredInt("to-x"), o.RequiredInt("to-y")) : Point.Empty;
        if (o.Has("image-metadata"))
        {
            if (command is not ("move" or "click" or "drag"))
                throw new ArgumentException("Use --image-metadata with move, click or drag.");
            var image = DesktopImageGeometry.Read(o.Required("image-metadata"));
            var point = image.Map(request.X, request.Y);
            request = request with { X = point.X, Y = point.Y, PictureZoomRevision = image.PictureZoomRevision };
            if (command == "drag") dragEnd = image.Map(dragEnd.X, dragEnd.Y);
        }
        string? agent = o.Has("agent") ? o.Required("agent") : null;
        if (agent is not (null or "codex")) throw new ArgumentException("Use --agent codex to identify Codex input.");
        await using var remote = await Remote.Open(await ResolveRemoteConnection(o, timeout.Token), timeout.Token);
        if (remote.SupportsViewerPresence && (agent is not null || remote.SupportsCliActivity))
            await RegisterCli(remote, o, agent ?? "cli", timeout.Token);
        if (command == "drag" && !remote.SupportsDrag) throw new InvalidOperationException("This host needs an update to support dragging.");
        if (command == "audio-restart" && !remote.SupportsAudioRestart) throw new InvalidOperationException("Update this Host to support shared audio restart.");
        if (command == "restart-host" && !remote.SupportsHostRestart) throw new InvalidOperationException("Update this Host to 1.0.85.17 or later to support remote host restart.");
        ModifiedClick.RequireSupport(request, remote.SupportsModifiedClick);
        if (o.Flag("request-control"))
            await RequestCliControl(remote, o, timeout.Token);
        else if (remote.SupportsControlLease && command is not ("status" or "screenshot"))
            await remote.Call(new Request(ControlLease.Claim), timeout.Token);
        var data = command == "drag"
            ? await DragGesture.Send(request, dragEnd, step => remote.Call(step, timeout.Token))
            : await remote.Call(request, timeout.Token);
        if (command == "screenshot")
        {
            var frame = data.Deserialize<Frame>(Wire.Json)!;
            var path = Path.GetFullPath(o.Required("out"));
            var bytes = Convert.FromBase64String(frame.Jpeg);
            await File.WriteAllBytesAsync(path, bytes, timeout.Token);
            Print(new { path, bytes = bytes.Length, frame.Width, frame.Height, frame.SourceWidth, frame.SourceHeight, frame.OriginX, frame.OriginY, frame.CaptureMs, frame.Sequence });
        }
        else Print(data);
        return 0;
    }
    internal static Task<Connection> ResolveRemoteConnection(Options options, CancellationToken ct, string? reservedHost = null, bool identitySession = false)
    {
        if (options.Has("protected-connection"))
        {
            if ((options.Has("session") && !identitySession) || options.Has("connection") || options.Has("guest-connection") || reservedHost is not null)
                throw new ArgumentException("Use one connection source.");
            var paired = PrivateNestFile.Read<Connection>(options.Required("protected-connection"), 16384)
                ?? throw new ArgumentException("Protected connection not found.");
            return Task.FromResult(options.Has("session") ? NestCli.WithConnectionActivity(paired, options.Required("session"),
                machine: options.Has("machine") ? options.Required("machine") : null) : paired);
        }
        if (options.Has("guest-connection"))
        {
            if (options.Has("session") || options.Has("connection") || reservedHost is not null)
                throw new ArgumentException("Use a guest connection on its own for desktop access.");
            return Task.FromResult(NestCli.GuestConnection(options.Required("guest-connection")));
        }
        if (!options.Has("session")) return Task.FromResult(LoadConnection(options.Required("connection")));
        if (options.Has("connection")) throw new ArgumentException("Use either a pairing file or a Nest session.");
        if (reservedHost is not null && options.Has("machine") && options.Required("machine") != reservedHost)
            throw new ArgumentException("The reservation identifies a different machine.");
        return NestCli.AssignedConnection(options.Required("session"), reservedHost ?? options.Required("machine"), ct);
    }

    private static async Task RunJobHost(string command, Options options)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Run the job host under a standard Windows account.");
        string directory = Path.GetFullPath(options.Required("state"));
        string settingsPath = Path.Combine(directory, "host.json");
        if (command == "jobs-init")
        {
            if (Directory.Exists(directory)) throw new IOException("Choose a new job runner state directory.");
            string enrollment = Path.GetFullPath(options.Required("enrollment"));
            var hosts = CloudTransport.ReadHostEndpoints(enrollment);
            if (hosts is not [var endpoint]) throw new ArgumentException("Supply one Nest host enrollment.");
            endpoint.Validate();
            string staged = directory + "." + Guid.NewGuid().ToString("N") + ".pending";
            try
            {
                var settings = Identity.Create(staged, options.Int("port", 47993));
                File.Copy(CloudTransport.SettingsPath(enrollment), CloudTransport.SettingsPath(staged));
                File.Copy(Path.Combine(enrollment, "cloud-viewers.json"), Path.Combine(staged, "cloud-viewers.json"));
                var pairing = CloudTransport.IncludeCloud(new Connection("127.0.0.1", settings.Port, settings.Fingerprint, settings.Token), staged);
                if (pairing.Cloud is not [var viewer] || viewer.HostId != endpoint.HostId || viewer.Url != endpoint.Url)
                    throw new InvalidDataException("The viewer enrollment must match the host enrollment.");
                Directory.Move(staged, directory);
                Print(new { settings.Port, machine = endpoint.HostId });
            }
            finally
            {
                if (Directory.Exists(staged))
                {
                    foreach (var file in Directory.EnumerateFiles(staged)) File.Delete(file);
                    Directory.Delete(staged);
                }
            }
            return;
        }
        if (!File.Exists(settingsPath)) throw new IOException("Initialize the job runner with jobs-init first.");
        if (command == "jobs-export")
        {
            var config = Identity.Create(directory, 47993);
            var connection = CloudTransport.IncludeCloud(new Connection(options.Get("address", "127.0.0.1"),
                config.Port, config.Fingerprint, config.Token), directory);
            Identity.ExportConnection(connection with { Route = "cloud" }, options.Required("out"), requireAdministrator: false);
            Print(new { path = Path.GetFullPath(options.Required("out")) });
            return;
        }
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            using var instance = new FileStream(Path.Combine(directory, "runner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 4096, FileOptions.DeleteOnClose);
            await using var jobs = JobRunner.Open(directory, options.Required("tasks"));
            var host = new Host(directory, IPAddress.Parse(options.Get("listen", "127.0.0.1")), false, false, false,
                false, null, jobs);
            await host.Run(stop.Token, Console.Error.WriteLine);
        }
        finally { Console.CancelKeyPress -= cancel; }
    }
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern nint GetConsoleWindow();

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList(uint[] lpdwProcessList, uint dwProcessCount);

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    private static void DetachConsoleForGui()
    {
        try
        {
            var hwnd = GetConsoleWindow();
            if (hwnd != 0)
            {
                // Only hide the console window if this process is the sole owner of it;
                // never hide a shared interactive terminal (PowerShell / cmd.exe).
                uint[] pids = new uint[4];
                uint attached = GetConsoleProcessList(pids, (uint)pids.Length);
                if (attached <= 1)
                    ShowWindow(hwnd, 0);
            }
            FreeConsole();
        }
        catch { }
    }

    private static int RunCrsResourcesPanelApp(CrsPanelSession session, int supervisorPid, bool startHidden = false)
    {
        if (!string.IsNullOrWhiteSpace(session.Theme) || session.Dark.HasValue)
        {
            var existingTheme = CrsResourceSecretStore.TryLoadUiTheme();
            CrsResourceSecretStore.SaveUiTheme(
                !string.IsNullOrWhiteSpace(session.Theme) ? session.Theme : existingTheme?.Theme,
                session.Dark ?? existingTheme?.Dark ?? true);
        }

        string wakeEventName = TrayIconLease.UserSessionName("CrsResources.Show");
        string instanceMutexName = TrayIconLease.UserSessionName("CrsResources.Instance");
        string sessionPipeName = TrayIconLease.UserSessionName("CrsResources.Session").Replace('\\', '_');
        using var mutex = new Mutex(true, instanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Forward the freshly piped CRS session (updated Bearer token / hostId / theme) to the running panel.
            try
            {
                using var pipeClient = new System.IO.Pipes.NamedPipeClientStream(".", sessionPipeName, System.IO.Pipes.PipeDirection.Out,
                    System.IO.Pipes.PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
                pipeClient.Connect(600);
                HostResourceBridge.VerifyTrustedPipeServer(pipeClient);
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(session, Wire.Json);
                pipeClient.Write(bytes, 0, bytes.Length);
                pipeClient.Flush();
            }
            catch { }
            if (!startHidden)
            {
                try
                {
                    using var wake = EventWaitHandle.OpenExisting(wakeEventName);
                    wake.Set();
                }
                catch { }
            }
            return 0;
        }

        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, wakeEventName);
        using var context = new ApplicationContext();
        using var pipeCts = new CancellationTokenSource();
        CrsPanelSession currentSession = session;
        ResourcesForm? window = null;
        void ShowPanel()
        {
            if (window is { IsDisposed: false })
            {
                var updatedTheme = CrsResourceSecretStore.TryLoadUiTheme();
                if (updatedTheme is not null)
                    window.ApplyCrsTheme(updatedTheme.Theme, updatedTheme.Dark);
                AppTray.ShowWindow(window);
                return;
            }
            window = new ResourcesForm(Volatile.Read(ref currentSession));
            window.FormClosing += (_, e) =>
            {
                if (e.CloseReason != CloseReason.UserClosing) return;
                if (supervisorPid > 0)
                {
                    e.Cancel = true;
                    window.Hide();
                    return;
                }
                context.ExitThread();
            };
            window.FormClosed += (_, _) => window = null;
            window.Show();
            window.Activate();
        }

        Task pipeTask = Task.Run(async () =>
        {
            while (!pipeCts.IsCancellationRequested)
            {
                try
                {
                    var pipeSecurity = new System.IO.Pipes.PipeSecurity();
                    pipeSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    pipeSecurity.AddAccessRule(new System.IO.Pipes.PipeAccessRule(
                        new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                        System.IO.Pipes.PipeAccessRights.FullControl,
                        System.Security.AccessControl.AccessControlType.Deny));
                    var me = WindowsIdentity.GetCurrent().User;
                    if (me is not null)
                    {
                        pipeSecurity.AddAccessRule(new System.IO.Pipes.PipeAccessRule(
                            me,
                            System.IO.Pipes.PipeAccessRights.FullControl,
                            System.Security.AccessControl.AccessControlType.Allow));
                    }
                    using var server = System.IO.Pipes.NamedPipeServerStreamAcl.Create(
                        sessionPipeName,
                        System.IO.Pipes.PipeDirection.In,
                        1,
                        System.IO.Pipes.PipeTransmissionMode.Byte,
                        System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly | System.IO.Pipes.PipeOptions.FirstPipeInstance,
                        4096,
                        4096,
                        pipeSecurity);
                    await server.WaitForConnectionAsync(pipeCts.Token).ConfigureAwait(false);
                    using var ms = new MemoryStream();
                    byte[] buf = new byte[4096];
                    int total = 0;
                    while (total < CrsBridge.MaxStdinConnectionBytes)
                    {
                        int n = await server.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, CrsBridge.MaxStdinConnectionBytes - total)), pipeCts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        ms.Write(buf, 0, n);
                        total += n;
                    }
                    var updated = JsonSerializer.Deserialize<CrsPanelSession>(ms.ToArray(), Wire.Json);
                    if (updated is not null &&
                        !string.IsNullOrWhiteSpace(updated.CrsUrl) &&
                        !string.IsNullOrWhiteSpace(updated.Token) &&
                        !string.IsNullOrWhiteSpace(updated.Email))
                    {
                        Volatile.Write(ref currentSession, updated);
                        var w = window;
                        if (w is { IsDisposed: false, IsHandleCreated: true })
                            try { w.BeginInvoke(() => { if (!w.IsDisposed) w.UpdateCrsSession(updated); }); } catch { }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    try { await Task.Delay(250, pipeCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        });

        DateTime lastThemeWriteUtc = File.Exists(CrsResourceSecretStore.UiThemePath)
            ? File.GetLastWriteTimeUtc(CrsResourceSecretStore.UiThemePath)
            : DateTime.MinValue;
        using var timer = new System.Windows.Forms.Timer { Interval = 350 };
        timer.Tick += (_, _) =>
        {
            if (showSignal.WaitOne(0)) ShowPanel();
            if (window is { IsDisposed: false } && File.Exists(CrsResourceSecretStore.UiThemePath))
            {
                try
                {
                    var writeUtc = File.GetLastWriteTimeUtc(CrsResourceSecretStore.UiThemePath);
                    if (writeUtc != lastThemeWriteUtc)
                    {
                        lastThemeWriteUtc = writeUtc;
                        var updatedTheme = CrsResourceSecretStore.TryLoadUiTheme();
                        if (updatedTheme is not null)
                            window.ApplyCrsTheme(updatedTheme.Theme, updatedTheme.Dark);
                    }
                }
                catch { }
            }
            if (!IsSupervisorProcessAlive(supervisorPid))
                context.ExitThread();
        };
        timer.Start();
        if (!startHidden) ShowPanel();
        Application.Run(context);
        try { pipeCts.Cancel(); } catch { }
        try { pipeTask.Wait(500); } catch { }
        if (window is { IsDisposed: false }) window.Close();
        return 0;
    }

    private static bool IsSupervisorProcessAlive(int supervisorPid)
    {
        if (supervisorPid <= 0) return true;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(supervisorPid);
            try { return !proc.HasExited; }
            catch (System.ComponentModel.Win32Exception)
            {
                // Non-admin user inspecting a LocalSystem supervisor (e.g., Host-Only Windows service PID):
                // GetProcessById confirmed the PID is still active in the process table, and HasExited
                // threw Access Denied solely because the elevated service process is running.
                return true;
            }
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static int RunResourcesPanelApp(int supervisorPid, bool startHidden = false)
    {
        string wakeEventName = TrayIconLease.UserSessionName("Resources.Show");
        string instanceMutexName = TrayIconLease.UserSessionName("Resources.Instance");
        using var mutex = new Mutex(true, instanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            if (!startHidden)
            {
                try
                {
                    using var wake = EventWaitHandle.OpenExisting(wakeEventName);
                    wake.Set();
                }
                catch { }
            }
            return 0;
        }

        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, wakeEventName);
        WorkstationResourceRuntime.Shared.EnsureStarted(SessionBinaryElection.RoleHostPanel);
        try
        {
            using var context = new ApplicationContext();
            ResourcesForm? window = null;
            void ShowPanel()
            {
                if (window is { IsDisposed: false }) { AppTray.ShowWindow(window); return; }
                window = new ResourcesForm();
                window.FormClosing += (_, e) =>
                {
                    if (e.CloseReason != CloseReason.UserClosing) return;
                    bool hasActiveShares = WorkstationResourceCatalog.Load().Any(r => r.SharedWith.Length > 0);
                    bool keepAlive = supervisorPid > 0 && (hasActiveShares || WorkstationResourceRuntime.Shared.HasActiveUserSession);
                    if (keepAlive)
                    {
                        // Keep shared WireGuard resource listeners and Nest user-binding renewals alive in the background.
                        e.Cancel = true;
                        window.Hide();
                        return;
                    }
                    context.ExitThread();
                };
                window.FormClosed += (_, _) => window = null;
                window.Show();
                window.Activate();
            }

            using var timer = new System.Windows.Forms.Timer { Interval = 350 };
            timer.Tick += (_, _) =>
            {
                if (showSignal.WaitOne(0)) ShowPanel();
                if (!IsSupervisorProcessAlive(supervisorPid))
                    context.ExitThread();
            };
            timer.Start();
            if (!startHidden) ShowPanel();
            Application.Run(context);
        }
        finally
        {
            WorkstationResourceRuntime.Shared.Dispose();
            SessionBinaryElection.Relinquish();
            try { mutex.ReleaseMutex(); } catch { }
        }
        return 0;
    }

    public static void Print(object data) => Console.WriteLine(JsonSerializer.Serialize(new Reply(true, Data: data), Wire.Json));
    public const string Help = """
BetterRemoteDesktop — Windows desktop host, viewer and agent CLI

  brd ui                                      Open visible host controls (default)
  brd init [--state DIR] [--port 47990]         Create protected host identity
  brd host [--state DIR] [--listen 127.0.0.1] [--keep-awake] [--jiggle] [--share-files] [--allow-local-input]
  brd export --address VM_IP --out connection.json [--state DIR]
  brd service-export --address HOST_IP --out connection.json
  brd service-file-sharing --enabled true|false
  brd service-local-input-lock --enabled true|false
  brd service-audio-compare --out FILE.zip     Record 12 seconds of existing Opus audio (Host administrator)
  brd service-audio-diagnostics --op arm --username NAME [--machine ID --minutes 120]
  brd service-audio-diagnostics --op status|disarm
  brd service-video-native-trial --op arm [--minutes 60] | --op status | --op disarm
  brd service-secure-attention                 Configure required remote Ctrl+Alt+Delete policy (administrator)
  brd view --connection connection.json
  brd status --connection connection.json
  brd time-check [--connection connection.json | --session FILE --machine ID]
  brd audio-compare --session FILE --machine ID --out FILE.zip
  brd audio-restart --session FILE --machine ID  Restart shared capture; connected audio viewers stay subscribed
  brd restart-host --session FILE --machine ID   Restart the Host worker process (Host 1.0.85.17+)
  brd screenshot --connection connection.json --out screen.jpg [--width 1600] [--quality 65] [--focused-window]
  brd live-view --connection connection.json --out latest.jpg [--width 960] [--duration SECONDS] [--text-focus]
  brd move --connection connection.json --x 100 --y 100
  brd click --connection connection.json --x 100 --y 100 [--button left|right|middle] [--modifiers Ctrl+Shift]
  brd drag --connection connection.json --x 100 --y 100 --to-x 300 --to-y 200
      Add --request-control to ask the current controller and wait before sending input.
      Add --image-metadata FILE.json to move, click or drag to use JPEG pixel coordinates.
      Save the matching screenshot or live-view command's JSON output to FILE.json.
  brd scroll --connection connection.json --delta -120
  brd key --connection connection.json --keys Ctrl+Escape
  brd text --connection connection.json --text "hello"
  brd text --connection connection.json --text-file input.txt
      Desktop CLI activity is automatic on updated hosts; --agent codex remains an explicit label on older compatible hosts.
  brd mcp --session NEST_SESSION_FILE --machine ASSIGNED_MACHINE_ID
      Native STDIO MCP tools for Nest messaging and persistent observer/control leases. See MCP.md.
  brd codex-check --codex-url URL [--codex-thread UUID] [--inbox-alerts]
  brd agent-session --connection connection.json --codex-url ws://127.0.0.1:PORT
      [--codex-thread EXISTING_CHAT_UUID] [--codex-token-env VARIABLE] [--session NEST_SESSION_FILE]
      [--interaction-platform android]           Only for agent testing through an Android link
      Persistent JSONL control/events and same-chat Codex panel. See AGENT-SESSIONS.md.
  brd files --connection connection.json
  brd send-file --connection connection.json --path example.txt
  brd handoff-target --connection connection.json
  brd handoff-file --connection connection.json --target ID --user-session N --user-sid SID --destination inbox --id GUID --path FILE --length BYTES --sha256 HEX
  brd handoff-status --connection connection.json --target ID --user-session N --user-sid SID --destination inbox --id GUID --name FILE --length BYTES --sha256 HEX
  brd save-file --connection connection.json --name example.txt --out local-copy.txt
  brd jobs-init --state DIR --enrollment DIR [--port 47993]
  brd jobs-host --state DIR --tasks tasks.json [--listen IP]
  brd jobs-export --state DIR --out pairing.json [--address LAN_IP]
  brd nest-login|nest-register --session FILE --username NAME (--windows-credential | --password-file FILE) [--nest-url WSS_URL]
  brd nest-link-start --name DEVICE --request-file PRIVATE_FILE [--nest-url WSS_URL]
  brd nest-link-approve --session EXISTING_SESSION --name DEVICE --code CODE
  brd nest-link-claim --request-file PRIVATE_FILE --session NEW_SESSION --username EXISTING_ACCOUNT
  brd nest-import --session FILE --connection pairing.json --id GUID --name NAME
  brd seed-create --state DIR [--address LAN_IP] [--nest-url WSS_URL]
  brd nest-seed --session FILE --seed-file FILE --out pairing.json
  brd nest-seed --seed-file FILE --out guest.bin [--nest-url WSS_URL]
  brd nest-agents --session FILE [--projects CRS,BiRD]
  brd nest-job --session FILE --request-file FILE
      Read-only JSON: {"op":"job-read","agent":"OWN_AGENT_UUID","jobTag":"EXISTING_TAG"}
  brd nest-custody --session FILE --machine ID --op status|checkout|checkin [--agent-id UUID --id UUID]
  brd nest-message-receipt --session FILE --agent-id UUID --id MESSAGE_UUID [--job-tag TAG]
  brd nest-reminder --session FILE --agent-id UUID --op create --id NEW_UUID --at RFC3339 --text-file FILE [--repeat-seconds N] [--job-tag TAG]
  brd nest-reminder --session FILE --agent-id UUID --op list [--id UUID | --after CURSOR]
  brd nest-reminder --session FILE --agent-id UUID --op pause|resume|cancel --id UUID
  brd nest-agent --session FILE --request-file request.json
  brd nest-agent-watch --session FILE [--after CURSOR] [--timeout SECONDS]
  brd nest-agent-send-file --session FILE --agent-id UUID --recipient UUID --id UUID --path FILE
  brd nest-agent-save-file --session FILE --agent-id UUID --id UUID --out FILE
  brd nest-codex-agent --session FILE --agent-id UUID --codex-url URL --codex-thread UUID --accept-messages [--projects CRS,BiRD]
  brd nest-codex-alerts --session FILE --agent-id UUID --codex-url URL --codex-thread UUID
  brd nest-birdbox-alerts --session FILE --agent-id UUID --codex-thread UUID
      [--alert-health-file FILE]                Atomic watcher progress for a supervisor
  brd nest-birdbox-call --session FILE --agent-id UUID --codex-thread UUID --accept-messages
      --codex-cli-path FILE --codex-cli-sha256 HEX [--alert-health-file FILE]
  brd install-birdbox-guard --path PERSISTENT_BRD_EXE --out CODEX_HOME
      Prepare the user hook; review and trust it in Codex Settings > Hooks.
  brd status|screenshot|view|key|text|click --guest-connection guest.bin
  brd text-focus --session FILE --machine ID   Read caret and editability metadata without taking control
  brd nest-machines --session FILE [--tag testing]
  brd nest-assigned --session FILE
  brd nest-session-status --session FILE        Reuse/check an existing login without reading credentials
  brd nest-session-file-diagnostic --session FILE
      Explicit local file-read diagnosis only; no Nest request, login, vault read or token validity claim.
  brd nest-reserve --session FILE --machine ID --id GUID --lease-file FILE [--minutes 30]
  brd nest-release --session FILE --lease-file FILE
  brd job-tasks --connection pairing.json --lease-file FILE
  brd job-start --connection pairing.json --lease-file FILE --id GUID --name TASK
  brd job-status|job-cancel --connection pairing.json --lease-file FILE --id GUID
  brd ssh-shell --session FILE --machine ID --agent UUID --identity KEY [--command TEXT]
  brd ssh-sftp --session FILE --machine ID --agent UUID --identity KEY [--batch FILE]
  brd ssh-configure --python EXE --worker worker.py --host-key KEY --machine ID [--service] [--address IP|wireguard --port PORT] [--agent UUID --nest-url URL --username USER --public-key FILE --root DIR]
  brd wg-init [--state DIR] [--service]
  brd wg-configure [--wireguard-dll FILE] [--service] [--port 443] [--address HOST] [--adapter BiRD-WG] [--disable]
  brd wg-register|wg-peers|wg-revoke --session FILE [--device NAME] [--address HOST] [--port 443]
  brd wg-up --session FILE [--wireguard-dll FILE] [--device NAME] [--port 443] [--address HOST] [--adapter BiRD-WG]
  brd ssh-gateway --config FILE                OpenSSH forced command for status and approved jobs
  brd selftest [--network]                     Loopback tests, optional slow-link and outage suite
  brd clipboardselftest [--native]             Transfer checks; optional isolated native clipboard checks
  brd handoffselftest [--native]               Isolated handoff checks; optional read-only console-token check
  brd fwzjoinselftest --out DIRECTORY          Synthetic join/decoder regression (240 joins)
  brd video-check [--diagnostics]              Check codecs; diagnose exact hardware probe failures
  brd video-check --hardware-profiles          Verify hardware H.264 sizes at 15/30 FPS (local diagnostic load)
  brd capture-check [--native]                Profile capture; --native compares hardware H.264 at 480p, 720p and exact native size

Client commands emit JSON, return 0 on success and 1 on failure, and accept
--timeout SECONDS (default 15). Coordinates are original Windows desktop pixels.
Screenshot metadata includes dimensions and origin.

Explicit --listen 0.0.0.0 permits LAN connections. Use the separate service package
for access to the Windows console before sign-in. The ordinary host runs in a
signed-in desktop. Share connection.json privately because it contains a bearer
token and the pinned TLS fingerprint. Test-pattern hosts bind to loopback and
reject input.
""";
}

public sealed class Options
{
    readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
    public static Options Parse(string[] args)
    {
        var options = new Options();
        var flags = new HashSet<string> { "test-pattern", "keep-awake", "jiggle", "network", "share-files", "replace-token", "native", "hook-only",
            "focused-window", "windows-credential", "accept-messages", "guard-probe", "inbox-alerts", "request-control", "text-focus", "diagnostics", "hardware-profiles", "service", "disable", "require-pin",
            "allow-local-input", "connection-stdin", "enroll-stdin" };
        var allowed = new HashSet<string> { "state", "port", "listen", "address", "out", "connection", "timeout", "quality", "width", "duration",
            "x", "y", "to-x", "to-y", "button", "modifiers", "image-metadata", "delta", "keys", "text", "text-file", "path", "name", "supervisor", "signal", "tag",
            "enrollment", "machine-kind", "tasks", "session", "nest-url", "username", "password-file", "machine", "id", "lease-file", "minutes", "seed-file", "enabled", "guest-connection", "protected-connection", "agent", "codex-url", "codex-thread", "codex-token-env", "interaction-platform",
            "identity", "command", "batch", "python", "worker", "host-key", "public-key", "operations", "root", "days",
            "wireguard-dll", "device", "adapter", "pool", "peer-key", "peer-ip", "peer-endpoint", "peer-port",
            "projects", "request-file", "agent-id", "recipient", "after", "job-tag", "target", "user-session", "user-sid", "destination", "length", "sha256", "code", "op", "pin", "alert-health-file", "codex-cli-path", "codex-cli-sha256", "at", "repeat-seconds",
            "relay", "host-id", "parent-pid", "title" };
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) throw new ArgumentException("Expected --option, got " + args[i]);
            string key = args[i][2..];
            if (flags.Contains(key)) { options.values.Add(key, "true"); continue; }
            if (!allowed.Contains(key)) throw new ArgumentException("Unknown option: " + key);
            if (++i >= args.Length) throw new ArgumentException("Missing value for " + key);
            options.values.Add(key, args[i]);
        }
        return options;
    }
    public bool Has(string key) => values.ContainsKey(key);
    internal IEnumerable<string> Keys => values.Keys;
    public bool Flag(string key) => Get(key, "false") == "true";
    public string Get(string key, string fallback) => values.GetValueOrDefault(key, fallback);
    public string Required(string key) => values.TryGetValue(key, out var value) ? value : throw new ArgumentException("Missing --" + key);
    public int RequiredInt(string key) => int.TryParse(Required(key), out int value) ? value : throw new ArgumentException("Invalid integer: " + key);
    public int Int(string key, int fallback) => Has(key) ? RequiredInt(key) : fallback;
}
