namespace BetterRemoteDesktop;

// Keep the shortcut row in logical units even when the surrounding form also autoscales.
internal sealed class BirdsEyeHeader : Panel
{
    private readonly Label title;
    private readonly Font titleFont = new("Segoe UI", 12, FontStyle.Bold);
    private readonly BirdsEyeFeedButton birdBox = new(false), activity = new(true);
    private readonly ToolTip tips = new();
    private int layoutDpi = 96;
    private bool arranging;
    internal event EventHandler? BirdBoxRequested;
    internal event EventHandler? CodexActivityRequested;

    internal BirdsEyeHeader(string caption)
    {
        Dock = DockStyle.Fill; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; Margin = Padding.Empty;
        AccessibleName = "Bird's Eye shortcuts"; BackColor = AppAppearance.Background; ForeColor = AppAppearance.Text;
        title = new Label { Text = caption, Font = titleFont, AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        birdBox.AccessibleName = "BirdBox"; birdBox.AccessibleDescription = "Open the message feed";
        activity.AccessibleName = "Agentic Activity"; activity.AccessibleDescription = "Open Agentic tool activity";
        tips.SetToolTip(birdBox, "BirdBox"); tips.SetToolTip(activity, "Agentic Activity");
        birdBox.Click += (_, _) => BirdBoxRequested?.Invoke(this, EventArgs.Empty);
        activity.Click += (_, _) => CodexActivityRequested?.Invoke(this, EventArgs.Empty);
        Controls.AddRange([title, birdBox, activity]);
        RescaleForDpi(DeviceDpi);
    }

    internal void SetAgenticVisible(bool visible)
    {
        birdBox.Visible = visible;
        activity.Visible = visible;
        PerformLayout();
    }

    private int Pixels(int logical) => (logical * layoutDpi + 48) / 96;
    internal void RescaleForDpi(int dpi)
    {
        layoutDpi = Math.Clamp(dpi, 96, 768);
        PerformLayout(); Parent?.PerformLayout(); Invalidate(true);
    }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); RescaleForDpi(DeviceDpi); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); RescaleForDpi(DeviceDpi); }
    public override Size GetPreferredSize(Size proposedSize) => new(1, Pixels(44));

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (arranging || title is null) return;
        arranging = true;
        try
        {
            int left = Pixels(3), gap = Pixels(12), size = Pixels(36), bottom = Pixels(8);
            // Constrained sidebars give up title width first; the two actual buttons never overlap or overflow.
            int available = Math.Max(0, ClientSize.Width - left);
            gap = Math.Min(gap, Math.Max(0, available / 8));
            size = Math.Min(size, Math.Max(0, (available - gap) / 2));
            int titleRoom = Math.Max(0, available - 2 * size - gap);
            int titleGap = titleRoom > gap ? gap : 0;
            int titleWidth = Math.Min(title.GetPreferredSize(Size.Empty).Width, Math.Max(0, titleRoom - titleGap));
            int top = Math.Max(0, (ClientSize.Height - bottom - size) / 2);
            title.SetBounds(left, top, titleWidth, size);
            int x = left + titleWidth + (titleWidth > 0 ? titleGap : 0);
            birdBox.SetBounds(x, top, size, size); activity.SetBounds(x + size + gap, top, size, size);
        }
        finally { arranging = false; }
    }
    protected override void Dispose(bool disposing)
    { if (disposing) tips.Dispose(); base.Dispose(disposing); if (disposing) titleFont.Dispose(); }
}

internal sealed class BirdsEyeFeedButton : Button
{
    private readonly bool codex;
    internal BirdsEyeFeedButton(bool codex)
    {
        this.codex = codex; AutoSize = false; Margin = Padding.Empty;
        AppAppearance.StyleButton(this);
        // StyleButton's physical minimum/padding are for text buttons; this square is sized by the logical header.
        MinimumSize = Size.Empty; Padding = Padding.Empty; Size = new(36, 36);
        Resize += (_, _) => Invalidate();
    }

    internal static RectangleF GlyphBounds(Size client)
    {
        float side = Math.Max(0, Math.Min(client.Width, client.Height) * 2f / 3f);
        return new((client.Width - side) / 2, (client.Height - side) / 2, side, side);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var bounds = GlyphBounds(ClientSize);
        if (bounds.Width < 1) return;
        if (codex) { CodexBadge.Paint(e.Graphics, ForeColor, Rectangle.Round(bounds)); return; }
        var state = e.Graphics.Save();
        try
        {
            // All geometry follows the actual client face, independent of DeviceDpi or a second parent scale.
            e.Graphics.TranslateTransform(bounds.X, bounds.Y);
            e.Graphics.ScaleTransform(bounds.Width / 24f, bounds.Height / 24f);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var pen = new Pen(ForeColor, 1.6f) { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
            e.Graphics.DrawLines(pen, [new(1, 1), new(23, 1), new(23, 17), new(12, 17), new(5, 23), new(5, 17), new(1, 17), new(1, 1)]);
            using var dots = new SolidBrush(ForeColor);
            foreach (int x in new[] { 6, 12, 18 }) e.Graphics.FillEllipse(dots, x - 1.25f, 7.5f, 2.5f, 2.5f);
        }
        finally { e.Graphics.Restore(state); }
    }
}
