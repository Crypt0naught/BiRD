using System.Drawing.Drawing2D;

namespace BetterRemoteDesktop;

public static class AppAppearance
{
    private static bool dark;
    private static string Preference => Identity.DefaultDirectory + ".theme";
    public static event EventHandler? ThemeChanged;

    public static void EnableClientTheme(bool defaultDark = true)
    {
        if (SystemInformation.HighContrast) return;
        dark = defaultDark;
        try { if (File.Exists(Preference)) dark = File.ReadAllText(Preference).Trim() == "dark"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static Color Background => Pick(0xf5f7fb, 0x20242c, SystemColors.Control);
    public static Color Surface => Pick(0xffffff, 0x262b34, SystemColors.Window);
    public static Color Text => Pick(0x1b2434, 0xe8edf6, SystemColors.WindowText);
    public static Color Muted => Pick(0x4e5b70, 0xb3bed0, SystemColors.WindowText);
    public static Color Border => Pick(0xd7dfeb, 0x414b5d, SystemColors.WindowText);
    public static Color TabBorder => Pick(0x77879e, 0x718198, SystemColors.WindowText);
    public static Color Accent => Pick(0x185aa8, 0x9bc6ff, SystemColors.Highlight);
    public static Color AccentText => Pick(0xffffff, 0x15253a, SystemColors.HighlightText);
    public static Color Selection => Pick(0xe9f2ff, 0x293f5e, SystemColors.Highlight);
    public static Color SelectedText => Pick(0x1b2434, 0xe8edf6, SystemColors.HighlightText);
    public static Color Online => Pick(0x23784f, 0x78d7a7, SystemColors.WindowText);

    private static Color Pick(int light, int night, Color contrast) =>
        SystemInformation.HighContrast ? contrast : Color.FromArgb(255, Color.FromArgb(dark ? night : light));

    public static void StyleStrip(ToolStrip strip)
    {
        strip.Renderer = new ToolStripProfessionalRenderer(new StripColors()) { RoundedEdges = false };
        strip.BackColor = Background;
        strip.ForeColor = Text;
    }

    private sealed class StripColors : ProfessionalColorTable
    {
        public override Color ToolStripGradientBegin => Background;
        public override Color ToolStripGradientMiddle => Background;
        public override Color ToolStripGradientEnd => Background;
        public override Color StatusStripGradientBegin => Background;
        public override Color StatusStripGradientEnd => Background;
        public override Color ToolStripDropDownBackground => Surface;
        public override Color ImageMarginGradientBegin => Surface;
        public override Color ImageMarginGradientMiddle => Surface;
        public override Color ImageMarginGradientEnd => Surface;
        public override Color ButtonSelectedHighlight => Selection;
        public override Color ButtonSelectedGradientBegin => Selection;
        public override Color ButtonSelectedGradientMiddle => Selection;
        public override Color ButtonSelectedGradientEnd => Selection;
        public override Color ButtonCheckedGradientBegin => Selection;
        public override Color ButtonCheckedGradientMiddle => Selection;
        public override Color ButtonCheckedGradientEnd => Selection;
        public override Color ButtonSelectedBorder => Border;
        public override Color MenuItemSelected => Selection;
        public override Color MenuBorder => Border;
        public override Color ToolStripBorder => Border;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Background;
    }

    public static void StyleButton(Button button, bool primary = false)
    {
        button.FlatStyle = FlatStyle.Flat;
        void ApplyColors()
        {
            bool emphasized = primary && button.Enabled;
            button.FlatAppearance.BorderColor = emphasized ? Accent : Border;
            button.BackColor = emphasized ? Accent : button.Enabled ? Surface : Background;
            button.FlatAppearance.MouseOverBackColor = emphasized ? Accent : Selection;
            button.ForeColor = emphasized ? AccentText : button.Enabled ? Text : Muted;
        }
        ApplyColors();
        button.MinimumSize = new Size(0, 33);
        button.Padding = new Padding(7, 0, 7, 0);
        button.UseVisualStyleBackColor = false;
        button.EnabledChanged += (_, _) => ApplyColors();
        EventHandler refresh = (_, _) => ApplyColors();
        ThemeChanged += refresh;
        button.Disposed += (_, _) => ThemeChanged -= refresh;
        RoundCorners(button, 8);
    }

    public static Button ThemeToggle(Control root)
    {
        var toggle = new Button { Size = new Size(38, 34), Font = new Font("Segoe UI Symbol", 13), Anchor = AnchorStyles.Right };
        StyleButton(toggle);
        void Label()
        {
            toggle.Text = dark ? "☀" : "☾";
            toggle.AccessibleName = dark ? "Switch to light theme" : "Switch to dark theme";
        }
        Label();
        toggle.Enabled = !SystemInformation.HighContrast;
        toggle.Click += (_, _) => { SwitchTheme(root); Label(); };
        return toggle;
    }

    public static void SwitchTheme(Control root)
    {
        if (SystemInformation.HighContrast) return;
        var oldBackgrounds = new[] { Background, Surface, Border, Selection, Accent };
        var oldForegrounds = new[] { Text, Muted, Accent, AccentText, SelectedText, Online };
        dark = !dark;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Preference)!);
            File.WriteAllText(Preference, dark ? "dark" : "light");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Recolor(root, oldBackgrounds, oldForegrounds);
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    private static void Recolor(Control root, Color[] backgrounds, Color[] foregrounds)
    {
        Color[] nextBackgrounds = [Background, Surface, Border, Selection, Accent];
        Color[] nextForegrounds = [Text, Muted, Accent, AccentText, SelectedText, Online];
        static Color Translate(Color color, Color[] old, Color[] next)
        {
            for (int i = 0; i < old.Length; i++) if (color.ToArgb() == old[i].ToArgb()) return next[i];
            return color;
        }
        void Apply(Control control)
        {
            control.BackColor = Translate(control.BackColor, backgrounds, nextBackgrounds);
            control.ForeColor = Translate(control.ForeColor, foregrounds, nextForegrounds);
            if (control is DataGridView grid)
            {
                grid.BackgroundColor = Surface;
                grid.GridColor = Border;
                foreach (var style in new[] { grid.DefaultCellStyle, grid.AlternatingRowsDefaultCellStyle, grid.ColumnHeadersDefaultCellStyle })
                {
                    style.BackColor = Translate(style.BackColor, backgrounds, nextBackgrounds);
                    style.ForeColor = Translate(style.ForeColor, foregrounds, nextForegrounds);
                    style.SelectionBackColor = Translate(style.SelectionBackColor, backgrounds, nextBackgrounds);
                    style.SelectionForeColor = Translate(style.SelectionForeColor, foregrounds, nextForegrounds);
                }
            }
            if (control is ToolStrip strip)
            {
                void Items(ToolStripItemCollection items)
                {
                    foreach (ToolStripItem item in items)
                    {
                        item.ForeColor = Translate(item.ForeColor, foregrounds, nextForegrounds);
                        if (item is ToolStripDropDownItem menu && menu.HasDropDownItems) Items(menu.DropDownItems);
                    }
                }
                Items(strip.Items);
            }
            foreach (Control child in control.Controls) Apply(child);
            control.Invalidate();
        }
        Apply(root);
    }

    public static void RoundCorners(Control control, int radius)
    {
        if (SystemInformation.HighContrast) return;
        void Resize()
        {
            if (control.Width < 4 || control.Height < 4) return;
            using var path = RoundedPath(control.ClientRectangle, radius);
            control.Region = new Region(path);
        }
        control.SizeChanged += (_, _) => Resize();
        Resize();
    }

    public static void FillRounded(Graphics graphics, Rectangle bounds, Color color, int radius) =>
        FillRounded(graphics, bounds, color, radius, null);

    public static void FillRounded(Graphics graphics, Rectangle bounds, Color color, int radius, Pen? outline)
    {
        if (bounds.Width < 4 || bounds.Height < 4) return;
        using var path = RoundedPath(bounds, radius);
        using var brush = new SolidBrush(color);
        var old = graphics.SmoothingMode;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.FillPath(brush, path);
        if (outline is not null) graphics.DrawPath(outline, path);
        graphics.SmoothingMode = old;
    }

    private static GraphicsPath RoundedPath(Rectangle bounds, int radius)
    {
        int d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
