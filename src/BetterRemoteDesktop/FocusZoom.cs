using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record FocusedWindowBounds(int X, int Y, int Width, int Height)
{
    internal const string Operation = "focused-window-bounds";

    internal Rectangle ReadBounds()
    {
        if (Width <= 0 || Height <= 0 || (long)X + Width > int.MaxValue || (long)Y + Height > int.MaxValue)
            throw new InvalidOperationException("The host returned invalid window bounds.");
        return new Rectangle(X, Y, Width, Height);
    }
}

public sealed partial class Remote
{
    internal bool SupportsFocusZoom { get; private set; }
}

public sealed partial class Viewer
{
    private bool supportsPictureZoom;

    internal static int PictureZoomShortcut(Keys keyData, bool fullScreen = false)
    {
        if (fullScreen) return 0;
        var key = keyData & Keys.KeyCode;
        var modifiers = keyData & Keys.Modifiers;
        if (key == Keys.Oemplus && modifiers is Keys.Control or (Keys.Control | Keys.Shift)) return 1;
        if (modifiers != Keys.Control) return 0;
        return key switch { Keys.Add => 1, Keys.OemMinus or Keys.Subtract => -1, _ => 0 };
    }

    private bool TryPictureZoom(Keys keyData)
    {
        int step = PictureZoomShortcut(keyData, IsFullScreen);
        if (step == 0 || !supportsPictureZoom || !CanSendInput() || frame is not { } current) return false;
        var source = picture.Crop ?? current.SourceBounds;
        var anchor = MapRemotePoint(picture.PointToClient(Cursor.Position)) ??
            new Point(source.Left + source.Width / 2, source.Top + source.Height / 2);
        FinishDrag(null);
        pendingHover = null;
        Enqueue(new Request(SharedPictureZoom.Operation, X: anchor.X, Y: anchor.Y, Delta: step));
        return true;
    }

    internal void ApplyPictureZoomResult(JsonElement reply)
    {
        if (IsFullScreen && reply.TryGetProperty("applied", out var applied) && applied.ValueKind == JsonValueKind.True)
            fullScreen.Checked = false;
    }

    private async Task ContinuePicturePan(long revision)
    {
        try { await Task.Delay(80, stop.Token); }
        catch (OperationCanceledException) { return; }
        if (frame is not { } current || current.PictureZoomRevision != revision || !cursorOverPicture ||
            press is not null || !CanSendInput()) return;
        var local = picture.PointToClient(Cursor.Position);
        if (picture.ClientRectangle.Contains(local) && MapRemotePoint(local) is { } point &&
            SharedPictureZoom.AtEdge(point, current.SourceBounds)) QueueHover(point);
    }

    private const string FocusZoomHint = "Fit the focused remote window and copy it to the synced clipboard. Click again to restore the previous view.";
    private readonly ToolStripButton focusZoom = ToolButton(ViewerIcons.Icon.FocusZoom, "Snap zoom to focused window", FocusZoomHint, enabled: false);
    private sealed record FocusView(Rectangle Window, string? Monitor);
    private FocusView? focusedView;
    private bool focusZoomPending;

    private bool supportsFocusVideo;
    private void ToggleFocusZoom()
    {
        if (supportsFocusVideo)
        {
            if (controlGranted)
            {
                FinishDrag(null);
                bool before = focusZoom.Checked;
                if (Enqueue(new Request(FocusVideo.Toggle, Text: before ? "off" : "on")))
                {
                    focusZoom.Checked = !before;
                    QueueModeScreenshot(ClipboardWire.Window, before, !before);
                }
            }
            return;
        }
        if (focusedView is not null) { QueueModeScreenshot(ClipboardWire.Window, true, false); ClearFocusZoom(); return; }
        if (inputs is not { } queue || frame is null) return;
        FinishDrag(null);
        if (queue.Writer.TryWrite(new InputWork(new Request(FocusedWindowBounds.Operation), 0)))
        {
            focusZoomPending = true;
            focusZoom.Enabled = false;
            focusZoom.ToolTipText = "Finding the focused remote window…";
        }
        else focusZoom.ToolTipText = "The input queue is busy. Try snap zoom again.";
    }

