using System.Drawing.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace BetterRemoteDesktop;

internal sealed class VideoCapture : IDisposable
{
    private readonly bool synthetic;
    private readonly DisplayLayout layout;
    private Rectangle bounds;
    private Bitmap? source, scaled;
    private byte[]? pixels;
    private byte[]? previousRgb;
    private byte[]? previousSourceBgra;
    private IDesktopCaptureBackend? duplication;
    private readonly Func<IDesktopCaptureBackend?>? openFast;
    private readonly Func<long> clock;
    private long nextFastProbe;
    private long nextDxgiProbe;
    private long lastDxgiFrameAt;
    private long lastLayoutCheck;
    private int retrySeconds = 1;
    internal int FastOpenAttempts { get; private set; }
    private bool haveCpuPrevious;
    private bool haveGpuPrevious;
    private bool haveGdiBgraPrevious;
    private bool dxgiHasFrame;
    private bool previousGrabChanged;
    private readonly Rectangle[] gdiDirtyRect = new Rectangle[1];
    private int gdiDirtyRectCount;
    private bool lastGrabUsedDxgi;
    internal VideoFormat Format { get; private set; }
    internal CaptureStages LastTiming { get; private set; } = new("uninitialized", 0, 0, 0, 0);
    internal int? FastCaptureFailure { get; private set; }
    internal nint GpuDevice => duplication?.GpuDevice ?? 0;
    internal nint GpuNv12Texture => duplication?.GpuNv12Texture ?? 0;
    internal bool HasGpuPrevious => haveGpuPrevious;
    internal bool DxgiHasFrame => dxgiHasFrame;
    internal long LastDxgiFrameAt => lastDxgiFrameAt;
    internal bool LastGrabChanged => previousGrabChanged;
    internal ReadOnlySpan<Rectangle> LastDirtyRects =>
        !previousGrabChanged ? default
        : lastGrabUsedDxgi ? (duplication is not null ? duplication.LastDirtyRects : default)
        : gdiDirtyRect.AsSpan(0, gdiDirtyRectCount);
    internal void ResetPrevious() { haveCpuPrevious = false; haveGpuPrevious = false; haveGdiBgraPrevious = false; gdiDirtyRectCount = 0; }
    internal void ReleaseFastCapture() { duplication?.Dispose(); duplication = null; haveGpuPrevious = false; dxgiHasFrame = false; lastGrabUsedDxgi = false; }
    internal void MarkDxgiDormant() { dxgiHasFrame = false; haveGpuPrevious = false; haveGdiBgraPrevious = false; gdiDirtyRectCount = 0; lastGrabUsedDxgi = false; nextDxgiProbe = clock() + Stopwatch.Frequency; }

    internal bool GrabGpuSurface(long sequence, bool heartbeat, bool allowGdiFallback = false)
    {
        long stage = Stopwatch.GetTimestamp();
        if (!synthetic)
        {
            if (duplication is null || Stopwatch.GetElapsedTime(lastLayoutCheck, stage) >= TimeSpan.FromMilliseconds(1000))
            {
                Desktop.CheckInteractive();
                if (!layout.Monitors.SequenceEqual(DisplayLayout.Read())) throw new InvalidOperationException("Display layout changed.");
                lastLayoutCheck = stage;
            }
        }
        double validateMs = Stopwatch.GetElapsedTime(stage).TotalMilliseconds;
        stage = Stopwatch.GetTimestamp();
        if (duplication is null) TryOpenFast(clock());
        if (duplication is null || duplication.GpuDevice == 0 || duplication.GpuNv12Texture == 0) return false;
        if (dxgiHasFrame || clock() >= nextDxgiProbe)
        {
            bool captured = false;
            try { captured = duplication.CaptureToGpuNv12(dxgiHasFrame && haveGpuPrevious); }
            catch (ExternalException ex)
            {
                HandleFastCaptureFailure(ex);
                return false;
            }
            if (captured)
            {
                LastTiming = new("DXGI", validateMs, Stopwatch.GetElapsedTime(stage).TotalMilliseconds, 0, 0);
                dxgiHasFrame = true;
                lastDxgiFrameAt = clock();
                nextDxgiProbe = 0;
                haveGpuPrevious = true;
                haveGdiBgraPrevious = false;
                lastGrabUsedDxgi = true;
                gdiDirtyRectCount = 0;
                previousGrabChanged = true;
                return true;
            }
            if (dxgiHasFrame)
            {
                LastTiming = new("DXGI", validateMs, Stopwatch.GetElapsedTime(stage).TotalMilliseconds, 0, 0);
                lastGrabUsedDxgi = true;
                gdiDirtyRectCount = 0;
                previousGrabChanged = false;
                return haveGpuPrevious && heartbeat;
            }
            nextDxgiProbe = clock() + Stopwatch.Frequency;
        }
        if (!allowGdiFallback)
        {
            LastTiming = new("DXGI", validateMs, Stopwatch.GetElapsedTime(stage).TotalMilliseconds, 0, 0);
            lastGrabUsedDxgi = false;
            gdiDirtyRectCount = 0;
            previousGrabChanged = false;
            return false;
        }
        // DXGI is dormant (e.g. monitor off / DPMS standby). Capture live pixels via GDI and
        // DMA-upload BGRA directly to the D3D11 VideoProcessor -> GPU NV12 surface so zero-copy
        // hardware encoding (~1 ms) stays active without CPU->MFT NV12 upload stalls (~6-7 ms).
        CopyWithGdi(sequence);
        double copyMs = Stopwatch.GetElapsedTime(stage).TotalMilliseconds;
        stage = Stopwatch.GetTimestamp();
        bool changed;
        bool uploaded;
        try { changed = UploadSourceToGpu(duplication, out uploaded); }
        catch (ExternalException ex)
        {
            HandleFastCaptureFailure(ex);
            return false;
        }
        if (!uploaded) return false;
        LastTiming = new(synthetic ? "synthetic" : "GDI", validateMs, copyMs, 0, Stopwatch.GetElapsedTime(stage).TotalMilliseconds);
        haveGdiBgraPrevious = true;
        haveGpuPrevious = true;
        lastGrabUsedDxgi = false;
        previousGrabChanged = changed;
        return changed || heartbeat;
    }

