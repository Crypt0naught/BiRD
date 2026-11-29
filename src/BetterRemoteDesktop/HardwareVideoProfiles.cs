namespace BetterRemoteDesktop;

internal static class HardwareVideoProfiles
{
    internal static Rectangle PadCapture(Rectangle bounds, Rectangle desktop, Size minimum)
    {
        if (minimum.IsEmpty || bounds.Width >= minimum.Width && bounds.Height >= minimum.Height) return bounds;
        int width = Math.Max(bounds.Width, minimum.Width), height = Math.Max(bounds.Height, minimum.Height);
        if (width > desktop.Width || height > desktop.Height || !desktop.Contains(bounds))
            throw new InvalidOperationException("The selected display is smaller than the hardware encoder's supported capture size.");
        return new(Math.Clamp(bounds.X, desktop.Left, desktop.Right - width),
            Math.Clamp(bounds.Y, desktop.Top, desktop.Bottom - height), width, height);
    }

    // Small 16-aligned profiles are checked in increasing pixel count. Decoder
    // compatibility already requires at least 96 pixels on each crop axis.
    internal static readonly Size[] MinimumCandidates = [new(96, 96), new(112, 96), new(128, 96),
        new(144, 96), new(160, 96), new(192, 112), new(256, 144), new(320, 176),
        new(640, 352), new(848, 480), new(1280, 720)];

    internal static Size MeasureMinimum()
    {
        foreach (var size in MinimumCandidates)
        {
            try
            {
                foreach (int fps in new[] { 15, 30 })
                {
                    using var encoder = new MediaFoundationVideoCodec(size.Width, size.Height, true,
                        VideoRate.MinimumSharedBitrate, frameRate: fps, hardware: true);
                    using var decoder = new MediaFoundationVideoCodec(size.Width, size.Height, false, frameRate: fps);
                    var pixels = new byte[size.Width * size.Height * 3 / 2];
                    pixels.AsSpan(size.Width * size.Height).Fill(128);
                    for (int frame = 1; frame <= 3; frame++)
                    {
                        pixels.AsSpan(0, size.Width * size.Height).Fill((byte)(64 + frame * 20));
                        var packet = encoder.ConvertFrame(pixels, frame);
                        if (packet is null || !MediaFoundationVideoCodec.HasAnnexBStart(packet) ||
                            decoder.ConvertFrame(packet, frame)?.Length != pixels.Length)
                            throw new InvalidDataException("Hardware profile did not immediately decode.");
                    }
                }
                return size;
            }
            catch (Exception ex) when (VideoCodecSupport.IsCodecFailure(ex)) { }
        }
        // The ordinary AVC capability check has already verified this size.
        // Never substitute an unverified smaller profile or a software encoder.
        return new(1280, 720);
    }
}
