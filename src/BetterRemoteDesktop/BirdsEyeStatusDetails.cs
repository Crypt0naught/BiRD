namespace BetterRemoteDesktop;

internal sealed class BirdsEyeStatusDetails : Panel
{
    private readonly Label status = new() { AutoEllipsis = true };
    internal Button Expander { get; } = new() { FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleLeft };
    internal Button Settings { get; } = new() { FlatStyle = FlatStyle.Flat, Text = "⚙ Settings" };
    internal bool Expanded { get; private set; } = true;
    internal event Action? ExpansionChanged;
    private int ToggleHeight => Math.Max(24, Font.Height + 7);
    private int StatusHeight => Font.Height * 4 + 5;
    internal int DesiredHeight => ToggleHeight + (Expanded ? StatusHeight + (HasSettings ? ToggleHeight : 0) : 0);
    private bool HasSettings { get; }

    internal BirdsEyeStatusDetails(bool settings)
    {
        HasSettings = settings;
        Expander.FlatAppearance.BorderSize = 0;
        Controls.AddRange([Expander, status, Settings]);
        Expander.Click += (_, _) => { Expanded = !Expanded; RefreshCaption(); ExpansionChanged?.Invoke(); };
        RefreshCaption();
    }

    internal void Update(string computer, string route, string controller, string version, string build, bool allowed)
    {
        BackColor = AppAppearance.Background;
        ForeColor = Expander.ForeColor = Settings.ForeColor = status.ForeColor = AppAppearance.Muted;
        Expander.BackColor = Settings.BackColor = AppAppearance.Background;
        Expander.AccessibleName = "Status Info for " + computer;
        Settings.AccessibleName = "Settings for " + computer;
        Settings.Enabled = allowed;
        status.Text = string.Join(Environment.NewLine, route, controller, version, build);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        Expander.SetBounds(0, 0, ClientSize.Width, ToggleHeight);
        status.SetBounds(6, ToggleHeight, Math.Max(1, ClientSize.Width - 12), StatusHeight);
        Settings.SetBounds(6, status.Bottom, Math.Min(105, Math.Max(1, ClientSize.Width - 12)), ToggleHeight);
    }

    private void RefreshCaption()
    {
        Expander.Text = (Expanded ? "▾ " : "▸ ") + "Status Info";
        Expander.AccessibleDescription = Expanded ? "Collapse status information" : "Expand status information";
        status.Visible = Expanded;
        Settings.Visible = Expanded && HasSettings;
    }
}
