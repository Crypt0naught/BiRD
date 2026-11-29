using System.Drawing.Drawing2D;

namespace BetterRemoteDesktop;

internal static class ViewerIcons
{
    internal enum Icon { Disconnect, Input, Request, Approve, Decline, Headphones, Clipboard, FocusZoom, Chat, FullScreen, SecureAttention,
        Files, Monitors, PrintScreen, PrintWindow, NetworkDirect, NetworkRemote, NetworkOffline, Speed, Chip }

    internal static Bitmap Draw(Icon icon, int level = 0, bool active = false)
    {
        if (icon == Icon.SecureAttention) return DrawSecureAttention(false, 96);
        using var bitmap = new Bitmap(96, 96);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TranslateTransform(6, 6);
        graphics.ScaleTransform(4.2f, 4.2f);
        using var pen = new Pen(icon == Icon.Chip ? active ? AppAppearance.Online : AppAppearance.Muted :
            icon == Icon.Request && active ? level == 0 ? AppAppearance.Online : AppAppearance.Muted : AppAppearance.Text, 1.5f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        void Line(int x, int y, int endX, int endY) => graphics.DrawLine(pen, x, y, endX, endY);
        void Path(params Point[] points) => graphics.DrawLines(pen, points);
        switch (icon)
        {
            case Icon.Disconnect:
                graphics.DrawRectangle(pen, 2, 3, 16, 11);
                Line(10, 14, 10, 17); Line(6, 17, 14, 17);
                Line(8, 6, 12, 11); Line(12, 6, 8, 11);
                break;
            case Icon.Input:
                graphics.DrawPolygon(pen, [new Point(4, 2), new Point(16, 11), new Point(11, 12), new Point(13, 17), new Point(10, 18), new Point(8, 13), new Point(4, 16)]);
                break;
            case Icon.Request:
                graphics.DrawEllipse(pen, 3, 2, 8, 8);
                graphics.DrawArc(pen, 1, 10, 12, 10, 190, 155);
                if (!active) Line(15, 8, 15, 16);
                Line(11, 12, 19, 12);
                break;
            case Icon.Approve:
                Path(new(3, 10), new(8, 15), new(17, 5));
                break;
            case Icon.Decline:
                Line(4, 4, 16, 16); Line(16, 4, 4, 16);
                break;
            case Icon.Headphones:
                graphics.DrawArc(pen, 2, 2, 16, 16, 180, 180);
                Path(new(2, 10), new(2, 14), new(4, 17), new(7, 17), new(7, 10), new(2, 10));
                Path(new(18, 10), new(18, 14), new(16, 17), new(13, 17), new(13, 10), new(18, 10));
                break;
            case Icon.Clipboard:
                Path(new(7, 4), new(4, 4), new(4, 18), new(16, 18), new(16, 4), new(13, 4));
                graphics.DrawRectangle(pen, 7, 2, 6, 5);
                Line(7, 10, 13, 10); Line(7, 13, 12, 13);
                break;
            case Icon.FocusZoom:
                pen.Width = 2;
                graphics.DrawEllipse(pen, 4, 4, 12, 12);
                Line(10, 1, 10, 7); Line(10, 13, 10, 19);
                Line(1, 10, 7, 10); Line(13, 10, 19, 10);
                using (var centerDot = new SolidBrush(AppAppearance.Text)) graphics.FillEllipse(centerDot, 9, 9, 2, 2);
                break;
            case Icon.FullScreen:
                Path(new(3, 8), new(3, 3), new(8, 3)); Path(new(12, 3), new(17, 3), new(17, 8));
                Path(new(17, 12), new(17, 17), new(12, 17)); Path(new(8, 17), new(3, 17), new(3, 12));
                break;
            case Icon.Files:
                Path(new(2, 14), new(2, 5), new(7, 5), new(9, 7), new(18, 7), new(18, 16), new(2, 16), new(2, 14));
                Line(6, 11, 14, 11); Path(new(12, 9), new(14, 11), new(12, 13));
                break;
            case Icon.Monitors:
                graphics.DrawRectangle(pen, 2, 3, 12, 9);
                Path(new(16, 7), new(18, 7), new(18, 15), new(8, 15));
                Line(8, 12, 8, 15); Line(5, 15, 11, 15);
                break;
            case Icon.PrintScreen:
                graphics.DrawRectangle(pen, 2, 3, 16, 11);
                Line(10, 14, 10, 17); Line(6, 17, 14, 17);
                graphics.DrawEllipse(pen, 8, 6, 4, 4);
                break;
            case Icon.PrintWindow:
                graphics.DrawRectangle(pen, 3, 3, 14, 14);
                Line(3, 7, 17, 7);
                graphics.DrawEllipse(pen, 8, 9, 4, 4);
                break;
            case Icon.NetworkDirect:
                graphics.DrawRectangle(pen, 2, 5, 5, 6);
                graphics.DrawRectangle(pen, 13, 5, 5, 6);
                Path(new(4, 11), new(4, 15), new(16, 15), new(16, 11));
                break;
            case Icon.NetworkRemote:
                graphics.DrawEllipse(pen, 2, 2, 16, 16);
                graphics.DrawEllipse(pen, 6, 2, 8, 16);
                Line(2, 10, 18, 10);
                break;
            case Icon.NetworkOffline:
                graphics.DrawEllipse(pen, 2, 2, 16, 16);
                Line(5, 15, 15, 5);
                break;
            case Icon.Speed:
                graphics.DrawArc(pen, 2, 4, 16, 16, 180, 180);
                double angle = Math.PI + Math.PI * level / 4;
                graphics.DrawLine(pen, 10, 12, 10 + (float)Math.Cos(angle) * 6, 12 + (float)Math.Sin(angle) * 6);
                Line(8, 16, 12, 16);
                break;
            case Icon.Chip:
                if (active)
                {
                    using var fill = new SolidBrush(Color.FromArgb(52, AppAppearance.Online));
                    graphics.FillRectangle(fill, 5, 5, 10, 10);
                }
                graphics.DrawRectangle(pen, 5, 5, 10, 10);
                for (int pin = 7; pin <= 13; pin += 3)
                {
                    Line(pin, 2, pin, 5); Line(pin, 15, pin, 18);
                    Line(2, pin, 5, pin); Line(15, pin, 18, pin);
                }
                break;
        }
        graphics.Flush();
        return FitGlyph(bitmap);
    }

    private static Bitmap FitGlyph(Bitmap source)
    {
        int left = source.Width, top = source.Height, right = -1, bottom = -1;
        for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
                if (source.GetPixel(x, y).A > 8)
                { left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x); bottom = Math.Max(bottom, y); }
        var result = new Bitmap(96, 96);
        if (right < left) return result;
        int width = right - left + 1, height = bottom - top + 1;
        float scale = 92f / Math.Max(width, height);
        using var graphics = Graphics.FromImage(result);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.DrawImage(source, new RectangleF((96 - width * scale) / 2, (96 - height * scale) / 2,
            width * scale, height * scale), new Rectangle(left, top, width, height), GraphicsUnit.Pixel);
        return result;
    }

    internal static Bitmap DrawSecureAttention(bool large, int dpi)
    {
        int width = large ? 42 : 38, height = width;
        var bitmap = new Bitmap((width * dpi + 48) / 96, (height * dpi + 48) / 96);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.ScaleTransform(dpi / 96f, dpi / 96f);
        using var pen = new Pen(AppAppearance.Text);
        using var font = new Font("Segoe UI", large ? 10 : 9, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(AppAppearance.Text);
        using var center = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        string[] keys = ["Ctrl", "Alt", "Del"];
        int keyWidth = large ? 19 : 17, keyHeight = keyWidth;
        for (int i = 0; i < keys.Length; i++)
        {
            var key = new RectangleF(i == 0 ? (width - keyWidth) / 2f : 1 + (i - 1) * (keyWidth + 2),
                i == 0 ? 1 : keyHeight + 3, keyWidth, keyHeight);
            graphics.DrawRectangle(pen, key.X, key.Y, key.Width, key.Height);
            graphics.DrawString(keys[i], font, brush, key, center);
        }
        return bitmap;
    }
}
