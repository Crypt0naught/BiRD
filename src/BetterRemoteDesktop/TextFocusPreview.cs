using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace BetterRemoteDesktop;

internal sealed class TextFocusPreview
{
    internal sealed record Result(Frame? Frame, TextFocusState? TextFocus, string? Fallback)
    {
        internal object Metadata(DesktopImageGeometry image, long sequence, Guid? imageId = null, DateTimeOffset? receivedAt = null) => new
        {
            sequence, keyframe = true, imageId, receivedAt, image.Width, image.Height, image.SourceWidth, image.SourceHeight,
            image.OriginX, image.OriginY, image.PictureZoomRevision,
            focusedText = Frame is not null, textFocus = TextFocus, focusFallback = Fallback
        };
    }

    private TypingPreviewGeometry geometry = new();
    private string? session;
    private long generation;
    private Rectangle desktop;

    internal async Task<Result> Capture(int width, Func<CancellationToken, Task<TextFocusState?>> inspect,
        Func<CancellationToken, Task<Frame?>> capture, CancellationToken ct)
    {
        var before = await inspect(ct);
        if (before is not { VerifiedEditableCaret: true, ValidForMs: > 0 })
            return new(null, before, "editable-caret-unavailable");
        long started = Stopwatch.GetTimestamp();
        var frame = await capture(ct);
        var capturedAfter = Stopwatch.GetElapsedTime(started);
        var after = await inspect(ct);
        return Crop(frame, before, after, capturedAfter, width);
    }

    internal Result Crop(Frame? frame, TextFocusState before, TextFocusState? after, TimeSpan elapsed, int width)
    {
        if (frame is null) return new(null, after, "capture-unavailable");
        if (!before.VerifiedEditableCaret || after is not { VerifiedEditableCaret: true,
            Caret: { Width: >= 1 and <= 256, Height: >= 2 and <= 256 } caret, ValidForMs: > 0 } ||
            before.Version != 1 || after.Version != 1 || after.Sequence < before.Sequence ||
            before.Session != after.Session || before.DesktopGeneration != after.DesktopGeneration ||
            before.Caret != after.Caret || elapsed.TotalMilliseconds >= before.ValidForMs)
            return new(null, after, "caret-changed-or-expired");
        if (frame.Width <= 0 || frame.Height <= 0 || frame.SourceWidth < 48 || frame.SourceHeight < 48 ||
            (long)frame.OriginX + frame.SourceWidth > int.MaxValue || (long)frame.OriginY + frame.SourceHeight > int.MaxValue)
            return new(null, after, "capture-geometry-unavailable");
        var area = new Rectangle(frame.OriginX, frame.OriginY, frame.SourceWidth, frame.SourceHeight);
        var bounds = new Rectangle(caret.X, caret.Y, caret.Width, caret.Height);
        if (area.Width < 48 || area.Height < 48 || !area.Contains(bounds))
            return new(null, after, "caret-outside-capture");
        if (session != after.Session || generation != after.DesktopGeneration || desktop != area)
        {
            geometry = new();
            session = after.Session;
            generation = after.DesktopGeneration;
            desktop = area;
        }
        var context = Rectangle.FromLTRB(Math.Max(area.Left, bounds.Left - bounds.Height * 12), area.Top, area.Right, area.Bottom);
        var row = geometry.Update(new(bounds, context, 0), area, 24);
        int height = Math.Min(Math.Min(area.Height, row.Width), Math.Max(96, bounds.Height * 6));
        var region = new Rectangle(row.X, Math.Clamp(bounds.Y - (height - bounds.Height) / 2,
            area.Top, area.Bottom - height), row.Width, height);
        var pixels = RectangleF.FromLTRB(
            (float)((long)(region.Left - area.Left) * frame.Width) / area.Width,
            (float)((long)(region.Top - area.Top) * frame.Height) / area.Height,
            (float)((long)(region.Right - area.Left) * frame.Width) / area.Width,
            (float)((long)(region.Bottom - area.Top) * frame.Height) / area.Height);
        using var input = new MemoryStream(Convert.FromBase64String(frame.Jpeg));
        using var original = Image.FromStream(input);
        if (original.Width != frame.Width || original.Height != frame.Height)
            return new(null, after, "capture-geometry-unavailable");
        using var preview = new Bitmap(width, Math.Max(1, (int)((long)height * width / region.Width)), PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(preview))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(original, new Rectangle(Point.Empty, preview.Size), pixels, GraphicsUnit.Pixel);
        }
        using var output = new MemoryStream();
        Desktop.WriteJpeg(preview, output, 75);
        return new(new(Convert.ToBase64String(output.ToArray()), preview.Width, preview.Height,
            region.Width, region.Height, region.X, region.Y, frame.CaptureMs, frame.Sequence), after, null);
    }
}
