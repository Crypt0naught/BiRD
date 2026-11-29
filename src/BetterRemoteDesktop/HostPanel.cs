using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using ToolbarIcon = BetterRemoteDesktop.ViewerIcons.Icon;

namespace BetterRemoteDesktop;

public sealed class HostPanel : Form
{
    public HostPanel(bool autoStart = false, bool showHandoff = false, bool shareFiles = false, bool jiggleOnAutoStart = true,
        bool showViewer = true)
    {
        Text = AppBrand.Name + " — Server";
        ClientSize = new Size(680, 425);
        MinimumSize = new Size(430, 330);
        var settings = new HostSettings(shareFiles, showViewer) { Dock = DockStyle.Fill };
        Controls.Add(settings);
        bool closing = false;
        Shown += (_, _) => settings.OnStartup(autoStart, showHandoff, jiggleOnAutoStart);
        AppTray.Attach(this, hostActivity: settings.TrayActivity, disconnectAllViewers: settings.DisconnectAllViewers);
        FormClosing += async (_, e) =>
        {
            if (e.Cancel || !settings.IsRunning) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            Enabled = false;
            await settings.StopAsync();
            Close();
        };
    }
}

public sealed class HostSettings : UserControl
{
    readonly TextBox address = new() { Text = "0.0.0.0", Width = 150 };
    readonly TextBox exportAddress = new() { Text = "", Width = 200, PlaceholderText = "Address for clients" };
    readonly TextBox log = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
    readonly Panel body = new() { Dock = DockStyle.Fill, AutoScroll = true };
    readonly Button start = new() { Text = "Start host", AutoSize = true };
    readonly Button stop = new() { Text = "Stop host", Enabled = false, AutoSize = true };
    readonly Button show = new() { Text = "Show desktop connection…", AutoSize = true };
    readonly Button activity = new() { Text = "Show activity", AutoSize = true };
    readonly CheckBox awake = new() { Text = "Keep awake", Checked = true, AutoSize = true };
    readonly CheckBox jiggle = new() { Text = "Mouse jiggle", AutoSize = true };
    readonly CheckBox share = new() { Text = "Share files", AutoSize = true };
    readonly CheckBox localInput = new() { Text = "Pause local keyboard and mouse during remote control", AutoSize = true, AutoCheck = false };
    CancellationTokenSource? cancellation;
    Task? running;
    Host? localHost;
    public bool IsRunning => running is { IsCompleted: false };
    internal string TrayActivity() => localHost?.GetTrayActivity() ?? "";
    internal void DisconnectAllViewers() => localHost?.DisconnectAllViewers();

