using System.Drawing.Drawing2D;

namespace BetterRemoteDesktop;

public static class ViewerCountIcon
{
    public static void Paint(Graphics graphics, Rectangle bounds, int? count, Color color)
    {
        var state = graphics.Save();
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float width = Math.Min(bounds.Width - 8, (bounds.Height - 6) * 1.6f);
        float height = width * .62f;
        float x = bounds.X + (bounds.Width - width) / 2, y = bounds.Y + (bounds.Height - height) / 2;
        using var shape = new GraphicsPath();
        shape.AddBezier(x, y + height / 2, x + width * .3f, y - height * .18f, x + width * .7f, y - height * .18f, x + width, y + height / 2);
        shape.AddBezier(x + width, y + height / 2, x + width * .7f, y + height * 1.18f, x + width * .3f, y + height * 1.18f, x, y + height / 2);
        using var outline = new Pen(color, Math.Max(1.3f, width / 28));
        graphics.DrawPath(outline, shape);
        using var font = new Font("Segoe UI", Math.Max(9, height * .65f), FontStyle.Bold, GraphicsUnit.Pixel);
        TextRenderer.DrawText(graphics, count?.ToString() ?? "—", font, Rectangle.Round(new RectangleF(x, y, width, height)), color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        graphics.Restore(state);
    }
}
