using System.Diagnostics;

namespace BetterRemoteDesktop;

internal static class TypingPreviewStream
{
    internal const string Operation = "typing-preview-v1";
    internal const int Bitrate = 350_000;
}

public sealed partial class Host
{
    private readonly SemaphoreSlim typingSlots = new(4);
    // Only in-process self-tests can supply synthetic caret coordinates.
    private Func<TypingCaret?>? typingTestSource = null;
    private async Task ServeTypingPreview(Stream stream, Request request, long desktop, CancellationToken setup, CancellationToken stop, HostConnectionTrace? trace = null)
    {
        if ((!double.IsFinite(request.TypingAspect) || request.TypingAspect is < 1 or > 64) || synthetic && typingTestSource is null)
        { await Wire.Write(stream, new Reply(false, "Typing preview is unavailable for this request."), setup);return; }
        if (!typingSlots.Wait(0))
        { await Wire.Write(stream, new Reply(false, "Typing preview slots are in use."), setup);return; }
        VideoCapture? capture = null;MediaFoundationVideoCodec? encoder = null;
        Rectangle? source = null;var geometry = new TypingPreviewGeometry();long epoch = 0, frameId = 0, sequence = 0, encodedSequence = 0, lastSent = 0;
        try
        {
            await WriteFormat(new Reply(true, Data: new { typingPreview = 1, codec = "h264" }), setup);
            await VideoStream.ReadReceiptWithTimeout(stream, 0, stop, trace: trace);
            while (!stop.IsCancellationRequested)
            {
                TypingCaret? caret = OnDesktop(() =>
                {
                    if (!synthetic) { Desktop.CheckInteractive();NativeClipboard.RequireNormalDesktop(); }
                    return typingTestSource?.Invoke() ?? (synthetic ? null : TypingCaretReader.Read(desktopGeneration));
                }, desktop);
                Rectangle? region = null;
                if (caret is not null)
                {
                    var monitors = OnDesktop(() => synthetic ? DisplayLayout.TestPattern : DisplayLayout.Read(), desktop);
                    try { region = geometry.Update(caret, DisplayLayout.AllBounds(monitors), request.TypingAspect); }
                    catch (ArgumentException)
                    {
                        // Focus transitions and application providers can report
                        // off-screen/invalid geometry. Keep this subscriber alive
                        // and report unavailable, just as for a missing caret.
                        caret = null;
                    }
                }
                if (caret is null)
                {
                    if (lastSent == 0 || Stopwatch.GetElapsedTime(lastSent) >= TimeSpan.FromMilliseconds(500))
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);deadline.CancelAfter(VideoStream.StallTimeout);
                        await WriteFormat(new { typingPreview = true, available = false, epoch, frameId = ++frameId }, deadline.Token);
                        await WritePacket([], 0, deadline.Token);
                        await VideoStream.ReadReceiptWithTimeout(stream, ++sequence, stop, trace: trace);lastSent = Stopwatch.GetTimestamp();
                    }
                    await Task.Delay(65, stop);continue;
                }
                Rectangle captureRegion = region!.Value;
                bool reset = source != captureRegion;
                if (reset)
                {
                    encoder?.Dispose();encoder = null;capture?.Dispose();capture = null;
                    capture = OnDesktop(() => new VideoCapture(synthetic, captureRegion.Width, DisplayLayout.All,
                        maxHeight: captureRegion.Height, region: captureRegion, minimumSize: encoders.HardwareMinimum), desktop);
                    encoder = encoders.Open(capture.Format.Width, capture.Format.Height, encode: true, hevc: false, frameRate: 15, bitrate: TypingPreviewStream.Bitrate);
                    source = captureRegion;epoch++;encodedSequence = 0;
                }
                bool heartbeat = lastSent == 0 || Stopwatch.GetElapsedTime(lastSent) >= TimeSpan.FromMilliseconds(750);
                byte[]? pixels = OnDesktop(() =>
                {
                    if (!synthetic) NativeClipboard.RequireNormalDesktop();
                    return reset ? capture!.GrabScreenshot(1) : capture!.Grab(encodedSequence + 1, heartbeat, followChanges: true);
                }, desktop);
                if (pixels is not null)
                {
                    var data = encoder!.ConvertFrame(pixels, ++encodedSequence) ?? throw new InvalidOperationException("Typing encoder buffered a frame.");
                    var format = capture!.Format with { FocusVideo = true, Focused = true, TypingPreview = true,
                        Caret = new(caret.Bounds.X, caret.Bounds.Y, caret.Bounds.Width, caret.Bounds.Height), Epoch = epoch, FrameId = ++frameId,
                        Codec = "h264", FrameRate = 15, Encoder = encoder.Backend };
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);deadline.CancelAfter(VideoStream.StallTimeout);
                    await WriteFormat(format, deadline.Token);
                    await WritePacket(data, TypingPreviewStream.Bitrate, deadline.Token);
                    await VideoStream.ReadReceiptWithTimeout(stream, ++sequence, stop, trace: trace);lastSent = Stopwatch.GetTimestamp();
                }
                await Task.Delay(65, stop);
            }
        }
        catch (Exception ex) { trace?.Failure(HostFailurePhase.Capture, ex); throw; }
        finally { encoder?.Dispose();capture?.Dispose();typingSlots.Release(); }

        async Task WriteFormat(object value, CancellationToken deadline)
        {
            try { await Wire.Write(stream, value, deadline); }
            catch (Exception ex) { trace?.Failure(HostFailurePhase.FormatWrite, ex, deadline.IsCancellationRequested && !stop.IsCancellationRequested); throw; }
        }
        async Task WritePacket(byte[] data, int bitrate, CancellationToken deadline)
        {
            try { await VideoStream.WritePacket(stream, data, bitrate, 0, deadline); }
            catch (Exception ex) { trace?.Failure(HostFailurePhase.PayloadWrite, ex, deadline.IsCancellationRequested && !stop.IsCancellationRequested); throw; }
        }
    }
}
