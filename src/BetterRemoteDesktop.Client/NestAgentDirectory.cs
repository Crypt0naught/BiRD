namespace BetterRemoteDesktop.Client;

internal sealed class NestAgentDirectory : Form
{
    private readonly NestLibrary nest;
    private readonly ListView agents = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };
    private readonly TextBox projects = new() { Width = 180, PlaceholderText = "All projects", AccessibleName = "Filter by project tags" };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly TextBox summary = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, AccessibleName = "Selected agent's published summary" };
    private readonly Button copy = new() { Text = "Copy agent ID", AutoSize = true, Enabled = false };
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 5000 };
    private readonly CancellationTokenSource stop = new();
    private bool loading;
    private readonly bool preview;
    private readonly NestConversationPanel conversation;
    private string? targetThread;
    protected override bool ShowWithoutActivation => preview;

    internal NestAgentDirectory(NestLibrary nest, bool preview = false, string? targetThread = null)
    {
        this.nest = nest; this.preview = preview;
        this.targetThread = targetThread;
        conversation = new NestConversationPanel(nest, preview) { Dock = DockStyle.Fill };
        Text = "Nest · Shared agent directory"; StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(1200, 720); MinimumSize = new Size(1000, 650);
        Font = new Font("Segoe UI", 10); BackColor = AppAppearance.Background; ForeColor = AppAppearance.Text;
        agents.BackColor = summary.BackColor = AppAppearance.Surface; agents.ForeColor = summary.ForeColor = AppAppearance.Text;
        agents.Columns.Add("Agent", 190); agents.Columns.Add("User", 130); agents.Columns.Add("Projects", 170);
        agents.Columns.Add("Status", 90); agents.Columns.Add("Computer", 190);
        var reload = new Button { Text = "Refresh", AutoSize = true };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        foreach (var button in new[] { reload, copy, close }) AppAppearance.StyleButton(button);
        var tools = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        tools.Controls.AddRange([new Label { Text = "Projects", AutoSize = true, Margin = new Padding(3, 8, 6, 0) }, projects, reload, copy, close]);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize)); layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize)); layout.RowStyles.Add(new(SizeType.Absolute, 100)); layout.RowStyles.Add(new(SizeType.Absolute, 32));
        layout.Controls.Add(tools); layout.Controls.Add(agents);
        layout.Controls.Add(new Label { Text = "Published status", AutoSize = true, Margin = new Padding(3, 10, 3, 6) });
        layout.Controls.Add(summary); layout.Controls.Add(status);
        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        columns.ColumnStyles.Add(new(SizeType.Percent, 43)); columns.ColumnStyles.Add(new(SizeType.Percent, 57));
        columns.Controls.Add(layout); columns.Controls.Add(conversation); Controls.Add(columns);
        agents.SelectedIndexChanged += (_, _) => ShowSelection();
        copy.Click += (_, _) =>
        {
            if (Selected is not { } selected) return;
            try { Clipboard.SetText(selected.Id.ToString()); status.Text = "Agent ID copied for a directed handoff."; }
            catch (System.Runtime.InteropServices.ExternalException) { status.Text = "Clipboard is busy. Try again."; }
        };
        reload.Click += async (_, _) => await Reload();
        projects.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await Reload(); } };
        refresh.Tick += async (_, _) => await Reload();
        Shown += async (_, _) => { if (!preview) { refresh.Start(); await Reload(); } };
        FormClosed += (_, _) => { refresh.Stop(); stop.Cancel(); };
        CancelButton = close;
    }

    private NestAgent? Selected => agents.SelectedItems.Count == 1 ? agents.SelectedItems[0].Tag as NestAgent : null;
    private void ShowSelection() { copy.Enabled = Selected is not null; summary.Text = Selected?.Summary ?? "Select an agent to read the status it has published."; conversation.SelectRecipient(Selected); }

    private async Task Reload()
    {
        if (loading || IsDisposed || stop.IsCancellationRequested) return;
        loading = true;
        try
        {
            string[] filter = projects.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var result = await nest.Collaborate(new("directory"), stop.Token);
            if (IsDisposed || stop.IsCancellationRequested) return;
            Guid? selected = Selected?.Id;
            agents.BeginUpdate();
            try
            {
                agents.Items.Clear();
                foreach (var agent in result.Agents ?? [])
                {
                    if (filter.Length != 0 && !filter.Any(p => agent.Projects.Contains(p, StringComparer.OrdinalIgnoreCase))) continue;
                    string machine = agent.HostId is null ? "Unassigned" : nest.Profiles.FirstOrDefault(p => p.Endpoint.Cloud.Any(c => c.HostId == agent.HostId))?.Name ?? "Assigned computer";
                    var item = new ListViewItem([agent.Name, agent.Owner, string.Join(", ", agent.Projects), agent.Online ? "Online" : "Offline", machine]) { Tag = agent };
                    agents.Items.Add(item); item.Selected = selected == agent.Id || selected is null && targetThread == agent.Thread;
                }
                targetThread = null;
            }
            finally { agents.EndUpdate(); }
            status.Text = $"{agents.Items.Count} agents · signed in as {nest.Login?.Username}";
            conversation.SetDirectory(result.Agents ?? []);
            ShowSelection();
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or ArgumentException or InvalidOperationException)
        {
            if (!IsDisposed && !stop.IsCancellationRequested)
            { agents.Items.Clear(); conversation.SetDirectory([]); summary.Clear(); copy.Enabled = false; status.Text = ex.Message; }
        }
        finally { loading = false; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            refresh.Dispose();
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            stop.Dispose();
        }
        base.Dispose(disposing);
    }

    internal static void RenderPreview(string output)
    {
        Directory.CreateDirectory(output);
        // No saved account reads, network calls or clipboard writes in this fixture.
        var library = new NestLibrary(Path.Combine(Path.GetTempPath(), "bird-directory-preview-" + Guid.NewGuid().ToString("N")));
        try
        {
            using var window = new NestAgentDirectory(library, preview: true)
                { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000) };
            window.agents.Items.Add(new ListViewItem(["CRS review", "alex", "bird, crs", "Online", "LabHost"]));
            window.agents.Items.Add(new ListViewItem(["BiRD verification", "alex", "bird", "Online", "Build VM"]));
            window.agents.Items.Add(new ListViewItem(["CRS implementation", "morgan", "crs", "Offline", "Assigned computer"]));
            window.summary.Text = "Waiting for approval or input in the owning Codex app.";
            window.status.Text = "3 agents · signed in as alex";
            window.Show(); Application.DoEvents(); window.PerformLayout();
            window.conversation.PreviewConversation(false); Application.DoEvents();
            using var image = new Bitmap(window.Width, window.Height);
            window.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
            image.Save(Path.Combine(output, "nest-agent-directory.png"));
            window.conversation.PreviewConversation(true); Application.DoEvents();
            window.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
            image.Save(Path.Combine(output, "nest-agent-files.png"));
        }
        finally { library.Close(); }
    }
}
