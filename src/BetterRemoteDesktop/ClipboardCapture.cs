using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal static class ClipboardCapture
{
    private const int ExtendedFrameBounds = 9;
    internal const int JpegQuality = 88;
    internal const string JpegPart = "image.jpg";

    internal static ClipboardBundle Grab(Request request, uint revision)
    {
        var (captured, _) = GrabImage(request);
        using var image = captured;
        return Encode(image, revision, request.ScreenshotJpeg);
    }

    internal static ClipboardBundle Encode(Image image, uint revision, bool jpeg)
    {
        using var buffer = new MemoryStream();
        if (!jpeg)
        {
            image.Save(buffer, ImageFormat.Png);
            return NativeClipboard.Bytes(revision, "image", buffer.ToArray());
        }
        Desktop.WriteJpeg(image, buffer, JpegQuality);
        var offer = new ClipboardOffer(revision, "image", [new(JpegPart, buffer.Length)]);
        offer.Validate();
        return new ClipboardBundle(offer, [new MemoryStream(buffer.ToArray(), writable: false)]);
    }

    internal static ClipboardBundle FromJpeg(Frame frame)
    {
        using var jpeg = new MemoryStream(Convert.FromBase64String(frame.Jpeg));
        using var image = Image.FromStream(jpeg, false, true);
        NativeClipboard.CheckImage(image);
        using var png = new MemoryStream();
        image.Save(png, ImageFormat.Png);
        return NativeClipboard.Bytes(0, "image", png.ToArray());
    }

    internal static (Bitmap Image, Rectangle Bounds) GrabImage(Request request)
    {
        Desktop.CheckInteractive();
        var monitors = DisplayLayout.Read();
        bool focusedWindow = request.Op == ClipboardWire.Window;
        IntPtr window = IntPtr.Zero;
        Rectangle? frame = null;
        if (focusedWindow) (window, frame) = FocusedWindow();
        else if (request.Op == ClipboardWire.View)
        {
            var desktop = DisplayLayout.AllBounds(monitors);
            if (request.Width < 1 || request.CaptureHeight < 1 || request.X < desktop.Left || request.Y < desktop.Top ||
                (long)request.X + request.Width > desktop.Right || (long)request.Y + request.CaptureHeight > desktop.Bottom)
                throw new InvalidOperationException("The visible area no longer matches the remote displays. Try again after the picture refreshes.");
            frame = new Rectangle(request.X, request.Y, request.Width, request.CaptureHeight);
        }

        var image = Compose(monitors, frame, static (graphics, source, offset) =>
            graphics.CopyFromScreen(source.Location, offset, source.Size, CopyPixelOperation.SourceCopy));
        if (focusedWindow && GetForegroundWindow() != window)
        {
            image.Dispose();
            throw new InvalidOperationException("The focused window changed during capture. Try again.");
        }
        return (image, CaptureBounds(monitors, frame));
    }

    internal static (IntPtr Window, Rectangle Bounds) FocusedWindow()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || window == GetDesktopWindow() || window == GetShellWindow() || IsIconic(window) ||
            !IsWindowVisible(window) ||
            (DwmGetWindowAttribute(window, ExtendedFrameBounds, out var bounds, Marshal.SizeOf<WindowRect>()) != 0 &&
             !GetWindowRect(window, out bounds)) || bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
            throw new InvalidOperationException("Focus a window on the remote desktop, then try again.");
        return (window, Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
    }

    internal static Bitmap Compose(RemoteMonitor[] monitors, Rectangle? frame,
        Action<Graphics, Rectangle, Point> copy)
    {
        var bounds = CaptureBounds(monitors, frame);
        if (bounds.Width < 1 || bounds.Height < 1) throw new InvalidOperationException(frame.HasValue
            ? "The capture area is outside the remote displays." : "No remote display is available.");
        if ((long)bounds.Width * bounds.Height > DisplayLayout.MaxPixels)
            throw new InvalidOperationException("The screenshot exceeds the 34 megapixel clipboard limit.");

        var image = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(image);
            graphics.Clear(Color.Black);
            foreach (var monitor in monitors)
            {
                var source = Rectangle.Intersect(bounds, monitor.Bounds);
                if (source.Width > 0 && source.Height > 0)
                    copy(graphics, source, new Point(source.X - bounds.X, source.Y - bounds.Y));
            }
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private static Rectangle CaptureBounds(RemoteMonitor[] monitors, Rectangle? frame)
    {
        var desktop = DisplayLayout.AllBounds(monitors);
        return frame is { } window ? Rectangle.Intersect(window, desktop) : desktop;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { internal int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect bounds);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out WindowRect bounds, int size);
}
