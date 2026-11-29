namespace BetterRemoteDesktop;

internal sealed record TypingCaret(Rectangle Bounds, Rectangle Field, nint Window, string Source = "unknown",
    long ObservedAt = 0, bool? Editable = null, bool EditabilityVerified = false);
internal sealed record TypingCaretBounds(int X, int Y, int Width, int Height);

// Per subscriber: movement inside the visible row never recenters the capture.
internal sealed class TypingPreviewGeometry
{
    private Rectangle? previous;
    private nint window;
    private int lineTop, caretHeight;
    internal Rectangle Update(TypingCaret caret, Rectangle desktop, double aspect)
    {
        if (!double.IsFinite(aspect) || aspect is < 1 or > 64 || caret.Bounds.Height is < 2 or > 256 ||
            caret.Bounds.Width is < 1 or > 256 || !desktop.Contains(caret.Bounds) || desktop.Width < 48 || desktop.Height < 48)
            throw new ArgumentException("Invalid typing preview geometry.");
        int width = Math.Min(desktop.Width / 16 * 16, Math.Clamp(((int)Math.Ceiling(caret.Bounds.Height * aspect) + 15) / 16 * 16, 48, 1920));
        int height = Math.Min(desktop.Height / 16 * 16, Math.Max(48, (caret.Bounds.Height + 15) / 16 * 16));
        int visibleWidth = Math.Min(width, Math.Max(caret.Bounds.Width, (int)Math.Floor(caret.Bounds.Height * aspect)));
        bool reset = previous is not { } old || window != caret.Window || caretHeight != caret.Bounds.Height || old.Width != width || old.Height != height;
        int x = reset ? Math.Clamp(caret.Field.Left, desktop.Left, desktop.Right - width) : previous!.Value.X;
        if (caret.Bounds.Right > x + visibleWidth) x = caret.Bounds.Right - visibleWidth;
        else if (caret.Bounds.Left < x) x = caret.Bounds.Left;
        x = Math.Clamp(x, desktop.Left, desktop.Right - width);
        int y = !reset && lineTop == caret.Bounds.Top ? previous!.Value.Y : Math.Clamp(caret.Bounds.Top - (height - caret.Bounds.Height) / 2, desktop.Top, desktop.Bottom - height);
        window = caret.Window;lineTop = caret.Bounds.Top;caretHeight = caret.Bounds.Height;
        return (previous = new Rectangle(x, y, width, height)).Value;
    }
}
