using System.Net;

namespace BetterRemoteDesktop;

// The administrator's routing UI exposes only the route and saved target.
// Authority and enrollment fields stay with the owning Nest adapter.
public sealed class ConnectionRoutingDialog : Form
{
    private readonly bool hasCloud;
    private readonly ComboBox route = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top,
        AccessibleName = "Connection route" };
    private readonly Label error = new() { AutoSize = true, MaximumSize = new(560, 0) };
    public string Route => route.SelectedIndex switch { 1 => "local-first", 2 => "cloud", _ => "direct" };

    public ConnectionRoutingDialog(string name, string host, int port, string mode, bool hasCloud = true)
    {
        this.hasCloud = hasCloud;
        Text = "Connection routing · " + name; Icon = AppBrand.WindowIcon;
        Font = new("Segoe UI", 10); AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        var layout = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Padding = new(16), ColumnCount = 1 };
        layout.ColumnStyles.Add(new(SizeType.Absolute, 560));
        void Note(string text) => layout.Controls.Add(new Label { Text = text, AutoSize = true,
            MaximumSize = new(560, 0), Margin = new(3, 6, 3, 8) });
        Note("Saved direct address");
        layout.Controls.Add(new TextBox { ReadOnly = true, Dock = DockStyle.Top,
            Text = $"{(host.Contains(':') ? "[" + host + "]" : host)}:{port}", AccessibleName = "Saved direct address" });
        Note("Connection route");
        route.Items.AddRange(["Direct only", "Local first, then Cloud automatically", "Cloud only"]);
        route.SelectedIndex = mode == "cloud" ? 2 : mode == "local-first" ? 1 : 0;
        layout.Controls.Add(route);
        Note("Local first checks Nest-advertised addresses on a mutually matching subnet and verifies the saved certificate before connecting. Checks are cached and failures back off. Older hosts without subnet reports use the saved address. While using Cloud, the Viewer retries when idle.");
        bool loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
        Note(loopback ? "This is a loopback address: it points to the computer running the Viewer. To connect directly from another computer, the host must accept LAN connections and advertise a reachable address. Cloud remains available."
            : "Direct access requires this saved address and port to be reachable from this Viewer. Being on the same LAN alone does not make an unreachable saved address usable.");
        Note("Changes apply after you close and reopen this machine's desktop. The current connection will stay open.");
        layout.Controls.Add(error);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, FlowDirection = FlowDirection.RightToLeft };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var save = new Button { Text = "Save", AutoSize = true };
        save.Click += (_, _) =>
        {
            try { ValidateRoute(); DialogResult = DialogResult.OK; }
            catch (ArgumentException ex) { error.Text = ex.Message; }
        };
        AppAppearance.StyleButton(save, primary: true); AppAppearance.StyleButton(cancel);
        buttons.Controls.Add(cancel); buttons.Controls.Add(save); layout.Controls.Add(buttons);
        AcceptButton = save; CancelButton = cancel; Controls.Add(layout);
    }

    private void ValidateRoute()
    {
        if (Route != "direct" && !hasCloud) throw new ArgumentException("This connection has no Cloud endpoint. Choose Direct only.");
    }

    public static string? Edit(IWin32Window owner, string name, string host, int port, string mode, bool hasCloud = true)
    {
        using var dialog = new ConnectionRoutingDialog(name, host, port, mode, hasCloud);
        return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.Route : null;
    }
}
