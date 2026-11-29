using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace BetterRemoteDesktop;

internal sealed record AnuLanPalette(
    bool IsDark,
    Color Canvas,
    Color TopBar,
    Color Card,
    Color CardHover,
    Color Input,
    Color Border,
    Color Divider,
    Color TextPrimary,
    Color TextSecondary,
    Color TextMuted,
    Color AccentBlue,
    Color AccentBlueHover,
    Color AccentBluePressed,
    Color OnAccent,
    Color SecondaryButton,
    Color SecondaryButtonHover,
    Color ConnectedGreen,
    Color WarningAmber,
    Color DangerRed,
    Color ToggleOff)
{
    public static readonly AnuLanPalette Dark = new(
        IsDark: true,
        Canvas: Color.FromArgb(19, 22, 27),
        TopBar: Color.FromArgb(24, 28, 35),
        Card: Color.FromArgb(27, 32, 40),
        CardHover: Color.FromArgb(34, 40, 51),
        Input: Color.FromArgb(22, 26, 33),
        Border: Color.FromArgb(46, 53, 65),
        Divider: Color.FromArgb(40, 47, 58),
        TextPrimary: Color.FromArgb(241, 245, 251),
        TextSecondary: Color.FromArgb(154, 164, 178),
        TextMuted: Color.FromArgb(115, 127, 145),
        AccentBlue: Color.FromArgb(33, 118, 255),
        AccentBlueHover: Color.FromArgb(56, 134, 255),
        AccentBluePressed: Color.FromArgb(24, 96, 214),
        OnAccent: Color.White,
        SecondaryButton: Color.FromArgb(38, 45, 56),
        SecondaryButtonHover: Color.FromArgb(49, 58, 72),
        ConnectedGreen: Color.FromArgb(52, 208, 88),
        WarningAmber: Color.FromArgb(242, 169, 44),
        DangerRed: Color.FromArgb(235, 87, 87),
        ToggleOff: Color.FromArgb(58, 66, 80));

    public static readonly AnuLanPalette Light = new(
        IsDark: false,
        Canvas: Color.FromArgb(244, 246, 250),
        TopBar: Color.FromArgb(255, 255, 255),
        Card: Color.FromArgb(255, 255, 255),
        CardHover: Color.FromArgb(245, 248, 252),
        Input: Color.FromArgb(255, 255, 255),
        Border: Color.FromArgb(214, 221, 232),
        Divider: Color.FromArgb(228, 233, 240),
        TextPrimary: Color.FromArgb(22, 27, 34),
        TextSecondary: Color.FromArgb(88, 99, 115),
        TextMuted: Color.FromArgb(120, 132, 148),
        AccentBlue: Color.FromArgb(29, 112, 242),
        AccentBlueHover: Color.FromArgb(49, 128, 250),
        AccentBluePressed: Color.FromArgb(21, 90, 202),
        OnAccent: Color.White,
        SecondaryButton: Color.FromArgb(236, 240, 246),
        SecondaryButtonHover: Color.FromArgb(224, 230, 240),
        ConnectedGreen: Color.FromArgb(31, 163, 76),
        WarningAmber: Color.FromArgb(209, 134, 15),
        DangerRed: Color.FromArgb(214, 58, 58),
        ToggleOff: Color.FromArgb(182, 190, 203));

    private sealed record CrsThemeColors(string Surface, string Ink, string Muted, string Accent, string OnAccent, string Selected, string Line, string Bg);

    // Matches CRS assets/themes/catalog.json (MessageToast.cs) 1:1.
    private static readonly Dictionary<string, CrsThemeColors> CrsThemes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["default:light"] = new("#ffffff", "#203347", "#4d5d6e", "#176d69", "#ffffff", "#e9eef4", "#aab5c1", "#f5f7fa"),
        ["default:dark"] = new("#1c2b31", "#e3eeed", "#bdcdd3", "#72cabb", "#122b27", "#243e40", "#52656e", "#111d23"),
        ["silver:light"] = new("#ffffff", "#161c25", "#4d5969", "#455160", "#ffffff", "#dce2e9", "#8b96a5", "#eef0f3"),
        ["silver:dark"] = new("#191c22", "#f1f3f5", "#b8c0cb", "#c5cbd3", "#111317", "#343a44", "#606976", "#0d0f12"),
        ["city:light"] = new("#ffffff", "#033762", "#3f647e", "#033762", "#ffffff", "#cceffc", "#7cbdd9", "#eaf5fc"),
        ["city:dark"] = new("#0b2f4c", "#edf8ff", "#afcfe3", "#00bbf4", "#04253c", "#0e4264", "#3d80a7", "#061d33"),
        ["giants:light"] = new("#ffffff", "#3e1d62", "#6d567d", "#5c2d91", "#ffffff", "#fff0c4", "#b79acb", "#f4eff9"),
        ["giants:dark"] = new("#2b193f", "#fff5d8", "#d5c0e3", "#f2b426", "#2d1544", "#4a2d64", "#8b6aa3", "#1c102b"),
        ["duke:light"] = new("#ffffff", "#012169", "#405775", "#00539b", "#ffffff", "#dbeaff", "#809ac2", "#edf3fa"),
        ["duke:dark"] = new("#0d2347", "#f4f8ff", "#b9cde8", "#a6cdff", "#012169", "#183968", "#6a8dbd", "#08152c"),
        ["purdue:light"] = new("#ffffff", "#203347", "#4d5d6e", "#5c471f", "#ffffff", "#e9eef4", "#aab5c1", "#f5f7fa"),
        ["purdue:dark"] = new("#201e18", "#fff9ed", "#d0c7b2", "#CEB888", "#16130c", "#393225", "#867b62", "#11100d"),
        ["indiana:light"] = new("#ffffff", "#203347", "#4d5d6e", "#990000", "#ffffff", "#e9eef4", "#aab5c1", "#f5f7fa"),
        ["indiana:dark"] = new("#341216", "#fff9ec", "#e1c7bc", "#eee7d7", "#4a0000", "#6d151d", "#96595b", "#21090c"),
        ["chiefs:light"] = new("#ffffff", "#203347", "#4d5d6e", "#b50f2c", "#ffffff", "#e9eef4", "#aab5c1", "#f5f7fa"),
        ["chiefs:dark"] = new("#371018", "#fff8e8", "#ebc4bf", "#FFB81C", "#270609", "#6b1425", "#a94f5e", "#21070c"),
        ["cubs:light"] = new("#ffffff", "#203347", "#4d5d6e", "#0e3386", "#ffffff", "#e9eef4", "#aab5c1", "#f5f7fa"),
        ["cubs:dark"] = new("#102447", "#f5f8ff", "#bbcce8", "#ff8295", "#24101c", "#153b78", "#CC3433", "#061127"),
        ["marion-fire:light"] = new("#ffffff", "#203347", "#4d5d6e", "#9c2338", "#ffffff", "#e9eef4", "#aab5c1", "#f5f7fa"),
        ["marion-fire:dark"] = new("#3b121c", "#fff7e8", "#dfc5ae", "#e8ba69", "#381006", "#6b2030", "#a76569", "#1e080d"),
        ["marion-police:light"] = new("#ffffff", "#203347", "#4d5d6e", "#163453", "#ffffff", "#e9eef4", "#aab5c1", "#f5f7fa"),
        ["marion-police:dark"] = new("#142136", "#f4f7fc", "#bbc8d8", "#ccd5e2", "#0f1c30", "#293e59", "#647a97", "#080f1d"),
        ["raiders:light"] = new("#ffffff", "#203347", "#4d5d6e", "#292d31", "#ffffff", "#e9eef4", "#aab5c1", "#f5f7fa"),
        ["raiders:dark"] = new("#181a1d", "#f5f6f7", "#c0c4c9", "#A5ACAF", "#101214", "#34383d", "#70777e", "#090a0b"),
        ["iwu:light"] = new("#eceeef", "#262729", "#55595c", "#a61936", "#ffffff", "#d0d3d5", "#919699", "#dfe1e2"),
        ["iwu:dark"] = new("#303234", "#f5f5f5", "#c8c9ca", "#ff91a4", "#2d0c14", "#414446", "#85888a", "#202122"),
        ["colts:light"] = new("#ffffff", "#1d252c", "#52606c", "#013369", "#ffffff", "#e0e9f4", "#a5acaf", "#edf1f5"),
        ["colts:dark"] = new("#142f4d", "#ffffff", "#c2ccd5", "#86baff", "#101c29", "#26486e", "#8294a4", "#1d252c"),
        ["steelers:light"] = new("#ffffff", "#203347", "#4d5d6e", "#725600", "#ffffff", "#e9eef4", "#aab5c1", "#f5f7fa"),
        ["steelers:dark"] = new("#202018", "#fffbed", "#d3cdb6", "#FFB612", "#171305", "#3b351d", "#8c7a3b", "#10100a"),
    };

    private static Color Blend(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)Math.Round(a.R + (b.R - a.R) * t),
            (int)Math.Round(a.G + (b.G - a.G) * t),
            (int)Math.Round(a.B + (b.B - a.B) * t));
    }

    public static AnuLanPalette ForCrsTheme(string? themeName, bool isDark)
    {
        string normalized = string.IsNullOrWhiteSpace(themeName) ? "default" : themeName.Trim().ToLowerInvariant();
        string key = normalized + ":" + (isDark ? "dark" : "light");
        if (!CrsThemes.TryGetValue(key, out var t))
            t = CrsThemes["default:" + (isDark ? "dark" : "light")];

        Color bg = ColorTranslator.FromHtml(t.Bg);
        Color surface = ColorTranslator.FromHtml(t.Surface);
        Color ink = ColorTranslator.FromHtml(t.Ink);
        Color muted = ColorTranslator.FromHtml(t.Muted);
        Color accent = ColorTranslator.FromHtml(t.Accent);
        Color onAccent = ColorTranslator.FromHtml(t.OnAccent);
        Color selected = ColorTranslator.FromHtml(t.Selected);
        Color line = ColorTranslator.FromHtml(t.Line);

        return new AnuLanPalette(
            IsDark: isDark,
            Canvas: bg,
            TopBar: isDark ? Blend(bg, surface, 0.55f) : surface,
            Card: surface,
            CardHover: Blend(surface, selected, isDark ? 0.55f : 0.65f),
            Input: isDark ? Blend(bg, surface, 0.35f) : surface,
            Border: Blend(surface, line, isDark ? 0.55f : 0.72f),
            Divider: Blend(surface, line, isDark ? 0.35f : 0.45f),
            TextPrimary: ink,
            TextSecondary: muted,
            TextMuted: Blend(muted, surface, 0.25f),
            AccentBlue: accent,
            AccentBlueHover: Blend(accent, isDark ? Color.White : Color.Black, 0.12f),
            AccentBluePressed: Blend(accent, Color.Black, 0.16f),
            OnAccent: onAccent,
            SecondaryButton: Blend(surface, selected, 0.65f),
            SecondaryButtonHover: selected,
            ConnectedGreen: isDark ? Color.FromArgb(72, 214, 114) : Color.FromArgb(31, 163, 76),
            WarningAmber: isDark ? Color.FromArgb(242, 169, 44) : Color.FromArgb(209, 134, 15),
            DangerRed: isDark ? Color.FromArgb(245, 108, 108) : Color.FromArgb(214, 58, 58),
            ToggleOff: Blend(surface, line, 0.50f));
    }
}

