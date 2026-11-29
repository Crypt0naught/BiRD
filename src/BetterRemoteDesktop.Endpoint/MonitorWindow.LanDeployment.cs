using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private Control CreateDeploymentPanel()
    {
        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Surface, ForeColor = Ink };
        var layout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, Padding = new Padding(14), BackColor = Surface, ForeColor = Ink };
        viewport.Controls.Add(layout);
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.Controls.Add(new Label { Text = "Host Only deployment", AutoSize = true, Font = new Font(Font, FontStyle.Bold) });
        layout.Controls.Add(new Label { Text = "Deploy link", AutoSize = true, Margin = new Padding(3, 12, 3, 3) });
        layout.Controls.Add(hostOnlyLink);
        hostOnlyLink.BackColor = AppAppearance.Background; hostOnlyLink.ForeColor = Ink;
        var actions = Toolbar();
        actions.Controls.AddRange([
            Action("Copy deploy link", () => { if (hostOnlyLink.Text.Length > 0) Clipboard.SetText(hostOnlyLink.Text); return Task.CompletedTask; }),
            Action("Deployment settings…", () => RunRequest(async () => { await ConfigureDeployments(); })),
            Action("Create Host Only…", () => RunRequest(() => ExportDeployment(true))),
            Action("Create client bundle…", () => RunRequest(() => ExportDeployment(false))),
            Action("Publish signed update…", PublishSignedUpdate)]);
        layout.Controls.Add(actions);
        var address = new TextBox { Width = 240, PlaceholderText = "192.168.1.50", AccessibleName = "Target LAN IPv4 address" };
        var username = new TextBox { Width = 320, PlaceholderText = @"COMPUTER\Administrator or DOMAIN\user", AccessibleName = "Target administrator username" };
        var password = new TextBox { Width = 320, UseSystemPasswordChar = true, AccessibleName = "Target administrator password" };
        var credentials = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 3, RowCount = 2, Margin = new Padding(0, 8, 0, 4) };
        credentials.ColumnStyles.Add(new(SizeType.Percent, 24)); credentials.ColumnStyles.Add(new(SizeType.Percent, 40)); credentials.ColumnStyles.Add(new(SizeType.Percent, 36));
        credentials.Controls.Add(new Label { Text = "Target IPv4 address", AutoSize = true }, 0, 0);
        credentials.Controls.Add(new Label { Text = "Administrator username", AutoSize = true }, 1, 0);
        credentials.Controls.Add(new Label { Text = "Password", AutoSize = true }, 2, 0);
        foreach (var input in new[] { address, username, password }) { input.Dock = DockStyle.Fill; input.BackColor = AppAppearance.Background; input.ForeColor = Ink; }
        credentials.Controls.Add(address, 0, 1); credentials.Controls.Add(username, 1, 1); credentials.Controls.Add(password, 2, 1); layout.Controls.Add(credentials);
        layout.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(750, 0), Text =
            "Runs Host Only quietly through Windows RPC/WMI and ADMIN$. The target must permit remote administration with this account. Credentials are used for this push only." });
        var progress = new ProgressBar { Dock = DockStyle.Top, Height = 22 };
        var stage = new Label { Text = "Ready", AutoSize = true, AccessibleName = "Deployment status" };
        var log = new TextBox { Multiline = true, ReadOnly = true, Height = 100, Dock = DockStyle.Top, ScrollBars = ScrollBars.Vertical, AccessibleName = "Deployment progress log", BackColor = AppAppearance.Background, ForeColor = Ink };
        var push = new Button { Text = "Push and install Host Only", AutoSize = true };
        AppAppearance.StyleButton(push, true);
        CancellationTokenSource? active = null;
        var cancel = new Button { Text = "Cancel push", AutoSize = true, Enabled = false };
        AppAppearance.StyleButton(cancel);
        var type = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 155, AccessibleName = "Deployment machine type" };
        type.Items.AddRange(["Physical computer", "Virtual machine"]); type.SelectedIndex = 0;
        var pushActions = Toolbar(); pushActions.Controls.AddRange([type, push, cancel]);
        layout.Controls.Add(pushActions); layout.Controls.Add(stage); layout.Controls.Add(progress); layout.Controls.Add(log);
        cancel.Click += (_, _) => active?.Cancel();
        layout.Disposed += (_, _) => active?.Cancel();
        push.Click += async (_, _) =>
        {
            if (active is not null) return;
            string selectedAddress = address.Text.Trim(), selectedUser = username.Text.Trim(), selectedPassword = password.Text;
            password.Clear(); log.Clear();
            active = new CancellationTokenSource(); push.Enabled = address.Enabled = username.Enabled = password.Enabled = type.Enabled = false; cancel.Enabled = true;
            viewport.ScrollControlIntoView(log);
            string folder = Path.Combine(Path.GetTempPath(), "BiRD-LAN-" + Guid.NewGuid().ToString("N"));
            IssuedDeployment? ticket = null;
            bool success = false;
            try
            {
                stage.Text = "Preparing a private one-machine Host Only deployment…";
                string source = Path.Combine(AppContext.BaseDirectory, "Downloads", "BiRD-HostOnly.exe");
                if (!File.Exists(source)) throw new IOException("Install the Nest package that includes Host Only.");
                ticket = (await DeploymentRequest(new("issue", Devices: 1, Hours: 1, MachineKind: type.SelectedIndex == 1 ? "vm" : "physical"))).Issued ?? throw new IOException("Nest did not issue a deployment ticket.");
                Identity.ProtectDirectory(folder);
                string package = Path.Combine(folder, "BiRD-HostOnly.exe"); File.Copy(source, package);
                bool signedTemplate;
                using (var probe = File.OpenRead(source)) signedTemplate = ExecutableOverlay.IsSigned(probe);
                if (signedTemplate)
                {
                    File.WriteAllBytes(Path.Combine(folder, "bird-ticket.json"),
                        JsonSerializer.SerializeToUtf8Bytes(ticket.Ticket, Wire.Json));
                }
                else
                {
                    using var file = File.Open(package, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    DeploymentEnvelope.Append(file, JsonSerializer.SerializeToUtf8Bytes(ticket.Ticket, Wire.Json));
                }
                var updates = new Progress<LanDeploymentProgress>(value =>
                {
                    if (layout.IsDisposed) return;
                    stage.Text = value.Stage + " · " + value.Message;
                    progress.Style = value.Percent < 0 ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
                    if (value.Percent >= 0) progress.Value = Math.Clamp(value.Percent, 0, 100);
                    log.AppendText(value.Stage + ": " + value.Message + Environment.NewLine);
                });
                await LanHostDeployment.Push(selectedAddress, selectedUser, selectedPassword, package, updates, active.Token);
                success = true;
            }
            catch (OperationCanceledException) { if (!layout.IsDisposed) stage.Text = "Push canceled. A remote installation already started may still finish; check the target before retrying."; }
            catch (Exception ex) when (ex is IOException or HttpRequestException or ArgumentException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or System.ComponentModel.Win32Exception or JsonException)
            { if (!layout.IsDisposed) { stage.Text = "Deployment failed"; log.AppendText(ex.Message + Environment.NewLine); } }
            finally
            {
                selectedPassword = "";
                if (ticket is not null && !success)
                    try { await DeploymentRequest(new("revoke", Id: ticket.Id)); } catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException or OperationCanceledException) { }
                try
                {
                    string package = Path.Combine(folder, "BiRD-HostOnly.exe");
                    if (File.Exists(package)) File.Delete(package);
                    if (Directory.Exists(folder)) Directory.Delete(folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                active.Dispose(); active = null;
                if (!layout.IsDisposed) { push.Enabled = address.Enabled = username.Enabled = password.Enabled = type.Enabled = true; cancel.Enabled = false; }
            }
        };
        return viewport;
    }

    private Task PublishSignedUpdate() => RunRequest(async () =>
    {
        using var file = new OpenFileDialog { Title = "Choose a BiRD viewer or Windows service update", Filter = "BiRD update (*.exe;*.zip)|*.exe;*.zip" };
        if (file.ShowDialog(this) != DialogResult.OK) return;
        string component = Path.GetExtension(file.FileName).Equals(".zip", StringComparison.OrdinalIgnoreCase) ? BrdUpdate.Service : BrdUpdate.Viewer;
        _ = await Post<NestUpdatePublishCommand, NestUpdatePublishStatus>("/admin/updates", new("publish", component, file.FileName));
        feedback.Text = $"Nest signed and published the {component} update. Viewers and hosts verify this Nest's saved public key.";
    });
}
