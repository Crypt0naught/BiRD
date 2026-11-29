using System.Diagnostics;

namespace BetterRemoteDesktop;

internal sealed record RemoteMonitor(string Id, Rectangle Bounds, bool Primary);

internal sealed class DisplayLayout(RemoteMonitor[] monitors, string? requested)
{
    private static readonly object CacheGate = new();
    private static RemoteMonitor[]? cachedMonitors;
    private static long cachedAt;

    internal const string All = "*";
    internal const long MaxPixels = 34_000_000;
    internal static readonly RemoteMonitor[] TestPattern =
        [new("test-primary", new Rectangle(0, 0, 1280, 720), true), new("test-left", new Rectangle(-800, -120, 800, 600), false)];

    internal RemoteMonitor[] Monitors { get; } = monitors;
    internal string Selection { get; } = requested == All && CanCapture(AllBounds(monitors)) ? All :
        (monitors.FirstOrDefault(m => m.Id == requested) ?? monitors.FirstOrDefault(m => m.Primary) ?? monitors[0]).Id;
    internal Rectangle Bounds => Selection == All ? AllBounds(Monitors) : Monitors.First(m => m.Id == Selection).Bounds;

    internal static RemoteMonitor[] Read()
    {
        var result = Screen.AllScreens
            .Select(screen => new RemoteMonitor(screen.DeviceName, screen.Bounds, screen.Primary))
            .OrderByDescending(m => m.Primary).ThenBy(m => m.Id, StringComparer.Ordinal).ToArray();
        lock (CacheGate) { cachedMonitors = result; cachedAt = Stopwatch.GetTimestamp(); }
        return result;
    }

    internal static RemoteMonitor[] ReadCached()
    {
        long now = Stopwatch.GetTimestamp();
        lock (CacheGate)
        {
            if (cachedMonitors is not null && Stopwatch.GetElapsedTime(cachedAt, now) < TimeSpan.FromMilliseconds(250))
                return cachedMonitors;
        }
        return Read();
    }

    internal static Rectangle AllBounds(RemoteMonitor[] monitors)
    {
        if (monitors.Length == 0) return Rectangle.Empty;
        int left = monitors.Min(m => m.Bounds.Left), top = monitors.Min(m => m.Bounds.Top);
        long right = monitors.Max(m => (long)m.Bounds.Left + m.Bounds.Width);
        long bottom = monitors.Max(m => (long)m.Bounds.Top + m.Bounds.Height);
        if (right > int.MaxValue || bottom > int.MaxValue || right - left > int.MaxValue || bottom - top > int.MaxValue)
            return Rectangle.Empty;
        return Rectangle.FromLTRB(left, top, (int)right, (int)bottom);
    }

    internal static bool CanCapture(Rectangle bounds) => bounds.Width >= 48 && bounds.Height >= 48 &&
        (long)bounds.Width * bounds.Height <= MaxPixels;

    internal static bool Contains(RemoteMonitor[] monitors, Point point) => monitors.Any(m => m.Bounds.Contains(point));
}
