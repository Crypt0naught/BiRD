using System.Drawing.Drawing2D;

namespace BetterRemoteDesktop;

public static class MachineStatusIndicator
{
    public static void Paint(Graphics graphics, Rectangle cell, bool online)
    {
        var previous = graphics.SmoothingMode;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        int size = Math.Max(12, Math.Min(18, cell.Height - 10));
        var circle = new Rectangle(cell.X + (cell.Width - size) / 2, cell.Y + (cell.Height - size) / 2, size, size);
        using var shadow = new SolidBrush(Color.FromArgb(45, Color.Black));
        graphics.FillEllipse(shadow, new Rectangle(circle.X, circle.Y + 2, circle.Width, circle.Height));
        using var light = new LinearGradientBrush(circle, online ? Color.FromArgb(180, 255, 184) : Color.FromArgb(210, 215, 220),
            online ? Color.FromArgb(21, 140, 66) : Color.FromArgb(113, 121, 131), 90);
        using var edge = new Pen(online ? Color.FromArgb(29, 118, 57) : Color.FromArgb(100, 108, 117));
        graphics.FillEllipse(light, circle); graphics.DrawEllipse(edge, circle);
        using var highlight = new SolidBrush(Color.FromArgb(online ? 205 : 95, Color.White));
        graphics.FillEllipse(highlight, circle.X + size * .22f, circle.Y + size * .13f, size * .48f, size * .27f);
        graphics.SmoothingMode = previous;
    }
}
