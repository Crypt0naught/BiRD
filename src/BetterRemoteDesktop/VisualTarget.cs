namespace BetterRemoteDesktop;

public sealed record TargetAppearance(int Width, int Height, int SourceWidth, int SourceHeight,
    int OriginX, int OriginY, byte[] Luma, bool CanFollow)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Monitor { get; init; }
}

internal static class VisualTarget
{
    internal const string Operation = "visual-click-v1";
    private const int Radius = 4;
    private const int Side = Radius * 2 + 1;
    internal const int SampleCount = Side * Side;
    private const int MaxError = SampleCount * 10;

    internal static TargetAppearance? Describe(byte[] pixels, VideoFormat format, Point source)
    {
        int step = SampleStep(format.Width);
        int margin = Radius * step;
        var center = ToFrame(source, format);
        if (center.X < margin || center.Y < margin || center.X >= format.Width - margin || center.Y >= format.Height - margin)
            return null;
        var patch = new byte[SampleCount];
        int sample = 0;
        for (int y = -margin; y <= margin; y += step)
        for (int x = -margin; x <= margin; x += step)
            patch[sample++] = pixels[(center.Y + y) * format.Width + center.X + x];

        int contrast = patch.Max() - patch.Min();
        if (contrast < 32) return null;
        bool canFollow = contrast >= 48 &&
            FindUnique(pixels, format, patch) is { } match &&
            Math.Abs(match.X - center.X) <= margin && Math.Abs(match.Y - center.Y) <= margin;
        return new TargetAppearance(format.Width, format.Height, format.SourceWidth, format.SourceHeight,
            format.OriginX, format.OriginY, patch, canFollow) { Monitor = format.Monitor };
    }

    internal static Point? Resolve(byte[] pixels, VideoFormat format, Point source, TargetAppearance target)
    {
        if (target.Luma is not { Length: SampleCount } || target.Luma.Max() - target.Luma.Min() < 32 ||
            target.Width != format.Width || target.Height != format.Height ||
            new Rectangle(target.OriginX, target.OriginY, target.SourceWidth, target.SourceHeight) != format.SourceBounds)
            return null;
        var bounds = new Rectangle(format.OriginX, format.OriginY, format.SourceWidth, format.SourceHeight);
        if (!bounds.Contains(source)) return null;
        var center = ToFrame(source, format);
        int step = SampleStep(format.Width), margin = Radius * step;
        if (center.X < margin || center.Y < margin || center.X >= format.Width - margin || center.Y >= format.Height - margin)
            return null;
        if (Error(pixels, format.Width, center, target.Luma, step) <= MaxError) return source;
        if (!target.CanFollow || target.Luma.Max() - target.Luma.Min() < 48 ||
            FindUnique(pixels, format, target.Luma) is not { } match ||
            Math.Abs(match.X - center.X) > format.Width * 3 / 5 ||
            Math.Abs(match.Y - center.Y) > format.Height / 4)
            return null;
        var mapped = new Point(source.X + (int)Math.Round((match.X - center.X) * (double)format.SourceWidth / format.Width),
            source.Y + (int)Math.Round((match.Y - center.Y) * (double)format.SourceHeight / format.Height));
        return bounds.Contains(mapped) ? mapped : null;
    }

    private static Point? FindUnique(byte[] pixels, VideoFormat format, byte[] patch)
    {
        int step = SampleStep(format.Width);
        int margin = Radius * step;
        Point? best = null;
        int bestError = MaxError + 1;
        // Several adjacent matches on the same object count as one match.
        for (int y = margin; y < format.Height - margin; y++)
        for (int x = margin; x < format.Width - margin; x++)
        {
            if (Math.Abs(pixels[y * format.Width + x] - patch[SampleCount / 2]) > 24) continue;
            var point = new Point(x, y);
            int error = Error(pixels, format.Width, point, patch, step);
            if (error > MaxError) continue;
            if (best is { } other && (Math.Abs(x - other.X) > margin || Math.Abs(y - other.Y) > margin))
                return null;
            if (error < bestError) { best = point; bestError = error; }
        }
        return best;
    }

    private static int Error(byte[] pixels, int width, Point center, byte[] patch, int step)
    {
        int margin = Radius * step, index = 0, total = 0;
        for (int y = -margin; y <= margin; y += step)
        {
            int row = (center.Y + y) * width + center.X;
            for (int x = -margin; x <= margin; x += step)
                total += Math.Abs(pixels[row + x] - patch[index++]);
            if (total > MaxError) break;
        }
        return total;
    }

    private static int SampleStep(int width) => Math.Max(1, width / 320);
    private static Point ToFrame(Point source, VideoFormat format) => new(
        (int)((long)(source.X - format.OriginX) * format.Width / format.SourceWidth),
        (int)((long)(source.Y - format.OriginY) * format.Height / format.SourceHeight));
}