    private Bitmap EnsureSource() => source ??= new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
    private Bitmap EnsureScaled() => scaled ??= new Bitmap(Format.Width, Format.Height, PixelFormat.Format32bppRgb);
    private byte[] EnsurePreviousRgb() => previousRgb ??= new byte[Format.Width * Format.Height * 4];
    private byte[] EnsurePixels()
    {
        if (pixels is not null) return pixels;
        var buf = new byte[Format.Width * Format.Height * 3 / 2];
        // Neutral NV12 chroma (UV=128) so an unpopulated buffer can never appear green.
        buf.AsSpan(Format.Width * Format.Height).Fill(128);
        pixels = buf;
        return buf;
    }

    private unsafe bool UploadSourceToGpu(IDesktopCaptureBackend backend, out bool uploaded)
    {
        uploaded = false;
        gdiDirtyRectCount = 0;
        var srcBmp = EnsureSource();
        int w = srcBmp.Width, h = srcBmp.Height, rowBytes = w * 4;
        byte[] prev = (w == Format.Width && h == Format.Height)
            ? EnsurePreviousRgb()
            : (previousSourceBgra ??= new byte[rowBytes * h]);
        var bits = srcBmp.LockBits(new Rectangle(Point.Empty, srcBmp.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            byte* basePtr = (byte*)bits.Scan0;
            int minY = -1, maxY = -1;
            if (!haveGdiBgraPrevious)
            {
                minY = 0;
                maxY = h - 1;
                for (int y = 0; y < h; y++)
                    new ReadOnlySpan<byte>(basePtr + (nint)y * bits.Stride, rowBytes).CopyTo(prev.AsSpan(y * rowBytes, rowBytes));
            }
            else
            {
                for (int y = 0; y < h; y++)
                {
                    if (!new ReadOnlySpan<byte>(basePtr + (nint)y * bits.Stride, rowBytes).SequenceEqual(prev.AsSpan(y * rowBytes, rowBytes)))
                    {
                        minY = y;
                        break;
                    }
                }
                if (minY >= 0)
                {
                    for (int y = h - 1; y >= minY; y--)
                    {
                        if (!new ReadOnlySpan<byte>(basePtr + (nint)y * bits.Stride, rowBytes).SequenceEqual(prev.AsSpan(y * rowBytes, rowBytes)))
                        {
                            maxY = y;
                            break;
                        }
                    }
                    for (int y = minY; y <= maxY; y++)
                        new ReadOnlySpan<byte>(basePtr + (nint)y * bits.Stride, rowBytes).CopyTo(prev.AsSpan(y * rowBytes, rowBytes));
                    // Emit a sparse macroblock-aligned dirty band when <= 65% of the screen changed.
                    int targetW = Format.Width, targetH = Format.Height;
                    int top = Math.Clamp(minY * targetH / h, 0, targetH) & ~15;
                    int bottom = Math.Min(targetH, ((((maxY + 1) * targetH + h - 1) / h) + 15) & ~15);
                    if (bottom > top && (bottom - top) * 100 <= targetH * 65)
                    {
                        gdiDirtyRect[0] = Rectangle.FromLTRB(0, top, targetW, bottom);
                        gdiDirtyRectCount = 1;
                    }
                }
            }
            bool changed = minY >= 0;
            if (changed || !haveGpuPrevious)
                uploaded = backend.UploadBgraToGpuNv12(bits.Scan0, bits.Stride);
            else
                uploaded = true; // GPU NV12 texture already holds this exact unchanged frame.
            return changed;
        }
        finally { srcBmp.UnlockBits(bits); }
    }

    internal VideoCapture(bool synthetic, int maxWidth, string? monitor = null, Size? encodedSize = null,
        int maxHeight = VideoFormat.StandardHeight, bool fastCapture = false, Rectangle? region = null,
        Func<IDesktopCaptureBackend?>? captureFactory = null, Func<long>? captureClock = null, Size minimumSize = default)
    {
        clock = captureClock ?? Stopwatch.GetTimestamp;
        this.synthetic = synthetic;
        if (!synthetic) Desktop.CheckInteractive();
        var monitors = synthetic ? DisplayLayout.TestPattern : DisplayLayout.Read();
        if (monitors.Length == 0) throw new InvalidOperationException("No interactive display.");
        layout = new DisplayLayout(monitors, monitor);
        bounds = region ?? layout.Bounds;
        bounds = HardwareVideoProfiles.PadCapture(bounds, region is null ? bounds : DisplayLayout.AllBounds(monitors), minimumSize);
        if (!DisplayLayout.CanCapture(bounds))
            throw new InvalidOperationException("Display dimensions are outside the capture limits.");
        double scale = Math.Min(1, Math.Min((double)maxWidth / bounds.Width, (double)maxHeight / bounds.Height));
        if (!minimumSize.IsEmpty)
            scale = Math.Max(scale, Math.Max((double)minimumSize.Width / bounds.Width, (double)minimumSize.Height / bounds.Height));
        int width = encodedSize?.Width ?? Math.Max(Math.Max(48, minimumSize.Width), (int)(bounds.Width * scale) / 16 * 16);
        int height = encodedSize?.Height ?? Math.Max(Math.Max(48, minimumSize.Height), (int)(bounds.Height * scale) / 16 * 16);
        if (!minimumSize.IsEmpty && (width > 1920 || height > 1088))
        {
            width = Math.Max(48, Math.Min(width, 1920) / 16 * 16);
            height = Math.Max(48, Math.Min(height, 1088) / 16 * 16);
        }
        Format = new VideoFormat(width, height, bounds.Width, bounds.Height, bounds.X, bounds.Y)
            { Monitor = layout.Selection, Monitors = monitors };
        if (encodedSize is not null && (width > bounds.Width || height > bounds.Height))
            throw new ArgumentException("The visual target is for a different display size.");
        // CPU staging bitmaps (source/scaled) and LOH byte buffers (pixels/previousRgb) are allocated
        // lazily on first CPU/GDI access so pure zero-copy DXGI hosts avoid ~25-50 MB of unused RAM/GDI handles.
        if (fastCapture && region is null && (!synthetic || captureFactory is not null))
        {
            var output = layout.Selection != DisplayLayout.All ? layout.Selection : monitors.Length == 1 ? monitors[0].Id : null;
            if (captureFactory is not null) openFast = captureFactory;
            else if (output is not null) openFast = () => DesktopDuplication.TryOpen(output, bounds, new Size(width, height), code => FastCaptureFailure = code);
            TryOpenFast(clock());
        }
        lastLayoutCheck = Stopwatch.GetTimestamp();
    }

    internal bool MoveRegion(Rectangle region)
    {
        if (openFast is not null || region.Size != bounds.Size) return false;
        bounds = region;
        Format = Format with { OriginX = region.X, OriginY = region.Y };
        haveCpuPrevious = false;
        haveGpuPrevious = false;
        haveGdiBgraPrevious = false;
        dxgiHasFrame = false;
        return true;
    }

    private double pendingValidateMs;
    private long pendingCopyStage;

    internal byte[]? Grab(long sequence, bool heartbeat = false, bool followChanges = false)
    {
        var result = GrabSubmit(sequence, heartbeat, followChanges, out bool pendingReadback);
        return pendingReadback ? FinishGpuReadback(heartbeat, followChanges) : result;
    }

    internal byte[]? GrabSubmit(long sequence, bool heartbeat, bool followChanges, out bool pendingGpuReadback)
    {
        pendingGpuReadback = false;
        long stage = Stopwatch.GetTimestamp();
        if (!synthetic)
        {
            // OpenInputDesktop + DisplayLayout.Read() can cost 5-60 ms under heavy DWM load.
            // Active DXGI Desktop Duplication already fails immediately with DXGI_ERROR_ACCESS_LOST
            // on any lock, UAC, desktop, or mode switch; re-validate every 1000 ms while DXGI is healthy
            // (and on every frame when on GDI fallback or before the first frame).
            if (duplication is null || !haveCpuPrevious || Stopwatch.GetElapsedTime(lastLayoutCheck, stage) >= TimeSpan.FromMilliseconds(1000))
            {
                Desktop.CheckInteractive();
                if (!layout.Monitors.SequenceEqual(DisplayLayout.Read())) throw new InvalidOperationException("Display layout changed.");
                lastLayoutCheck = stage;
            }
        }
        double validateMs = Stopwatch.GetElapsedTime(stage).TotalMilliseconds;
        stage = Stopwatch.GetTimestamp();
        bool copied = false;
        // Desktop switches and temporary DXGI failures must not permanently pin
        // this shared capture to expensive GDI readback. Recovery changes only
        // the pixel source, not the encoder, frame IDs, sockets or media clock.
        if (duplication is null) TryOpenFast(clock());
        if (duplication is not null && (dxgiHasFrame || clock() >= nextDxgiProbe))
        {
            if (duplication.SupportsDirectNv12)
            {
                bool submitted = false;
                try { submitted = duplication.SubmitNv12(dxgiHasFrame && haveCpuPrevious); }
                catch (ExternalException ex) { HandleFastCaptureFailure(ex); }
                if (duplication is not null)
                {
                    if (!submitted)
                    {
                        if (dxgiHasFrame && haveCpuPrevious)
                        {
                            LastTiming = new("DXGI", validateMs, Stopwatch.GetElapsedTime(stage).TotalMilliseconds, 0, 0);
                            return SelectPixels(changed: false, heartbeat, followChanges);
                        }
                        // DXGI opened on a dormant/monitor-off output and has not delivered a frame yet.
                        // Probe DXGI non-blockingly at 1 Hz and fall through to live GDI capture instead of freezing.
                        nextDxgiProbe = clock() + Stopwatch.Frequency;
                    }
                    else
                    {
                        dxgiHasFrame = true;
                        lastDxgiFrameAt = clock();
                        nextDxgiProbe = 0;
                        pendingValidateMs = validateMs;
                        pendingCopyStage = stage;
                        pendingGpuReadback = true;
                        return null;
                    }
                }
            }
            else
            {
                try { copied = duplication.CopyFrame(EnsureSource(), dxgiHasFrame && haveCpuPrevious); }
                catch (ExternalException ex)
                {
                    // The output can stop duplicating after a desktop or display transition.
                    HandleFastCaptureFailure(ex);
                }
                if (duplication is not null)
                {
                    if (copied)
                    {
                        dxgiHasFrame = true;
                        lastDxgiFrameAt = clock();
                        nextDxgiProbe = 0;
                    }
                    else if (dxgiHasFrame && haveCpuPrevious)
                    {
                        LastTiming = new("DXGI", validateMs, Stopwatch.GetElapsedTime(stage).TotalMilliseconds, 0, 0);
                        return SelectPixels(changed: false, heartbeat, followChanges);
                    }
                    else
                    {
                        nextDxgiProbe = clock() + Stopwatch.Frequency;
                    }
                }
            }
        }
        if (!copied) CopyWithGdi(sequence);
        double copyMs = Stopwatch.GetElapsedTime(stage).TotalMilliseconds;
        stage = Stopwatch.GetTimestamp();

        var srcBmp = EnsureSource();
        var image = srcBmp;
        if (srcBmp.Width != Format.Width || srcBmp.Height != Format.Height)
        {
            var dstBmp = EnsureScaled();
            using (var graphics = Graphics.FromImage(dstBmp))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                graphics.DrawImage(srcBmp, new Rectangle(Point.Empty, dstBmp.Size), new Rectangle(Point.Empty, srcBmp.Size), GraphicsUnit.Pixel);
            }
            image = dstBmp;
        }
        double scaleMs = Stopwatch.GetElapsedTime(stage).TotalMilliseconds;
        stage = Stopwatch.GetTimestamp();
        bool changed = VideoPixels.UpdateNv12(image, EnsurePixels(), EnsurePreviousRgb(), haveCpuPrevious);
        LastTiming = new(copied ? "DXGI" : synthetic ? "synthetic" : "GDI",
            validateMs, copyMs, scaleMs, Stopwatch.GetElapsedTime(stage).TotalMilliseconds);
        haveCpuPrevious = true;
        return SelectPixels(changed, heartbeat, followChanges);
    }