internal enum AnuLanGlyph
{
    Sun,
    Moon,
    Plus,
    Refresh,
    Close,
    Server,
    Globe,
    Folder,
    Printer,
    ExternalLink,
    ChevronUp,
    ChevronDown,
    Search,
    Info,
    MoreDots
}

internal static class AnuLanDraw
{
    public static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRounded(Graphics g, Brush brush, RectangleF bounds, float radius)
    {
        using var path = RoundedRect(bounds, radius);
        g.FillPath(brush, path);
    }

    public static void DrawRounded(Graphics g, Pen pen, RectangleF bounds, float radius)
    {
        using var path = RoundedRect(bounds, radius);
        g.DrawPath(pen, path);
    }

    public static void DrawGlyph(Graphics g, AnuLanGlyph glyph, RectangleF rect, Color color, float stroke = 1.6f)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(color);
        float x = rect.X, y = rect.Y, w = rect.Width, h = rect.Height;
        float cx = x + w / 2f, cy = y + h / 2f;

        switch (glyph)
        {
            case AnuLanGlyph.Sun:
            {
                float r = w * 0.22f;
                g.DrawEllipse(pen, cx - r, cy - r, r * 2f, r * 2f);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4.0;
                    float r1 = w * 0.34f, r2 = w * 0.46f;
                    g.DrawLine(pen, cx + (float)Math.Cos(a) * r1, cy + (float)Math.Sin(a) * r1,
                        cx + (float)Math.Cos(a) * r2, cy + (float)Math.Sin(a) * r2);
                }
                break;
            }
            case AnuLanGlyph.Moon:
            {
                var outer = new RectangleF(x + w * 0.16f, y + h * 0.16f, w * 0.68f, h * 0.68f);
                g.DrawArc(pen, outer, 40, 250);
                var inner = new RectangleF(x + w * 0.34f, y + h * 0.12f, w * 0.56f, h * 0.56f);
                g.DrawArc(pen, inner, 95, 145);
                break;
            }
            case AnuLanGlyph.Plus:
            {
                float pad = w * 0.22f;
                g.DrawLine(pen, cx, y + pad, cx, y + h - pad);
                g.DrawLine(pen, x + pad, cy, x + w - pad, cy);
                break;
            }
            case AnuLanGlyph.Close:
            {
                float pad = w * 0.26f;
                g.DrawLine(pen, x + pad, y + pad, x + w - pad, y + h - pad);
                g.DrawLine(pen, x + w - pad, y + pad, x + pad, y + h - pad);
                break;
            }
            case AnuLanGlyph.Refresh:
            {
                var arcRect = new RectangleF(x + w * 0.18f, y + h * 0.18f, w * 0.64f, h * 0.64f);
                g.DrawArc(pen, arcRect, -45, 295);
                float ax = x + w * 0.78f, ay = y + h * 0.25f;
                g.DrawLine(pen, ax, ay, ax - w * 0.18f, ay);
                g.DrawLine(pen, ax, ay, ax, ay + h * 0.18f);
                break;
            }
            case AnuLanGlyph.Server:
            {
                var top = new RectangleF(x + w * 0.14f, y + h * 0.14f, w * 0.72f, h * 0.30f);
                var bot = new RectangleF(x + w * 0.14f, y + h * 0.56f, w * 0.72f, h * 0.30f);
                DrawRounded(g, pen, top, 2.5f);
                DrawRounded(g, pen, bot, 2.5f);
                g.FillEllipse(brush, top.X + w * 0.10f, top.Y + top.Height * 0.35f, 2.5f, 2.5f);
                g.FillEllipse(brush, bot.X + w * 0.10f, bot.Y + bot.Height * 0.35f, 2.5f, 2.5f);
                break;
            }
            case AnuLanGlyph.Globe:
            {
                var circle = new RectangleF(x + w * 0.12f, y + h * 0.12f, w * 0.76f, h * 0.76f);
                g.DrawEllipse(pen, circle);
                g.DrawEllipse(pen, cx - w * 0.19f, circle.Y, w * 0.38f, circle.Height);
                g.DrawLine(pen, circle.Left, cy, circle.Right, cy);
                g.DrawLine(pen, circle.Left + w * 0.08f, cy - h * 0.19f, circle.Right - w * 0.08f, cy - h * 0.19f);
                g.DrawLine(pen, circle.Left + w * 0.08f, cy + h * 0.19f, circle.Right - w * 0.08f, cy + h * 0.19f);
                break;
            }
            case AnuLanGlyph.Folder:
            {
                using var path = new GraphicsPath();
                float l = x + w * 0.12f, r = x + w * 0.88f, t = y + h * 0.20f, b = y + h * 0.82f;
                path.AddLine(l, t + h * 0.08f, l, b);
                path.AddLine(l, b, r, b);
                path.AddLine(r, b, r, t + h * 0.14f);
                path.AddLine(r, t + h * 0.14f, x + w * 0.48f, t + h * 0.14f);
                path.AddLine(x + w * 0.48f, t + h * 0.14f, x + w * 0.40f, t);
                path.AddLine(x + w * 0.40f, t, l, t);
                path.CloseFigure();
                g.DrawPath(pen, path);
                break;
            }
            case AnuLanGlyph.Printer:
            {
                g.DrawRectangle(pen, x + w * 0.26f, y + h * 0.14f, w * 0.48f, h * 0.22f);
                DrawRounded(g, pen, new RectangleF(x + w * 0.12f, y + h * 0.36f, w * 0.76f, h * 0.34f), 2.5f);
                g.DrawRectangle(pen, x + w * 0.26f, y + h * 0.56f, w * 0.48f, h * 0.28f);
                break;
            }
            case AnuLanGlyph.ExternalLink:
            {
                float l = x + w * 0.14f, r = x + w * 0.86f, t = y + h * 0.14f, b = y + h * 0.86f;
                g.DrawLine(pen, l + w * 0.30f, t, l, t);
                g.DrawLine(pen, l, t, l, b);
                g.DrawLine(pen, l, b, r, b);
                g.DrawLine(pen, r, b, r, b - h * 0.30f);
                g.DrawLine(pen, cx - w * 0.06f, cy + h * 0.06f, r, t);
                g.DrawLine(pen, r - w * 0.28f, t, r, t);
                g.DrawLine(pen, r, t, r, t + h * 0.28f);
                break;
            }
            case AnuLanGlyph.ChevronUp:
            {
                g.DrawLines(pen, [new PointF(x + w * 0.22f, cy + h * 0.12f), new PointF(cx, cy - h * 0.14f), new PointF(x + w * 0.78f, cy + h * 0.12f)]);
                break;
            }
            case AnuLanGlyph.ChevronDown:
            {
                g.DrawLines(pen, [new PointF(x + w * 0.22f, cy - h * 0.12f), new PointF(cx, cy + h * 0.14f), new PointF(x + w * 0.78f, cy - h * 0.12f)]);
                break;
            }
            case AnuLanGlyph.Search:
            {
                float r = w * 0.28f;
                g.DrawEllipse(pen, x + w * 0.16f, y + h * 0.16f, r * 2f, r * 2f);
                g.DrawLine(pen, x + w * 0.62f, y + h * 0.62f, x + w * 0.86f, y + h * 0.86f);
                break;
            }
            case AnuLanGlyph.Info:
            {
                g.DrawEllipse(pen, x + w * 0.12f, y + h * 0.12f, w * 0.76f, h * 0.76f);
                g.FillEllipse(brush, cx - 1f, y + h * 0.30f, 2.2f, 2.2f);
                g.DrawLine(pen, cx, y + h * 0.48f, cx, y + h * 0.70f);
                break;
            }
            case AnuLanGlyph.MoreDots:
            {
                float d = 2.6f;
                g.FillEllipse(brush, cx - d / 2f, y + h * 0.22f, d, d);
                g.FillEllipse(brush, cx - d / 2f, cy - d / 2f, d, d);
                g.FillEllipse(brush, cx - d / 2f, y + h * 0.78f - d, d, d);
                break;
            }
        }
    }
}

