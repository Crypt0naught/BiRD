namespace BetterRemoteDesktop;

// Native, selectable conversation messages shared by the viewer and Nest.
internal sealed class AgentChatTranscript : Panel
{
    private readonly List<(Panel Box, RichTextBox Body, Label Label, bool User)> messages = [];
    private bool arranging;

    internal AgentChatTranscript()
    {
        Dock = DockStyle.Fill; AutoScroll = true; BackColor = AppAppearance.Surface;
        DoubleBuffered = true;
        AccessibleName = "Live Codex conversation";
    }

    internal void Render(AgentPanelState snapshot)
    {
        int scroll = -AutoScrollPosition.Y;
        bool bottom = scroll + ClientSize.Height >= DisplayRectangle.Height - 32;
        SuspendLayout();
        foreach (var item in messages) item.Box.Dispose();
        messages.Clear();
        foreach (var item in snapshot.Items) Add(item.Kind, item.Text);
        foreach (var item in snapshot.Prompts.Where(p => p.State != "accepted"))
            Add("delivery", $"{item.Sender} · {item.State}\n{item.Text}");
        ResumeLayout(false);
        ArrangeMessages();
        AutoScrollPosition = new Point(0, bottom ? DisplayRectangle.Height : scroll);
    }

    private void Add(string kind, string text)
    {
        bool user = kind == "user";
        bool detail = kind is not ("user" or "assistant");
        var box = new Panel { BackColor = user ? AppAppearance.Selection : BackColor };
        var label = new Label { Text = kind switch { "user" => "User", "assistant" => "Codex", _ => kind },
            AutoSize = true, ForeColor = AppAppearance.Muted, BackColor = box.BackColor, Font = Font };
        var body = new RichTextBox { ReadOnly = true, BorderStyle = BorderStyle.None, DetectUrls = false, WordWrap = true,
            ScrollBars = RichTextBoxScrollBars.None, TabStop = false, Text = text, Font = Font,
            BackColor = box.BackColor, ForeColor = detail ? AppAppearance.Muted : AppAppearance.Text };
        box.Controls.Add(label); box.Controls.Add(body); Controls.Add(box);
        if (user) AppAppearance.RoundCorners(box, 14);
        messages.Add((box, body, label, user));
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); ArrangeMessages(); }

    private void ArrangeMessages()
    {
        if (arranging || ClientSize.Width <= 0) return;
        arranging = true;
        try
        {
            int scroll = -AutoScrollPosition.Y;
            int available = Math.Max(100, ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 32);
            int column = Math.Min(860, available), left = Math.Max(16, (available - column) / 2 + 16), y = 20;
            foreach (var (box, body, label, user) in messages)
            {
                int width = user ? Math.Max(100, (int)(column * .84)) : column;
                int inner = Math.Max(50, width - 32);
                int height = TextRenderer.MeasureText(body.Text + "\n", body.Font, new Size(inner - 8, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix).Height + 8;
                label.Location = new(16, 12);
                body.SetBounds(16, label.Bottom + 8, inner, height);
                box.SetBounds(left + (user ? column - width : 0), y - scroll, width, body.Bottom + 14);
                y += box.Height + 22;
            }
            AutoScrollMinSize = new(0, y);
        }
        finally { arranging = false; }
    }
}