    internal byte[]? FinishGpuReadback(bool heartbeat, bool followChanges)
    {
        if (duplication is null) return null;
        bool gpuChanged = false;
        try
        {
            duplication.ReadbackNv12(EnsurePixels(), haveCpuPrevious, out gpuChanged);
        }
        catch (ExternalException ex)
        {
            HandleFastCaptureFailure(ex);
            return null;
        }
        double gpuMs = Stopwatch.GetElapsedTime(pendingCopyStage).TotalMilliseconds;
        LastTiming = new("DXGI", pendingValidateMs, gpuMs, 0, 0);
        haveCpuPrevious = true;
        return SelectPixels(gpuChanged, heartbeat, followChanges);
    }

    private void HandleFastCaptureFailure(ExternalException ex)
    {
        FastCaptureFailure = ex.HResult;
        duplication?.Dispose();
        duplication = null;
        haveGpuPrevious = false;
        haveGdiBgraPrevious = false;
        dxgiHasFrame = false;
        ScheduleFastRetry(clock());
    }

    // Use the same full-resolution source capture as the screenshot buttons for
    // the first keyframe of a new focused target. No JPEG roundtrip is involved.
    internal byte[] GrabScreenshot(long sequence)
    {
        if (synthetic) return Grab(sequence, heartbeat: true)!;
        var (captured, actual) = ClipboardCapture.GrabImage(new Request(ClipboardWire.View,
            X: bounds.X, Y: bounds.Y, Width: bounds.Width, CaptureHeight: bounds.Height));
        using var screenshot = captured;
        if (actual != bounds) throw new InvalidOperationException("Display layout changed during focused screenshot capture.");
        var dstBmp = EnsureScaled();
        using (var graphics = Graphics.FromImage(dstBmp))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            if (screenshot.Size == dstBmp.Size) graphics.DrawImageUnscaled(screenshot, Point.Empty);
            else graphics.DrawImage(screenshot, new Rectangle(Point.Empty, dstBmp.Size),
                new Rectangle(Point.Empty, screenshot.Size), GraphicsUnit.Pixel);
        }
        var nv12 = EnsurePixels();
        VideoPixels.UpdateNv12(dstBmp, nv12, EnsurePreviousRgb(), havePrevious: false);
        haveCpuPrevious = true;
        previousGrabChanged = true;
        return nv12;
    }

    private void CopyWithGdi(long sequence)
    {
        using (var graphics = Graphics.FromImage(EnsureSource()))
        {
            if (layout.Selection != DisplayLayout.All && bounds == layout.Bounds) Desktop.PaintCapture(graphics, bounds, synthetic, sequence);
            else
            {
                graphics.Clear(Color.Black);
                foreach (var monitor in layout.Monitors)
                {
                    var area = Rectangle.Intersect(monitor.Bounds, bounds);
                    if (area.Width <= 0 || area.Height <= 0) continue;
                    var offset = new Point(area.X - bounds.X, area.Y - bounds.Y);
                    if (!synthetic) graphics.CopyFromScreen(area.Location, offset, area.Size, CopyPixelOperation.SourceCopy);
                    else
                    {
                        var state = graphics.Save();
                        graphics.TranslateTransform(offset.X, offset.Y);
                        graphics.SetClip(new Rectangle(Point.Empty, area.Size));
                        Desktop.PaintCapture(graphics, area, true, sequence);
                        graphics.Restore(state);
                    }
                }
            }
        }
    }

    private byte[]? SelectPixels(bool changed, bool heartbeat, bool followChanges)
    {
        // A decoder may need the next access unit to display the last changed picture.
        bool followUp = followChanges && previousGrabChanged;
        previousGrabChanged = changed;
        return changed || heartbeat || followUp ? EnsurePixels() : null;
    }

    private void TryOpenFast(long now)
    {
        if (openFast is null || now < nextFastProbe) return;
        FastOpenAttempts++;
        try { duplication = openFast(); }
        catch (ExternalException ex) { FastCaptureFailure = ex.HResult; }
        if (duplication is null) ScheduleFastRetry(now);
        else { haveGpuPrevious = false; haveGdiBgraPrevious = false; dxgiHasFrame = false; nextDxgiProbe = 0; retrySeconds = 1; nextFastProbe = 0; }
    }

    private void ScheduleFastRetry(long now)
    {
        nextFastProbe = now + retrySeconds * Stopwatch.Frequency;
        retrySeconds = Math.Min(30, retrySeconds * 2);
    }

    public void Dispose() { duplication?.Dispose(); scaled?.Dispose(); source?.Dispose(); }
}

