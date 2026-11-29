using System.Diagnostics;
using System.Drawing.Imaging;

namespace BetterRemoteDesktop;

internal static class TypingManualStream
{
    internal const string Operation = "typing-manual-v1";
    internal const int MaximumWidth = 1920, MaximumHeight = 512, MaximumPacket = 4 * 1024 * 1024, FrameRate = 10;
    internal static readonly TimeSpan Heartbeat = TimeSpan.FromMilliseconds(1500);

    internal static Rectangle Region(Request request, Rectangle desktop)
    {
        if (request.Width is < 1 or > MaximumWidth || request.CaptureHeight is < 1 or > MaximumHeight ||
            desktop.Width < 1 || desktop.Height < 1 || request.X < desktop.X || request.Y < desktop.Y ||
            (long)request.X + request.Width > (long)desktop.X + desktop.Width ||
            (long)request.Y + request.CaptureHeight > (long)desktop.Y + desktop.Height)
            throw new ArgumentException("The manual preview area is outside the capture limits or remote displays.");
        return new(request.X, request.Y, request.Width, request.CaptureHeight);
    }
}

public sealed partial class Host
{
    // The only synthetic pixel provider is assigned by in-process self-tests.
    private Func<Rectangle, Bitmap>? typingManualTestSource = null;

    private async Task ServeTypingManual(Stream stream, Request request, long desktop, CancellationToken setup,
        CancellationToken stop, HostConnectionTrace? trace = null)
    {
        if (synthetic && typingManualTestSource is null)
        { await Wire.Write(stream, new Reply(false, "Manual preview is unavailable for this request."), setup); return; }
        var monitors = OnDesktop(() =>
        {
            if (!synthetic) { Desktop.CheckInteractive(); NativeClipboard.RequireNormalDesktop(); }
            return synthetic ? DisplayLayout.TestPattern : DisplayLayout.Read();
        }, desktop);
        Rectangle region;
        try { region = TypingManualStream.Region(request, DisplayLayout.AllBounds(monitors)); }
        catch (ArgumentException)
        { await Wire.Write(stream, new Reply(false, "The manual preview area is outside the capture limits or remote displays."), setup); return; }
        // Automatic and manual previews share the same four-subscriber budget.
        if (!typingSlots.Wait(0))
        { await Wire.Write(stream, new Reply(false, "Typing preview slots are in use."), setup); return; }
        try
        {
            await WriteFormat(new Reply(true, Data: new { typingManualPreview = 1, codec = "png" }), setup);
            await VideoStream.ReadReceiptWithTimeout(stream, 0, stop, trace: trace);
            byte[]? previous = null; long sequence = 0, lastSent = 0;
            while (!stop.IsCancellationRequested)
            {
                byte[] png = OnDesktop(() =>
                {
                    Bitmap image;
                    if (synthetic) image = typingManualTestSource!(region);
                    else
                    {
                        Desktop.CheckInteractive(); NativeClipboard.RequireNormalDesktop();
                        if (!monitors.SequenceEqual(DisplayLayout.Read())) throw new InvalidOperationException("Display layout changed during manual preview.");
                        var captured = ClipboardCapture.GrabImage(new Request(ClipboardWire.View, X: region.X, Y: region.Y,
                            Width: region.Width, CaptureHeight: region.Height));
                        image = captured.Image;
                        if (captured.Bounds != region) { image.Dispose(); throw new InvalidOperationException("Display layout changed during manual preview."); }
                    }
                    using (image)
                    {
                        if (image.Width != region.Width || image.Height != region.Height) throw new InvalidOperationException("Manual preview capture dimensions changed.");
                        using var encoded = new MemoryStream();
                        image.Save(encoded, ImageFormat.Png);
                        if (encoded.Length is <= 0 or > TypingManualStream.MaximumPacket) throw new InvalidOperationException("Manual preview PNG exceeds the packet limit.");
                        if (!synthetic)
                        {
                            NativeClipboard.RequireNormalDesktop();
                            if (!monitors.SequenceEqual(DisplayLayout.Read())) throw new InvalidOperationException("Display layout changed during manual preview.");
                        }
                        return encoded.ToArray();
                    }
                }, desktop);
                bool heartbeat = lastSent != 0 && Stopwatch.GetElapsedTime(lastSent) >= TypingManualStream.Heartbeat;
                if (previous is null || !png.AsSpan().SequenceEqual(previous) || heartbeat)
                {
                    // PNG stays at native source resolution: no JPEG, NV12 or encoder alignment.
                    var format = new { typingPreview = true, manual = true, available = true, codec = "png",
                        width = region.Width, height = region.Height, sourceWidth = region.Width, sourceHeight = region.Height,
                        originX = region.X, originY = region.Y, epoch = 1, frameId = sequence + 1,
                        frameRate = TypingManualStream.FrameRate, heartbeat };
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop); deadline.CancelAfter(VideoStream.StallTimeout);
                    await WriteFormat(format, deadline.Token);
                    try { await VideoStream.WritePacket(stream, png, 0, 0, deadline.Token); }
                    catch (Exception ex) { trace?.Failure(HostFailurePhase.PayloadWrite, ex, deadline.IsCancellationRequested && !stop.IsCancellationRequested); throw; }
                    await VideoStream.ReadReceiptWithTimeout(stream, ++sequence, stop, trace: trace);
                    previous = png; lastSent = Stopwatch.GetTimestamp();
                }
                await Task.Delay(1000 / TypingManualStream.FrameRate, stop);
            }
        }
        catch (Exception ex) { trace?.Failure(HostFailurePhase.Capture, ex); throw; }
        finally { typingSlots.Release(); }

        async Task WriteFormat(object value, CancellationToken deadline)
        {
            try { await Wire.Write(stream, value, deadline); }
            catch (Exception ex) { trace?.Failure(HostFailurePhase.FormatWrite, ex, deadline.IsCancellationRequested && !stop.IsCancellationRequested); throw; }
        }
    }
}
