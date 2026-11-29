using System.Drawing.Imaging;

namespace BetterRemoteDesktop;

internal sealed class ControlRequestButton : ToolStripButton
{
    private readonly System.Windows.Forms.Timer blink = new() { Interval = 500 };
    private bool pending, bright;
    private ToolStrip? alertOwner;
    internal ToolStripItem? AlertEnd;

    internal bool Pending => pending;
    internal bool Blinking => blink.Enabled;

    internal ControlRequestButton()
    {
        DisplayStyle = ToolStripItemDisplayStyle.Image;
        AutoToolTip = false;
        SetLabel(null);
        RefreshIcon();
        blink.Tick += (_, _) => AdvanceBlink();
        AppAppearance.ThemeChanged += ThemeChanged;
    }

    internal void SetPending(bool value, string? requester = null)
    {
        SetLabel(value ? requester ?? "Another viewer" : null);
        UpdateTaskbar(value);
        if (pending == value) return;
        pending = value;
        bright = value;
        blink.Enabled = value;
        RefreshIcon();
        alertOwner?.Invalidate();
    }

    internal void AdvanceBlink()
    {
        if (!pending) return;
        bright = !bright;
        Invalidate();
        alertOwner?.Invalidate();
    }

    protected override void OnOwnerChanged(EventArgs e)
    {
        alertOwner?.Invalidate();
        base.OnOwnerChanged(e);
        alertOwner = Owner;
        alertOwner?.Invalidate();
        UpdateTaskbar(pending);
    }

    private void UpdateTaskbar(bool active)
    {
        Form? form = Owner?.FindForm();
        while (form is { TopLevel: false } && form.Parent?.FindForm() is { } parent && parent != form) form = parent;
        TaskbarRequestAttention.Shared.Set(this, active && form is { IsHandleCreated: true, Visible: true } ? form.Handle : 0);
    }

    internal void PaintAlertBorder(Graphics graphics, ToolStrip strip)
    {
        if (!pending || !bright || alertOwner != strip || !Available) return;
        int end = AlertEnd?.Owner == strip ? strip.Items.IndexOf(AlertEnd) : strip.Items.Count - 1;
        int right = strip.Items.Cast<ToolStripItem>().Take(end + 1)
            .Where(item => item.Available && item.Placement == ToolStripItemPlacement.Main)
            .Select(item => item.Bounds.Right).DefaultIfEmpty(strip.ClientSize.Width).Max();
        int thickness = Math.Max(3, strip.DeviceDpi * 3 / 96);
        using var pen = new Pen(Color.LimeGreen, thickness);
        var bounds = new Rectangle(0, 0, Math.Min(right + 1, strip.ClientSize.Width), strip.ClientSize.Height);
        bounds.Inflate(-thickness / 2, -thickness / 2);
        bounds.Width--; bounds.Height--;
        if (bounds.Width > 0 && bounds.Height > 0) graphics.DrawRectangle(pen, bounds);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (!pending) { base.OnPaint(e); return; }
        var size = ImageScaling == ToolStripItemImageScaling.None ? Image!.Size : Owner?.ImageScalingSize ?? new Size(38, 38);
        size = new Size(Math.Min(size.Width, ContentRectangle.Width), Math.Min(size.Height, ContentRectangle.Height));
        PaintPending(e.Graphics, new Rectangle(Point.Empty, Size),
            new Rectangle((Width - size.Width) / 2, (Height - size.Height) / 2, size.Width, size.Height), bright);
    }

    internal void PaintPending(Graphics graphics, Rectangle square, Rectangle symbol, bool inverted)
    {
        static Color Invert(Color color) => Color.FromArgb(255 - color.R, 255 - color.G, 255 - color.B);
        Color background = inverted ? Invert(AppAppearance.Background) : AppAppearance.Background;
        Color foreground = inverted ? Invert(AppAppearance.Text) : AppAppearance.Text;
        using var fill = new SolidBrush(background);
        graphics.FillRectangle(fill, square);
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix(new[] {
            new float[] {0,0,0,0,0}, new float[] {0,0,0,0,0}, new float[] {0,0,0,0,0},
            new float[] {0,0,0,1,0}, new float[] {foreground.R/255f,foreground.G/255f,foreground.B/255f,0,1} }));
        graphics.DrawImage(Image!, symbol, 0, 0, Image!.Width, Image.Height, GraphicsUnit.Pixel, attributes);
    }

    private void SetLabel(string? requester)
    {
        Text = AccessibleName = requester is null ? "Request control" : "Respond to control request";
        ToolTipText = requester is null ? "Take free control or ask the current controller for it."
            : requester + " is requesting control. Click to transfer control or deny.";
    }

    private void ThemeChanged(object? sender, EventArgs e) => RefreshIcon();
    private void RefreshIcon()
    {
        var previous = Image;
        Image = ViewerIcons.Draw(ViewerIcons.Icon.Request, level: bright ? 0 : 1, active: pending);
        previous?.Dispose();
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            pending = false;
            AppAppearance.ThemeChanged -= ThemeChanged;
            blink.Dispose();
            TaskbarRequestAttention.Shared.Set(this, 0);
            if (alertOwner is { } strip) { strip.Invalidate(); alertOwner = null; }
            var image = Image; Image = null; image?.Dispose();
        }
        base.Dispose(disposing);
    }
}

// Draw the single outline after every button has painted its whole square.
// A normal ToolStrip.Paint handler runs before its items and is overpainted.
public sealed class ControlRequestToolStrip : ToolStrip
{
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        foreach (var request in Items.OfType<ControlRequestButton>()) request.PaintAlertBorder(e.Graphics, this);
    }
}

internal sealed class ControlRequestDialog : Form
{
    internal ControlRequestDialog(string id, ControlState state, Func<ControlState> refresh)
    {
        Text = "Control requested";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = new Font("Segoe UI", 10);
        BackColor = AppAppearance.Background;
        ForeColor = AppAppearance.Text;
        string requester = state.Requester?.Name ?? "Another viewer";
        var transfer = new Button { Text = "Transfer control", DialogResult = DialogResult.Yes, AutoSize = true };
        var deny = new Button { Text = "Deny", DialogResult = DialogResult.No, AutoSize = true };
        AppAppearance.StyleButton(transfer); AppAppearance.StyleButton(deny);
        var actions = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        actions.Controls.AddRange([transfer, deny]);
        var content = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(16) };
        content.Controls.Add(new Label { Text = requester + " is requesting control of this computer.", AutoSize = true,
            MaximumSize = new Size(420, 0), Margin = new Padding(3, 3, 3, 16) });
        content.Controls.Add(actions);
        Controls.Add(content);
        CancelButton = deny;
        var timer = new System.Windows.Forms.Timer { Interval = 250 };
        timer.Tick += (_, _) =>
        {
            var current = refresh();
            if (!current.Granted || current.Incoming != id) { DialogResult = DialogResult.Cancel; Close(); }
        };
        Shown += (_, _) => timer.Start();
        Disposed += (_, _) => timer.Dispose();
    }
}
