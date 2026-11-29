using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal enum BirdNotificationKind { Attention, Reconnecting, Failed }
internal sealed record BirdNotification(BirdNotificationKind Kind, string Description);

// Inventory observations and local opening failures, never inferred control or activity.
internal sealed class BirdsEyeIndicators(TimeProvider clock)
{
    internal static bool AnimationAllowed() => !SystemInformation.HighContrast &&
        SystemParametersInfo(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, out bool enabled, 0) && enabled;
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, [MarshalAs(UnmanagedType.Bool)] out bool value, uint flags);
    private readonly Dictionary<string, bool> online = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> disconnected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> failures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> transfers = new(StringComparer.Ordinal);
    private long? observedAt;

    // Nest filters host reports using its own clock. Bound the age of our received
    // inventory monotonically; do not compare the Viewer's clock to Nest timestamps.
    internal bool Fresh(NestAdminMachine host) => host.Online && observedAt is { } at &&
        clock.GetElapsedTime(at) <= TimeSpan.FromSeconds(20);

    internal void Observe(NestAdminMachine[] inventory)
    {
        observedAt = clock.GetTimestamp();
        var ids = inventory.Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
        Prune(online); Prune(disconnected); Prune(failures); Prune(transfers);
        foreach (var host in inventory)
        {
            if (online.GetValueOrDefault(host.Id) && !host.Online) disconnected[host.Id] = clock.GetUtcNow();
            if (host.Online) disconnected.Remove(host.Id);
            online[host.Id] = host.Online;
            if (host.Online && host.Activity is { Connected: true, Transferring: true })
                transfers.TryAdd(host.Id, clock.GetTimestamp());
            else transfers.Remove(host.Id);
        }
        void Prune<T>(Dictionary<string, T> entries)
        { foreach (string id in entries.Keys.Where(id => !ids.Contains(id)).ToArray()) entries.Remove(id); }
    }

    internal void Failed(string id, string description) => failures[id] = description;
    internal void Succeeded(string id) => failures.Remove(id);
    internal BirdNotification? Notification(NestAdminMachine host)
    {
        if (failures.TryGetValue(host.Id, out string? error)) return new(BirdNotificationKind.Failed, error);
        if (!host.Allowed) return new(BirdNotificationKind.Attention, "Blocked in Nest. Review this machine’s access settings.");
        if (host.ReviewRequired) return new(BirdNotificationKind.Attention, "This machine’s changed certificate needs administrator review.");
        if (disconnected.TryGetValue(host.Id, out var at) && clock.GetUtcNow() - at < TimeSpan.FromSeconds(30))
            return new(BirdNotificationKind.Reconnecting, "Connection lost. Waiting for the host to reconnect.");
        return null;
    }
    internal bool Transferring(NestAdminMachine host) => transfers.ContainsKey(host.Id) && Fresh(host);
    internal TimeSpan TransferElapsed(NestAdminMachine host) => transfers.TryGetValue(host.Id, out long at)
        ? clock.GetElapsedTime(at) : TimeSpan.Zero;
    internal void Clear()
    { online.Clear(); disconnected.Clear(); failures.Clear(); transfers.Clear(); observedAt = null; }

    internal static void Paint(Graphics graphics, Rectangle bounds, BirdNotificationKind kind)
    {
        var state = graphics.Save();
        try
        {
            float size = Math.Min(18, Math.Min(bounds.Width - 6, bounds.Height - 6));
            if (size <= 0) return;
            graphics.TranslateTransform(bounds.Left + (bounds.Width - size) / 2, bounds.Top + (bounds.Height - size) / 2);
            graphics.ScaleTransform(size / 20, size / 20);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            bool dark = AppAppearance.Text.GetBrightness() > .5f;
            int rgb = kind == BirdNotificationKind.Failed ? (dark ? 0xff8585 : 0xb63030) : (dark ? 0xf6bd58 : 0x9a6200);
            Color color = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(255, Color.FromArgb(rgb));
            using var pen = new Pen(color, 1.65f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            if (kind == BirdNotificationKind.Attention)
            {
                using var bell = new GraphicsPath();
                bell.AddBezier(3, 15, 6, 12, 4, 4, 10, 4);
                bell.AddBezier(10, 4, 16, 4, 14, 12, 17, 15);
                bell.AddLine(17, 15, 3, 15); graphics.DrawPath(pen, bell);
                graphics.DrawLine(pen, 10, 2, 10, 4); graphics.DrawArc(pen, 8, 15, 4, 3, 0, 180);
            }
            else if (kind == BirdNotificationKind.Failed)
            {
                graphics.DrawPolygon(pen, [new PointF(10, 2), new PointF(19, 18), new PointF(1, 18)]);
                graphics.DrawLine(pen, 10, 7, 10, 11.5f); graphics.DrawLine(pen, 10, 14.5f, 10, 14.8f);
            }
            else
            {
                // Separate plug halves make the lost-link state distinct from the bell and triangle.
                graphics.TranslateTransform(10, 10); graphics.RotateTransform(-45); graphics.TranslateTransform(-10, -10);
                graphics.DrawLines(pen, [new PointF(5, 4), new PointF(5, 8), new PointF(15, 8), new PointF(15, 4)]);
                graphics.DrawLine(pen, 10, 1, 10, 4); graphics.DrawLine(pen, 7, 8, 7, 10); graphics.DrawLine(pen, 13, 8, 13, 10);
                graphics.DrawLines(pen, [new PointF(5, 16), new PointF(5, 12), new PointF(15, 12), new PointF(15, 16)]);
                graphics.DrawLine(pen, 10, 16, 10, 19);
            }
        }
        finally { graphics.Restore(state); }
    }
}
