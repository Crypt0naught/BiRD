namespace BetterRemoteDesktop;

// The Host calls this under its input lock. Every viewer receives the resulting
// rectangle through the shared video format, including viewers that join later.
internal sealed class SharedPictureZoom
{
    internal const string Operation = "picture-zoom";
    private const int MaximumLevel = 6;
    private int level;
    private long revision;
    private Rectangle desktop;
    private string? monitor;

    internal Rectangle? Region { get; private set; }
    internal long Revision => Region is null ? 0 : revision;

    internal void Clear()
    {
        level = 0;
        Region = null;
    }

    internal void Validate(RemoteMonitor[] monitors)
    {
        if (Region is null) return;
        if (monitors.Length == 0) { Clear(); return; }
        var layout = new DisplayLayout(monitors, monitor);
        if (layout.Selection != monitor || layout.Bounds != desktop) Clear();
    }

    internal bool Adjust(DisplayLayout layout, int delta, Point anchor)
    {
        if (Region is not null && (layout.Bounds != desktop || layout.Selection != monitor)) Clear();
        int nextLevel = Math.Clamp(level + delta, 0, MaximumLevel);
        if (nextLevel == level) return false;
        if (nextLevel == 0) { Clear(); return true; }
        var bounds = layout.Bounds;
        if (!DisplayLayout.CanCapture(bounds) || bounds.Width < 96 || bounds.Height < 96) return false;
        var current = Region ?? bounds;
        anchor = Clamp(anchor, current);
        double divisor = Math.Pow(1.25, nextLevel);
        int width = Math.Min(bounds.Width, Math.Max(96, (int)Math.Round(bounds.Width / divisor / 16) * 16));
        int height = Math.Min(bounds.Height, Math.Max(96, (int)Math.Round(bounds.Height / divisor / 16) * 16));
        int left = anchor.X - (int)Math.Round((double)(anchor.X - current.Left) * width / current.Width);
        int top = anchor.Y - (int)Math.Round((double)(anchor.Y - current.Top) * height / current.Height);
        desktop = bounds;
        monitor = layout.Selection;
        level = nextLevel;
        Region = Fit(left, top, width, height);
        revision++;
        return true;
    }

    internal (Point Point, Rectangle? Pan) Move(Point requested, RemoteMonitor[] monitors)
    {
        if (Region is not { } visible) return (requested, null);
        var bounded = Clamp(requested, visible);
        if (!visible.Contains(requested)) return (bounded, null);
        int dx = EdgeStep(bounded.X - visible.Left, visible.Width);
        int dy = EdgeStep(bounded.Y - visible.Top, visible.Height);
        var moved = Fit(visible.Left + dx, visible.Top + dy, visible.Width, visible.Height);
        if (moved == visible) return (bounded, null);
        var target = new Point(bounded.X + moved.Left - visible.Left, bounded.Y + moved.Top - visible.Top);
        return DisplayLayout.Contains(monitors, target) ? (target, moved) : (bounded, null);
    }

    internal void Pan(Rectangle region)
    {
        Region = region;
        revision++;
    }

    internal static Point Clamp(Point point, Rectangle bounds) =>
        new(Math.Clamp(point.X, bounds.Left, bounds.Right - 1), Math.Clamp(point.Y, bounds.Top, bounds.Bottom - 1));

    internal static bool AtEdge(Point point, Rectangle bounds) => bounds.Contains(point) &&
        (EdgeStep(point.X - bounds.Left, bounds.Width) != 0 || EdgeStep(point.Y - bounds.Top, bounds.Height) != 0);

    private Rectangle Fit(int left, int top, int width, int height) =>
        new(Math.Clamp(left, desktop.Left, desktop.Right - width), Math.Clamp(top, desktop.Top, desktop.Bottom - height), width, height);

    private static int EdgeStep(int offset, int size)
    {
        int margin = Math.Max(2, size / 40);
        int step = Math.Max(8, size / 10);
        return offset < margin ? -step : offset >= size - margin ? step : 0;
    }
}

public sealed partial class Host
{
    private readonly SharedPictureZoom pictureZoom = new();

    private object ApplyPictureZoom(Request request, ControlLease.Session session)
    {
        if (control.Owner != session || session.VideoProfile is not { } profile || !viewerRegistry.IsWatching(session))
            throw new InvalidOperationException("Take control of the shared video before zooming.");
        if (request.Delta is not (-1 or 1)) throw new ArgumentException("Picture zoom expects one step in or out.");
        if (dragOwner is not null) throw new InvalidOperationException("Finish the drag before zooming.");
        Desktop.CheckInteractive();
        NativeClipboard.RequireNormalDesktop();
        var monitors = DisplayLayout.Read();
        if (monitors.Length == 0) throw new InvalidOperationException("No interactive display.");
        bool applied = pictureZoom.Adjust(new DisplayLayout(monitors, profile.Monitor), request.Delta, new(request.X, request.Y));
        if (applied)
        {
            focus.Enabled = false;
            control.InputApplied(session);
        }
        return new { applied };
    }

    private void MoveZoomPointer(Request request, RemoteMonitor[] monitors)
    {
        var (point, pan) = pictureZoom.Move(new(request.X, request.Y), monitors);
        Desktop.Move(point.X, point.Y);
        if (pan is { } region) pictureZoom.Pan(region);
    }
}