    private async Task SnapFocusedWindow(Remote remote, CancellationToken ct)
    {
        try
        {
            var reply = await CallInput(remote, new Request(FocusedWindowBounds.Operation), ct);
            var bounds = (reply.Deserialize<FocusedWindowBounds>(Wire.Json) ?? throw new InvalidOperationException("The host returned no window bounds.")).ReadBounds();
            if (inputs is null || frame is not { } current) throw new InvalidOperationException("Wait for the remote picture before using snap zoom.");
            string? target = FocusMonitor(current, bounds);
            if (target == selectedMonitor && FocusRegion(current, bounds) is null)
                throw new InvalidOperationException("The focused window is outside the available remote displays.");

            FinishDrag(null);
            lastDisplaySwitch = Stopwatch.GetTimestamp();
            focusedView = new FocusView(bounds, selectedMonitor);
            focusZoom.Checked = true;
            QueueModeScreenshot(ClipboardWire.Window, false, true);
            focusZoom.ToolTipText = "Focused window fitted. Click to restore the previous view.";
            if (target != selectedMonitor) SelectMonitor(target, focusSwitch: true);
            else LayoutPicture();
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            status.Text = focusZoom.ToolTipText = ex.Message;
        }
        finally
        {
            focusZoomPending = false;
            focusZoom.Enabled = inputs is not null && frame is not null && remote.SupportsFocusZoom;
        }
    }

    private void ClearFocusZoom(bool restoreMonitor = true, bool layout = true)
    {
        if (focusedView is not { } previous) return;
        FinishDrag(null);
        lastDisplaySwitch = Stopwatch.GetTimestamp();
        focusedView = null;
        picture.Crop = null;
        focusZoom.Checked = false;
        focusZoom.ToolTipText = FocusZoomHint;
        if (restoreMonitor && previous.Monitor != selectedMonitor && switchVideo is not null)
            SelectMonitor(previous.Monitor, focusSwitch: true);
        else if (layout) LayoutPicture();
    }

    private Rectangle? FocusRegion(VideoFormat current) => focusedView is { } view ? FocusRegion(current, view.Window) : null;

    internal static Rectangle? FocusRegion(VideoFormat format, Rectangle window)
    {
        var clipped = Rectangle.Intersect(format.SourceBounds, window);
        return clipped.Width > 0 && clipped.Height > 0 ? clipped : null;
    }

    internal static string? FocusMonitor(VideoFormat format, Rectangle window)
    {
        if (format.Monitor == DisplayLayout.All || FocusRegion(format, window) == window || format.Monitors is not { } monitors)
            return format.Monitor;
        var overlapping = monitors.Select(monitor => (monitor, overlap: Rectangle.Intersect(window, monitor.Bounds)))
            .Where(pair => pair.overlap.Width > 0 && pair.overlap.Height > 0)
            .OrderByDescending(pair => (long)pair.overlap.Width * pair.overlap.Height).ToArray();
        if (overlapping.Length > 1 && DisplayLayout.CanCapture(DisplayLayout.AllBounds(monitors))) return DisplayLayout.All;
        return overlapping.Length == 0 ? format.Monitor : overlapping[0].monitor.Id;
    }

    private sealed class ViewerPicture : PictureBox
    {
        private D3D11VideoPresenter? gpuPresenter;
        private bool gpuFailed;
        private bool gpuActive;
        private int gpuFrameWidth, gpuFrameHeight;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal Rectangle SourceBounds { get; set; }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal Rectangle? Crop { get; set; }

