using System.Diagnostics;
using System.Security.Principal;

namespace BetterRemoteDesktop;

internal static class HostOnlyCodexSetup
{
    private const string Title = "BiRD for Codex";
    private const string ReadyMessage = "BiRD is ready. Restart Codex to load the MCP server and CLI rules. " +
        "Open Settings > Hooks and review and trust 'Checking BiRD Call freshness' to enable stale-alert protection.";

    internal static int Run(bool automatic)
    {
        int Explain(int code, string message)
        {
            if (!automatic) MessageBox.Show(message, Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return code;
        }

        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        string root = Path.Combine(WindowsHostService.HostOnlyTrayDirectory, "CodexRuntime");
        string executable = Environment.ProcessPath!;
        if (identity.IsSystem || process.SessionId == 0 || !HostCodexConfiguration.IsManagedRuntime(root, executable))
            return Explain(2, "Open this setup from the Host Only tray while signed in to Windows.");
        using var mutex = new Mutex(false, @"Local\BiRD.HostOnly.Codex." + identity.User!.Value);
        bool acquired;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) return Explain(2, "BiRD setup is already open for this Windows user.");
        try
        {
            string? codex = HostCodexConfiguration.FindCodex();
            if (codex is null) return Explain(2, "Open Codex once or install its Windows CLI, then open this setup again.");
            if (ServerAccess.HostOnlyCodexTarget() is not { } target)
                return Explain(2, "Wait for this Host Only computer to finish Nest enrollment, then open setup again.");
            _ = NestProtocol.AccountUri(target.Relay);
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string managedSession = Path.Combine(profile, ".bird", "host-only", target.Machine, "nest-session.bin");
            var config = new HostCodexConfiguration(codex, profile, root, executable, target.Machine);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string? configured = config.ConfiguredSession(deadline.Token).GetAwaiter().GetResult();
            string session = configured ?? managedSession;
            if (configured is null && !File.Exists(session))
                NestCli.ReuseViewerHostCodexSession(session, target.Relay, deadline.Token).GetAwaiter().GetResult();
            try
            {
                bool changed = Configure(config, target, session, deadline.Token).GetAwaiter().GetResult();
                if (automatic && changed) return 10;
                return Explain(0, ReadyMessage);
            }
            catch (NestSessionProblem ex) when (ex.Code is "session-missing" or "session-rejected")
            {
                if (automatic) return 3;
                if (!string.Equals(session, managedSession, StringComparison.OrdinalIgnoreCase))
                    return Explain(3, "Renew the existing protected Nest session with BiRD, then open setup again.");
            }

            using var dialog = new SignInDialog(config, target, managedSession, configured is null);
            return dialog.ShowDialog() == DialogResult.OK ? 0 : 2;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Explain(4, Error(ex));
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static async Task<bool> Configure(HostCodexConfiguration config, (string Relay, string Machine) target, string session, CancellationToken ct)
    {
        await NestCli.CheckHostCodexSession(session, target.Relay, target.Machine, ct);
        return await config.Install(session, ct);
    }

    private static string Error(Exception ex) => ex switch
    {
        NestRequestFailed failed => failed.Message,
        NestSessionProblem problem => problem.Message,
        OperationCanceledException => "Setup timed out. Check the Nest connection and try again.",
        HttpRequestException => "Could not reach the Nest. Check the connection and try again.",
        InvalidOperationException or ArgumentException => ex.Message,
        _ => "BiRD could not complete Codex setup. Check the Codex installation and user configuration."
    };

    private sealed class SignInDialog : Form
    {
        private readonly TextBox username = new() { Width = 385, MaxLength = 32, PlaceholderText = "Nest username" };
        private readonly TextBox password = new() { Width = 385, MaxLength = 1024, UseSystemPasswordChar = true, PlaceholderText = "Password" };
        private readonly Button signIn = new() { Text = "Sign in and set up", AutoSize = true };
        private readonly Button browse = new() { Text = "Use a saved Nest session…", AutoSize = true };
        private readonly Label status = new() { AutoSize = true, MaximumSize = new Size(400, 0) };
        private bool busy;

        internal SignInDialog(HostCodexConfiguration config, (string Relay, string Machine) target, string managedSession, bool chooseSession)
        {
            Text = Title;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            browse.Visible = chooseSession;
            actions.Controls.AddRange([signIn, browse, cancel]);
            var fields = new FlowLayoutPanel
            {
                AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(14),
                Dock = DockStyle.Fill
            };
            string nest = NestProtocol.AccountUri(target.Relay).Authority;
            fields.Controls.AddRange([
                new Label { Text = $"Sign in to {nest} with a Nest account that has access to this computer.", AutoSize = true,
                    MaximumSize = new Size(400, 0) },
                username, password, status, actions
            ]);
            Controls.Add(fields);
            AcceptButton = signIn;
            CancelButton = cancel;
            FormClosing += (_, e) => { if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };

            signIn.Click += async (_, _) =>
            {
                string user = username.Text.Trim(), secret = password.Text;
                password.Clear();
                if (user.Length == 0 || secret.Length == 0) { status.Text = "Enter your Nest username and password."; return; }
                await Finish(async ct =>
                {
                    for (var folder = new DirectoryInfo(Path.GetDirectoryName(managedSession)!); folder is not null; folder = folder.Parent)
                    {
                        if (folder.Exists && folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            throw new InvalidOperationException("The local Nest sign-in folder must be a regular directory.");
                        if (folder.Name.Equals(".bird", StringComparison.OrdinalIgnoreCase)) break;
                    }
                    await NestCli.SignInHostCodex(managedSession, target.Relay, user, secret, ct);
                    await Configure(config, target, managedSession, ct);
                });
            };
            browse.Click += async (_, _) =>
            {
                using var choose = new OpenFileDialog { Title = "Select this Windows user's protected Nest session",
                    Filter = "Protected session (*.bin)|*.bin|All files (*.*)|*.*", CheckFileExists = true };
                if (choose.ShowDialog(this) == DialogResult.OK)
                    await Finish(ct => Configure(config, target, choose.FileName, ct));
            };
        }

        private async Task Finish(Func<CancellationToken, Task> configure)
        {
            if (busy) return;
            busy = true;
            signIn.Enabled = browse.Enabled = false;
            status.Text = "Checking the Nest and setting up Codex…";
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await configure(deadline.Token);
                busy = false;
                MessageBox.Show(this, ReadyMessage, Title);
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { status.Text = Error(ex); }
            finally { busy = false; signIn.Enabled = browse.Enabled = true; }
        }
    }
}
