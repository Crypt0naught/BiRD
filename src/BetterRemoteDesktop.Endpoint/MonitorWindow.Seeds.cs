using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private sealed record SeedEnrollment(string Id, string Name, BirdSeedTarget? Target = null, bool PinNeedsReview = false)
    {
        public string Label => $"{Name} ({Id})";
    }

    private sealed record SeedInventory(SeedEnrollment[] Hosts, string[] Allow, string[] Deny, bool AllowOnly);

    private Task IssueSeed() => RunRequest(async () =>
    {
        var inventory = await Post<AdminCommand, SeedInventory>("/admin", new AdminCommand("status"));
        if (IsDisposed) return;
        var hosts = inventory.Hosts.Where(host => !inventory.Deny.Contains(host.Id) &&
            (!inventory.AllowOnly || inventory.Allow.Contains(host.Id))).OrderBy(host => host.Name).ToArray();
        if (hosts.Length == 0)
        {
            MessageBox.Show(this, "There are no allowed machines enrolled in this Nest.", "Issue Bird Seed",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        await IssueSeed(hosts);
        await ReadSeeds(new NestCommand("seeds"));
    });

    private async Task IssueSeed(SeedEnrollment[] hosts)
    {
        var registered = await Post<NestCommand, NestGrantOptions>("/admin/seeds", new NestCommand("grant-options"));
        if (IsDisposed) return;
        var checkIns = registered.Hosts.ToDictionary(host => host.Id, StringComparer.Ordinal);
        hosts = hosts.Select(host => checkIns.TryGetValue(host.Id, out var reported)
            ? host with { Target = reported.Pending is null ? reported.Target : null, PinNeedsReview = reported.Pending is not null }
            : host).ToArray();
        if (ChooseSeedTarget(hosts) is not { } selection) return;
        var (host, target, mode) = selection;
        var reply = await Post<NestCommand, NestReply>("/admin/seeds", new NestCommand(mode, HostId: host.Id, Target: target));
        if (reply.Seed is not { } seed) throw new IOException("Nest did not return a Bird Seed.");
        if (IsDisposed) return;
        if (seed.Mode == "codex")
            ShowCopyableValue($"Agentic Handoff for {host.Name}", "Share this handoff privately with the Agentic session.",
                NestProtocol.CodexSeedHandoff(seed, seed.RelayUrl ?? NestProtocol.DefaultRelay, host.Name), "Copy Agentic Handoff", multiline: true);
        else if (seed.Mode == "presentation")
            ShowCopyableValue($"Presentation Seed for {host.Name}", "Reusable, view only. Revoke it under Bird Seeds to end access.",
                seed.Code, "Copy Presentation Seed");
        else
            ShowCopyableValue($"Bird Seed for {host.Name}", $"One use. Expires at {seed.Expires?.LocalDateTime:t}.", seed.Code, "Copy Bird Seed");
    }

    private (SeedEnrollment Host, BirdSeedTarget Target, string Mode)? ChooseSeedTarget(SeedEnrollment[] hosts)
    {
        using var dialog = new Form
        {
            Text = "Issue Bird Seed", StartPosition = FormStartPosition.CenterParent, Font = Font,
            AutoScaleMode = AutoScaleMode.Dpi, ClientSize = new Size(625, 355), FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false
        };
        var machine = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill,
            DisplayMember = nameof(SeedEnrollment.Label), DropDownWidth = 500 };
        machine.Items.AddRange(hosts);
        machine.SelectedIndex = 0;
        var address = new TextBox { Dock = DockStyle.Fill, MaxLength = 253 };
        var port = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = 47990, Width = 100 };
        var fingerprint = new TextBox { Dock = DockStyle.Fill, MaxLength = 64 };
        var mode = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
        var seedModes = agenticEnabled
            ? new (string Label, string Op)[]
            {
                ("Bird Seed (one use, Nest account)", "seed-create"),
                ("Agentic Seed (one use, desktop control)", "codex-seed-create"),
                ("Presentation Seed (reusable, view only)", "presentation-create")
            }
            : new (string Label, string Op)[]
            {
                ("Bird Seed (one use, Nest account)", "seed-create"),
                ("Presentation Seed (reusable, view only)", "presentation-create")
            };
        foreach (var entry in seedModes) mode.Items.Add(entry.Label);
        mode.SelectedIndex = 0;
        var load = new Button { Text = "Load pairing JSON…", AutoSize = true };
        var issue = new Button { Text = "Issue Seed", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        AppAppearance.StyleButton(load);
        AppAppearance.StyleButton(issue, primary: true);
        AppAppearance.StyleButton(cancel);
        dialog.AcceptButton = issue;
        dialog.CancelButton = cancel;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 2, RowCount = 7 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int row = 0; row < layout.RowCount; row++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var hint = new Label { AutoSize = true, MaximumSize = new Size(565, 0),
            Margin = new Padding(3, 3, 3, 12) };
        layout.Controls.Add(hint, 0, 0);
        layout.SetColumnSpan(hint, 2);
        Field("Enrolled machine", machine, 1);
        Field("Host address", address, 2);
        Field("Port", port, 3);
        Field("Certificate fingerprint", fingerprint, 4);
        Field("Seed type", mode, 5);
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false,
            Margin = new Padding(0, 10, 0, 0) };
        actions.Controls.AddRange([load, issue, cancel]);
        layout.Controls.Add(actions, 0, 6);
        layout.SetColumnSpan(actions, 2);
        dialog.Controls.Add(layout);

        machine.SelectedIndexChanged += (_, _) => FillTarget();
        dialog.Shown += (_, _) => FillTarget();
        FillTarget();
        load.Click += (_, _) =>
        {
            using var file = new OpenFileDialog { Filter = "BiRD connection (*.json)|*.json" };
            if (file.ShowDialog(dialog) != DialogResult.OK) return;
            try
            {
                var pairing = Program.LoadConnection(file.FileName);
                var matching = hosts.Where(host => pairing.Cloud?.Any(endpoint => endpoint?.HostId == host.Id) == true).ToArray();
                if (NestProtocol.IsBirdSeedConnection(pairing) || matching.Length == 0)
                {
                    Inform("Choose a pairing JSON for an allowed machine on this Nest.");
                    return;
                }
                if (matching.Length == 1) machine.SelectedItem = matching[0];
                else if (machine.SelectedItem is not SeedEnrollment current || !matching.Contains(current))
                {
                    Inform("Select one of the enrolled machines in this pairing first.");
                    return;
                }
                var target = new BirdSeedTarget(pairing.Host, pairing.Port, pairing.Fingerprint);
                if (!NestProtocol.ValidSeedTarget(target)) { Inform("This pairing has invalid host details."); return; }
                address.Text = target.Host;
                port.Value = target.Port;
                fingerprint.Text = target.Fingerprint;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
            { Inform("Could not read that pairing JSON."); }
        };
        (SeedEnrollment Host, BirdSeedTarget Target, string Mode)? selection = null;
        issue.Click += (_, _) =>
        {
            var target = new BirdSeedTarget(address.Text.Trim(), (int)port.Value, fingerprint.Text.Trim());
            if (machine.SelectedItem is not SeedEnrollment host || !NestProtocol.ValidSeedTarget(target))
            {
                Inform("Select a machine and enter its address, port and 64-character certificate fingerprint.");
                return;
            }
            string selectedOp = seedModes[Math.Max(0, mode.SelectedIndex)].Op;
            if (selectedOp == "codex-seed-create" && MessageBox.Show(dialog,
                "Generating a new Agentic Seed revokes the previous Agentic Seed and disconnects its session. Continue?",
                "Generate new Agentic Seed", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            selection = (host, target, selectedOp);
            dialog.DialogResult = DialogResult.OK;
        };
        return dialog.ShowDialog(this) == DialogResult.OK ? selection : null;

        void FillTarget()
        {
            var selected = machine.SelectedItem as SeedEnrollment;
            address.Text = selected?.Target?.Host ?? "";
            port.Value = selected?.Target?.Port ?? 47990;
            fingerprint.Text = selected?.Target?.Fingerprint ?? "";
            hint.Text = selected switch
            {
                { PinNeedsReview: true } => "This machine reported a different certificate. Review it under Grant access, or load its verified pairing JSON.",
                { Target: not null } => "Connection details came from this machine’s Nest check-in. A new Seed replaces any unclaimed code for this machine.",
                _ => "Start the enrolled BiRD host so it can report its connection details, or load a verified pairing JSON."
            };
        }

        void Field(string name, Control input, int row)
        {
            input.AccessibleName = name;
            layout.Controls.Add(new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            layout.Controls.Add(input, 1, row);
        }

        void Inform(string message) => MessageBox.Show(dialog, message, dialog.Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
