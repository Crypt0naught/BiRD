using System.Diagnostics;

namespace BetterRemoteDesktop;

internal static class CaptureDiagnostics
{
    internal static object CompareNative()
    {
        // This diagnostic owns temporary capture/encoder objects only. It never
        // changes the running Host's shared stream, subscribers or audio clock.
        var layout = new DisplayLayout(DisplayLayout.Read(), null);
        var native = layout.Bounds.Size;
        if (native.Width > 1920 || native.Height > 1088 || native.Width % 2 != 0 || native.Height % 2 != 0)
            throw new InvalidOperationException("The native desktop must fit the supported even-sized 1920 by 1088 video bounds.");
        const int fps = 30, bitrate = 2_200_000, warmup = 5, count = 45;
        var cases = new List<object>();
        foreach (var size in new[] { new Size(848, 480), new Size(1280, 720), native }.Distinct())
        {
            var rows = new List<object>();
            var costs = new List<double>();
            string phase = "open capture";
            VideoBackend? backend = null;
            try
            {
                using var capture = new VideoCapture(false, size.Width, maxHeight: size.Height,
                    fastCapture: true, encodedSize: size == native ? native : null);
                capture.Format.Validate();
                phase = "open hardware H.264 encoder";
                using var encoder = new MediaFoundationVideoCodec(capture.Format.Width, capture.Format.Height,
                    true, bitrate, hevc: false, frameRate: fps, hardware: true);
                backend = encoder.Backend;
                long due = Stopwatch.GetTimestamp(), measuredStart = 0, measuredEnd = 0;
                int packets = 0;
                long bytes = 0;
                for (int frame = 0; frame < warmup + count; frame++)
                {
                    double delay = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due).TotalMilliseconds;
                    if (delay > 0) Thread.Sleep((int)Math.Ceiling(delay));
                    long start = Stopwatch.GetTimestamp();
                    phase = "capture and convert";
                    var pixels = capture.Grab(frame + 1, heartbeat: true)!;
                    double captureMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    phase = "encode";
                    long encoding = Stopwatch.GetTimestamp();
                    var packet = encoder.ConvertFrame(pixels, frame + 1);
                    long end = Stopwatch.GetTimestamp();
                    if (frame == 0)
                    {
                        phase = "verify first picture in Windows decoder";
                        using var decoder = new MediaFoundationVideoCodec(capture.Format.Width, capture.Format.Height,
                            false, frameRate: fps);
                        var decoded = packet is null ? null : decoder.ConvertFrame(packet, 1);
                        if (decoded?.Length != pixels.Length)
                            throw new InvalidDataException("The Windows decoder did not return the exact native pixel dimensions.");
                    }
                    if (frame >= warmup)
                    {
                        if (measuredStart == 0) measuredStart = start;
                        measuredEnd = end;
                        if (packet is { Length: > 0 }) { packets++; bytes += packet.Length; }
                        double totalMs = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
                        costs.Add(totalMs);
                        rows.Add(new { captureMs, encodeMs = Stopwatch.GetElapsedTime(encoding, end).TotalMilliseconds,
                            totalMs, bytes = packet?.Length ?? 0, stages = capture.LastTiming });
                    }
                    // Do not make a burst of catch-up encodes after a stall.
                    due = Math.Max(due + Stopwatch.Frequency / fps, end);
                }
                costs.Sort();
                double seconds = Stopwatch.GetElapsedTime(measuredStart, measuredEnd).TotalSeconds;
                cases.Add(new { requested = size, nativeRequested = size == native, capture.Format, backend,
                    capture.FastOpenAttempts, capture.FastCaptureFailure, targetFps = fps, bitrate, packets,
                    elapsedSeconds = seconds, outputFps = packets / seconds,
                    meanProcessingMs = costs.Average(), p95ProcessingMs = costs[(int)Math.Ceiling(costs.Count * .95) - 1],
                    missedFrameBudgets = costs.Count(ms => ms > 1000.0 / fps),
                    encodedBitsPerSecond = bytes * 8 / seconds, samples = rows, error = (object?)null });
            }
            catch (Exception ex)
            {
                cases.Add(new { requested = size, nativeRequested = size == native, backend, phase, samples = rows,
                    error = new { type = ex.GetType().Name, hresult = $"0x{ex.HResult:X8}", ex.Message } });
            }
        }
        return new { computer = Environment.MachineName, started = DateTimeOffset.UtcNow,
            note = "Temporary hardware H.264 comparison at equal bitrate and frame rate; the running shared stream is unchanged.", cases };
    }

    internal static object Run()
    {
        var cases = new List<object>();
        foreach (var size in new[] { new Size(320, 240), new Size(848, 480) })
        foreach (bool fast in new[] { false, true })
        {
            var rows = new List<CaptureStages>();
            try
            {
                using var capture = new VideoCapture(false, size.Width, maxHeight: size.Height, fastCapture: fast);
                long due = Stopwatch.GetTimestamp();
                for (int i = 0; i < 33; i++)
                {
                    double delay = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due).TotalMilliseconds;
                    if (delay > 0) Thread.Sleep((int)Math.Ceiling(delay));
                    capture.Grab(i + 1, heartbeat: true);
                    if (i >= 3) rows.Add(capture.LastTiming);
                    due += Stopwatch.Frequency / 30;
                }
                cases.Add(new { requested = size, fastRequested = fast, capture.Format, capture.FastCaptureFailure, samples = rows, error = (object?)null });
            }
            catch (Exception ex)
            {
                cases.Add(new { requested = size, fastRequested = fast, samples = rows,
                    error = new { type = ex.GetType().Name, hresult = $"0x{ex.HResult:X8}", ex.Message } });
            }
        }
        return new { computer = Environment.MachineName, started = DateTimeOffset.UtcNow, cases };
    }
}
