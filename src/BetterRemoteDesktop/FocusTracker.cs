using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;

namespace BetterRemoteDesktop;

// One tracker belongs to the host, so all streams use the same settled focus.
internal sealed class FocusTracker
{
    private readonly object gate = new();
    private bool enabled;
    private ControlLease.Session? typingOwner;
    private string? typingFocusId;
    private Rectangle? typingRegion;
    private Rectangle? settled, candidate;
    private nint settledWindow, candidateWindow;
    internal long TargetRevision { get; private set; }
    internal bool HasTarget { get { lock (gate) return typingRegion is not null || settled is not null; } }
    internal string? TypingFocusId { get { lock (gate) return typingFocusId; } }
    private long candidateSince;
    internal bool Enabled
    {
        get { lock (gate) return enabled || typingRegion is not null; }
        set { lock (gate) { enabled = value; typingOwner = null; typingFocusId = null; typingRegion = null; ResetTarget(); } }
    }

    internal void SetTyping(ControlLease.Session owner, string scope, Rectangle region)
    {
        lock (gate)
        {
            if (ReferenceEquals(typingOwner, owner) && typingFocusId == scope && typingRegion == region) return;
            typingOwner = owner; typingFocusId = scope; typingRegion = region;
            ResetTarget();
        }
    }

    internal bool ClearTyping(ControlLease.Session owner, string? scope = null)
    {
        lock (gate)
        {
            if (!ReferenceEquals(typingOwner, owner) || scope is not null && typingFocusId != scope) return false;
            typingOwner = null; typingFocusId = null; typingRegion = null; ResetTarget();
            return true;
        }
    }

    internal void ValidateTyping(Rectangle desktop)
    {
        lock (gate)
        {
            if (typingRegion is not { } region || desktop.Contains(region)) return;
            typingOwner = null; typingFocusId = null; typingRegion = null; ResetTarget();
        }
    }

    private void ResetTarget()
    { settled = candidate = null; settledWindow = candidateWindow = 0; candidateSince = 0; TargetRevision++; }

    internal Rectangle? Read(RemoteMonitor[] monitors)
    {
        lock (gate)
        {
            if (typingRegion is { } region)
            {
                if (DisplayLayout.AllBounds(monitors).Contains(region)) return region;
                typingOwner = null; typingFocusId = null; typingRegion = null; ResetTarget();
            }
            if (!enabled) return null;
            var bounds = ReadActive(monitors, out var window);
            return Observe(bounds, Stopwatch.GetTimestamp(), window);
        }
    }

    internal Rectangle? Observe(Rectangle? next, long now, nint window = default)
    {
        if (next is null) window = 0;
        if (next == settled && window == settledWindow) { candidate = next; candidateWindow = window; candidateSince = now; return settled; }
        if (candidate != next || candidateWindow != window) { candidate = next; candidateWindow = window; candidateSince = now; }
        if (settled is null || Stopwatch.GetElapsedTime(candidateSince, now) >= TimeSpan.FromMilliseconds(120))
        {
            if (window != settledWindow || (next is null) != (settled is null)) TargetRevision++;
            settled = next;
            settledWindow = window;
        }
        return settled;
    }

    private static Rectangle? ReadActive(RemoteMonitor[] monitors, out nint window)
    {
        window = GetForegroundWindow();
        if (window == IntPtr.Zero || window == GetDesktopWindow() || window == GetShellWindow() ||
            IsIconic(window) || !IsWindowVisible(window) || !TryBounds(window, out var bounds)) return null;
        var windowClass = new StringBuilder(64);
        GetClassName(window, windowClass, windowClass.Capacity);
        if (windowClass.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return null;
        uint thread = GetWindowThreadProcessId(window, out _);
        // Menus and combo lists stay attached to the current window instead of becoming tiny zoom targets.
        EnumWindows((popup, parameter) =>
        {
            if (IsWindowVisible(popup) && GetWindowThreadProcessId(popup, out _) == thread)
            {
                var name = new StringBuilder(64);
                GetClassName(popup, name, name.Capacity);
                if (name.ToString() is "#32768" or "ComboLBox" && TryBounds(popup, out var area))
                    bounds = Rectangle.Union(bounds, area);
            }
            return true;
        }, IntPtr.Zero);
        bounds = Rectangle.Intersect(bounds, DisplayLayout.AllBounds(monitors));
        return DisplayLayout.CanCapture(bounds) ? bounds : null;
    }

    private static bool TryBounds(IntPtr window, out Rectangle bounds)
    {
        bool valid = DwmGetWindowAttribute(window, 9, out var rect, Marshal.SizeOf<Rect>()) == 0 || GetWindowRect(window, out rect);
        bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return valid && bounds.Width > 0 && bounds.Height > 0;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool EnumWindow(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, IntPtr parameter);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect rect, int size);
}

internal static class FocusVideo
{
    internal const string Toggle = "focused-window-zoom";
    internal const string TypingFocus = "typing-focus";
    internal const int MinimumTypingCapture = 96;

