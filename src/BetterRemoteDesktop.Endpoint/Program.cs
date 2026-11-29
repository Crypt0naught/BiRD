using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class EndpointProgram
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            string Get(string name, string fallback)
            {
                int i = Array.IndexOf(args, "--" + name);
                return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
            }
            string directory = Path.GetFullPath(Get("state", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BRD Endpoint")));
            string path = Path.Combine(directory, "endpoint.json");
            string command = args.FirstOrDefault() ?? "monitor";
            if (command == "init")
            {
                if (File.Exists(path)) throw new IOException("Endpoint already initialized.");
                if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any()) throw new IOException("Use an empty state directory.");
                Identity.ProtectDirectory(directory);
                new EndpointConfig(EndpointConfig.NewKey(), [], [], [])
                {
                    LocalOnly = args.Contains("--local-only"),
                    AgenticEnabled = args.Contains("--enable-agentic"),
                    MediaHubEnabled = args.Contains("--enable-media-hub"),
                    WebViewerEnabled = args.Contains("--enable-web-viewer")
                }.Save(path);
                Console.WriteLine("Endpoint identity created. Keep the state directory private.");
                return 0;
            }
            if (command == "enroll")
            {
                string url = Get("url", NestProtocol.DefaultRelay);
                string name = Get("name", "Host");
                string kind = Get("machine-kind", "");
                if (kind is not ("" or "vm" or "physical")) throw new ArgumentException("Machine kind must be vm or physical.");
                if (!RelayServer.ValidMachineName(name))
                    throw new ArgumentException("Use a machine name of 1–80 characters.");
                var host = new Enrollment(Guid.NewGuid().ToString("N"), name, EndpointConfig.NewKey(), EndpointConfig.NewKey(),
                    kind.Length == 0 ? null : kind, url, DateTimeOffset.UtcNow);
                var endpoint = new CloudEndpoint(Get("endpoint-name", "BiRD Nest"), url, host.Id, host.HostKey);
                endpoint.Validate();
                string output = Path.GetFullPath(Get("out", Path.Combine(directory, host.Id)));
                if (Directory.Exists(output)) throw new IOException("Choose a new enrollment output directory.");
                Identity.ProtectDirectory(output);
                File.WriteAllText(Path.Combine(output, "cloud.json"), JsonSerializer.Serialize(new CloudHostSettings([endpoint]), Wire.Json));
                File.WriteAllText(Path.Combine(output, "cloud-viewers.json"), JsonSerializer.Serialize(new CloudHostSettings([endpoint with { Key = host.ViewerKey }]), Wire.Json));
                EndpointConfig.Update(path, config => config with { Hosts = [.. config.Hosts, host] });
                Console.WriteLine($"Enrollment {host.Id} created. Refresh New Enrollments or restart Nest to load it. Transfer both files privately to the host state directory.");
                return 0;
            }
            if (command == "deployment-ticket")
            {
                string capacity = Get("capacity", "");
                string relay = Get("url", EndpointConfig.Load(path).DeploymentSettings?.Relay ?? "");
                DeploymentTickets.Issue(path, Get("out", ""), relay,
                    Get("machine-kind", "physical"), int.Parse(Get("devices", "1")), int.Parse(Get("hours", "48")),
                    capacity.Length == 0 ? null : int.Parse(capacity));
                return 0;
            }
            if (command == "key-init")
            {
                string keyFile = Path.GetFullPath(Get("key-file", Path.Combine(directory, "nest-master.key")));
                string keyId = Get("key-id", "k1");
                NestEnvelopeProtector.InitializeKeyFile(keyFile, keyId);
                Console.WriteLine($"Initialized portable Nest keyring at {keyFile} (active KeyId={keyId}).");
                return 0;
            }
            if (command == "key-migrate")
            {
                string keyFile = Path.GetFullPath(Get("key-file", Path.Combine(directory, "nest-master.key")));
                var protector = NestEnvelopeProtector.LoadFile(keyFile, allowLegacyDpapiFallback: true);
                int count = NestEnvelopeProtector.MigrateStateDirectory(directory, protector);
                Console.WriteLine($"Migrated {count} Nest state file(s) to BRDENV01 using KeyId={protector.ActiveKeyId}.");
                return 0;
            }
            if (command == "key-rotate")
            {
                string keyFile = Path.GetFullPath(Get("key-file", Path.Combine(directory, "nest-master.key")));
                string keyIdOpt = Get("key-id", "");
                var (newId, count) = NestEnvelopeProtector.RotateKey(directory, keyFile, keyIdOpt.Length == 0 ? null : keyIdOpt);
                Console.WriteLine($"Rotated Nest keyring to KeyId={newId} and re-encrypted {count} state file(s).");
                return 0;
            }
            if (command == "deployment-configure")
            {
                var settings = DeploymentTickets.Configure(path, Get("name", ""), Get("domain", ""));
                Console.WriteLine($"Nest relay {settings.Relay}");
                return 0;
            }
            if (command == "deployment-revoke")
            {
                DeploymentTickets.Revoke(path, Get("id", ""));
                return 0;
            }
            if (command == "collaboration-access")
            {
                using var adminIdentity = System.Security.Principal.WindowsIdentity.GetCurrent();
                if (!new System.Security.Principal.WindowsPrincipal(adminIdentity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                    throw new UnauthorizedAccessException("Open Nest with Administrator privileges to change collaboration permissions.");
                if (!bool.TryParse(Get("enabled", ""), out bool enabled)) throw new ArgumentException("Use --enabled true or false.");
                using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
                using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post,
                    $"http://127.0.0.1:{int.Parse(Get("admin-port", "47992"))}/admin/accounts");
                request.Headers.Authorization = new("Bearer", EndpointConfig.Load(path).AdminKey);
                request.Content = System.Net.Http.Json.JsonContent.Create(new NestAdminCommand(enabled ? "collaboration-enable" : "collaboration-disable", Get("username", "")), options: Wire.Json);
                using var response = http.SendAsync(request).GetAwaiter().GetResult();
                response.EnsureSuccessStatusCode();
                Console.WriteLine("Nest collaboration permission updated.");
                return 0;
            }
            int port = int.Parse(Get("port", "47991"));
            int adminPort = int.Parse(Get("admin-port", "47992"));
            if (port is < 1 or > 65535 || adminPort is < 1 or > 65535 || port == adminPort) throw new ArgumentException("Invalid ports.");
            if (command == "monitor")
            {
                // The executable manifest handles normal launches. Keep the same
                // requirement when a development build is opened through dotnet.
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(
                    System.Security.Principal.WindowsBuiltInRole.Administrator))
                {
                    var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath
                        ?? throw new InvalidOperationException("Nest's executable path is unavailable."))
                        { UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
                    if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
                        start.ArgumentList.Add(typeof(EndpointProgram).Assembly.Location);
                    foreach (var argument in args) start.ArgumentList.Add(argument);
                    try { using var elevated = System.Diagnostics.Process.Start(start); }
                    catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
                    return 0;
                }
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                AppAppearance.EnableClientTheme(defaultDark: false);
                Application.EnableVisualStyles();
                Application.Run(new MonitorWindow(path, adminPort));
                return 0;
            }
            if (command == "mediahubhwcheck") { Console.WriteLine(JsonSerializer.Serialize(MediaHubHardwareProbe.Probe(), Wire.Json)); return 0; }
            if (command == "android-install")
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);Application.EnableVisualStyles();AppAppearance.EnableClientTheme();
                var helper = new AndroidUsbInstaller(Get("android-dir", Path.Combine(AppContext.BaseDirectory, "Android")));
                using var dialog = new AndroidInstallWindow(helper);Application.Run(dialog);return 0;
            }
            if (command == "androidpayloadcheck")
            {
                string folder = Get("android-dir", Path.Combine(AppContext.BaseDirectory, "Android"));
                foreach (bool tv in new[] { false, true })
                {
                    var payload = AndroidPayload.Load(folder, tv);payload.Verify(folder);
                    using var apk = File.OpenRead(Path.Combine(folder, payload.Apk));
                    if (AndroidApkInfo.Read(apk) != new AndroidApkInfo(payload.Package, payload.Version, payload.VersionCode, payload.MinSdk)) throw new IOException("APK metadata does not match its packaged manifest.");
                    Console.WriteLine(JsonSerializer.Serialize(new { payload.Package, payload.Version, payload.VersionCode, payload.MinSdk, verified = true }));
                }
                return 0;
            }
            if (command == "androidusbinventory")
            {
                var installer = new AndroidUsbInstaller(Get("android-dir", Path.Combine(AppContext.BaseDirectory, "Android")));
                var devices = installer.Discover(CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { usbDevices = devices.Length, ready = devices.Count(d => d.Ready), authorizedOnlyInstall = true })); return 0;
            }
            if (command is "android-client-publish" or "android-tv-client-publish")
            {
                if (!File.Exists(path)) throw new IOException("Select this installed Nest's existing state directory.");
                string bundled = Path.Combine(AppContext.BaseDirectory, "Android");
                bool television = command == "android-tv-client-publish";
                AndroidClientStore.Publish(Get("apk", ""), bundled, directory, CancellationToken.None, television);
                var published = AndroidClientStore.Current(bundled, directory, television).Payload;
                Console.WriteLine(JsonSerializer.Serialize(new { published.Package, published.Version, published.VersionCode,
                    sha256 = published.Files.Single(f => f.Name == published.Apk).Sha256, nestRestarted = false }, Wire.Json)); return 0;
            }
