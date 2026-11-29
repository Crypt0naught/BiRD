namespace BetterRemoteDesktop;

public static class CodexBadge
{
    // Unmodified official app assets; see Assets/CodexBadge.NOTICE.txt.
    private static readonly Image light = Load("Light"), dark = Load("Dark");

    private static Image Load(string variant)
    {
        using var stream = typeof(CodexBadge).Assembly.GetManifestResourceStream("BiRD.CodexBadge." + variant)!;
        using var original = Image.FromStream(stream);
        return new Bitmap(original);
    }

    public static void Paint(Graphics graphics, Color color, Rectangle bounds, bool active = false, ConnectedViewer? actor = null)
    {
        var state = graphics.Save();
        try
        {
            if (active)
            {
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                foreach (var (width, alpha) in new[] { (9f, 24), (5f, 60), (2f, 210) })
                {
                    using var halo = new Pen(Color.FromArgb(alpha, 67, 240, 117), width);
                    graphics.DrawRectangle(halo, bounds.Left + 1, bounds.Top + 1, Math.Max(1, bounds.Width - 2), Math.Max(1, bounds.Height - 2));
                }
            }
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            graphics.DrawImage(color.GetBrightness() >= .5f ? dark : light, bounds);
            if (actor is { ClientKind: "codex", InteractionPlatform: "android" }) PaintAndroidHead(graphics, bounds);
        }
        finally { graphics.Restore(state); }
    }

    private static void PaintAndroidHead(Graphics graphics, Rectangle bounds)
    {
        // Geometry matches Assets/AndroidBadgeOverlay.svg (see its NOTICE). The official Codex
        // raster remains unchanged; the Android head is a separate display layer.
        graphics.TranslateTransform(bounds.Left, bounds.Top);
        graphics.ScaleTransform(bounds.Width / 64f, bounds.Height / 64f);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var outline = new Pen(Color.FromArgb(12, 25, 38), 5)
        { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
        using var antenna = new Pen(Color.FromArgb(164, 198, 57), 2.8f)
        { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
        foreach (var (a, b) in new[] { (new PointF(21, 47), new PointF(16, 39)), (new PointF(43, 47), new PointF(48, 39)) })
        { graphics.DrawLine(outline, a, b); graphics.DrawLine(antenna, a, b); }
        using var head = new System.Drawing.Drawing2D.GraphicsPath();
        head.AddLine(12, 63, 12, 58); head.AddArc(12, 41, 40, 34, 180, 180);
        head.AddLine(52, 58, 52, 63); head.CloseFigure();
        using var green = new SolidBrush(Color.FromArgb(164, 198, 57));
        using var edge = new Pen(Color.FromArgb(12, 25, 38), 2);
        graphics.FillPath(green, head); graphics.DrawPath(edge, head);
        using var eyes = new SolidBrush(Color.FromArgb(20, 39, 55));
        graphics.FillEllipse(eyes, 20.7f, 52.7f, 4.6f, 4.6f); graphics.FillEllipse(eyes, 38.7f, 52.7f, 4.6f, 4.6f);
    }

}
