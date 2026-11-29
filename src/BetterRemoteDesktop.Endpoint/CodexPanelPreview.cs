using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    internal static void RenderCodexPreview(string output)
    {
        // Disposable offscreen controls only; no activation, screen capture,
        // network, service access or physical input. Throw rather than modal UI.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Directory.CreateDirectory(output);
        string config = Path.Combine(output, "fixture-config.json");
        new EndpointConfig(EndpointConfig.NewKey(), [], [], []) { AgenticEnabled = true }.Save(config);
        using var window = new MonitorWindow(config, 1, preview: true) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000) };
        window.codexAccountInventory = [new("codex", false, false, 1, "Codex", true), new("agentic-coord", false, false, 2, "User", true), new("human", false, false, 2, "Admin")];
        window.codexMachineInventory = [new("alpha", "Alpha workstation", "physical", null, true, true, [], ["codex"], false, true),
            new("beta", "Beta laptop", "physical", null, false, true, [], [], false, true)];
        window.codexRelay = "wss://nest.fixture.invalid/relay";
        window.DisplayCodexAccounts();
        window.navigation.Controls.OfType<RadioButton>().Single(b => b.Text == "Agentic").Checked = true;
        window.Show(); Application.DoEvents();
        foreach (var size in new[] { new Size(1200, 760), new Size(900, 620) })
        {
            window.ClientSize = size; window.CreateControl(); window.PerformLayout(); Application.DoEvents();
            using var bitmap = new Bitmap(window.Width, window.Height); window.DrawToBitmap(bitmap, new Rectangle(0, 0, window.Width, window.Height));
            bitmap.Save(Path.Combine(output, $"codex-panel-{size.Width}.png"));
            if (window.codexAccounts.Rows.Count != 2 || window.codexMachines.Rows.Count != 2 || !window.codexRevoke.Enabled || window.codexGrant.Enabled)
                throw new InvalidOperationException("Codex account/machine selection or action state is invalid.");
            foreach (var button in new[] { window.codexGrant, window.codexRevoke, window.codexMessaging })
                if (button.Bounds.Right > button.Parent!.ClientSize.Width || button.Bounds.Bottom > button.Parent.ClientSize.Height)
                    throw new InvalidOperationException("Codex action is clipped.");
            if (window.codexAccounts.ClientSize.Height < window.codexAccounts.ColumnHeadersHeight + 2 * window.codexAccounts.RowTemplate.Height ||
                window.codexAccounts.Columns.Cast<DataGridViewColumn>().Sum(c => c.Width) > window.codexAccounts.ClientSize.Width + 2)
                throw new InvalidOperationException($"Codex accounts need visible rows and bounded columns ({window.codexAccounts.ClientSize}, header {window.codexAccounts.ColumnHeadersHeight}, columns {window.codexAccounts.Columns.Cast<DataGridViewColumn>().Sum(c => c.Width)}).");
        }
        window.codexShowAll.Checked = true;
        if (window.codexAccounts.Rows.Count != 3) throw new InvalidOperationException("All-account option omitted a user.");
        window.codexAccounts.ClearSelection(); window.codexAccounts.Rows[1].Selected = true;
        if (window.CodexAccount?.Username != "agentic-coord" || !window.codexHandoff.Text.Contains("Existing Nest username: agentic-coord"))
            throw new InvalidOperationException("Handoff did not follow the selected account.");
        window.codexReference.SelectedIndex = AuditHandoffIndex;
        if (!window.codexHandoff.Text.StartsWith("BiRD Agentic audit handoff") ||
            !window.codexHandoff.Text.Contains("Existing Nest username: agentic-coord"))
            throw new InvalidOperationException("Audit handoff did not follow the selected account.");
        var guideTab = (TabPage)window.codexReference.Parent!.Parent!.Parent!;
        ((TabControl)guideTab.Parent!).SelectedTab = guideTab;
        window.PerformLayout(); Application.DoEvents();
        var auditCopy = window.codexReference.Parent.Controls.OfType<Button>().Single(b => b.Text == "Copy audit handoff");
        if (!auditCopy.Visible || auditCopy.Right > auditCopy.Parent!.ClientSize.Width || auditCopy.Bottom > auditCopy.Parent.ClientSize.Height)
            throw new InvalidOperationException("Audit copy action does not fit the 900px preview.");
        using (var bitmap = new Bitmap(window.Width, window.Height))
        {
            window.DrawToBitmap(bitmap, new Rectangle(0, 0, window.Width, window.Height));
            bitmap.Save(Path.Combine(output, "codex-audit-handoff-900.png"));
        }
        Console.WriteLine("PASS Codex panel renders at 1200/900px, preserves account identity, shows all-account option and fits action buttons; no live UI used.");
    }
}