public sealed record CaptureStages(string Backend, double ValidateMs, double CopyMs, double ScaleMs, double ConvertMs)
{
    internal double TotalMs => ValidateMs + CopyMs + ScaleMs + ConvertMs;
    internal bool Valid() => (Backend is "DXGI" or "GDI" or "synthetic" or "uninitialized") &&
        ValidateMs is >= 0 and <= 10_000 && CopyMs is >= 0 and <= 10_000 &&
        ScaleMs is >= 0 and <= 10_000 && ConvertMs is >= 0 and <= 10_000;
}

internal static class VideoPixels
{
    private static readonly int EncodeParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
    private static readonly ParallelOptions EncodeParallelOptions = new() { MaxDegreeOfParallelism = EncodeParallelism };

    private sealed record ScaleLut(int SrcW, int SrcH, int DstW, int DstH,
        int[] MapX0, int[] MapX1, int[] WeightX, int[] MapY0, int[] MapY1, int[] WeightY);
    private static volatile ScaleLut? cachedScaleLut;

    private static ScaleLut GetScaleLut(int srcW, int srcH, int dstW, int dstH)
    {
        var cached = cachedScaleLut;
        if (cached is not null && cached.SrcW == srcW && cached.SrcH == srcH && cached.DstW == dstW && cached.DstH == dstH)
            return cached;
        int[] mapX0 = new int[dstW], mapX1 = new int[dstW], weightX = new int[dstW];
        int[] mapY0 = new int[dstH], mapY1 = new int[dstH], weightY = new int[dstH];
        long stepX = ((long)srcW << 16) / dstW;
        long stepY = ((long)srcH << 16) / dstH;
        for (int x = 0; x < dstW; x++)
        {
            long fx = x * stepX + (stepX >> 1) - 32768;
            if (fx < 0) fx = 0;
            int sx0 = (int)(fx >> 16);
            int sx1 = sx0 + 1;
            if (sx0 >= srcW - 1) { sx0 = srcW - 1; sx1 = srcW - 1; weightX[x] = 0; }
            else { weightX[x] = (int)((fx >> 8) & 0xFF); }
            mapX0[x] = sx0 * 4;
            mapX1[x] = sx1 * 4;
        }
        for (int y = 0; y < dstH; y++)
        {
            long fy = y * stepY + (stepY >> 1) - 32768;
            if (fy < 0) fy = 0;
            int sy0 = (int)(fy >> 16);
            int sy1 = sy0 + 1;
            if (sy0 >= srcH - 1) { sy0 = srcH - 1; sy1 = srcH - 1; weightY[y] = 0; }
            else { weightY[y] = (int)((fy >> 8) & 0xFF); }
            mapY0[y] = sy0;
            mapY1[y] = sy1;
        }
        var created = new ScaleLut(srcW, srcH, dstW, dstH, mapX0, mapX1, weightX, mapY0, mapY1, weightY);
        cachedScaleLut = created;
        return created;
    }

