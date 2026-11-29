using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private Task ChangeRole() => RunRequest(async () =>
    {
        if (SelectedAccount is not { } account) return;
        using var dialog = new Form { Text = $"Role · {account.Username}", Font = Font, ClientSize = new Size(520, 245),
            StartPosition = FormStartPosition.CenterParent, AutoScaleMode = AutoScaleMode.Dpi, ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false };
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(18) };
        var choice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220, AccessibleName = "Account role" };
        choice.Items.AddRange(agenticEnabled || NestProtocol.IsAgenticRole(account.Role) ? ["User", "Admin", "Agentic"] : ["User", "Admin"]);
        choice.SelectedItem = NestProtocol.RoleDisplayName(account.Role);
        layout.Controls.Add(new Label { Text = $"Role for {account.Username}", AutoSize = true }); layout.Controls.Add(choice);
        layout.Controls.Add(new Label { Text = agenticEnabled
            ? "User: access to assigned machines.\nAdmin: browse and connect to allowed Nest desktops; open Agentic panels.\nAgentic: worker access; blocked by Not For Agentic."
            : "User: access to assigned machines.\nAdmin: browse and connect to allowed Nest desktops.", AutoSize = true,
            MaximumSize = new Size(470, 0), Margin = new Padding(3, 12, 3, 12) });
        var buttons = Toolbar();
        var save = new Button { Text = "Save role", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        AppAppearance.StyleButton(save, true); AppAppearance.StyleButton(cancel); buttons.Controls.AddRange([save, cancel]);
        layout.Controls.Add(buttons); dialog.Controls.Add(layout); dialog.AcceptButton = save; dialog.CancelButton = cancel;
        if (dialog.ShowDialog(this) == DialogResult.OK && choice.SelectedItem is string role)
            await ReadAccounts(new NestAdminCommand("role", account.Username, role));
    });
}
