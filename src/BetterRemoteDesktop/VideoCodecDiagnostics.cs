using System.Diagnostics;

namespace BetterRemoteDesktop;

internal static class VideoCodecDiagnostics
{
    internal static object HardwareProfiles()
    {
        var results = new List<object>();
        foreach (var (width, height) in new[] { (96, 96), (112, 112), (128, 96), (128, 128), (160, 96), (192, 128),
            (320, 176), (320, 240), (480, 272), (640, 352), (848, 480), (1280, 720), (1920, 1080) })
        foreach (int fps in new[] { 15, 30 })
        {
            string phase = "open hardware encoder";
            VideoBackend? backend = null;
            var frames = new List<object>();
            long began = Stopwatch.GetTimestamp();
            try
            {
                using var encoder = new MediaFoundationVideoCodec(width, height, true, VideoRate.MinimumSharedBitrate,
                    frameRate: fps, hardware: true);
                backend = encoder.Backend;
                phase = "open verification decoder";
                using var decoder = new MediaFoundationVideoCodec(width, height, false, frameRate: fps);
                var pixels = new byte[width * height * 3 / 2];
                pixels.AsSpan(width * height).Fill(128);
                for (int sequence = 1; sequence <= 8; sequence++)
                {
                    pixels.AsSpan(0, width * height).Fill((byte)(64 + sequence * 12));
                    phase = $"encode frame {sequence}";
                    long started = Stopwatch.GetTimestamp();
                    var packet = encoder.ConvertFrame(pixels, sequence) ?? throw new InvalidDataException("Hardware encoder buffered a frame.");
                    double encodeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    phase = $"verify frame {sequence}";
                    var decoded = decoder.ConvertFrame(packet, sequence);
                    if (decoded?.Length != pixels.Length || !MediaFoundationVideoCodec.HasAnnexBStart(packet))
                        throw new InvalidDataException("Hardware output did not decode immediately at the requested dimensions.");
                    frames.Add(new { sequence, bytes = packet.Length, encodeMs, decodedBytes = decoded.Length });
                }
                results.Add(new { width, height, fps, backend, frames, elapsedMs = Stopwatch.GetElapsedTime(began).TotalMilliseconds,
                    phase = "complete", error = (object?)null });
            }
            catch (Exception ex) when (VideoCodecSupport.IsCodecFailure(ex))
            {
                results.Add(new { width, height, fps, backend, frames, elapsedMs = Stopwatch.GetElapsedTime(began).TotalMilliseconds, phase,
                    error = new { type = ex.GetType().Name, hresult = $"0x{ex.HResult:X8}", ex.Message } });
            }
            Thread.Sleep(100);
        }
        return new { hardwareRequired = true, bitrate = VideoRate.MinimumSharedBitrate, results };
    }

    internal static object Native()
    {
        const int width = 1920, height = 1080;
        using var encoder = new MediaFoundationVideoCodec(width, height, true, 3_000_000, frameRate: 30, hardware: true);
        using var decoder = new MediaFoundationVideoCodec(width, height, false, frameRate: 30);
        var pixels = new byte[width * height * 3 / 2];
        pixels.AsSpan(0, width * height).Fill(82);
        pixels.AsSpan(width * height).Fill(128);
        var results = new List<object>();
        for (int sequence = 1; sequence <= 3; sequence++)
        {
            pixels.AsSpan((height - 2) * width, width * 2).Fill((byte)(100 + sequence * 20));
            var packet = encoder.ConvertFrame(pixels, sequence) ?? throw new InvalidDataException("Native encoder buffered a picture.");
            var decoded = decoder.ConvertFrame(packet, sequence) ?? throw new InvalidDataException("Native Windows decoder buffered a picture.");
            if (decoded.Length != pixels.Length || decoded[(height - 1) * width + width / 2] < 100)
                throw new InvalidDataException("Native decoded picture lost its final visible row.");
            results.Add(new { sequence, encodedBytes = packet.Length, decodedBytes = decoded.Length,
                finalRowLuma = decoded[(height - 1) * width + width / 2] });
            if (sequence == 1) encoder.SetBitrate(1_400_000);
        }
        return new { width, height, encoder = encoder.Backend, decoder = decoder.Backend, results };
    }

    internal static object Run()
    {
        var results = new List<object>();
        foreach (bool hevc in new[] { false, true })
        {
            string phase = "open encoder";
            VideoBackend? backend = null;
            var frames = new List<object>();
            try
            {
                int width = hevc ? 960 : 1280, height = hevc ? 528 : 720;
                using var encoder = new MediaFoundationVideoCodec(width, height, true,
                    hevc ? VideoRate.InitialBitrate : 5_000_000, hevc, 30, hardware: true);
                backend = encoder.Backend;
                phase = "open software verification decoder";
                using var decoder = new MediaFoundationVideoCodec(width, height, false, hevc: hevc, frameRate: 30);
                var pixels = new byte[width * height * 3 / 2];
                pixels.AsSpan(0, width * height).Fill(82);
                pixels.AsSpan(width * height).Fill(128);
                for (int sequence = 1; sequence <= 5; sequence++)
                {
                    phase = $"encode frame {sequence}";
                    pixels.AsSpan((sequence - 1) * width, width).Fill((byte)(80 + sequence * 30));
                    long start = Stopwatch.GetTimestamp();
                    var packet = encoder.ConvertFrame(pixels, sequence);
                    double encodeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    phase = $"decode frame {sequence}";
                    var decoded = packet is null ? null : decoder.ConvertFrame(packet, sequence);
                    frames.Add(new { sequence, bytes = packet?.Length, encodeMs, decodedBytes = decoded?.Length,
                        annexB = packet is not null && MediaFoundationVideoCodec.HasAnnexBStart(packet) });
                    if (sequence == 2)
                    {
                        phase = "change bitrate to 220 kbps";
                        encoder.SetBitrate(220_000);
                    }
                }
                results.Add(new { codec = hevc ? "h265" : "h264", hardwareRequired = true, backend, frames,
                    encoder.EncoderFormatChanges, phase = "complete", error = (object?)null });
            }
            catch (Exception ex) when (VideoCodecSupport.IsCodecFailure(ex))
            {
                results.Add(new { codec = hevc ? "h265" : "h264", hardwareRequired = true, backend, frames, phase,
                    error = new { type = ex.GetType().Name, hresult = $"0x{ex.HResult:X8}", ex.Message, stack = ex.StackTrace } });
            }
        }
        return new { results, acceptedHardwareEncoders = VideoCodecSupport.Encoders.GetAwaiter().GetResult().HardwareNames };
    }
}