internal sealed class AnuLanIconButton : Control
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public AnuLanGlyph Glyph { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public AnuLanPalette Palette { get; set; } = AnuLanPalette.Dark;
    private bool hovered;

    public AnuLanIconButton(AnuLanGlyph glyph)
    {
        Glyph = glyph;
        Size = new Size(32, 32);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
    }

    protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        float scale = DeviceDpi / 96f;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var bg = new SolidBrush(Parent?.BackColor ?? Palette.TopBar);
        e.Graphics.FillRectangle(bg, ClientRectangle);
        if (hovered)
        {
            using var hoverBrush = new SolidBrush(Palette.CardHover);
            AnuLanDraw.FillRounded(e.Graphics, hoverBrush, new RectangleF(1, 1, Width - 2, Height - 2), 6f * scale);
        }
        int pad = Math.Max((int)Math.Round(6 * scale), Width / 5);
        AnuLanDraw.DrawGlyph(e.Graphics, Glyph, new RectangleF(pad, pad, Width - pad * 2, Height - pad * 2),
            hovered ? Palette.TextPrimary : Palette.TextSecondary, 1.65f * scale);
    }
}

internal sealed class AnuLanPillButton : Control
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public AnuLanPalette Palette { get; set; } = AnuLanPalette.Dark;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Primary { get; set; } = true;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public AnuLanGlyph? TrailingGlyph { get; set; }
    private bool hovered;
    private bool pressed;

    public AnuLanPillButton(string text, bool primary = true, AnuLanGlyph? trailingGlyph = null)
    {
        Text = text;
        Primary = primary;
        TrailingGlyph = trailingGlyph;
        Size = new Size(88, 30);
        Cursor = Cursors.Hand;
        Font = new Font("Segoe UI Semibold", 8.8f);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
    }

    protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hovered = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { pressed = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using var parentBg = new SolidBrush(Parent?.BackColor ?? Palette.Card);
        g.FillRectangle(parentBg, ClientRectangle);

        Color fill = Primary
            ? (!Enabled ? Palette.SecondaryButton : pressed ? Palette.AccentBluePressed : hovered ? Palette.AccentBlueHover : Palette.AccentBlue)
            : (hovered ? Palette.SecondaryButtonHover : Palette.SecondaryButton);
        Color fg = Primary
            ? (!Enabled ? Palette.TextMuted : Palette.OnAccent)
            : Palette.TextPrimary;

        float scale = DeviceDpi / 96f;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var fillBrush = new SolidBrush(fill))
            AnuLanDraw.FillRounded(g, fillBrush, rect, 6.5f * scale);
        if (!Primary)
        {
            using var borderPen = new Pen(Palette.Border, Math.Max(1f, scale));
            AnuLanDraw.DrawRounded(g, borderPen, rect, 6.5f * scale);
        }

        if (TrailingGlyph.HasValue)
        {
            var textSize = TextRenderer.MeasureText(g, Text, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            int iconSize = Math.Max(10, (int)Math.Round(13 * scale));
            int gap = Math.Max(3, (int)Math.Round(5 * scale));
            int totalW = textSize.Width + gap + iconSize;
            int startX = Math.Max((int)Math.Round(6 * scale), (Width - totalW) / 2);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(startX, 0, Math.Max(1, Width - startX - iconSize - gap), Height), fg,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            AnuLanDraw.DrawGlyph(g, TrailingGlyph.Value,
                new RectangleF(startX + textSize.Width + gap, (Height - iconSize) / 2f, iconSize, iconSize), fg, 1.45f * scale);
        }
        else
        {
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}

internal sealed class AnuLanToggleSwitch : Control
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public AnuLanPalette Palette { get; set; } = AnuLanPalette.Dark;
    private bool isChecked = true;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Checked
    {
        get => isChecked;
        set { if (isChecked == value) return; isChecked = value; Invalidate(); CheckedChanged?.Invoke(this, EventArgs.Empty); }
    }

    public event EventHandler? CheckedChanged;

    public AnuLanToggleSwitch()
    {
        Size = new Size(44, 24);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
    }

    protected override void OnClick(EventArgs e)
    {
        Checked = !Checked;
        base.OnClick(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        float scale = DeviceDpi / 96f;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var parentBg = new SolidBrush(Parent?.BackColor ?? Palette.Canvas);
        g.FillRectangle(parentBg, ClientRectangle);

        var track = new RectangleF(1, 1, Width - 2, Height - 2);
        using var trackBrush = new SolidBrush(isChecked ? Palette.ConnectedGreen : Palette.ToggleOff);
        AnuLanDraw.FillRounded(g, trackBrush, track, track.Height / 2f);

        float margin = Math.Max(2.5f, 3f * scale);
        float thumbD = Math.Max(6f, Height - margin * 2f);
        float thumbX = isChecked ? Width - thumbD - margin : margin;
        using var thumbBrush = new SolidBrush(Color.White);
        g.FillEllipse(thumbBrush, thumbX, margin, thumbD, thumbD);
    }
}

internal sealed class AnuLanSegmentedTabs : Control
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public AnuLanPalette Palette { get; set; } = AnuLanPalette.Dark;
    private string leftText = "This Workstation";
    private string rightText = "Remote Resources";
    private int selectedIndex;
    private int hoveredIndex = -1;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex
    {
        get => selectedIndex;
        set
        {
            int clamped = value == 1 ? 1 : 0;
            if (selectedIndex == clamped) return;
            selectedIndex = clamped;
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? SelectedIndexChanged;

    public AnuLanSegmentedTabs()
    {
        Height = 36;
        Cursor = Cursors.Hand;
        Font = new Font("Segoe UI Semibold", 8.8f);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }

    public void SetLabels(string left, string right)
    {
        leftText = left;
        rightText = right;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int next = e.X < Width / 2 ? 0 : 1;
        if (next != hoveredIndex) { hoveredIndex = next; Invalidate(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        hoveredIndex = -1;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
            SelectedIndex = e.X < Width / 2 ? 0 : 1;
        base.OnMouseDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        float scale = DeviceDpi / 96f;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using var bg = new SolidBrush(Parent?.BackColor ?? Palette.Canvas);
        g.FillRectangle(bg, ClientRectangle);

        var outer = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var trackBrush = new SolidBrush(Palette.Input))
            AnuLanDraw.FillRounded(g, trackBrush, outer, 8f * scale);
        using (var borderPen = new Pen(Palette.Border, Math.Max(1f, scale)))
            AnuLanDraw.DrawRounded(g, borderPen, outer, 8f * scale);

        float inset = Math.Max(2f, 3f * scale);
        float half = (Width - inset * 2f) / 2f;
        var leftRect = new RectangleF(inset, inset, half, Height - inset * 2f);
        var rightRect = new RectangleF(inset + half, inset, half, Height - inset * 2f);

        DrawTab(g, leftRect, leftText, selectedIndex == 0, hoveredIndex == 0, scale);
        DrawTab(g, rightRect, rightText, selectedIndex == 1, hoveredIndex == 1, scale);
    }

    private void DrawTab(Graphics g, RectangleF rect, string text, bool active, bool hovered, float scale)
    {
        if (active)
        {
            using var b = new SolidBrush(Palette.AccentBlue);
            AnuLanDraw.FillRounded(g, b, rect, 6f * scale);
        }
        else if (hovered)
        {
            using var b = new SolidBrush(Palette.CardHover);
            AnuLanDraw.FillRounded(g, b, rect, 6f * scale);
        }
        TextRenderer.DrawText(g, text, Font, Rectangle.Round(rect),
            active ? Palette.OnAccent : Palette.TextSecondary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

internal sealed class AnuLanRoundedCard : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public AnuLanPalette Palette { get; set; } = AnuLanPalette.Dark;

    public AnuLanRoundedCard()
    {
        Padding = new Padding(1);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        float scale = DeviceDpi / 96f;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var parentBg = new SolidBrush(Parent?.BackColor ?? Palette.Canvas);
        g.FillRectangle(parentBg, ClientRectangle);
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var cardBrush = new SolidBrush(Palette.Card);
        AnuLanDraw.FillRounded(g, cardBrush, rect, 10f * scale);
        using var borderPen = new Pen(Palette.Border, Math.Max(1f, scale));
        AnuLanDraw.DrawRounded(g, borderPen, rect, 10f * scale);
    }
}

internal sealed class AnuLanMenuRenderer : ToolStripProfessionalRenderer
{
    private readonly AnuLanPalette palette;

    public AnuLanMenuRenderer(AnuLanPalette palette) : base(new MenuColors(palette))
    {
        this.palette = palette;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? palette.TextPrimary : palette.TextMuted;
        base.OnRenderItemText(e);
    }

    private sealed class MenuColors(AnuLanPalette p) : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => p.Card;
        public override Color ImageMarginGradientBegin => p.Card;
        public override Color ImageMarginGradientMiddle => p.Card;
        public override Color ImageMarginGradientEnd => p.Card;
        public override Color MenuBorder => p.Border;
        public override Color MenuItemBorder => p.Border;
        public override Color MenuItemSelected => p.CardHover;
        public override Color SeparatorDark => p.Divider;
        public override Color SeparatorLight => p.Divider;
    }
}
