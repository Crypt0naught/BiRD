using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private async Task GrantMachineAccess(NestEnrollmentInfo selected, IWin32Window owner)
    {
        if (!selected.Allowed)
        {
            MessageBox.Show(this, $"{selected.Name} is blocked. Allow the machine in Nest before granting access.",
                "Grant access", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        while (!IsDisposed)
        {
            var options = await Post<NestCommand, NestGrantOptions>("/admin/seeds", new NestCommand("grant-options"));
            if (IsDisposed) return;
            options = options with { Hosts = options.Hosts.Where(host => host.Id == selected.Id).ToArray() };
            if (options.Hosts.Length == 0)
            {
                MessageBox.Show(this, $"Start an updated BiRD host or job runner for {selected.Name} so it can check in with Nest.",
                    "Grant access", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            options = options with { Users = options.Users.Except(selected.AssignedTo, StringComparer.OrdinalIgnoreCase).ToArray() };
            if (ChooseGrant(options, owner) is not { } command) return;
            await Post<NestCommand, NestReply>("/admin/seeds", command);
            if (command.Op == "grant-approve-pin") continue;
            if (IsDisposed) return;
            if (!IsDisposed)
                MessageBox.Show(owner, $"{command.Username} can now see {selected.Name} in their Nest account.",
                    "Access granted", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
    }

    private NestCommand? ChooseGrant(NestGrantOptions options, IWin32Window? owner = null)
    {
        using var dialog = new Form
        {
            Text = options.Hosts.Length == 1 ? $"Grant access to {options.Hosts[0].Name}" : "Grant access",
            StartPosition = FormStartPosition.CenterParent, Font = Font,
            AutoScaleMode = AutoScaleMode.Dpi, ClientSize = new Size(650, 255), FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false
        };
        var machine = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, FormattingEnabled = true };
        machine.Format += (_, e) =>
        {
            if (e.ListItem is NestGrantHost host)
                e.Value = $"{host.Name} · {host.Kind switch { "service" => "Windows service", "runner" => "Job runner", _ => "Desktop" }} · {host.Id}";
        };
        machine.Items.AddRange(options.Hosts);
        if (options.Hosts.Length == 1) machine.SelectedIndex = 0;
        var account = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        account.Items.AddRange(options.Users);
        var hint = new Label { AutoSize = true, MaximumSize = new Size(545, 0), Margin = new Padding(3, 12, 3, 12) };
        var grant = new Button { Text = "Grant access", AutoSize = true, DialogResult = DialogResult.OK };
        var approve = new Button { Text = "Review certificate…", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        AppAppearance.StyleButton(grant, primary: true);
        AppAppearance.StyleButton(approve);
        AppAppearance.StyleButton(cancel);
        dialog.AcceptButton = grant;
        dialog.CancelButton = cancel;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 2, RowCount = 4 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int row = 0; row < layout.RowCount; row++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Add("Enrolled host", machine, 0);
        Add("Nest account", account, 1);
        layout.Controls.Add(hint, 0, 2);
        layout.SetColumnSpan(hint, 2);
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        actions.Controls.AddRange([grant, approve, cancel]);
        layout.Controls.Add(actions, 0, 3);
        layout.SetColumnSpan(actions, 2);
        dialog.Controls.Add(layout);

        NestCommand? approval = null;
        approve.Click += (_, _) =>
        {
            if (machine.SelectedItem is not NestGrantHost { Pending: { } pending } host) return;
            string review = $"Verify the new certificate fingerprint on {host.Name} before approving.\n\n" +
                $"Current fingerprint\n{host.Target.Fingerprint}\n\nReported fingerprint\n{pending.Fingerprint}";
            if (MessageBox.Show(dialog, review, "Approve host certificate", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            approval = new NestCommand("grant-approve-pin", HostId: host.Id, Target: pending);
            dialog.DialogResult = DialogResult.OK;
        };
        machine.SelectedIndexChanged += (_, _) => RefreshChoice();
        account.SelectedIndexChanged += (_, _) => RefreshChoice();
        dialog.Shown += (_, _) =>
        {
            (options.Hosts.Length == 1 ? account : machine).Focus();
        };
        RefreshChoice();
        if (dialog.ShowDialog(owner ?? this) != DialogResult.OK) return null;
        return approval ?? (machine.SelectedItem is NestGrantHost selected && account.SelectedItem is string username
            ? new NestCommand("grant-access", Username: username, HostId: selected.Id) : null);

        void RefreshChoice()
        {
            var host = machine.SelectedItem as NestGrantHost;
            approve.Visible = host?.Pending is not null;
            grant.Enabled = host is { Pending: null } && account.SelectedItem is string;
            hint.Text = host?.Pending is not null ? "Review the host’s new certificate before granting access."
                : options.Users.Length == 0 ? "Ask the recipient to create an account on this Nest first."
                : account.SelectedItem is string username && host is not null
                    ? $"{username} will receive {host.Name} in their saved Nest connections."
                    : "Choose the recipient’s Nest username. For Codex workers, use the username the session posts in chat.";
        }

        void Add(string name, Control control, int row)
        {
            control.AccessibleName = name;
            layout.Controls.Add(new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            layout.Controls.Add(control, 1, row);
        }
    }
}
