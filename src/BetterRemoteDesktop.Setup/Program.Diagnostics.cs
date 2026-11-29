using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace BetterRemoteDesktop.Setup;

internal static partial class Program
{
    private static string SetupVersion => typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "unknown";
    private sealed record DiagnosticOptions(string? Output, string Computer, bool Quiet);

    private static Form HostActionDialog()
    {
        var form = new Form { Text = "BiRD Host Only · " + SetupVersion, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            StartPosition = FormStartPosition.CenterScreen, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, Font = new("Segoe UI", 10) };
        var panel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Padding = new(18),
            FlowDirection = FlowDirection.TopDown, WrapContents = false };
        panel.Controls.Add(new Label { Text = "This computer: " + Environment.MachineName, AutoSize = true });
        panel.Controls.Add(new Label { Text = "Collect diagnostics before changing an existing host.\nThe local report contains status, versions and redacted errors.\nIt is saved locally and is not uploaded.", AutoSize = true, Margin = new(3, 12, 3, 15) });
        var collect = new Button { Text = "Collect diagnostics", AutoSize = true, DialogResult = DialogResult.OK };
        var install = new Button { Text = "Install/update host", AutoSize = true, DialogResult = DialogResult.Yes };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var local = new CheckBox { Name = "enableLocal", Text = "Enable local connections during update (Private/Domain, local subnet)", AutoSize = true };
        form.Tag = local;
        panel.Controls.AddRange([collect, local, install, cancel]); form.Controls.Add(panel);
        form.AcceptButton = collect; form.CancelButton = cancel;
        return form;
    }

    private static DiagnosticOptions ParseDiagnostics(string[] args)
    {
        string? output = null, computer = null; bool quiet = false;
        var seen = new HashSet<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (!seen.Add(args[i])) throw new ArgumentException("Duplicate diagnostics option.");
            switch (args[i])
            {
                case "--diagnostics": break;
                case "--quiet": quiet = true; break;
                case "--out" when i + 1 < args.Length:
                    string supplied = args[++i];
                    if (!LocalDiagnosticPath(supplied)) throw new ArgumentException("Choose an absolute local JSON report path.");
                    output = Path.GetFullPath(supplied); break;
                case "--expected-computer" when i + 1 < args.Length: computer = args[++i]; break;
                default: throw new ArgumentException("Use --diagnostics [--out report.json] [--expected-computer NAME] [--quiet].");
            }
        }
        if (computer is { Length: 0 }) throw new ArgumentException("Supply the expected computer name.");
        return new(output, computer ?? Environment.MachineName, quiet);
    }

    private static bool LocalDiagnosticPath(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) &&
        path[1] == ':' && path[2] is '\\' or '/' && path.IndexOf(':', 2) < 0 && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private static ProcessStartInfo DiagnosticCommand(string script, string output, string computer)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string value in new[] { "-NoLogo", "-NoProfile", "-ExecutionPolicy", "RemoteSigned", "-File", script,
            "-ExpectedComputer", computer, "-OutputFile", output }) start.ArgumentList.Add(value);
        return start;
    }

    private static int RunDiagnostics(string[] args)
    {
        var options = ParseDiagnostics(args);
        if (!string.Equals(options.Computer, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("This is not the expected computer. No diagnostics were collected.");
        string? output = options.Output;
        if (output is null)
        {
            if (options.Quiet) throw new ArgumentException("Supply --out for quiet diagnostics.");
            using var save = new SaveFileDialog { Title = "Save local BiRD host diagnostics", Filter = "JSON report (*.json)|*.json",
                FileName = $"BiRD-Host-{Environment.MachineName}-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AddExtension = true };
            if (save.ShowDialog() != DialogResult.OK) return 0;
            output = Path.GetFullPath(save.FileName);
        }
        if (!LocalDiagnosticPath(output) || new DriveInfo(Path.GetPathRoot(output)!).DriveType == DriveType.Network)
            throw new ArgumentException("Choose a local JSON report path, without a network or device path.");
        if (File.Exists(output) || !Directory.Exists(Path.GetDirectoryName(output)))
            throw new ArgumentException("Choose an unused JSON report filename in an existing local folder.");
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            if (options.Quiet) throw new UnauthorizedAccessException("Run quiet diagnostics from an elevated shell.");
            var elevated = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (string value in new[] { "--diagnostics", "--out", output, "--expected-computer", options.Computer }) elevated.ArgumentList.Add(value);
            using var process = Process.Start(elevated) ?? throw new IOException("Could not start administrator diagnostics.");
            process.WaitForExit(); return process.ExitCode;
        }
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string stage = Path.Combine(programFiles, "BiRD Diagnostics-" + Guid.NewGuid().ToString("N"));
        var acl = new DirectorySecurity(); acl.SetAccessRuleProtection(true, false);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null); acl.SetOwner(administrators);
        foreach (var sid in new[] { administrators, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        FileSystemAclExtensions.CreateDirectory(acl, stage);
        try
        {
            if (Path.GetFullPath(output).StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a persistent report location outside diagnostics staging.");
            string script = Path.Combine(stage, "Read-BRDHostDiagnostics.ps1");
            using (var resource = typeof(Program).Assembly.GetManifestResourceStream("BiRD.HostDiagnostics.ps1") ?? throw new IOException("Diagnostics resource is missing."))
            using (var file = new FileStream(script, FileMode.CreateNew, FileAccess.Write)) resource.CopyTo(file);
            using var process = Process.Start(DiagnosticCommand(script, output, options.Computer)) ?? throw new IOException("Could not start the read-only diagnostic.");
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(120_000)) { process.Kill(); process.WaitForExit(); throw new IOException("Diagnostics timed out. No host update was started. Check for a partial report at:\n" + output); }
            _ = stdout.GetAwaiter().GetResult();
            string error = stderr.GetAwaiter().GetResult().Trim();
            string message = File.Exists(output) ? (process.ExitCode == 0 ? "Local diagnostics report saved:\n" : "Partial diagnostic output:\n") + output : "No diagnostics report was created. Selected location:\n" + output;
            if (process.ExitCode != 0) message += "\nCollection returned an error. No host update was started.\n" + error;
            if (!options.Quiet) MessageBox.Show(message, "BiRD host diagnostics · " + SetupVersion, MessageBoxButtons.OK,
                process.ExitCode == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            Console.WriteLine(message); return process.ExitCode;
        }
        catch (Exception ex)
        { throw new IOException("Diagnostics did not complete. No host update was started. Selected report location:\n" + output + "\n" + ex.Message, ex); }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(stage)) == programFiles && Directory.Exists(stage) &&
                (File.GetAttributes(stage) & FileAttributes.ReparsePoint) == 0) Directory.Delete(stage, recursive: true);
        }
    }

    private static void VerifyDiagnostics()
    {
        using var resource = typeof(Program).Assembly.GetManifestResourceStream("BiRD.HostDiagnostics.ps1") ?? throw new IOException("Diagnostics resource is missing.");
        using var reader = new StreamReader(resource); string script = reader.ReadToEnd();
        if (!script.Contains("#Requires -RunAsAdministrator") || !script.Contains("$OutputFile") || !script.Contains("function SafeListener"))
            throw new IOException("Diagnostics resource is incomplete.");
        var options = ParseDiagnostics(["--diagnostics", "--out", @"C:\Fixture\persistent.json", "--expected-computer", "fixture-host", "--quiet"]);
        if (!options.Quiet || options.Computer != "fixture-host" || options.Output != @"C:\Fixture\persistent.json") throw new IOException("Diagnostics option binding failed.");
        foreach (var invalid in new[] { new[] { "--diagnostics", "--install" }, new[] { "--diagnostics", "--ticket", "private.json" }, new[] { "--diagnostics", "--quiet", "--quiet" },
            new[] { "--diagnostics", "--out", @"\\server\share\report.json" }, new[] { "--diagnostics", "--out", @"\\?\C:\report.json" },
            new[] { "--diagnostics", "--out", @"C:\fixture\existing:report.json" } })
        {
            bool refused = false; try { ParseDiagnostics(invalid); } catch (ArgumentException) { refused = true; }
            if (!refused) throw new IOException("An installation option was accepted in diagnostics mode.");
        }
        var start = DiagnosticCommand(@"C:\Fixture\Read-BRDHostDiagnostics.ps1", options.Output!, options.Computer);
        if (start.UseShellExecute || !start.RedirectStandardError || !start.ArgumentList.Contains("-ExpectedComputer") ||
            !start.ArgumentList.Contains("-OutputFile") || start.ArgumentList.Any(s => s.Contains("Install-BRD", StringComparison.Ordinal)))
            throw new IOException("Diagnostics command was not isolated from installation.");
        using var dialog = HostActionDialog();
        if (dialog.AcceptButton is not Button { Text: "Collect diagnostics", DialogResult: DialogResult.OK } || dialog.CancelButton is not Button { DialogResult: DialogResult.Cancel })
            throw new IOException("Host setup must default to diagnostics with a separate cancel action.");
        if (dialog.Tag is not CheckBox { Name: "enableLocal", Checked: false }) throw new IOException("Existing network changes must be explicitly selected.");
        Console.WriteLine("Diagnostics resource, safe options, command isolation and default collect action verified.");
    }
}
