namespace BetterRemoteDesktop;

// Recorded Nest events are history, independent of current presence freshness.
internal sealed class BirdsEyeRecentDetails : Panel
{
    private readonly Button toggle = new() { FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleLeft, TabStop = true };
    private readonly TextBox history = new() { ReadOnly = true, Multiline = true, WordWrap = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None };
    internal bool Expanded { get; private set; }
    internal event Action? ExpansionChanged;
    internal int ToggleHeight => Math.Max(24, Font.Height + 7);
    internal int DesiredHeight => ToggleHeight + (Expanded ? Math.Min(240, Font.Height * Math.Max(2, history.Lines.Length) + 12) : 0);
    internal Button Expander => toggle;
    internal string HistoryText => history.Text;
    internal BirdsEyeRecentDetails()
    {
        Controls.Add(history); Controls.Add(toggle); toggle.BringToFront();
        toggle.FlatAppearance.BorderSize = 0;
        toggle.Click += (_, _) => SetExpanded(!Expanded);
        RefreshCaption();
    }
    internal void SetExpanded(bool expanded)
    {
        if (Expanded == expanded) return;
        Expanded = expanded;
        RefreshCaption();
        ExpansionChanged?.Invoke();
    }
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        toggle.SetBounds(0, 0, ClientSize.Width, ToggleHeight);
        history.SetBounds(0, ToggleHeight, ClientSize.Width, Math.Max(0, ClientSize.Height - ToggleHeight));
    }
    internal void Update(NestAdminMachine host)
        => Update("Recent activity for " + host.Name, "Last ten recorded activity triggers for " + host.Name, Format(host.RecentTriggers));
    internal void Update(string name, string description, string text)
    {
        BackColor = history.BackColor = toggle.BackColor = AppAppearance.Background;
        ForeColor = history.ForeColor = toggle.ForeColor = AppAppearance.Muted;
        toggle.Height = ToggleHeight; history.Visible = Expanded;
        toggle.AccessibleName = name;
        history.AccessibleName = description;
        if (history.Text != text) history.Text = text;
        RefreshCaption();
    }
    private void RefreshCaption()
    { toggle.Text = (Expanded ? "▾ " : "▸ ") + "Recent activity"; toggle.AccessibleDescription = Expanded ? "Collapse recorded activity" : "Expand recorded activity"; history.Visible = Expanded; }
    internal static string Format(IEnumerable<NestRecentTrigger>? triggers)
    {
        var lines = (triggers ?? []).Where(item => item is not null && (ToolLabel(item) ?? Label(item.Kind)) is not null && item.At != default).Take(10)
            .Select(item => (ToolLabel(item) ?? Label(item.Kind)) + ActorLabel(item) + Environment.NewLine + item.At.ToLocalTime().ToString("g")).ToArray();
        return lines.Length == 0 ? "No recorded activity" : string.Join(Environment.NewLine, lines);
    }
    internal static string ActorLabel(NestRecentTrigger item)
    {
        if (item.Actor?.ClientKind is "codex" or "cli" || item.Source is "mcp" or "cli" || item.Kind is "codex-connected" or "codex-activity")
            return item.SessionName is { Length: > 0 } sessionName ? " · " + sessionName : " · Session name unavailable";
        return item.Actor?.Name is { Length: > 0 } name
            ? " · " + name + (item.Actor.Verified ? "" : " (device-reported)") : "";
    }
    internal static string? ToolLabel(NestRecentTrigger item) => item.Kind == "codex-tool" &&
        new CodexToolCall(item.Id ?? "", item.Source ?? "", item.Tool ?? "").Valid()
        ? item.Source!.ToUpperInvariant() + " · " + item.Tool : null;
    private static string? Label(string kind) => kind switch
    {
        "host-online" => "Host came online", "viewer-joined" => "Viewer joined",
        "mcp-live-view" => "MCP live view started", "cli-live-view" => "CLI live view started",
        "transfer-started" => "Transfer started", "codex-connected" => "Agentic connected", "codex-activity" => "Agentic activity", _ => null
    };
}
