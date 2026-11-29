using System.ComponentModel;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed class AndroidInstallWindow : Form
{
    private AndroidUsbInstaller installer;
    private readonly Func<string, CancellationToken, Task<AndroidUsbInstaller>>? publish;
    private readonly Func<string, CancellationToken, Task<AndroidUsbInstaller>>? publishTv;
    private readonly Label version = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 10) };
    private readonly Button updateApk = new() { Text = "Update phone APK…", AutoSize = true };
    private readonly Button updateTvApk = new() { Text = "Update TV APK…", AutoSize = true };
    private readonly ListView devices = new() { Dock = DockStyle.Fill, View = View.Details, HeaderStyle = ColumnHeaderStyle.Nonclickable,
        FullRowSelect = true, MultiSelect = false, HideSelection = false, AccessibleName = "USB and network Android devices" };
    private readonly Button wireless = new() { Text = "Connect over network…", AutoSize = true };
    private readonly Button refresh = new() { Text = "Refresh devices", AutoSize = true };
    private readonly Button install = new() { Text = "Install client", AutoSize = true, Enabled = false, AccessibleName = "Install matching client on selected device" };
    private readonly Button close = new() { Text = "Close", AutoSize = true };
    private readonly Label status = new() { AutoSize = true, MaximumSize = new Size(590, 0), Text = "Connect an Android device, then refresh.",
        AccessibleName = "Android installation status", LiveSetting = System.Windows.Forms.Automation.AutomationLiveSetting.Polite };
    private readonly ProgressBar progress = new() { Dock = DockStyle.Fill, Height = 6, Visible = false, Style = ProgressBarStyle.Marquee };
    private CancellationTokenSource? active;
    private bool closeAfter;

    internal AndroidInstallWindow(AndroidUsbInstaller installer, bool scanOnShow = true, Func<string, CancellationToken, Task<AndroidUsbInstaller>>? publish = null,
        Func<string, CancellationToken, Task<AndroidUsbInstaller>>? publishTv = null)
    {
        this.installer = installer;
        this.publish = publish;
        this.publishTv = publishTv;
        Text = "Install Android client · BiRD Nest";
        ClientSize = new Size(830, 470); MinimumSize = new Size(780, 430);
        AutoScaleMode = AutoScaleMode.Dpi; Font = new Font("Segoe UI", 10);
        StartPosition = FormStartPosition.CenterParent; ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false; BackColor = AppAppearance.Background; ForeColor = AppAppearance.Text;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 7 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        for (int row = 0; row < layout.RowCount; row++)
            layout.RowStyles.Add(row == 2 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        version.Font = new Font(Font, FontStyle.Bold); UpdateVersion(); layout.Controls.Add(version, 0, 0);
        layout.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(590, 0), Margin = new Padding(0, 0, 0, 12), Text =
            "Select a phone, tablet or Android TV. Nest installs the matching BiRD client." }, 0, 1);
        devices.Columns.Add("Device", 135);
        devices.Columns.Add("Type", 150);
        devices.Columns.Add("Connection", 95);
        devices.Columns.Add("Status", 225);
        devices.Columns.Add("Serial / address", 175);
        devices.ClientSizeChanged += (_, _) => devices.Columns[4].Width = Math.Max(150,
            devices.ClientSize.Width - devices.Columns.Cast<ColumnHeader>().Take(4).Sum(column => column.Width) - SystemInformation.VerticalScrollBarWidth);
        layout.Controls.Add(devices, 0, 2);
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 8) };
        AppAppearance.StyleButton(refresh); AppAppearance.StyleButton(install, true); AppAppearance.StyleButton(close);
        AppAppearance.StyleButton(updateApk); AppAppearance.StyleButton(updateTvApk); AppAppearance.StyleButton(wireless);
        actions.Controls.AddRange([refresh, wireless, install, updateApk, updateTvApk]); layout.Controls.Add(actions, 0, 3);
        layout.Controls.Add(progress, 0, 4); layout.Controls.Add(status, 0, 5);
        var footer = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        footer.Controls.Add(close); layout.Controls.Add(footer, 0, 6); Controls.Add(layout);
        devices.BackColor = AppAppearance.Surface; devices.ForeColor = AppAppearance.Text;
        devices.SelectedIndexChanged += (_, _) => UpdateActions();
        wireless.Click += async (_, _) =>
        {
            if (active is not null) return;
            using var dialog = new AndroidWirelessWindow(installer);
            if (dialog.ShowDialog(this) == DialogResult.OK) await RefreshDevices(preserveSelection: false);
        };
        refresh.Click += async (_, _) => await RefreshDevices();
        install.Click += async (_, _) => await InstallSelected();
        updateApk.Click += async (_, _) => await UpdateApk(television: false);
        updateTvApk.Click += async (_, _) => await UpdateApk(television: true);
        close.Click += (_, _) => { if (active is null) Close(); else active.Cancel(); };
        FormClosing += (_, e) => { if (active is not null) { e.Cancel = true; closeAfter = true; active.Cancel(); } };
        if (scanOnShow) Shown += async (_, _) => await RefreshDevices();
        AcceptButton = install; CancelButton = close;
        UpdateActions();
    }

    private async Task UpdateApk(bool television)
    {
        var publishSelected = television ? publishTv : publish;
        if (active is not null || publishSelected is null) return;
        using var file = new OpenFileDialog { Title = television ? "Choose a newer BiRD Watcher TV APK" : "Choose a newer BiRD Watcher APK",
            Filter = "Android client (*.apk)|*.apk", CheckFileExists = true };
        if (file.ShowDialog(this) != DialogResult.OK) return;
        await Operation("Verifying the Android client package…", async cancellation =>
        {
            installer = await publishSelected(file.FileName, cancellation); UpdateVersion();
            status.Text = (television ? "TV client " + installer.TvPayload!.Version : "Phone client " + installer.Payload.Version) +
                " is ready for USB or network installation and in-app updates. Nest was not restarted. Devices require a compatible app signing key when updating.";
        });
    }

    private AndroidUsbDevice? SelectedDevice => devices.SelectedItems.Count == 1 ? devices.SelectedItems[0].Tag as AndroidUsbDevice : null;

    internal async Task RefreshDevices(bool preserveSelection = true)
    {
        if (active is not null) return;
        var previous = preserveSelection ? SelectedDevice : null;
        await Operation("Checking USB and network devices…", async cancellation =>
        {
            var found = await installer.Discover(cancellation);
            if (IsDisposed) return;
            devices.BeginUpdate();
            try
            {
                devices.Items.Clear();
                foreach (var device in found)
                    devices.Items.Add(new ListViewItem([device.Model.Length == 0 ? "Android" : device.Model.Replace('_', ' '),
                        device.DeviceType, device.ConnectionType == 1 ? "USB" : "Network", device.Status, device.Serial]) { Tag = device });
                int selected = previous is null ? -1 : Array.FindIndex(found, d => d.TransportId == previous.TransportId && d.Serial == previous.Serial);
                if (selected < 0 && found.Length == 1) selected = 0;
                if (selected >= 0)
                {
                    devices.Items[selected].Selected = true;
                    devices.Items[selected].EnsureVisible();
                }
            }
            finally { devices.EndUpdate(); }
            status.Text = found.Length switch
            {
                0 => "No Android devices connected. Plug in a USB device or choose Connect over network.",
                1 when !found[0].Ready => found[0].Status + ". After accepting the prompt or reconnecting, click Refresh devices.",
                _ => "Select a device to install or update its client."
            };
        });
    }

    internal async Task InstallSelected()
    {
        if (active is not null || SelectedDevice is not { Ready: true } selected) return;
        await Operation("Installing on " + selected.Model.Replace('_', ' ') + "… Keep the device connected.", async cancellation =>
        {
            var payload = await installer.Install(selected, cancellation);
            if (!IsDisposed) status.Text = (payload.Package == AndroidPayload.TvPackageName ? "BiRD Watcher TV " : "BiRD Watcher ") + payload.Version + " is installed and its version is verified. Open it on the device and sign in to your Nest.";
        });
    }

    private async Task Operation(string message, Func<CancellationToken, Task> operation)
    {
        active = new CancellationTokenSource(); status.Text = message; progress.Visible = true; UpdateActions();
        try { await operation(active.Token); }
        catch (OperationCanceledException) { if (!IsDisposed) status.Text = "Canceled. An installation already started on the device may still finish; check it before retrying."; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or JsonException or ArgumentException)
        { if (!IsDisposed) status.Text = ex.Message; }
        finally
        {
            active.Dispose(); active = null;
            if (!IsDisposed) { progress.Visible = false; UpdateActions(); if (closeAfter) Close(); }
        }
    }

    private void UpdateActions()
    {
        bool idle = active is null;
        refresh.Enabled = wireless.Enabled = devices.Enabled = idle;
        updateApk.Enabled = idle && publish is not null;
        updateTvApk.Enabled = idle && publishTv is not null && installer.TvPayload is not null;
        var selected = SelectedDevice;
        install.Enabled = idle && selected is { Ready: true } && (selected.Kind == AndroidDeviceKind.PhoneTablet || selected.Kind == AndroidDeviceKind.Television && installer.TvPayload is not null);
        install.Text = selected?.Kind == AndroidDeviceKind.Television ? "Install TV client" : selected?.Kind == AndroidDeviceKind.PhoneTablet ? "Install phone client" : "Install client";
        close.Text = idle ? "Close" : "Cancel";
    }
    private void UpdateVersion() => version.Text = "Phone: " + installer.Payload.Version + "  ·  TV: " + (installer.TvPayload?.Version ?? "not included");
}