    public HostSettings(bool shareFiles = false, bool showViewer = false)
    {
        bool administrator = ServerAccess.IsAdministrator;
        BackColor = AppAppearance.Background;
        ForeColor = AppAppearance.Text;
        Padding = new Padding(16, 10, 16, 10);
        share.Checked = shareFiles;
        localInput.Checked = ServerAccess.DesktopLocalInputLockEnabled;
        localInput.Enabled = administrator;
        localInput.Click += (_, _) =>
        {
            try { ServerAccess.SetDesktopLocalInputLock(!localInput.Checked); }
            catch (Exception ex) { AddLog("Could not change the desktop input setting: " + ex.Message); }
            localInput.Checked = ServerAccess.DesktopLocalInputLockEnabled;
        };
        var export = new Button { Text = "Export desktop JSON…", AutoSize = true };
        var seed = new Button { Text = "Create desktop Bird Seed…", AutoSize = true, Enabled = administrator };
        seed.Click += async (_, _) =>
        {
            seed.Enabled = false;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                string local = exportAddress.Text.Trim();
                var issued = await NestCli.CreateSeed(Identity.DefaultDirectory, local.Length == 0 ? "127.0.0.1" : local,
                    null, deadline.Token);
                if (!IsDisposed) ShowBirdSeed(issued);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or ArgumentException or UnauthorizedAccessException or OperationCanceledException or JsonException or InvalidOperationException)
            { if (!IsDisposed) MessageBox.Show(this, ex.Message, "Bird Seed", MessageBoxButtons.OK, MessageBoxIcon.Information); }
            finally { if (!IsDisposed) seed.Enabled = true; }
        };
        var cloud = new Button { Text = "Cloud endpoints…", AutoSize = true, Enabled = administrator };
        cloud.Click += (_, _) =>
        {
            try { CloudSettingsDialog.ConfigureHost(this, Identity.DefaultDirectory); }
            catch (Exception ex) { AddLog("Could not configure desktop cloud endpoints: " + ex.Message); }
        };
        var serviceCloud = new Button { Text = "Service cloud…", AutoSize = true, Enabled = administrator };
        serviceCloud.Click += (_, _) =>
        {
            try
            {
                if (!File.Exists(Path.Combine(WindowsHostService.StateDirectory, "host.json"))) throw new IOException("Install the Windows host service first.");
                CloudSettingsDialog.ConfigureHost(this, WindowsHostService.StateDirectory);
            }
            catch (Exception ex) { AddLog("Could not configure service cloud endpoints: " + ex.Message); }
        };
        var view = new Button { Text = "Open viewer…", AutoSize = true, Visible = showViewer };
        var audioSetup = new Button { Text = "Audio setup…", AutoSize = true };
        audioSetup.Click += (_, _) => AudioSetupDialog.Show(this);
        var files = new Button { Text = "Transfer folder…", AutoSize = true, Enabled = false };
        var label = new Label { AutoSize = true, ForeColor = AppAppearance.Muted, Margin = new Padding(0) };
        var elevate = new Button { Text = "Elevate to administrator", AutoSize = true, Visible = !administrator };
        var startService = new Button { Text = "Start service", AutoSize = true, Enabled = false };
        var stopService = new Button { Text = "Stop service", AutoSize = true, Enabled = false };
        var installService = new Button { Text = "Install service…", AutoSize = true, Enabled = false };
        var removeService = new Button { Text = "Remove service…", AutoSize = true, Enabled = false };
        var exportService = new Button { Text = "Export service JSON…", AutoSize = true, Enabled = false };
        var shareService = new Button { Text = "Share service via Nest…", AutoSize = true, Enabled = false };
        var serviceSeed = new Button { Text = "Create service Bird Seed…", AutoSize = true, Enabled = false };
        foreach (var button in new[] { start, stop, show, export, seed, cloud, serviceCloud, view, audioSetup, files, startService, stopService,
            installService, removeService, exportService, serviceSeed, activity })
            AppAppearance.StyleButton(button);
        AppAppearance.StyleButton(shareService, primary: true);
        AppAppearance.StyleButton(elevate, primary: true);