#if INCLUDE_SELF_TESTS
            if (command == "wireguardselftest") { NestWireGuardSelfTest.Run(); return 0; }
            if (command == "resourceselftest") { NestResourcesSelfTest.Run(); return 0; }
            if (command == "e2eselftest")
            {
                string py = Get("python", "");
                string wk = Get("worker", "");
                NestWireGuardHttpSelfTest.Run(py.Length == 0 ? null : py, wk.Length == 0 ? null : wk).GetAwaiter().GetResult();
                return 0;
            }
            if (command == "selftest")
            {
                NestSelfTest.Run().GetAwaiter().GetResult();
                NestWireGuardSelfTest.Run();
                RelaySelfTest.Run().GetAwaiter().GetResult();
                AndroidUsbSelfTest.Run().GetAwaiter().GetResult();
                NestAndroidDownloadSelfTest.Run().GetAwaiter().GetResult();
                return 0;
            }
            if (command == "relayselftest") { RelaySelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "cloudvideoselftest") { RelaySelfTest.Run(videoOnly: true).GetAwaiter().GetResult(); return 0; }
            if (command == "relaybudgetselftest") { NestRelayBudgetSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "bandwidthselftest") { NestBandwidthSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "configurationpreview")
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); Application.EnableVisualStyles(); AppAppearance.EnableClientTheme();
                MonitorWindow.RenderConfigurationPreview(Get("out", Path.Combine(directory, "configuration-preview"))); return 0;
            }
            if (command == "nestselftest") { NestSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "tvlinkselftest") { NestTvLinkSelfTest.Run(); return 0; }
            if (command == "sessionselftest") { NestSessionSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "sessionhttpselftest") { NestSessionHttpSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "machineaccessselftest") { NestMachineAccessSelfTest.Run(); return 0; }
            if (command == "machine-management-selftest") { NestMachineManagementSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "codexpanelselftest") { CodexPanelSelfTest.Run(); return 0; }
            if (command == "agenticselftest") { NestAgenticSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "quicrelayselftest") { NestQuicRelaySelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "mediahubselftest") { NestMediaHubSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "codexpanelpreview") { MonitorWindow.RenderCodexPreview(Get("out", Path.Combine(directory, "codex-preview"))); return 0; }
            if (command == "hostmigrationselftest") { NestHostMigrationSelfTest.Run(); return 0; }
            if (command == "hostmigrationhttpselftest") { NestHostMigrationHttpSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "recentactivityselftest") { NestRecentActivitySelfTest.Run(); NestToolActivitySelfTest.Run(); return 0; }
            if (command == "updatesigningselftest") { NestUpdateSelfTest.Run(); return 0; }
            if (command == "birdseyepreview")
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); Application.EnableVisualStyles(); AppAppearance.EnableClientTheme();
                NestViewerWindow.RenderPreview(Get("out", Path.Combine(directory, "preview"))); return 0;
            }
            if (command == "machinepreview")
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); Application.EnableVisualStyles(); AppAppearance.EnableClientTheme();
                MonitorWindow.RenderMachinePreview(Get("out", Path.Combine(directory, "preview"))); return 0;
            }
            if (command == "workspacefeedpreview") { NestViewerWindow.TestWorkspaceFeeds(Get("out", Path.Combine(directory, "feed-preview"))); return 0; }
            if (command == "humanreplyselftest") { NestHumanReplySelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "workspacefeedselftest") { WorkspaceFeedSelfTest.Run(); return 0; }
            if (command == "collaborationselftest") { NestCollaborationSelfTest.Run(); return 0; }
            if (command == "reminderselftest") { NestReminderSelfTest.Run(); return 0; }
            if (command == "scopedmessageselftest") { NestScopedMessageSelfTest.Run(); return 0; }
            if (command == "workselftest") { NestWorkSelfTest.Run(); return 0; }
            if (command == "backupscheduleselftest") { NestBackupScheduleSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "backuppreview")
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); Application.EnableVisualStyles(); AppAppearance.EnableClientTheme();
                MonitorWindow.RenderBackupPreview(Get("out", Path.Combine(directory, "preview"))); return 0;
            }
            if (command == "deviceloginselftest") { NestDeviceLoginSelfTest.Run(); return 0; }
            if (command == "diagnosticsselftest") { NestDiagnosticsSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "downloadselftest") { NestDownloadSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "androidusbselftest") { AndroidUsbSelfTest.Run(Get("apk", "")).GetAwaiter().GetResult(); return 0; }
            if (command == "androidtvstoreselftest") { AndroidTvStoreSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "androiddownloadselftest") { NestAndroidDownloadSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "envelopekeyselftest") { NestEnvelopeKeySelfTest.Run(); return 0; }
            if (command == "identityselftest") { NestIdentitySelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "webviewerselftest") { NestWebViewerSelfTest.Run().GetAwaiter().GetResult(); return 0; }
            if (command == "androidusbpreview")
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); Application.EnableVisualStyles(); AppAppearance.EnableClientTheme(defaultDark: false);
                AndroidUiPreview.Run(Get("out", Path.Combine(directory, "android-preview"))); return 0;
            }