    // NV12 uses limited-range BT.709 here to match HD VUI / Android / TV hardware pipelines. Average chroma over each 2x2 block.
    internal static unsafe bool UpdateNv12(Bitmap bitmap, byte[] pixels, byte[] previousRgb, bool havePrevious)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(previousRgb);
        int width = bitmap.Width, height = bitmap.Height;
        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(bitmap), "NV12 frame dimensions must be positive and even.");
        long requiredNv12 = (long)width * height * 3 / 2;
        if (pixels.Length < requiredNv12)
            throw new ArgumentException("NV12 destination buffer is too small.", nameof(pixels));
        if (previousRgb.Length < (long)width * height * 4)
            throw new ArgumentException("Previous RGB buffer is too small.", nameof(previousRgb));
        var bits = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int rowBytes = width * 4;
            int stride = bits.Stride;
            if (Math.Abs(stride) < rowBytes) throw new InvalidOperationException("Bitmap stride is smaller than row width.");
            nint scan0 = bits.Scan0;
            int rowPairs = height / 2;
            int changedFlag = 0;

            void ConvertPair(int pair)
            {
                int y = pair * 2;
                byte* top = (byte*)scan0 + (nint)y * stride;
                byte* bottom = top + stride;
                var topRow = new ReadOnlySpan<byte>(top, rowBytes);
                var bottomRow = new ReadOnlySpan<byte>(bottom, rowBytes);
                var previousTop = previousRgb.AsSpan(y * rowBytes, rowBytes);
                var previousBottom = previousRgb.AsSpan((y + 1) * rowBytes, rowBytes);
                if (havePrevious && topRow.SequenceEqual(previousTop) && bottomRow.SequenceEqual(previousBottom)) return;
                Volatile.Write(ref changedFlag, 1);
                topRow.CopyTo(previousTop);
                bottomRow.CopyTo(previousBottom);
                int luma = y * width, chroma = width * height + pair * width;
                for (int x = 0; x < width; x += 2)
                {
                    int offset = x * 4;
                    var a = top + offset; var b = a + 4;
                    var c = bottom + offset; var d = c + 4;
                    pixels[luma + x] = Luma(a);
                    pixels[luma + x + 1] = Luma(b);
                    pixels[luma + width + x] = Luma(c);
                    pixels[luma + width + x + 1] = Luma(d);
                    int blue = (a[0] + b[0] + c[0] + d[0] + 2) / 4;
                    int green = (a[1] + b[1] + c[1] + d[1] + 2) / 4;
                    int red = (a[2] + b[2] + c[2] + d[2] + 2) / 4;
                    pixels[chroma + x] = (byte)(((-26 * red - 86 * green + 112 * blue + 128) >> 8) + 128);
                    pixels[chroma + x + 1] = (byte)(((112 * red - 102 * green - 10 * blue + 128) >> 8) + 128);
                }
            }

            if (height >= 240 && Environment.ProcessorCount >= 2)
                Parallel.For(0, rowPairs, ConvertPair);
            else
                for (int pair = 0; pair < rowPairs; pair++) ConvertPair(pair);

            return Volatile.Read(ref changedFlag) != 0;
        }
        finally { bitmap.UnlockBits(bits); }
    }

    private static unsafe byte Luma(byte* bgr) =>
        (byte)(((47 * bgr[2] + 157 * bgr[1] + 16 * bgr[0] + 128) >> 8) + 16);

    // Fused parallel BT.709 limited-range BGRA -> NV12 directly from a D3D11 mapped staging texture.
    // Supports both 1:1 native capture (zero scaling) and crisp 2x2 bilinear downscaling with inline
    // pixel-change detection, avoiding GDI Bitmap copies, Graphics.DrawImage, and Intel VEBOX contention.
    internal static unsafe bool ConvertBgraToNv12(nint srcPtr, int srcPitch, Size srcSize, Size dstSize,
        byte[] nv12, bool havePrevious)
    {
        ArgumentNullException.ThrowIfNull(nv12);
        if (srcPtr == 0) throw new ArgumentNullException(nameof(srcPtr));
        int dstW = dstSize.Width, dstH = dstSize.Height;
        int srcW = srcSize.Width, srcH = srcSize.Height;
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0 || (dstW & 1) != 0 || (dstH & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(dstSize), "NV12 dimensions must be positive and even.");
        if (Math.Abs(srcPitch) < srcW * 4)
            throw new ArgumentOutOfRangeException(nameof(srcPitch), "Source pitch is smaller than row width.");
        if (nv12.Length < (long)dstW * dstH * 3 / 2)
            throw new ArgumentException("NV12 destination buffer is too small.", nameof(nv12));
        int rowPairs = dstH / 2;
        int yPlane = dstW * dstH;
        int changedFlag = 0;

        if (srcW == dstW && srcH == dstH)
        {
            void ConvertNativePair(int pair)
            {
                int y = pair * 2;
                byte* top = (byte*)srcPtr + (nint)y * srcPitch;
                byte* bot = top + srcPitch;
                int yOff0 = y * dstW;
                int yOff1 = yOff0 + dstW;
                int uvOff = yPlane + pair * dstW;
                bool rowChanged = !havePrevious;
                fixed (byte* dst = nv12)
                {
                    byte* dY0 = dst + yOff0;
                    byte* dY1 = dst + yOff1;
                    byte* dUv = dst + uvOff;
                    for (int x = 0; x < dstW; x += 2)
                    {
                        int o = x * 4;
                        byte* a = top + o, b = a + 4;
                        byte* c = bot + o, d = c + 4;
                        byte y00 = (byte)(((47 * a[2] + 157 * a[1] + 16 * a[0] + 128) >> 8) + 16);
                        byte y01 = (byte)(((47 * b[2] + 157 * b[1] + 16 * b[0] + 128) >> 8) + 16);
                        byte y10 = (byte)(((47 * c[2] + 157 * c[1] + 16 * c[0] + 128) >> 8) + 16);
                        byte y11 = (byte)(((47 * d[2] + 157 * d[1] + 16 * d[0] + 128) >> 8) + 16);
                        int blue = (a[0] + b[0] + c[0] + d[0] + 2) >> 2;
                        int green = (a[1] + b[1] + c[1] + d[1] + 2) >> 2;
                        int red = (a[2] + b[2] + c[2] + d[2] + 2) >> 2;
                        byte u = (byte)(((-26 * red - 86 * green + 112 * blue + 128) >> 8) + 128);
                        byte v = (byte)(((112 * red - 102 * green - 10 * blue + 128) >> 8) + 128);
                        if (!rowChanged && (dY0[x] != y00 || dY0[x + 1] != y01 || dY1[x] != y10 || dY1[x + 1] != y11 || dUv[x] != u || dUv[x + 1] != v))
                            rowChanged = true;
                        dY0[x] = y00; dY0[x + 1] = y01;
                        dY1[x] = y10; dY1[x + 1] = y11;
                        dUv[x] = u; dUv[x + 1] = v;
                    }
                }
                if (rowChanged) Volatile.Write(ref changedFlag, 1);
            }

            if (dstH >= 240 && EncodeParallelism >= 2)
                Parallel.For(0, rowPairs, EncodeParallelOptions, ConvertNativePair);
            else
                for (int pair = 0; pair < rowPairs; pair++) ConvertNativePair(pair);
            return Volatile.Read(ref changedFlag) != 0;
        }

        // Reuse cached fixed-point source coordinates and 8-bit weights for crisp 2x2 bilinear scaling fused into BT.709 NV12.
        var lut = GetScaleLut(srcW, srcH, dstW, dstH);
        int[] mapX0 = lut.MapX0, mapX1 = lut.MapX1, weightX = lut.WeightX;
        int[] mapY0 = lut.MapY0, mapY1 = lut.MapY1, weightY = lut.WeightY;

        static void SampleBilinear(byte* row0, byte* row1, int ox0, int ox1, int wx, int wy, out int b, out int g, out int r)
        {
            int iwx = 256 - wx, iwy = 256 - wy;
            int w00 = iwx * iwy, w10 = wx * iwy, w01 = iwx * wy, w11 = wx * wy;
            byte* p00 = row0 + ox0, p10 = row0 + ox1, p01 = row1 + ox0, p11 = row1 + ox1;
            b = (p00[0] * w00 + p10[0] * w10 + p01[0] * w01 + p11[0] * w11 + 32768) >> 16;
            g = (p00[1] * w00 + p10[1] * w10 + p01[1] * w01 + p11[1] * w11 + 32768) >> 16;
            r = (p00[2] * w00 + p10[2] * w10 + p01[2] * w01 + p11[2] * w11 + 32768) >> 16;
        }

        void ConvertScaledPair(int pair)
        {
            int y = pair * 2;
            byte* top0 = (byte*)srcPtr + (nint)mapY0[y] * srcPitch;
            byte* top1 = (byte*)srcPtr + (nint)mapY1[y] * srcPitch;
            int wyTop = weightY[y];
            byte* bot0 = (byte*)srcPtr + (nint)mapY0[y + 1] * srcPitch;
            byte* bot1 = (byte*)srcPtr + (nint)mapY1[y + 1] * srcPitch;
            int wyBot = weightY[y + 1];
            int yOff0 = y * dstW;
            int yOff1 = yOff0 + dstW;
            int uvOff = yPlane + pair * dstW;
            bool rowChanged = !havePrevious;
            fixed (byte* dst = nv12)
            {
                byte* dY0 = dst + yOff0;
                byte* dY1 = dst + yOff1;
                byte* dUv = dst + uvOff;
                for (int x = 0; x < dstW; x += 2)
                {
                    SampleBilinear(top0, top1, mapX0[x], mapX1[x], weightX[x], wyTop, out int b00, out int g00, out int r00);
                    SampleBilinear(top0, top1, mapX0[x + 1], mapX1[x + 1], weightX[x + 1], wyTop, out int b01, out int g01, out int r01);
                    SampleBilinear(bot0, bot1, mapX0[x], mapX1[x], weightX[x], wyBot, out int b10, out int g10, out int r10);
                    SampleBilinear(bot0, bot1, mapX0[x + 1], mapX1[x + 1], weightX[x + 1], wyBot, out int b11, out int g11, out int r11);
                    byte y00 = (byte)(((47 * r00 + 157 * g00 + 16 * b00 + 128) >> 8) + 16);
                    byte y01 = (byte)(((47 * r01 + 157 * g01 + 16 * b01 + 128) >> 8) + 16);
                    byte y10 = (byte)(((47 * r10 + 157 * g10 + 16 * b10 + 128) >> 8) + 16);
                    byte y11 = (byte)(((47 * r11 + 157 * g11 + 16 * b11 + 128) >> 8) + 16);
                    int blue = (b00 + b01 + b10 + b11 + 2) >> 2;
                    int green = (g00 + g01 + g10 + g11 + 2) >> 2;
                    int red = (r00 + r01 + r10 + r11 + 2) >> 2;
                    byte u = (byte)(((-26 * red - 86 * green + 112 * blue + 128) >> 8) + 128);
                    byte v = (byte)(((112 * red - 102 * green - 10 * blue + 128) >> 8) + 128);
                    if (!rowChanged && (dY0[x] != y00 || dY0[x + 1] != y01 || dY1[x] != y10 || dY1[x + 1] != y11 || dUv[x] != u || dUv[x + 1] != v))
                        rowChanged = true;
                    dY0[x] = y00; dY0[x + 1] = y01;
                    dY1[x] = y10; dY1[x + 1] = y11;
                    dUv[x] = u; dUv[x + 1] = v;
                }
            }
            if (rowChanged) Volatile.Write(ref changedFlag, 1);
        }

        if (dstH >= 240 && EncodeParallelism >= 2)
            Parallel.For(0, rowPairs, EncodeParallelOptions, ConvertScaledPair);
        else
            for (int pair = 0; pair < rowPairs; pair++) ConvertScaledPair(pair);
        return Volatile.Read(ref changedFlag) != 0;
    }

    internal static unsafe void RenderNv12(byte[] pixels, Bitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(bitmap);
        int width = bitmap.Width, height = bitmap.Height;
        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(bitmap), "NV12 frame dimensions must be positive and even.");
        long required = (long)width * height * 3 / 2;
        if (pixels.Length < required)
            throw new ArgumentException("NV12 source buffer is too small.", nameof(pixels));
        var bits = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            // Keep NV12 -> BGRA strictly synchronous on the caller's thread so STA
            // WinForms callers never pump WM_PAINT into ViewerPicture.OnPaint while
            // LockBits is held. SIMD vectorization (AVX2 / SSE4.1) renders 1080p in ~1 ms
            // on a single core with bit-exact BT.709 output and zero re-entrancy.
            byte* dstBase = (byte*)bits.Scan0;
            int stride = bits.Stride;
            if (Math.Abs(stride) < width * 4) throw new InvalidOperationException("Bitmap stride is smaller than row width.");
            int chromaBase = width * height;
            fixed (byte* srcBase = pixels)
            {
                if (Avx2.IsSupported)
                    RenderNv12Avx2(srcBase, dstBase, width, height, stride, chromaBase);
                else if (Sse41.IsSupported && Ssse3.IsSupported)
                    RenderNv12Sse41(srcBase, dstBase, width, height, stride, chromaBase);
                else
                    RenderNv12Scalar(srcBase, dstBase, width, height, stride, chromaBase);
            }
        }
        finally { bitmap.UnlockBits(bits); }
    }

    private static unsafe void RenderNv12Avx2(byte* src, byte* dst, int width, int height, int stride, int chromaBase)
    {
        var v16 = Vector256.Create(16);
        var v128 = Vector256.Create(128);
        var v255 = Vector256.Create(255);
        var v298 = Vector256.Create(298);
        var v541 = Vector256.Create(541);
        var v55 = Vector256.Create(55);
        var v136 = Vector256.Create(136);
        var v459 = Vector256.Create(459);
        var uMask = Vector128.Create((byte)0, 0, 2, 2, 4, 4, 6, 6, 0, 0, 0, 0, 0, 0, 0, 0);
        var vMask = Vector128.Create((byte)1, 1, 3, 3, 5, 5, 7, 7, 0, 0, 0, 0, 0, 0, 0, 0);
        var bgraMask = Vector256.Create(
            (byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15,
            (byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
        int simdWidth = width & ~7;

        for (int y = 0; y < height; y++)
        {
            byte* row = dst + (nint)y * stride;
            byte* lumaRow = src + (nint)y * width;
            byte* chromaRow = src + chromaBase + (nint)(y >> 1) * width;
            int x = 0;
            for (; x < simdWidth; x += 8)
            {
                var yBytes = Sse2.LoadScalarVector128((ulong*)(lumaRow + x)).AsByte();
                var uvBytes = Sse2.LoadScalarVector128((ulong*)(chromaRow + x)).AsByte();
                var yVec = Avx2.Add(Avx2.MultiplyLow(Avx2.Subtract(Avx2.ConvertToVector256Int32(yBytes), v16), v298), v128);
                var uVec = Avx2.Subtract(Avx2.ConvertToVector256Int32(Ssse3.Shuffle(uvBytes, uMask)), v128);
                var vVec = Avx2.Subtract(Avx2.ConvertToVector256Int32(Ssse3.Shuffle(uvBytes, vMask)), v128);

                var b32 = Avx2.ShiftRightArithmetic(Avx2.Add(yVec, Avx2.MultiplyLow(v541, uVec)), 8);
                var g32 = Avx2.ShiftRightArithmetic(Avx2.Subtract(Avx2.Subtract(yVec, Avx2.MultiplyLow(v55, uVec)), Avx2.MultiplyLow(v136, vVec)), 8);
                var r32 = Avx2.ShiftRightArithmetic(Avx2.Add(yVec, Avx2.MultiplyLow(v459, vVec)), 8);

                var bg16 = Avx2.PackSignedSaturate(b32, g32);
                var ra16 = Avx2.PackSignedSaturate(r32, v255);
                var bgra = Avx2.Shuffle(Avx2.PackUnsignedSaturate(bg16, ra16), bgraMask);
                Avx.Store(row + (x << 2), bgra);
            }
            RenderNv12RowTail(lumaRow, chromaRow, row, x, width);
        }
    }

    private static unsafe void RenderNv12Sse41(byte* src, byte* dst, int width, int height, int stride, int chromaBase)
    {
        var v16 = Vector128.Create(16);
        var v128 = Vector128.Create(128);
        var v255 = Vector128.Create(255);
        var v298 = Vector128.Create(298);
        var v541 = Vector128.Create(541);
        var v55 = Vector128.Create(55);
        var v136 = Vector128.Create(136);
        var v459 = Vector128.Create(459);
        var uMask = Vector128.Create((byte)0, 0, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var vMask = Vector128.Create((byte)1, 1, 3, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var bgraMask = Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
        int simdWidth = width & ~3;

        for (int y = 0; y < height; y++)
        {
            byte* row = dst + (nint)y * stride;
            byte* lumaRow = src + (nint)y * width;
            byte* chromaRow = src + chromaBase + (nint)(y >> 1) * width;
            int x = 0;
            for (; x < simdWidth; x += 4)
            {
                var yBytes = Sse2.LoadScalarVector128((uint*)(lumaRow + x)).AsByte();
                var uvBytes = Sse2.LoadScalarVector128((uint*)(chromaRow + x)).AsByte();
                var yVec = Sse2.Add(Sse41.MultiplyLow(Sse2.Subtract(Sse41.ConvertToVector128Int32(yBytes), v16), v298), v128);
                var uVec = Sse2.Subtract(Sse41.ConvertToVector128Int32(Ssse3.Shuffle(uvBytes, uMask)), v128);
                var vVec = Sse2.Subtract(Sse41.ConvertToVector128Int32(Ssse3.Shuffle(uvBytes, vMask)), v128);

                var b32 = Sse2.ShiftRightArithmetic(Sse2.Add(yVec, Sse41.MultiplyLow(v541, uVec)), 8);
                var g32 = Sse2.ShiftRightArithmetic(Sse2.Subtract(Sse2.Subtract(yVec, Sse41.MultiplyLow(v55, uVec)), Sse41.MultiplyLow(v136, vVec)), 8);
                var r32 = Sse2.ShiftRightArithmetic(Sse2.Add(yVec, Sse41.MultiplyLow(v459, vVec)), 8);

                var bg16 = Sse2.PackSignedSaturate(b32, g32);
                var ra16 = Sse2.PackSignedSaturate(r32, v255);
                var bgra = Ssse3.Shuffle(Sse2.PackUnsignedSaturate(bg16, ra16), bgraMask);
                Sse2.Store(row + (x << 2), bgra);
            }
            RenderNv12RowTail(lumaRow, chromaRow, row, x, width);
        }
    }

    private static unsafe void RenderNv12Scalar(byte* src, byte* dst, int width, int height, int stride, int chromaBase)
    {
        for (int y = 0; y < height; y++)
            RenderNv12RowTail(src + (nint)y * width, src + chromaBase + (nint)(y >> 1) * width, dst + (nint)y * stride, 0, width);
    }

    private static unsafe void RenderNv12RowTail(byte* lumaRow, byte* chromaRow, byte* row, int xStart, int width)
    {
        for (int x = xStart; x < width; x += 2)
        {
            int u = chromaRow[x] - 128, v = chromaRow[x + 1] - 128;
            int bAdd = 541 * u, gAdd = -55 * u - 136 * v, rAdd = 459 * v;
            int y0 = 298 * (lumaRow[x] - 16) + 128;
            int y1 = 298 * (lumaRow[x + 1] - 16) + 128;
            byte* p = row + (x << 2);
            p[0] = ClampByte((y0 + bAdd) >> 8);
            p[1] = ClampByte((y0 + gAdd) >> 8);
            p[2] = ClampByte((y0 + rAdd) >> 8);
            p[3] = 255;
            p[4] = ClampByte((y1 + bAdd) >> 8);
            p[5] = ClampByte((y1 + gAdd) >> 8);
            p[6] = ClampByte((y1 + rAdd) >> 8);
            p[7] = 255;
        }
    }

    private static byte ClampByte(int value) => value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;
}