        var header = new TableLayoutPanel { Dock = DockStyle.Top, Height = 43, ColumnCount = 2, RowCount = 1 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var headerFont = new Font("Segoe UI", 13, FontStyle.Bold);
        Disposed += (_, _) => headerFont.Dispose();
        header.Controls.Add(new Label { Text = "Server settings", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
            Font = headerFont }, 0, 0);
        header.Controls.Add(new Label { Text = administrator ? "Administrator" : "Read only", AutoSize = true, Anchor = AnchorStyles.Right,
            Padding = new Padding(6, 3, 6, 3), BackColor = AppAppearance.Selection, ForeColor = AppAppearance.SelectedText }, 1, 0);

        var serviceShare = new CheckBox { Text = "Share service files", AutoSize = true, AutoCheck = false, Margin = new Padding(0),
            AccessibleDescription = "Allow authenticated clients to transfer files through the Windows service." };
        var serviceLocalInput = new CheckBox { Text = localInput.Text, AutoSize = true, AutoCheck = false, Margin = new Padding(0),
            AccessibleDescription = "Applies to new Windows service control sessions. Press Ctrl+Alt+Del locally to take back control." };
        var serviceInfo = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        serviceInfo.Controls.Add(new Label { Text = "Windows service", AutoSize = true, Margin = new Padding(0, 2, 0, 1) });
        serviceInfo.Controls.AddRange([label, serviceShare, serviceLocalInput]);
        var serviceButtons = ActionRow();
        serviceButtons.Controls.AddRange([installService, startService, stopService, serviceCloud, serviceSeed, shareService, exportService, removeService]);
        var serviceRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 0, 0, 6) };
        serviceRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        serviceRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        serviceRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        serviceRow.Controls.Add(serviceInfo, 0, 0);
        serviceRow.Controls.Add(serviceButtons, 0, 1);

        var desktop = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 5, Margin = Padding.Empty };
        desktop.Controls.Add(new Label { Text = "Desktop host", AutoSize = true, Margin = new Padding(2, 3, 0, 3) }, 0, 0);
        var hostOptions = ActionRow();
        hostOptions.Controls.AddRange([Field("Listen address", address), awake, jiggle, share]);
        var pairing = ActionRow();
        pairing.Controls.AddRange([Field("Address for clients", exportAddress), export, seed, show]);
        var extras = ActionRow();
        extras.Controls.AddRange([start, stop, cloud, files, audioSetup, view]);
        desktop.Controls.Add(hostOptions, 0, 1);
        desktop.Controls.Add(localInput, 0, 2);
        desktop.Controls.Add(pairing, 0, 3);
        desktop.Controls.Add(extras, 0, 4);

        var settings = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 2,
            Padding = new Padding(10, 8, 10, 8), BackColor = AppAppearance.Surface };
        settings.Paint += (_, e) => ControlPaint.DrawBorder(e.Graphics, settings.ClientRectangle, AppAppearance.Border, ButtonBorderStyle.Solid);
        settings.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        settings.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        settings.Controls.Add(serviceRow, 0, 0);
        settings.Controls.Add(desktop, 0, 1);
        var actions = ActionRow(DockStyle.Bottom);
        actions.Padding = new Padding(0, 6, 0, 4);
        actions.Controls.AddRange([elevate, activity]);
        if (!administrator)
            actions.Controls.Add(new Label { Text = "Administrator approval is required to make changes.", AutoSize = true,
                ForeColor = AppAppearance.Muted, Margin = new Padding(3, 9, 3, 3) });

        log.Visible = false;
        log.Dock = DockStyle.Top;
        log.Height = 140;
        log.AccessibleName = "Host activity";
        log.BackColor = AppAppearance.Surface;
        log.ForeColor = AppAppearance.Text;
        activity.Click += (_, _) => ShowActivity(!log.Visible);
        body.Controls.Add(log);
        body.Controls.Add(settings);
        Controls.Add(body);
        Controls.Add(actions);
        Controls.Add(header);
        address.ReadOnly = exportAddress.ReadOnly = !administrator;
        awake.Enabled = jiggle.Enabled = share.Enabled = start.Enabled = show.Enabled = export.Enabled = administrator;
        bool changingService = false;
        bool sharingService = false;
        void ShowServerStatus()
        {
            var state = ServerAccess.ServiceStatus;
            var description = state == BrdServiceState.NotInstalled ? "not installed" : state.ToString().ToLowerInvariant();
            label.Text = char.ToUpperInvariant(description[0]) + description[1..];
            bool installed = state is not (BrdServiceState.NotInstalled or BrdServiceState.Unavailable);
            serviceShare.Checked = ServerAccess.ServiceFileSharingEnabled;
            serviceShare.Enabled = administrator && installed && !changingService;
            serviceLocalInput.Checked = ServerAccess.ServiceLocalInputLockEnabled;
            serviceLocalInput.Enabled = administrator && installed && !changingService;
            bool settled = state is BrdServiceState.Stopped or BrdServiceState.Running or BrdServiceState.Paused;
            bool stopAction = state is BrdServiceState.Running or BrdServiceState.Stopping;
            stopService.Visible = installed && stopAction;
            startService.Visible = installed && !stopAction;
            serviceCloud.Visible = serviceSeed.Visible = shareService.Visible = exportService.Visible = removeService.Visible = installed;
            installService.Visible = state == BrdServiceState.NotInstalled;
            startService.Enabled = administrator && !changingService && !IsRunning && state == BrdServiceState.Stopped;
            stopService.Enabled = administrator && !changingService && state == BrdServiceState.Running;
            serviceCloud.Enabled = exportService.Enabled = removeService.Enabled = administrator && !changingService && settled;
            serviceSeed.Enabled = shareService.Enabled = administrator && !changingService && !sharingService && state == BrdServiceState.Running;
            installService.Enabled = administrator && !changingService && !IsRunning && state == BrdServiceState.NotInstalled;
            start.Enabled = administrator && !changingService && !IsRunning;
        }
        async Task ChangeService(Func<Task> change)
        {
            if (changingService) return;
            changingService = true;
            ShowServerStatus();
            try { await change(); }
            catch (Exception ex) { AddLog("Could not change the Windows service: " + ex.Message); }
            finally { changingService = false; if (!IsDisposed) ShowServerStatus(); }
        }
        startService.Click += async (_, _) => await ChangeService(() => Task.Run(() => ServerAccess.SetServiceRunning(true)));
        stopService.Click += async (_, _) => await ChangeService(() => Task.Run(() => ServerAccess.SetServiceRunning(false)));
        serviceShare.Click += (_, _) =>
        {
            try { ServerAccess.SetServiceFileSharing(!serviceShare.Checked); }
            catch (Exception ex) { AddLog("Could not change Windows service file sharing: " + ex.Message); }
            ShowServerStatus();
        };
        serviceLocalInput.Click += (_, _) =>
        {
            try { ServerAccess.SetServiceLocalInputLock(!serviceLocalInput.Checked); }
            catch (Exception ex) { AddLog("Could not change the Windows service input setting: " + ex.Message); }
            ShowServerStatus();
        };
        installService.Click += async (_, _) =>
        {
            if (!IPAddress.TryParse(address.Text.Trim(), out var listen))
            { MessageBox.Show(this, "Enter a valid listen address first.", "Install BiRD service"); return; }
            var package = new[] { AppContext.BaseDirectory, Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))?.FullName }
                .OfType<string>().FirstOrDefault(ServerAccess.IsServicePackage);
            if (package is null)
            {
                using var picker = new FolderBrowserDialog { Description = "Select the extracted BiRD Windows Service package",
                    UseDescriptionForTitle = true, ShowNewFolderButton = false };
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                package = picker.SelectedPath;
                if (!ServerAccess.IsServicePackage(package))
                { MessageBox.Show(this, "Choose the folder containing the Host and Tray folders.", "Install BiRD service"); return; }
            }
            if (MessageBox.Show(this, $"Install and start the BiRD Windows service on {listen} (TCP 47990)?",
                "Install BiRD service", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ShowActivity(true);
            await ChangeService(async () => AddLog(await ServerAccess.InstallService(package, listen)));
        };
        removeService.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "Remove the BiRD Windows service and disconnect its viewers? BiRD keeps the pairing identity.",
                "Remove BiRD service", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ShowActivity(true);
            await ChangeService(async () => AddLog(await ServerAccess.RemoveService()));
        };
        exportService.Click += (_, _) =>
        {
            string target = exportAddress.Text.Trim();
            if (Uri.CheckHostName(target) == UriHostNameType.Unknown || target is "0.0.0.0" or "::" or "[::]")
            { MessageBox.Show(this, "Enter this computer’s reachable address for clients first.", "Export service pairing"); return; }
            using var picker = new SaveFileDialog { Filter = "BiRD connection (*.json)|*.json", DefaultExt = "json",
                FileName = "service-connection.json", OverwritePrompt = false };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                Identity.ExportService(WindowsHostService.StateDirectory, target, picker.FileName, replaceToken: false);
                AddLog("Exported the private service pairing.");
            }
            catch (Exception ex) { AddLog("Could not export the service pairing: " + ex.Message); }
        };
        serviceSeed.Click += async (_, _) =>
        {
            sharingService = true;
            ShowServerStatus();
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                string target = exportAddress.Text.Trim();
                if (Uri.CheckHostName(target) == UriHostNameType.Unknown || target is "0.0.0.0" or "::" or "[::]")
                    target = Environment.MachineName;
                var issued = await NestCli.CreateSeed(WindowsHostService.StateDirectory, target, null, deadline.Token);
                if (!IsDisposed) ShowBirdSeed(issued);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or ArgumentException or UnauthorizedAccessException
                or InvalidOperationException or OperationCanceledException or JsonException)
            {
                if (!IsDisposed) MessageBox.Show(this, ex.Message, "Create service Bird Seed", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally { sharingService = false; if (!IsDisposed) ShowServerStatus(); }
        };
        shareService.Click += async (_, _) =>
        {
            sharingService = true;
            ShowServerStatus();
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(16));
                var pairing = await VerifyServiceCloud(deadline.Token);
                if (IsDisposed) return;
                using var dialog = new ConnectionDialog(pairing, "Windows service · Cloud only", async owner =>
                {
                    using var seedDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    var current = await VerifyServiceCloud(seedDeadline.Token);
                    var issued = await NestCli.CreateServiceSeed(current, seedDeadline.Token);
                    if (owner is Control { IsDisposed: false }) ShowBirdSeed(issued, owner);
                });
                dialog.ShowDialog(this);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException
                or OperationCanceledException or JsonException)
            {
                if (!IsDisposed) MessageBox.Show(this, ex is OperationCanceledException ? "Timed out checking the service through Nest." : ex.Message,
                    "Could not share the Windows service", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally { sharingService = false; if (!IsDisposed) ShowServerStatus(); }
        };
        ShowServerStatus();
        var serviceStatus = new System.Windows.Forms.Timer { Interval = 2000 };
        serviceStatus.Tick += (_, _) => ShowServerStatus();
        VisibleChanged += (_, _) => { if (Visible) { ShowServerStatus(); serviceStatus.Start(); } else serviceStatus.Stop(); };
        Disposed += (_, _) => serviceStatus.Dispose();
        elevate.Click += (_, _) =>
        {
            try { ServerAccess.OpenAdministrator(); }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
            catch (Exception ex) { AddLog("Could not open administrator settings: " + ex.Message); }
        };
        AddLog("Start only on a trusted network. Clients need the exported connection file.\r\nTCP port 47990. No automatic firewall changes.\r\nVideo streaming with remote monitor selection.");
        try
        {
            var addresses = Dns.GetHostAddresses(Dns.GetHostName()).Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).ToArray();
            if (addresses.Length > 0) exportAddress.Text = addresses[0].ToString();
            AddLog("Local IPv4 addresses: " + string.Join(", ", addresses.Select(a => a.ToString())));
        }
        catch (Exception ex) { AddLog("Address lookup: " + ex.Message); }
        start.Click += async (_, _) =>
        {
            if (!administrator) return;
            try
            {
                Desktop.CheckInteractive();
                Identity.Create(Identity.DefaultDirectory, 47990);
                var host = new Host(Identity.DefaultDirectory, IPAddress.Parse(address.Text.Trim()), false,
                    awake.Checked || jiggle.Checked, jiggle.Checked, share.Checked, lockLocalInput: localInput.Checked);
                localHost = host;
                cancellation = new CancellationTokenSource();
                start.Enabled = false; stop.Enabled = true; address.Enabled = false;
                awake.Enabled = jiggle.Enabled = share.Enabled = localInput.Enabled = false;
                files.Enabled = share.Checked;
                running = Task.Run(() => host.Run(cancellation.Token, AddLog));
                ShowServerStatus();
                await running;
            }
            catch (Exception ex) { AddLog("Host error: " + ex.Message); }
            finally
            {
                localHost = null;
                start.Enabled = true; stop.Enabled = files.Enabled = false; address.Enabled = true;
                awake.Enabled = jiggle.Enabled = share.Enabled = localInput.Enabled = true;
                cancellation?.Dispose(); cancellation = null;
                if (!IsDisposed) ShowServerStatus();
            }
        };
        files.Click += (_, _) =>
        {
            try
            {
                var path = Path.Combine(Identity.DefaultDirectory, "Transfers");
                if (Directory.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex) { AddLog("Could not open transfer folder: " + ex.Message); }
        };
        stop.Click += (_, _) => cancellation?.Cancel();
        show.Click += (_, _) =>
        {
            try
            {
                var pairing = ReadDesktopPairing(out bool shared);
                string title = pairing.Route == "direct" ? "Desktop host · Direct only" : "Desktop host";
                using var dialog = new ConnectionDialog(pairing, title, guidance: shared ? SharedEnrollmentNotice : null);
                dialog.ShowDialog(this);
            }
            catch (Exception ex) { ShowDesktopPairingError("Could not show the Desktop connection", ex); }
        };
        export.Click += (_, _) =>
        {
            try
            {
                var pairing = ReadDesktopPairing(out bool shared);
                if (shared) MessageBox.Show(this, SharedEnrollmentNotice, "Export Desktop connection", MessageBoxButtons.OK, MessageBoxIcon.Information);
                using var dialog = new SaveFileDialog { Filter = "Connection JSON|*.json",
                    FileName = pairing.Route == "direct" ? "desktop-direct-connection.json" : "desktop-connection.json", OverwritePrompt = false };
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                Identity.ExportConnection(pairing, dialog.FileName);
                AddLog("Exported private connection file: " + dialog.FileName);
            }
            catch (Exception ex) { ShowDesktopPairingError("Could not export the Desktop connection", ex); }
        };
        view.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = "Connection JSON|*.json" };
            if (dialog.ShowDialog() == DialogResult.OK)
                try { new Viewer(Program.LoadConnection(dialog.FileName)).Show(); } catch (Exception ex) { AddLog(ex.Message); }
        };
    }

    private const string SharedEnrollmentNotice = "This Desktop pairing uses Direct only because the Windows service is configured for the same Nest enrollment. For Cloud access, use Share service via Nest or assign the Desktop host a separate enrollment.";

    private Connection ReadDesktopPairing(out bool shared)
    {
        string target = exportAddress.Text.Trim();
        if (Uri.CheckHostName(target) == UriHostNameType.Unknown || target is "0.0.0.0" or "::" or "[::]")
            throw new ArgumentException("Enter this computer's reachable IP address or hostname first.");
        WindowsHostService.RequireAdministrator();
        string directory = Identity.DefaultDirectory;
        Identity.Create(directory, 47990);
        var pairing = Identity.ReadHostConnection(directory, target);
        if (!IsRunning && ServerAccess.ServiceStatus is BrdServiceState.Running or BrdServiceState.Starting or BrdServiceState.Stopping or BrdServiceState.Paused &&
            Identity.ReadHostConnection(WindowsHostService.StateDirectory, target).Port == pairing.Port)
            throw new InvalidOperationException("The Windows service is using the Desktop host port. Use Share service via Nest or Export service JSON for this computer.");
        shared = CloudTransport.HasSharedHostEnrollment(directory, pairing.Cloud);
        return shared ? pairing with { Route = "direct", Cloud = [] } : pairing;
    }

    private void ShowDesktopPairingError(string action, Exception error)
    {
        AddLog($"{action}: {error.Message}");
        MessageBox.Show(this, error.Message, action, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static async Task<Connection> VerifyServiceCloud(CancellationToken ct)
    {
        string directory = WindowsHostService.StateDirectory;
        var hosts = CloudTransport.ReadHostEndpoints(directory);
        CloudTransport.RequireSeparateHostEnrollments(directory, hosts);
        var saved = Identity.ReadHostConnection(directory, Environment.MachineName);
        var endpoints = saved.Cloud.Where(viewer => hosts.Any(host => host.HostId == viewer.HostId && host.Url == viewer.Url)).ToArray();
        if (endpoints.Length == 0) throw new InvalidOperationException("Import the matching service enrollment files in Service cloud, then restart the Windows service.");

        var failure = new ConnectionIssue("Windows service not reached", "Check that this Nest enrollment belongs to the Windows service and restart it after importing changes.");
        foreach (var endpoint in endpoints)
        {
            var pairing = saved with { Route = "cloud", Cloud = [endpoint] };
            try
            {
                await using var remote = await Remote.Open(pairing, ct);
                var status = await remote.Call(new Request("status"), ct);
                if (status.TryGetProperty("serviceMode", out var mode) && mode.ValueKind == JsonValueKind.True)
                    return pairing;
                failure = new("Windows service not reached", "Check that this Nest enrollment belongs to the Windows service and restart it after importing changes.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or System.Security.Authentication.AuthenticationException
                or System.Net.Sockets.SocketException or InvalidOperationException or OperationCanceledException)
            { failure = ConnectionIssue.Describe(ex); }
        }
        ct.ThrowIfCancellationRequested();
        throw new IOException($"{failure.Title}. {failure.Detail}");
    }

    private void ShowBirdSeed(BirdSeed seed, IWin32Window? owner = null)
    {
        using var dialog = new Form { Text = "Bird Seed", ClientSize = new Size(400, 150), StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
            BackColor = AppAppearance.Background, ForeColor = AppAppearance.Text };
        var body = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(16), WrapContents = false };
        body.Controls.Add(new Label { Text = $"Single use · Expires at {seed.Expires?.LocalDateTime:t}", AutoSize = true });
        using var codeFont = new Font("Consolas", 15);
        var code = new TextBox { Text = seed.Code, ReadOnly = true, Width = 340, BackColor = AppAppearance.Surface,
            ForeColor = AppAppearance.Text, Font = codeFont };
        var copy = new Button { Text = "Copy code", AutoSize = true };
        AppAppearance.StyleButton(copy, primary: true);
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(seed.Code); copy.Text = "Copied"; }
            catch (System.Runtime.InteropServices.ExternalException) { code.Focus(); code.SelectAll(); }
        };
        body.Controls.Add(code);
        body.Controls.Add(copy);
        dialog.Controls.Add(body);
        dialog.ShowDialog(owner ?? this);
    }

    public void ScrollToWindowsService() => body.AutoScrollPosition = Point.Empty;

    private static FlowLayoutPanel ActionRow(DockStyle dock = DockStyle.Fill) => new()
    {
        Dock = dock, AutoSize = true, WrapContents = true, Margin = Padding.Empty
    };

    private static Control Field(string name, TextBox input)
    {
        input.AccessibleName = name;
        var field = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        field.Controls.Add(new Label { Text = name, AutoSize = true, ForeColor = AppAppearance.Muted, Margin = new Padding(3, 0, 3, 0) });
        field.Controls.Add(input);
        return field;
    }

    internal void OnStartup(bool autoStart, bool showHandoff, bool jiggleOnAutoStart)
    {
        if (!ServerAccess.IsAdministrator) return;
        if (autoStart) { jiggle.Checked = jiggleOnAutoStart; start.PerformClick(); }
        if (showHandoff) BeginInvoke(() => show.PerformClick());
    }

    public async Task StopAsync()
    {
        cancellation?.Cancel();
        if (running is { } host) try { await host; } catch { /* Start reports the host failure. */ }
    }

    void AddLog(string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => AddLog(text)); return; }
        if (log.TextLength > 20000) log.Clear();
        log.AppendText(text + Environment.NewLine);
        if (text.StartsWith("Host error:", StringComparison.Ordinal) || text.StartsWith("Could not ", StringComparison.Ordinal))
            ShowActivity(true);
    }

    private void ShowActivity(bool visible)
    {
        log.Visible = visible;
        activity.Text = visible ? "Hide activity" : "Show activity";
    }
}
