using System.Diagnostics;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record HostVideoProfile(int Width, int Height, int Bitrate, double SustainedFps, double P95EncodeMs, bool Hardware)
{
    internal bool Valid() => Width is >= 320 and <= 1920 && Height is >= 240 and <= 1088 &&
        Bitrate is >= 120_000 and <= VideoRate.MaximumSoloBitrate && SustainedFps is >= 30 and <= 10_000 &&
        P95EncodeMs is > 0 and <= 1000.0 / 30;
}

public sealed record HostVideoCapacity(DateTimeOffset MeasuredAt, int Tested, HostVideoProfile[] Profiles)
{
    internal bool Valid() => MeasuredAt >= DateTimeOffset.UnixEpoch && MeasuredAt < DateTimeOffset.MaxValue &&
        Tested is >= 1 and <= 3 && Profiles is not null && Profiles.Length <= Tested &&
        Profiles.All(p => p is not null && p.Valid()) && Profiles.Select(p => (p.Width, p.Height)).Distinct().Count() == Profiles.Length;

    internal HostVideoProfile? BestFor(int width, int height)
    {
        var exact = Profiles.Where(p => p.Width <= width && p.Height <= height).MaxBy(p => p.Width * p.Height);
        if (exact is not null) return exact;
        // If a larger hardware profile already qualified at >= 30 FPS (e.g., 1080p passed
        // while 720p hit a transient cold-start timeout), that encoder can sustain (width, height).
        var larger = Profiles.Where(p => p.Hardware && p.Width >= width && p.Height >= height).MinBy(p => p.Width * p.Height);
        return larger is null ? null : larger with { Width = width, Height = height };
    }
}

public sealed record HostVideoTiming(int Width, int Height, int TargetFps, int Bitrate, double OutputFps,
    double CaptureMs, double EncodeMs, bool Hardware)
{
    public int ScheduledFps { get; init; }
    public CaptureStages? LastCapture { get; init; }
    public double CaptureDispatchMs { get; init; }
    public int FastCaptureOpenAttempts { get; init; }
    public int? FastCaptureFailure { get; init; }
    public bool NativeResolutionTrial { get; init; }
    public bool NativeResolution { get; init; }
    public int FallbackLevel { get; init; }
    internal bool Valid() => Width is >= 48 and <= 1920 && Height is >= 48 and <= 1088 && TargetFps is 15 or 30 or 60 &&
        Bitrate is >= 1 and <= VideoRate.LegacyFastMaximumBitrate && OutputFps is >= 0 and <= 90 &&
        CaptureMs is >= 0 and <= 10_000 && EncodeMs is >= 0 and <= 10_000 &&
        CaptureDispatchMs is >= 0 and <= 10_000 && FastCaptureOpenAttempts >= 0 && ScheduledFps is >= 0 and <= 60 &&
        (LastCapture is null || LastCapture.Valid());
}

internal static class HostVideoBenchmark
{
    private const int FrameCount = 30;
    private const int WarmupFrames = 6;
    internal static readonly (int Width, int Height, int Bitrate) Profile480p = (854, 480, 2_200_000);
    internal static readonly (int Width, int Height, int Bitrate) Profile720p = (1280, 720, 4_500_000);
    internal static readonly (int Width, int Height, int Bitrate) Profile1080p = (1920, 1080, VideoRate.MaximumSoloBitrate);
    private static readonly (int Width, int Height, int Bitrate)[] Targets = [Profile480p, Profile720p, Profile1080p];

    internal static Task<HostVideoCapacity> Run(VideoCodecSupport codecs, CancellationToken stop) => Task.Factory.StartNew(() =>
    {
        Thread.CurrentThread.Priority = ThreadPriority.Normal;
        return Measure(codecs, stop);
    }, stop, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static HostVideoCapacity Measure(VideoCodecSupport codecs, CancellationToken stop)
    {
        List<HostVideoProfile> qualified = [];
        foreach (var target in Targets)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                // Use the worst-case aligned size within each aspect-preserving profile.
                int width = target.Width / 16 * 16, height = target.Height / 16 * 16;
                using var encoder = codecs.Open(width, height, encode: true, hevc: false, 30, target.Bitrate, allowCodecFailover: false);
                var frames = Pattern(width, height);
                var durations = new double[FrameCount];
                double total = 0;
                for (int frame = 0; frame < FrameCount + WarmupFrames; frame++)
                {
                    stop.ThrowIfCancellationRequested();
                    long start = Stopwatch.GetTimestamp();
                    if (encoder.ConvertFrame(frames[frame % frames.Length], frame + 1) is not { Length: > 0 }) break;
                    if (frame < WarmupFrames) continue;
                    total += durations[frame - WarmupFrames] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (total > FrameCount * (1000.0 / 30)) break;
                    if (frame != FrameCount + WarmupFrames - 1) continue;
                    Array.Sort(durations);
                    double p95 = durations[(int)Math.Ceiling(FrameCount * .95) - 1];
                    double fps = FrameCount * 1000 / total;
                    var result = new HostVideoProfile(target.Width, target.Height, target.Bitrate, fps, p95, encoder.Backend.Hardware);
                    if (result.Valid()) qualified.Add(result);
                }
            }
            catch (Exception ex) when (VideoCodecSupport.IsCodecFailure(ex) || ex is VideoCodecFallbackException) { }
        }
        return new(DateTimeOffset.UtcNow, Targets.Length, qualified.ToArray());
    }

    internal static string HardwareKey(VideoCodecSupport codecs) =>
        codecs.HardwareNames.Length == 0 ? "" : "v3:" + string.Join(",", codecs.HardwareNames.OrderBy(n => n, StringComparer.Ordinal));

    internal static HostVideoCapacity? ReadCached(string directory, string hardwareKey)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrEmpty(hardwareKey)) return null;
        try
        {
            string path = Path.Combine(directory, "video-capacity.json");
            if (!File.Exists(path)) return null;
            var entry = JsonSerializer.Deserialize<CachedCapacity>(File.ReadAllText(path), Wire.Json);
            if (entry is null || !string.Equals(entry.HardwareKey, hardwareKey, StringComparison.Ordinal)) return null;
            return entry.Capacity is { Profiles.Length: > 0 } cap && cap.Valid() ? cap : null;
        }
        catch { return null; }
    }

    internal static void WriteCached(string directory, string hardwareKey, HostVideoCapacity capacity)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrEmpty(hardwareKey) ||
            capacity.Profiles.Length == 0 || !capacity.Valid()) return;
        try
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "video-capacity.json");
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new CachedCapacity(hardwareKey, capacity), Wire.Json));
            File.Move(temp, path, overwrite: true);
        }
        catch { /* Non-fatal cache write error. */ }
    }

    private sealed record CachedCapacity(string HardwareKey, HostVideoCapacity Capacity);

    private static byte[][] Pattern(int width, int height)
    {
        var frames = new byte[8][];
        int luma = width * height;
        for (int frame = 0; frame < frames.Length; frame++)
        {
            var pixels = frames[frame] = new byte[luma * 3 / 2];
            pixels.AsSpan(luma).Fill(128);
            int top = height / 4, bottom = top + height / 2;
            int left = width / 8 + frame * width / 24, right = left + width / 3;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int background = 44 + ((x / 24 + y / 18) * 29 % 117);
                    pixels[y * width + x] = (byte)(x >= left && x < right && y >= top && y < bottom
                        ? 90 + (((x - left) / 7 + y / 9 + frame) * 13 % 129) : background);
                }
        }
        return frames;
    }
}
