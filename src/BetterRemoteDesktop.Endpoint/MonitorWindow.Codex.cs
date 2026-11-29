using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private readonly DataGridView codexAccounts = Grid(), codexMachines = Grid();
    private readonly CheckBox codexShowAll = new() { Text = "Show all Nest accounts", AutoSize = true };
    private readonly Label codexSummary = new() { AutoSize = true, ForeColor = Muted };
    private readonly Button codexGrant = new() { Text = "Add machine access", AutoSize = true };
    private readonly Button codexRevoke = new() { Text = "Remove machine access…", AutoSize = true };
    private readonly Button codexMessaging = new() { Text = "Enable messaging", AutoSize = true };
    private readonly TextBox codexHandoff = GuideBox();
    private readonly ComboBox codexReference = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210, AccessibleName = "Agentic reference" };
    private const int AuditHandoffIndex = 1;
    private static readonly string[] CodexReferences = ["", ""];
    private NestAccountInfo[] codexAccountInventory = [];
    private NestEnrollmentInfo[] codexMachineInventory = [];
    private string? codexRelay;
    private bool updatingCodex;
    private NestAccountInfo? CodexAccount => codexAccounts.SelectedRows.Count == 1 ? codexAccounts.SelectedRows[0].Tag as NestAccountInfo : null;
    private NestEnrollmentInfo? CodexMachine => codexMachines.SelectedRows.Count == 1 ? codexMachines.SelectedRows[0].Tag as NestEnrollmentInfo : null;

    private Panel CodexPage()
    {
        AddColumns(codexAccounts, ("Nest account", 28), ("Role", 15), ("Status", 20), ("Messaging", 20), ("Saved hosts", 17));
        AddColumns(codexMachines, ("Machine", 38), ("Access for selected account", 42), ("Host", 20));
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var access = new TabPage("Accounts and machines") { BackColor = Surface, Padding = new Padding(8) };
        var accessLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        accessLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        accessLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        accessLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var layout = new TableLayoutPanel { Dock = DockStyle.Top, Height = 320, ColumnCount = 1, RowCount = 3 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scroll.SizeChanged += (_, _) => layout.Height = Math.Max(320, scroll.ClientSize.Height);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
        layout.Controls.Add(codexAccounts, 0, 0);
        var hint = new Label { Text = "Select an account above, then a machine below. Changes use Nest’s administrator access controls.", AutoSize = true, Margin = new Padding(3, 9, 3, 9) };
        layout.SizeChanged += (_, _) => hint.MaximumSize = new Size(Math.Max(100, layout.ClientSize.Width - 6), 0);
        layout.Controls.Add(hint, 0, 1);
        layout.Controls.Add(codexMachines, 0, 2);
        var actions = Toolbar();
        foreach (var button in new[] { codexGrant, codexRevoke, codexMessaging }) AppAppearance.StyleButton(button);
        actions.Controls.AddRange([codexGrant, codexRevoke, codexMessaging]);
        scroll.Controls.Add(layout); accessLayout.Controls.Add(scroll, 0, 0); accessLayout.Controls.Add(actions, 0, 1);
        access.Controls.Add(accessLayout); tabs.TabPages.Add(access);

        var handoff = new TabPage("New chat handoff") { BackColor = Surface, Padding = new Padding(8) };
        var handoffLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        handoffLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        handoffLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); handoffLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var guideTools = Toolbar();
        codexReference.Items.AddRange(["New chat instructions", "Audit handoff"]);
        codexReference.SelectedIndex = 0;
        var copy = Action("Copy instructions for a new chat", () =>
        {
            bool audit = codexReference.SelectedIndex == AuditHandoffIndex;
            try
            {
                Clipboard.SetText(CodexGuide.Handoff(CodexAccount, codexRelay, CodexMachine, audit));
                feedback.Text = audit ? "Audit handoff copied." : "Agentic instructions copied; no credentials included.";
            }
            catch (System.Runtime.InteropServices.ExternalException) { feedback.Text = "Clipboard is busy. Try copying again."; }
            return Task.CompletedTask;
        });
        codexReference.SelectedIndexChanged += (_, _) =>
        {
            copy.Text = codexReference.SelectedIndex == AuditHandoffIndex ? "Copy audit handoff" : "Copy instructions for a new chat";
            UpdateCodexHandoff();
        };
        guideTools.Controls.AddRange([codexReference, copy]);
        handoffLayout.Controls.Add(guideTools, 0, 0); handoffLayout.Controls.Add(codexHandoff, 0, 1);
        handoff.Controls.Add(handoffLayout); tabs.TabPages.Add(handoff);
        codexAccounts.SelectionChanged += (_, _) => { if (!updatingCodex) DisplayCodexMachines(); };
        codexMachines.SelectionChanged += (_, _) => { if (!updatingCodex) { UpdateCodexHandoff(); UpdateCodexActions(); } };
        codexShowAll.CheckedChanged += (_, _) => DisplayCodexAccounts();
        codexGrant.Click += async (_, _) => await ChangeCodexAccess(remove: false);
        codexRevoke.Click += async (_, _) => await ChangeCodexAccess(remove: true);
        codexMessaging.Click += async (_, _) => await RunRequest(async () =>
        {
            if (CodexAccount is not { } account) return;
            await Post<NestAdminCommand, NestAdminReply>("/admin/accounts", new(account.Collaboration ? "collaboration-disable" : "collaboration-enable", account.Username));
            await ReadCodexPanel();
        });
        var tools = Toolbar(); tools.Controls.AddRange([codexShowAll, Action("Refresh", RefreshDashboard)]);
        codexSummary.Text = "Reuse one Nest account across that Agentic user’s chats. Agentic-role and Agentic/Codex-named accounts appear here; show all for other usernames.";
        UpdateCodexHandoff();
        var page = Page("Agentic", "Agentic · MCP, CLI and machine access", codexSummary, tools, tabs);
        ((TableLayoutPanel)page.Controls[0]).ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        page.SizeChanged += (_, _) => codexSummary.MaximumSize = new Size(Math.Max(100, page.ClientSize.Width - 32), 0);
        return page;
    }

    private static TextBox GuideBox() => new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, WordWrap = true,
        ScrollBars = ScrollBars.Vertical, BackColor = Surface, ForeColor = Ink, Font = new Font("Consolas", 10), AccessibleName = "Agentic setup instructions" };

    private async Task ReadCodexPanel()
    {
        var accountReply = await Post<NestAdminCommand, NestAdminReply>("/admin/accounts", new("list"));
        var machineReply = await Post<NestEnrollmentCommand, NestEnrollmentReply>("/admin/enrollments", new("list", IncludeAssigned: true));
        if (IsDisposed) return;
        codexAccountInventory = accountReply.Accounts; codexMachineInventory = machineReply.Machines;
        codexRelay = EndpointConfig.Load(configurationPath).DeploymentSettings?.Relay;
        DisplayCodexAccounts();
    }

    private void DisplayCodexAccounts()
    {
        string? selected = CodexAccount?.Username;
        updatingCodex = true;
        try
        {
            codexAccounts.Rows.Clear();
            foreach (var account in codexAccountInventory.Where(a => codexShowAll.Checked || CodexGuide.IsCodexAccount(a)))
            {
                int row = codexAccounts.Rows.Add(account.Username, NestProtocol.RoleDisplayName(account.Role), account.Banned ? "Banned" : account.MustChange ? "Password change required" : "Active",
                    account.Collaboration ? "Enabled" : "Disabled", account.SavedHosts);
                codexAccounts.Rows[row].Tag = account;
            }
            codexAccounts.ClearSelection();
            var match = codexAccounts.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => string.Equals((r.Tag as NestAccountInfo)?.Username, selected, StringComparison.OrdinalIgnoreCase))
                ?? codexAccounts.Rows.Cast<DataGridViewRow>().FirstOrDefault();
            if (match is not null) match.Selected = true;
        }
        finally { updatingCodex = false; }
        DisplayCodexMachines();
    }

    private void DisplayCodexMachines()
    {
        string? selected = CodexMachine?.Id;
        updatingCodex = true;
        try
        {
            codexMachines.Rows.Clear();
            if (CodexAccount is { } account)
                foreach (var machine in codexMachineInventory)
                {
                    int row = codexMachines.Rows.Add(machine.Name, CodexGuide.AccessLabel(account, machine), machine.Online ? "Online" : "Offline");
                    codexMachines.Rows[row].Tag = machine;
                }
            codexMachines.ClearSelection();
            var match = codexMachines.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => (r.Tag as NestEnrollmentInfo)?.Id == selected)
                ?? codexMachines.Rows.Cast<DataGridViewRow>().FirstOrDefault();
            if (match is not null) match.Selected = true;
        }
        finally { updatingCodex = false; }
        UpdateCodexHandoff(); UpdateCodexActions();
    }

    private void UpdateCodexHandoff()
    {
        int index = codexReference.SelectedIndex;
        string text = index > AuditHandoffIndex ? CodexGuide.Resource(CodexReferences[index])
            : CodexGuide.Handoff(CodexAccount, codexRelay, CodexMachine, audit: index == AuditHandoffIndex);
        if (codexHandoff.Text != text) codexHandoff.Text = text;
    }

    private void UpdateCodexActions()
    {
        var account = CodexAccount; var machine = CodexMachine;
        bool assigned = account is not null && machine?.AssignedTo.Contains(account.Username, StringComparer.OrdinalIgnoreCase) == true;
        codexGrant.Enabled = !busy && account is { Banned: false, MustChange: false, Role: not "Admin" } && machine is { Allowed: true, Registered: true, ReviewRequired: false }
            && !(NestProtocol.IsAgenticRole(account.Role) && machine.NotForCodex) && !assigned;
        codexRevoke.Enabled = !busy && account is { Role: not "Admin" } && assigned;
        codexMessaging.Enabled = !busy && account is { Banned: false, MustChange: false };
        codexMessaging.Text = account?.Collaboration == true ? "Disable messaging" : "Enable messaging";
    }

    private Task ChangeCodexAccess(bool remove)
    {
        if (CodexAccount is not { } account || CodexMachine is not { } machine) return Task.CompletedTask;
        return RunRequest(async () =>
        {
            if (remove)
            {
                if (!await RevokeMachineAccess(machine, account.Username, this)) return;
            }
            else await Post<NestCommand, NestReply>("/admin/seeds", new("grant-access", Username: account.Username, HostId: machine.Id));
            await ReadCodexPanel();
            feedback.Text = $"{account.Username}: access {(remove ? "removed from" : "added to")} {machine.Name}.";
        });
    }
}