        internal bool TryPresentNv12(byte[] pixels, int frameWidth, int frameHeight)
        {
            if (gpuFailed || !IsHandleCreated || ClientSize.Width < 2 || ClientSize.Height < 2) return false;
            var region = Crop ?? SourceBounds;
            if (region.Width <= 0 || region.Height <= 0 || SourceBounds.Width <= 0 || SourceBounds.Height <= 0) return false;
            var destination = Rectangle.Round(FitPicture(ClientSize, region.Size));
            if (destination.Width <= 0 || destination.Height <= 0) return false;
            if (gpuPresenter is null)
            {
                gpuPresenter = D3D11VideoPresenter.TryCreate(Handle, ClientSize.Width, ClientSize.Height);
                if (gpuPresenter is null) { gpuFailed = true; return false; }
            }
            var source = ComputeSourceRect(frameWidth, frameHeight, region);
            if (gpuPresenter.PresentNv12(pixels, frameWidth, frameHeight, ClientSize, source, destination))
            {
                gpuActive = true;
                gpuFrameWidth = frameWidth;
                gpuFrameHeight = frameHeight;
                return true;
            }
            ClearGpu();
            gpuFailed = true;
            return false;
        }

        internal void RedrawGpu()
        {
            if (!gpuActive || gpuPresenter is null || ClientSize.Width < 2 || ClientSize.Height < 2) return;
            var region = Crop ?? SourceBounds;
            if (region.Width <= 0 || region.Height <= 0 || SourceBounds.Width <= 0 || SourceBounds.Height <= 0) return;
            var destination = Rectangle.Round(FitPicture(ClientSize, region.Size));
            if (destination.Width <= 0 || destination.Height <= 0) return;
            var source = ComputeSourceRect(gpuFrameWidth, gpuFrameHeight, region);
            if (!gpuPresenter.Redraw(ClientSize, source, destination))
            {
                ClearGpu();
                gpuFailed = true;
                Invalidate();
            }
        }

        internal void ClearGpu()
        {
            gpuActive = false;
            gpuPresenter?.Dispose();
            gpuPresenter = null;
        }

        private Rectangle ComputeSourceRect(int frameWidth, int frameHeight, Rectangle region)
        {
            double scaleX = (double)frameWidth / SourceBounds.Width, scaleY = (double)frameHeight / SourceBounds.Height;
            int sx = (int)Math.Round((region.X - SourceBounds.X) * scaleX);
            int sy = (int)Math.Round((region.Y - SourceBounds.Y) * scaleY);
            int sw = Math.Max(1, (int)Math.Round(region.Width * scaleX));
            int sh = Math.Max(1, (int)Math.Round(region.Height * scaleY));
            return new Rectangle(sx, sy, sw, sh);
        }

        protected override void OnPaintBackground(PaintEventArgs pevent)
        {
            if (gpuActive) return;
            base.OnPaintBackground(pevent);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (gpuActive) RedrawGpu();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            ClearGpu();
            base.OnHandleDestroyed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ClearGpu();
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (gpuActive) { RedrawGpu(); return; }
            if (Image is not { } image) { base.OnPaint(e); return; }
            var region = Crop ?? SourceBounds;
            var destination = FitPicture(ClientSize, region.Size);
            if (destination.Width <= 0 || destination.Height <= 0) return;

            // The encoded frame can have a different aspect ratio due to codec alignment.
            double scaleX = (double)image.Width / SourceBounds.Width, scaleY = (double)image.Height / SourceBounds.Height;
            var source = new RectangleF((float)((region.X - SourceBounds.X) * scaleX), (float)((region.Y - SourceBounds.Y) * scaleY),
                (float)(region.Width * scaleX), (float)(region.Height * scaleY));
            e.Graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            e.Graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            bool exactPixels = Math.Abs(destination.Width - source.Width) < 0.5f && Math.Abs(destination.Height - source.Height) < 0.5f;
            e.Graphics.InterpolationMode = exactPixels
                ? System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor
                : System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            e.Graphics.DrawImage(image, destination, source, GraphicsUnit.Pixel);
        }
    }
}
