using System.Text.Json;

namespace BetterRemoteDesktop;

internal readonly record struct DesktopImageGeometry(int Width, int Height, int SourceWidth, int SourceHeight, int OriginX, int OriginY,
    long PictureZoomRevision = 0)
{
    internal static DesktopImageGeometry From(Frame frame) =>
        new(frame.Width, frame.Height, frame.SourceWidth, frame.SourceHeight, frame.OriginX, frame.OriginY);

    internal static DesktopImageGeometry Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 65536) throw new DesktopImageException("Expected BiRD screenshot or live-view JSON metadata.");
        using var reader = new StreamReader(file);
        using var json = JsonDocument.Parse(reader.ReadToEnd());
        var metadata = json.RootElement;
        if (metadata.TryGetProperty("data", out var data)) metadata = data;
        if (metadata.TryGetProperty("frame", out var frame)) metadata = frame;
        return metadata.Deserialize<DesktopImageGeometry>(Wire.Json);
    }

    internal Point Map(int x, int y)
    {
        if (Width <= 0 || Height <= 0 || SourceWidth <= 0 || SourceHeight <= 0 ||
            (long)OriginX + SourceWidth > int.MaxValue || (long)OriginY + SourceHeight > int.MaxValue)
            throw new DesktopImageException("Invalid BiRD image dimensions. Capture a new image.");
        if (x < 0 || x >= Width || y < 0 || y >= Height)
            throw new DesktopImageException($"Image coordinates must be inside the {Width} × {Height} image.");
        return new(OriginX + (int)((long)x * SourceWidth / Width),
            OriginY + (int)((long)y * SourceHeight / Height));
    }
}

internal sealed class DesktopImageException(string message) : ArgumentException(message);