    // The supported phone's hardware AVC decoder requires 96 pixels on either
    // axis. Keep its native 16-aligned crop, preserving the selected text box;
    // the phone's existing source-coordinate clipping excludes the padding.
    internal static Rectangle AlignTypingCapture(Rectangle region, Rectangle desktop, int maxWidth, int maxHeight)
    {
        int width = Math.Min(desktop.Width, Math.Max(MinimumTypingCapture, region.Width));
        int height = Math.Min(desktop.Height, Math.Max(MinimumTypingCapture, region.Height));
        var padded = new Rectangle(Math.Max(desktop.Left, Math.Min(region.Left, desktop.Right - width)),
            Math.Max(desktop.Top, Math.Min(region.Top, desktop.Bottom - height)), width, height);
        return AlignCapture(padded, desktop, maxWidth, maxHeight);
    }

    internal static Rectangle AlignCapture(Rectangle window, Rectangle desktop, int maxWidth, int maxHeight)
    {
        // Keep window pixels at native resolution when they fit the video budget.
        // Capture a few surrounding pixels instead of shrinking every text stroke
        // to satisfy the encoder's 16-pixel alignment. Never cut off the window.
        if (!desktop.Contains(window) || !DisplayLayout.CanCapture(window) ||
            window.Width > maxWidth || window.Height > maxHeight) return window;
        int width = (window.Width + 15) / 16 * 16, height = (window.Height + 15) / 16 * 16;
        if (width > maxWidth || height > maxHeight || width > desktop.Width || height > desktop.Height) return window;
        return new Rectangle(Math.Min(window.X, desktop.Right - width), Math.Min(window.Y, desktop.Bottom - height), width, height);
    }

    internal static async Task Play(Remote remote, Action<DecodedFrame> present, CancellationToken stop)
    { await foreach (var frame in Frames(remote, stop)) present(frame); }

    internal static async IAsyncEnumerable<DecodedFrame> Frames(Remote remote, [EnumeratorCancellation] CancellationToken stop,
        Action<LiveDesktopSnapshot>? snapshot = null, Func<long, CancellationToken, Task>? acknowledge = null)
    {
        acknowledge ??= remote.AcknowledgeVideo;
        MediaFoundationVideoCodec? decoder = null;
        DesktopRegions.Decoder? regionDecoder = null;
        long epoch = -1, lastFrameId = 0, decoderSequence = 0;
        VideoFormat? previous = null;
        try
        {
            for (long sequence = 1; ; sequence++)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(sequence == 1 ? TimeSpan.FromSeconds(8) : VideoStream.StallTimeout);
                var format = await remote.ReadFocusFormat(deadline.Token);
                if (format.LiveSnapshotId is { } snapshotId)
                {
                    if (snapshot is null || snapshotId == Guid.Empty) throw new InvalidDataException("Unexpected live desktop snapshot.");
                    deadline.CancelAfter(LiveDesktopSnapshot.Timeout);
                    var captured = await remote.ReadLiveDesktopSnapshot(deadline.Token);
                    if (captured.Id != snapshotId || (captured.Frame is null) == (captured.Error is null))
                        throw new InvalidDataException("Invalid live desktop snapshot response.");
                    await acknowledge(sequence, deadline.Token);
                    snapshot(captured);
                    continue;
                }
                if (!format.FocusVideo || format.Epoch < 1 || format.Epoch < epoch || format.FrameId <= lastFrameId)
                    throw new InvalidDataException("Invalid FWZ frame metadata.");
                if (format.Epoch == epoch && previous is { } old && (old.Width != format.Width || old.Height != format.Height || old.RegionBatch != format.RegionBatch || old.IsHevc != format.IsHevc))
                    throw new InvalidDataException("FWZ dimensions or codec changed without a decoder reset.");
                var (packet, bitrate, timestamp) = await remote.ReadVideoFrame(deadline.Token);
                if (epoch != format.Epoch)
                {
                    // Same-dimension, same-codec epoch transitions begin with an independently decodable IDR + parameter sets.
                    // Keep the existing decoder open in-band instead of tearing down and reopening Media Foundation.
                    bool reuseDecoder = decoder is not null && !format.RegionBatch && previous is { RegionBatch: false } prev &&
                        prev.Width == format.Width && prev.Height == format.Height && prev.IsHevc == format.IsHevc;
                    if (!reuseDecoder)
                    {
                        decoder?.Dispose();
                        decoder = null;
                        regionDecoder = format.RegionBatch ? new() : null;
                        if (!format.RegionBatch)
                            decoder = (await VideoCodecSupport.Decoders.WaitAsync(stop)).Open(format.Width, format.Height, encode: false, hevc: format.IsHevc, format.FrameRate);
                        decoderSequence = 0;
                    }
                    epoch = format.Epoch;
                }
                var pixels = regionDecoder?.Apply(packet, format) ?? decoder!.ConvertFrame(packet, ++decoderSequence);
                if (pixels is null)
                {
                    if (format.IsHevc && decoderSequence <= 2)
                    {
                        previous = format;
                        lastFrameId = format.FrameId;
                        await acknowledge(sequence, deadline.Token);
                        continue;
                    }
                    throw new InvalidDataException("The FWZ decoder buffered a frame.");
                }
                previous = format;
                lastFrameId = format.FrameId;
                await acknowledge(sequence, deadline.Token);
                yield return new DecodedFrame(pixels, sequence, bitrate, packet.Length, timestamp) { Format = format, Decoder = decoder?.Backend ?? DesktopRegions.Backend };
            }
        }
        finally { decoder?.Dispose(); }
    }
}