#endif
            if (command is not ("run" or "service")) throw new ArgumentException("Commands: init, enroll --url wss://DOMAIN/relay --name NAME --out DIRECTORY, run, service, monitor, selftest. Options: --state DIRECTORY --listen IP --port 47991 --admin-port 47992.");
            var proxySetting = Get("account-proxy", "");
            System.Net.IPAddress? accountProxy = null;
            if (proxySetting.Length != 0 && !System.Net.IPAddress.TryParse(proxySetting, out accountProxy))
                throw new ArgumentException("--account-proxy must be the trusted HTTPS reverse proxy's IP address.");
            async Task Run(CancellationToken ct)
            {
                PrivateNestFile.DefaultProtector = NestEnvelopeProtector.TryLoadForState(directory);
                NestBackup.ApplyPending(path);
                await using var app = new RelayServer(path).Create(Get("listen", "127.0.0.1"), port, adminPort, accountProxy);
                await app.StartAsync(ct);
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                finally { await app.StopAsync(CancellationToken.None); }
            }
            if (command == "service") NativeService.Run(Run);
            else
            {
                using var stop = new CancellationTokenSource();
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
                Run(stop.Token).GetAwaiter().GetResult();
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(args.FirstOrDefault()?.EndsWith("selftest", StringComparison.Ordinal) == true ? ex : ex.Message); return 1; }
    }
}
