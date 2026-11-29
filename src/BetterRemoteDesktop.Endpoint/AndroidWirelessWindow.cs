using System.ComponentModel;
using System.Net.Sockets;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed class AndroidWirelessWindow : Form
{
    private readonly AndroidUsbInstaller installer;
    private readonly ListView targets = new() { Dock = DockStyle.Fill, View = View.Details, HeaderStyle = ColumnHeaderStyle.Nonclickable,
        FullRowSelect = true, MultiSelect = false, HideSelection = false, AccessibleName = "Available Android devices on the network" };
    private readonly TextBox pairingAddress = new() { Dock = DockStyle.Fill, PlaceholderText = "IP:port from the pairing-code dialog", AccessibleName = "Pairing address" };
    private readonly TextBox connectionAddress = new() { Dock = DockStyle.Fill, AccessibleName = "Connection address" };
    private readonly TextBox code = new() { Width = 120, MaxLength = 6, UseSystemPasswordChar = true, AccessibleName = "Six-digit pairing code" };
    private readonly Button refresh = new() { Text = "Refresh devices", AutoSize = true };
    private readonly Button connect = new() { Text = "Connect", AutoSize = true };
    private readonly Button close = new() { Text = "Close", AutoSize = true };
    private readonly Label status = new() { AutoSize = true, MaximumSize = new Size(690, 0), AccessibleName = "Network connection status",
        LiveSetting = System.Windows.Forms.Automation.AutomationLiveSetting.Polite };
    private CancellationTokenSource? active;
    private bool closeAfter;

    internal AndroidWirelessWindow(AndroidUsbInstaller installer, bool scanOnShow = true)
    {
        this.installer = installer;
        Text = "Connect Android over network · BiRD Nest";
        ClientSize = new Size(760, 475); MinimumSize = new Size(720, 440);
        StartPosition = FormStartPosition.CenterParent; ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false; AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10); BackColor = AppAppearance.Background; ForeColor = AppAppearance.Text;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        for (int row = 0; row < layout.RowCount; row++)
            layout.RowStyles.Add(row == 1 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(690, 0), Margin = new Padding(0, 0, 0, 10),
            Text = "For USB debugging, enter the TV’s IP under Connection address and leave Pairing address blank. For Wireless debugging, select a device or enter its pairing details." }, 0, 0);
        targets.BackColor = AppAppearance.Surface; targets.ForeColor = AppAppearance.Text;
        targets.Columns.Add("Device", 255);
        targets.Columns.Add("IP address", 170);
        targets.Columns.Add("Pairing port", 105);
        targets.Columns.Add("Connection port", 130);
        layout.Controls.Add(targets, 0, 1);

        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 3, Margin = new Padding(0, 10, 0, 0) };
        fields.ColumnStyles.Add(new(SizeType.AutoSize)); fields.ColumnStyles.Add(new(SizeType.Percent, 100));
        AddField("Pairing address", pairingAddress, 0);
        AddField("Pairing code", code, 1);
        AddField("Connection address", connectionAddress, 2);
        layout.Controls.Add(fields, 0, 2);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 8, 0, 8) };
        actions.Controls.AddRange([refresh, connect, close]);
        layout.Controls.Add(actions, 0, 3); layout.Controls.Add(status, 0, 4);
        Controls.Add(layout);
        foreach (var button in new[] { refresh, connect, close }) AppAppearance.StyleButton(button, button == connect);
        AcceptButton = connect; CancelButton = close;

        targets.SelectedIndexChanged += (_, _) =>
        {
            if (targets.SelectedItems.Count != 1 || targets.SelectedItems[0].Tag is not AndroidWirelessTarget target) return;
            code.Clear();
            pairingAddress.Text = target.PairingAddress ?? "";
            connectionAddress.Text = target.PairingAddress is null ? target.ConnectionAddress ?? "" : "";
        };
        foreach (var field in new[] { pairingAddress, code, connectionAddress })
            field.TextChanged += (_, _) => UpdateActions();
        refresh.Click += async (_, _) => await RefreshTargets();
        connect.Click += async (_, _) => await ConnectSelected();
        close.Click += (_, _) => { if (active is null) Close(); else active.Cancel(); };
        FormClosing += (_, e) =>
        {
            if (active is null) return;
            e.Cancel = true;
            closeAfter = true;
            active.Cancel();
        };
        if (scanOnShow) Shown += async (_, _) => await RefreshTargets();
        UpdateActions();

        void AddField(string label, Control input, int row)
        {
            fields.RowStyles.Add(new(SizeType.AutoSize));
            fields.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            fields.Controls.Add(input, 1, row);
        }
    }

    internal async Task RefreshTargets()
    {
        await Operation("Looking for Android devices…", async cancellation =>
        {
            var found = AndroidWirelessTarget.FromServices(await installer.DiscoverWireless(cancellation)).ToArray();
            targets.BeginUpdate();
            try
            {
                targets.Items.Clear();
                foreach (var target in found)
                    targets.Items.Add(new ListViewItem([target.Name, target.Host, Port(target.PairingAddress),
                        Port(target.ConnectionAddress)]) { Tag = target });
            }
            finally { targets.EndUpdate(); }
            status.Text = found.Length == 0
                ? "No Wireless debugging devices found. You can still enter a TV’s IP address."
                : "Select a device or enter its address.";
        });

        static string Port(string? address) => address is null ? "—" : System.Net.IPEndPoint.Parse(address).Port.ToString();
    }

    internal async Task ConnectSelected()
    {
        if (active is not null || !connect.Enabled) return;
        string pairing = pairingAddress.Text, connection = connectionAddress.Text;
        string pairingCode = code.Text;
        code.Clear();
        bool connected = false;
        await Operation(string.IsNullOrWhiteSpace(pairing) ? "Connecting… Allow debugging on the device if prompted." : "Pairing and connecting…", async cancellation =>
        {
            if (string.IsNullOrWhiteSpace(pairing)) await installer.Connect(connection, cancellation);
            else await installer.PairAndConnect(pairing, pairingCode, connection, () =>
            {
                pairingAddress.Clear();
                status.Text = "Paired. Connecting…";
            }, cancellation);
            connected = true;
        });
        if (connected && !IsDisposed)
        {
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    private async Task Operation(string message, Func<CancellationToken, Task> action)
    {
        if (active is not null) return;
        active = new CancellationTokenSource();
        status.Text = message;
        UpdateActions();
        try { await action(active.Token); }
        catch (OperationCanceledException) { if (!IsDisposed) status.Text = "Canceled. Refresh to check the connection."; }
        catch (Exception ex) when (ex is IOException or SocketException or ArgumentException or UnauthorizedAccessException or Win32Exception)
        { if (!IsDisposed) status.Text = ex.Message; }
        finally
        {
            active.Dispose(); active = null;
            if (!IsDisposed) { UpdateActions(); if (closeAfter) Close(); }
        }
    }

    private void UpdateActions()
    {
        bool idle = active is null;
        bool pairing = !string.IsNullOrWhiteSpace(pairingAddress.Text);
        targets.Enabled = pairingAddress.Enabled = connectionAddress.Enabled = refresh.Enabled = idle;
        code.Enabled = idle && pairing;
        connectionAddress.PlaceholderText = pairing ? "Discovered after pairing, or enter IP:port" :
            "TV IP address or Wireless debugging IP:port";
        connect.Text = pairing ? "Pair and connect" : "Connect";
        connect.Enabled = idle && (pairing ? code.Text.Length == 6 && code.Text.All(c => c is >= '0' and <= '9')
            : !string.IsNullOrWhiteSpace(connectionAddress.Text));
        close.Text = idle ? "Close" : "Cancel";
    }
}
