using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BetterRemoteDesktop.Setup;

internal static partial class Program
{
    private const string Title = "BiRD Setup";
    private static bool HostOnly => typeof(Program).Assembly.GetManifestResourceInfo("BiRD.HostOnly.zip") is not null;
    private static bool ClientSetup => typeof(Program).Assembly.GetManifestResourceInfo("BiRD.ClientSetup.zip") is not null;
    private static bool NestSetup => typeof(Program).Assembly.GetManifestResourceInfo("BiRD.NestSetup.zip") is not null;
    private static readonly string[] HostEntries =
        ["Install-BRDHostOnly.ps1", "Install-BRDService.ps1", "Update-BRDService.ps1", "Enable-BRDLocalNetwork.ps1", "Host/brd.exe", "Host/brd.dll", "Host/brd.runtimeconfig.json",
            "HostTray/Show-BRDHostOnlyTray.ps1", "HostTray/BiRD.ico", "HostTray/WorkerHandoff.txt", "HostTray/Get-BRDCodexHandoff.ps1",
            "HostTray/TrayActivityDisplay.cs"];
    private static readonly string[] RequiredEntries =
    [
        "Install-BRDSuite.ps1", "Client/Install-BRDService.ps1", "Client/Tray/brd-client.exe",
        "Client/Update-BRDService.ps1", "Client/Host/brd.exe", "Client/Host/brd.runtimeconfig.json"
    ];
    private static readonly string[] NestEntries =
        ["Nest/Install-BRDEndpoint.ps1", "Nest/App/brd-endpoint.exe", "Nest/Nest.ico",
            "Nest/New-BRDNestShortcut.ps1", "Nest/Open-BRDNestMonitor.ps1"];

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (HostOnly && args is ["--verify-public-deployment"])
            {
                using var self = File.OpenRead(Environment.ProcessPath!);
                if (DeploymentEnvelope.Read(self) is not null) throw new InvalidDataException("A private ticket is not a public download.");
                _ = PublicHostBootstrap.ReadFromExecutableOrSidecar(Environment.ProcessPath!)
                    ?? throw new InvalidDataException("This installer has no Nest routing metadata.");
                Console.WriteLine("Public Host Only setup verified; fresh installs request Nest approval.");
                return 0;
            }
            if (HostOnly && args is ["--prepare-public-deployment", "--nest-relay", var relay, "--out", var destination])
            {
                var bootstrap = new PublicHostBootstrap(1, relay); bootstrap.Validate();
                string target = Path.GetFullPath(destination);
                using var self = File.OpenRead(Environment.ProcessPath!);
                if (DeploymentEnvelope.Read(self) is not null || PublicHostBootstrap.ReadFromExecutableOrSidecar(Environment.ProcessPath!) is not null)
                    throw new InvalidDataException("Use the generic Host Only installer as the template.");
                self.Position = 0;
                if (File.Exists(target)) throw new IOException("Choose a new public installer output file.");
                bool signed = ExecutableOverlay.IsSigned(self);
                self.Position = 0;
                string pending = target + "." + Guid.NewGuid().ToString("N") + ".partial";
                try
                {
                    using (var preparedFile = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    {
                        self.CopyTo(preparedFile);
                        if (!signed) bootstrap.Append(preparedFile);
                        preparedFile.Flush(true);
                        if (!signed && PublicHostBootstrap.Read(preparedFile) != bootstrap) throw new IOException("Public setup verification failed.");
                    }
                    if (signed)
                    {
                        string sidecar = Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target) + ".bootstrap.json");
                        bootstrap.WriteSidecar(sidecar);
                    }
                    File.Move(pending, target);
                    if (signed && PublicHostBootstrap.ReadFromExecutableOrSidecar(target) != bootstrap)
                        throw new IOException("Public setup sidecar verification failed.");
                }
                finally { File.Delete(pending); }
                Console.WriteLine(signed
                    ? "Public Host Only setup prepared with sidecar metadata (Authenticode signature preserved). Enrollment still requires Nest approval."
                    : "Public Host Only setup prepared. Enrollment still requires Nest approval.");
                return 0;
            }
            if (args is ["--verify-diagnostics"]) { VerifyDiagnostics(); return 0; }
            if (args.Contains("--diagnostics")) return RunDiagnostics(args);
            if (args is ["--verify-payload"])
            {
                using var payload = OpenPayload();
                foreach (var entry in payload.Entries)
                {
                    using var file = entry.Open();
                    file.CopyTo(Stream.Null);
                }
                if (HostOnly) { _ = EmbeddedTicket(); _ = PublicHostBootstrap.ReadFromExecutableOrSidecar(Environment.ProcessPath!); }
                if (NestSetup) VerifyNestOptions();
                return 0;
            }
            if (HostOnly)
            {
                if ((args.Length == 0 || args is ["--interactive"]) && Environment.UserInteractive && !WindowsIdentity.GetCurrent().IsSystem)
                {
                    ApplicationConfiguration.Initialize();
                    using var choice = HostActionDialog();
                    return choice.ShowDialog() switch
                    {
                        DialogResult.OK => RunDiagnostics(["--diagnostics"]),
                        DialogResult.Yes => RunHostOnly(choice.Tag is CheckBox { Checked: true }
                            ? ["--install", "--interactive", "--enable-local"] : ["--install", "--interactive"]),
                        _ => 0
                    };
                }
                return RunHostOnly(args);
            }

            ApplicationConfiguration.Initialize();
            var selection = args.Length == 0 ? ChooseComponents() : Selection.Parse(args);
            if (selection is null) return 0;
            ValidatePackageSelection(selection);
            if (args.Length == 0 && selection.Nest)
            {
                using var existingNest = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\BetterRemoteDesktopEndpoint");
                if (existingNest is null)
                {
                    selection = ChooseNestAddress(selection);
                    if (selection is null) return 0;
                }
            }
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                var launch = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
                foreach (var argument in selection.Arguments()) launch.ArgumentList.Add(argument);
                using var elevated = Process.Start(launch);
                if (elevated is null) throw new InvalidOperationException("Could not start the administrator installer.");
                elevated.WaitForExit();
                if (elevated.ExitCode == 0 && selection.Client)
                {
                    string installedViewer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        "BiRD Suite", "Viewer", "brd-client.exe");
                    using var repair = Process.Start(new ProcessStartInfo(installedViewer, "--repair-bundle-viewer")
                    { UseShellExecute = false });
                    if (repair is null) throw new InvalidOperationException("Could not repair the Viewer shortcut for this user.");
                    repair.WaitForExit();
                    if (repair.ExitCode != 0) throw new IOException("The Viewer installed, but this user's shortcut could not be repaired.");
                }
                return elevated.ExitCode;
            }

            var output = Install("Install-BRDSuite.ps1",
                (selection.Client ? new[] { "-Client" } : []).Concat(selection.Nest ? ["-Nest"] : [])
                    .Concat(selection.Host ? ["-HostService"] : [])
                    .Concat(selection.NestAddress is { } address ? ["-NestPublicAddress", address] : [])
                    .Concat(selection.UseCaddy ? ["-UseCaddy"] : [])
                    .Concat(selection.EnableAgentic ? ["-EnableAgentic"] : [])
                    .Concat(selection.EnableMediaHub ? ["-EnableMediaHub"] : []));
            if (selection.Client)
            {
                // Also reconcile when the installer was already elevated in
                // this user's session, rather than only in its UAC parent.
                string viewer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "BiRD Suite", "Viewer", "brd-client.exe");
                using var repair = Process.Start(new ProcessStartInfo(viewer, "--repair-bundle-viewer") { UseShellExecute = false });
                if (repair is null) throw new IOException("Could not repair this user's Viewer shortcuts.");
                repair.WaitForExit();
                if (repair.ExitCode != 0) throw new IOException("The Viewer installed, but this user's shortcuts could not be repaired.");
            }
            MessageBox.Show(output, Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return 1; }
        catch (Exception ex)
        {
            if (HostOnly)
            {
                Console.Error.WriteLine(ex.Message);
                if (args is not ["--verify-payload"] && (HostOnlyInteractive(args) ||
                    (args.Contains("--diagnostics") && !args.Contains("--quiet") && Environment.UserInteractive)))
                    MessageBox.Show(ex.Message, "BiRD Host Only", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            else if (args is not ["--verify-payload"])
                MessageBox.Show(ex.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static int RunHostOnly(string[] args)
    {
        var options = new List<string>();
        bool interactive = HostOnlyInteractive(args);
        string? ticket = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--ticket" when ticket is null && i + 1 < args.Length:
                    ticket = Path.GetFullPath(args[++i]);
                    break;
                case "--cloud-only" when options.Count == 0:
                    options.Add("-CloudOnly");
                    break;
                case "--enable-local":
                    options.Add("-EnableLocal");
                    break;
                case "--interactive":
                case "--install":
                case "--quiet":
                    break;
                default: throw new ArgumentException("Use --install, --ticket <path>, --cloud-only, --enable-local, --interactive, --quiet, or --diagnostics.");
            }
        }
        if (options.Contains("-CloudOnly") && options.Contains("-EnableLocal")) throw new ArgumentException("Choose Cloud Only or Enable local connections.");
        byte[]? embedded = ticket is null ? EmbeddedTicket() : null;
        if (ticket is null && embedded is null)
        {
            string adjacent = Path.Combine(AppContext.BaseDirectory, "bird-ticket.json");
            if (File.Exists(adjacent)) ticket = adjacent;
        }
        PublicHostBootstrap? publicSetup = null;
        if (ticket is null && embedded is null)
            publicSetup = PublicHostBootstrap.ReadFromExecutableOrSidecar(Environment.ProcessPath!);
        using var installedHost = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\BetterRemoteDesktop");
        // An ordinary update retains this machine's existing Nest and identity.
        publicSetup = publicSetup?.ForInstall(installedHost is not null, ticket is not null || embedded is not null);
        if (ticket is null && embedded is null && publicSetup is null && interactive)
        {
            if (installedHost is null)
            {
                using var choose = new OpenFileDialog { Title = "Select the deployment ticket issued by your Nest", Filter = "Nest deployment ticket (*.json)|*.json", CheckFileExists = true };
                if (choose.ShowDialog() != DialogResult.OK) return 0;
                ticket = Path.GetFullPath(choose.FileName);
            }
        }
        if (ticket is not null) options.AddRange(["-EnrollmentFile", ticket]);
        if (publicSetup is not null) options.AddRange(["-NestRelay", publicSetup.Relay]);
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            if (!interactive) throw new UnauthorizedAccessException("Run BiRD Host Only as LocalSystem or from an elevated shell.");
            var launch = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (string arg in args.Length == 0 ? ["--interactive"] : args) launch.ArgumentList.Add(arg);
            if (ticket is not null && !args.Contains("--ticket")) { launch.ArgumentList.Add("--ticket"); launch.ArgumentList.Add(ticket); }
            using var elevated = Process.Start(launch) ?? throw new IOException("Could not start the administrator installer.");
            elevated.WaitForExit();
            return elevated.ExitCode;
        }
        string output = Install("Install-BRDHostOnly.ps1", options, embedded);
        Console.WriteLine(output);
        if (interactive) MessageBox.Show(output, "BiRD Host Only", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }

    private static bool HostOnlyInteractive(string[] args)
    {
        if (!Environment.UserInteractive || args.Contains("--quiet")) return false;
        using var identity = WindowsIdentity.GetCurrent();
        return !identity.IsSystem && (args.Contains("--interactive") ||
            (args.Length == 0 && !Console.IsOutputRedirected && GetConsoleProcessList(new uint[2], 2) <= 1));
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);

    private static byte[]? EmbeddedTicket()
    {
        using var executable = File.OpenRead(Environment.ProcessPath!);
        return DeploymentEnvelope.Read(executable);
    }

    private static Selection? ChooseComponents()
    {
        using var form = new Form { Text = Title, ClientSize = new Size(505, 230), StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        using var existingHost = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\BetterRemoteDesktop");
        var defaults = DefaultSelection();
        var client = new CheckBox { Text = "BiRD Client", Checked = defaults.Client, AutoSize = true, Enabled = !ClientSetup };
        var host = new CheckBox { Text = "Install or update the Windows host service for remote access", AutoSize = true,
            Checked = ClientSetup && existingHost is not null,
            Margin = new Padding(22, 2, 3, 8) };
        var nest = new CheckBox { Text = "BiRD Nest relay and administrator monitor", Checked = defaults.Nest, Enabled = !NestSetup, AutoSize = true };
        var install = new Button { Text = "Install", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        buttons.Controls.AddRange([install, cancel]);
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            Padding = new Padding(14) };
        panel.Controls.Add(new Label { Text = NestSetup ? "Install or update BiRD Nest on this computer" : "Choose what to install on this computer", AutoSize = true });
        if (!NestSetup) panel.Controls.AddRange([client, host]);
        if (!ClientSetup) panel.Controls.Add(nest);
        panel.Controls.AddRange([new Label { Text = NestSetup
                ? "Includes Viewer and Host downloads for computers you enroll."
                : existingHost is not null
                ? "Updating the host briefly disconnects remote sessions." : "Setup creates desktop shortcuts for the components you select.",
            AutoSize = true, Margin = new Padding(3, 12, 3, 9) }, buttons]);
        client.CheckedChanged += (_, _) => { host.Enabled = client.Checked; install.Enabled = client.Checked || nest.Checked; };
        nest.CheckedChanged += (_, _) => install.Enabled = client.Checked || nest.Checked;
        form.Controls.Add(panel);
        form.AcceptButton = install;
        form.CancelButton = cancel;
        return form.ShowDialog() == DialogResult.OK ? new Selection(client.Checked, nest.Checked, client.Checked && host.Checked) : null;
    }

    private static ZipArchive OpenPayload()
    {
        string resource = HostOnly ? "BiRD.HostOnly.zip" : ClientSetup ? "BiRD.ClientSetup.zip" : NestSetup ? "BiRD.NestSetup.zip" : "BiRD.Suite.zip";
        var stream = typeof(Program).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException("Build the complete BiRD installer first.");
        var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var assemblyVersion = typeof(Program).Assembly.GetName().Version!;
        string versionText = assemblyVersion.Revision > 0 ? assemblyVersion.ToString(4) : assemblyVersion.ToString(3);
        string[] nestRequired = ["Install-BRDSuite.ps1", .. NestEntries, "Nest/App/Downloads/brd-client.exe",
            "Nest/App/Downloads/BiRD-Setup.exe", "Nest/App/Downloads/BiRD-HostOnly.exe", "Nest/App/Downloads/Preview/manifest.json",
            "Nest/App/Downloads/Preview/BiRD-MCP-" + versionText + "-win-x64.zip"];
        foreach (string name in HostOnly ? HostEntries : ClientSetup ? RequiredEntries : NestSetup ? nestRequired : [.. RequiredEntries, .. NestEntries])
        {
            if (archive.Entries.Any(entry => entry.FullName.Replace('\\', '/') == name && entry.Length > 0)) continue;
            archive.Dispose();
            throw new InvalidDataException($"Setup is missing {name}.");
        }
        if (ClientSetup && archive.Entries.Any(entry => entry.FullName.Replace('\\', '/').StartsWith("Nest/", StringComparison.OrdinalIgnoreCase)))
        {
            archive.Dispose();
            throw new InvalidDataException("The client installer must exclude Nest.");
        }
        if (NestSetup && archive.Entries.Any(entry =>
            entry.FullName.Replace('\\', '/') is var name && name != "Install-BRDSuite.ps1" &&
            !name.StartsWith("Nest/", StringComparison.Ordinal)))
        {
            archive.Dispose();
            throw new InvalidDataException("The Nest installer must contain only the Nest package and its installer.");
        }
        return archive;
    }

    private static Selection DefaultSelection() => new(!NestSetup, NestSetup, false);

    private static void ValidatePackageSelection(Selection selection)
    {
        if (ClientSetup && selection.Nest) throw new ArgumentException("This installer contains the BiRD viewer and Windows host service.");
        if (NestSetup && (!selection.Nest || selection.Client || selection.Host))
            throw new ArgumentException("This installer installs BiRD Nest. Install the Client or Host separately from Nest's downloads.");
    }

    private static void VerifyNestOptions()
    {
        if (DefaultSelection() != new Selection(false, true, false)) throw new InvalidDataException("Nest must be selected by default.");
        var selection = Selection.Parse(["--install", "--nest", "--nest-address", "nest.example.invalid", "--use-caddy", "--enable-agentic", "--enable-media-hub"]);
        ValidatePackageSelection(selection);
        if (Selection.Parse(selection.Arguments().ToArray()) != selection || !selection.EnableAgentic || !selection.EnableMediaHub)
            throw new InvalidDataException("Nest elevation arguments changed.");
        var minimal = Selection.Parse(["--install", "--nest"]);
        if (minimal.EnableAgentic || minimal.EnableMediaHub)
            throw new InvalidDataException("Agentic and GPU Media Hub must be optional and off by default.");
        MediaHubHardwareProbe.SelfTest();
        foreach (string[] invalid in new[] { new[] { "--install", "--client" }, new[] { "--install", "--client", "--nest" },
            new[] { "--install", "--client", "--nest", "--host-service" }, new[] { "--install", "--client", "--enable-agentic" },
            new[] { "--install", "--client", "--enable-media-hub" } })
        {
            try { ValidatePackageSelection(Selection.Parse(invalid)); }
            catch (ArgumentException) { continue; }
            throw new InvalidDataException("The Nest package accepted another component.");
        }
    }

    private static string Install(string script, IEnumerable<string> arguments, byte[]? embeddedTicket = null)
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string stage = Path.Combine(programFiles, "BiRD Setup-" + Guid.NewGuid().ToString("N"));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.SetOwner(administrators);
        foreach (var sid in new[] { administrators, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.CreateDirectory(stage);
        try
        {
            using (var payload = OpenPayload()) payload.ExtractToDirectory(stage);
            var launch = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-File",
                Path.Combine(stage, script) }) launch.ArgumentList.Add(arg);
            foreach (string argument in arguments) launch.ArgumentList.Add(argument);
            if (embeddedTicket is not null)
            {
                string ticket = Path.Combine(stage, "bird-ticket.json");
                File.WriteAllBytes(ticket, embeddedTicket);
                launch.ArgumentList.Add("-EnrollmentFile");
                launch.ArgumentList.Add(ticket);
            }
            using var process = Process.Start(launch) ?? throw new IOException("Could not start the BiRD component installers.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            string message = output.GetAwaiter().GetResult().Trim();
            string failure = error.GetAwaiter().GetResult().Trim();
            if (process.ExitCode != 0)
                throw new IOException(string.Join(Environment.NewLine, new[] { message, failure }.Where(s => s.Length > 0)));
            return message.Length > 0 ? message : "BiRD installation completed.";
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(stage)) == programFiles && Directory.Exists(stage) &&
                (File.GetAttributes(stage) & FileAttributes.ReparsePoint) == 0) Directory.Delete(stage, recursive: true);
        }
    }

    private sealed record Selection(bool Client, bool Nest, bool Host, string? NestAddress = null, bool UseCaddy = false, bool EnableAgentic = false, bool EnableMediaHub = false)
    {
        internal IEnumerable<string> Arguments()
        {
            yield return "--install";
            if (Client) yield return "--client";
            if (Nest) yield return "--nest";
            if (Host) yield return "--host-service";
            if (NestAddress is { } address)
            {
                yield return "--nest-address";
                yield return address;
            }
            if (UseCaddy) yield return "--use-caddy";
            if (EnableAgentic) yield return "--enable-agentic";
            if (EnableMediaHub) yield return "--enable-media-hub";
        }

        internal static Selection Parse(string[] args)
        {
            if (args.Length < 2 || args[0] != "--install")
                throw new ArgumentException("Select --install with --client, --nest, or both. --host-service is available with --client.");
            var flags = new HashSet<string>();
            string? address = null;
            for (int i = 1; i < args.Length; i++)
            {
                string arg = args[i];
                if (!flags.Add(arg)) throw new ArgumentException("Duplicate setup option.");
                if (arg == "--nest-address" && i + 1 < args.Length) address = ValidatePublicAddress(args[++i]);
                else if (arg is not ("--client" or "--nest" or "--host-service" or "--use-caddy" or "--enable-agentic" or "--enable-media-hub"))
                    throw new ArgumentException("Unknown setup option.");
            }
            var selection = new Selection(flags.Contains("--client"), flags.Contains("--nest"), flags.Contains("--host-service"),
                address, flags.Contains("--use-caddy"), flags.Contains("--enable-agentic"), flags.Contains("--enable-media-hub"));
            if ((!selection.Client && !selection.Nest) || (selection.Host && !selection.Client) ||
                (!selection.Nest && address is not null) ||
                (!selection.Nest && selection.EnableAgentic) ||
                (!selection.Nest && selection.EnableMediaHub) ||
                (selection.UseCaddy && (!selection.Nest || address is null || System.Net.IPAddress.TryParse(address, out _))))
                throw new ArgumentException("Select Client or Nest. The Windows host service requires Client.");
            return selection;
        }
    }
}
