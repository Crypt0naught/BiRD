using System.Diagnostics;
using System.Net;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    internal static async Task TestVideoQuality()
    {
        int passed = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            passed++;
            Console.WriteLine("PASS " + message);
        }
        var profiles = new HostVideoCapacity(DateTimeOffset.UtcNow, 3, [
            new(854, 480, 2_200_000, 100, 10, true),
            new(1280, 720, 4_500_000, 60, 16, true),
            new(1920, 1080, 10_000_000, 40, 25, true)]);
        Check(NativeVideoPolicy.BitrateLimit(new(1920, 1080), profiles) == 10_000_000 &&
            NativeVideoPolicy.InitialBitrate(new(1920, 1080), profiles) == 6_000_000,
            "qualified native 1080 uses measured 10 Mbps headroom and a bounded 6 Mbps start");
        Check(NativeVideoPolicy.BitrateLimit(new(1280, 720), profiles) == 4_500_000,
            "native 720 honors its own measured profile instead of borrowing the 1080 budget");
        var limited = new HostVideoCapacity(DateTimeOffset.UtcNow, 1, [new(1920, 1080, 1_000_000, 40, 25, true)]);
        Check(NativeVideoPolicy.BitrateLimit(new(1920, 1080), limited) == 1_000_000 &&
            NativeVideoPolicy.InitialBitrate(new(1920, 1080), limited) == 1_000_000,
            "a legacy low-bitrate native qualification is never exceeded at startup");
        Check(NativeVideoPolicy.BitrateLimit(new(1920, 1080), null) == 4_500_000,
            "an explicit unmeasured native trial retains its existing finite ceiling");
        Check(!NativeVideoPolicy.CanUse(new(1920, 1080), profiles, true, true, false, false, runtimeLimited: true),
            "more bandwidth cannot override live host overload");
        var cadence = new HostVideoTiming(848, 480, 15, 2_200_000, 11.8, 12, 5, true) { ScheduledFps = 12 };
        Check(cadence.Valid() && (cadence with { ScheduledFps = 0 }).Valid() &&
            !(cadence with { ScheduledFps = 61 }).Valid(),
            "actual scheduled cadence is reported separately from the codec frame rate with legacy telemetry compatibility");

        // An actual shared encoder on a wider synthetic desktop distinguishes the
        // modern full-detail path from the old route-only 720p resize.
        var host = new Host("", IPAddress.Loopback, true, false, false) { videoCapacity = profiles };
        var request = new Request(VideoStream.Operation, Width: 1920, Monitor: DisplayLayout.All,
            VideoDetail: true, VideoRelay30: true, VideoNativeSize: true);
        var modern = new ControlLease.Session { VideoProfile = request };
        host.viewerRegistry.Add(modern, "fixture");
        ViewerRegistry.Identify(modern, "Modern Windows", null, clientVersion: "1.0.77");
        host.viewerRegistry.Attach(modern.ViewerLink, "fixture");
        Check(host.viewerRegistry.SupportsHighBandwidthVideo, "updated Windows readers negotiate shared headroom");
        using var shared = new SharedFocusStream(host, request, 0);
        long cursor = shared.Join().Cursor;
        var high = await Next();
        Check(high.Format.Width == 1920 && high.Format.ExtendedBandwidth && high.Format.FrameRate == 30,
            "a qualified modern Cloud stream keeps full detail at 30 FPS");
        Decode(high);
        long now = Stopwatch.GetTimestamp();
        for (int i = 0; i < 110; i++)
        {
            long at = now + i * Stopwatch.Frequency / 10;
            shared.Observe(20, at, at);
        }
        var clear = await Next();
        Check(clear.Bitrate == 10_000_000 && clear.Format.Epoch == high.Format.Epoch,
            "clean delivery probes to the measured 10 Mbps ceiling without resetting the decoder");
        using (var wire = new MemoryStream())
        {
            await VideoStream.WritePacket(wire, clear.Data, clear.Bitrate, clear.Timestamp, CancellationToken.None);
            wire.Position = 0;
            Check((await VideoStream.ReadPacket(wire, CancellationToken.None, extendedBandwidth: true)).Bitrate == clear.Bitrate,
                "the existing negotiated wire format accepts the higher actual encoded packet");
        }
        long congestedAt = now + 12 * Stopwatch.Frequency;
        shared.Observe(500, congestedAt, congestedAt);
        Check((await Next()).Bitrate < clear.Bitrate, "congestion still lowers an expanded stream immediately");
        for (int i = 0; i < 150; i++)
        {
            long at = congestedAt + (i + 1) * Stopwatch.Frequency / 10;
            shared.Observe(20, at, at);
        }
        Check((await Next()).Bitrate == 10_000_000, "clean delivery recovers quality after congestion");

        var legacy = new ControlLease.Session { VideoProfile = request with { VideoNativeSize = false } };
        host.viewerRegistry.Add(legacy, "fixture");
        ViewerRegistry.Identify(legacy, "Legacy Windows", null, clientVersion: "1.0.59");
        host.viewerRegistry.Attach(legacy.ViewerLink, "fixture");
        Check(!host.viewerRegistry.SupportsHighBandwidthVideo, "one legacy reader keeps the shared format compatible");
        var compatible = await Next();
        Check(compatible.Format.Width == 1280 && !compatible.Format.ExtendedBandwidth && compatible.Bitrate <= 3_000_000,
            "a legacy Cloud join restores both the 720p and 3 Mbps compatibility ceilings");
        Decode(compatible);
        host.viewerRegistry.Detach(legacy);
        var restored = await Next();
        Check(restored.Format.Width == 1920 && restored.Format.ExtendedBandwidth && restored.Bitrate <= 3_000_000,
            "legacy departure restores detail while bitrate must probe for headroom again");
        Decode(restored);
        var subscriber = new VideoSubscriber(request with { VideoFrameFeedback = true });
        shared.AddSubscriber(subscriber);
        for (int i = 0; i < 160; i++)
        {
            long at = now + 40 * Stopwatch.Frequency + i * Stopwatch.Frequency / 30;
            shared.ObserveSubscriber(subscriber, null, at, at, false, 1);
        }
        var pressured = await Next();
        Check(pressured.Format.Width == 1280 && pressured.Bitrate is >= 2_200_000 and <= 4_500_000,
            "sustained viewer pressure retains the existing 720p floor and lower bitrate budget");
        for (int i = 0; i < 1400; i++)
        {
            long at = now + 50 * Stopwatch.Frequency + i * Stopwatch.Frequency / 30;
            shared.ObserveSubscriber(subscriber, null, at, at, false, 0);
        }
        Check((await Next()).Format.Width == 1920, "sustained clean presentation restores qualified Cloud detail");
        host.videoCapacity = new(DateTimeOffset.UtcNow, 3, []);
        var unqualified = await Next();
        Check(unqualified.Format.Width <= 854 && unqualified.Format.FrameRate == 15 && unqualified.Bitrate <= 2_200_000,
            "an unqualified host retains the CPU-safe compatibility profile despite modern viewers");
        Check(high.Format.SourceBounds == compatible.Format.SourceBounds && compatible.Format.SourceBounds == restored.Format.SourceBounds,
            "quality changes preserve the entire shared desktop and source coordinates");

        // Volatile / inconsistent connection stability checks:
        // 1. VideoPresentationHealth locks downgraded resolution for 120s after a flip-flop instead of ping-ponging every 8s.
        var flipFlop = new VideoPresentationHealth();
        long t0 = Stopwatch.GetTimestamp();
        long s30 = Stopwatch.Frequency / 30;
        for (int i = 0; i <= 31; i++) flipFlop.Observe(t0 + s30 * i, 1); // Drop #1: 0 -> 1
        Check(flipFlop.FallbackLevel == 1, "first sustained skip window steps down to 720p");
        for (int i = 32; i < 340; i++) flipFlop.Observe(t0 + s30 * i, 0); // 10s clean -> recovers 1 -> 0
        Check(flipFlop.FallbackLevel == 0, "first transient drop still recovers after 8s clean");
        for (int i = 340; i <= 375; i++) flipFlop.Observe(t0 + s30 * i, 1); // Drop #2 within 180s -> flip-flop detected!
        Check(flipFlop.FallbackLevel == 1 && flipFlop.OscillationCount >= 1,
            "repeat drop after recovery flags flip-flop oscillation");
        for (int i = 376; i < 1280; i++) flipFlop.Observe(t0 + s30 * i, 0); // 30s clean MUST remain locked at 720p
        Check(flipFlop.FallbackLevel == 1,
            "oscillating link stays locked at 720p through 30s of clean playback (no flip-flop)");
        for (int i = 1280; i < 4200; i++) flipFlop.Observe(t0 + s30 * i, 0); // >120s uninterrupted clean finally recovers
        Check(flipFlop.FallbackLevel == 0,
            "prolonged 2-minute uninterrupted clean playback eventually restores resolution");

        // 2. VideoRate learns a midpoint ceiling on a volatile link instead of chasing its highest recorded bandwidth.
        var volatileRate = new VideoRate(20, 6_000_000, detail: true, fastProfile: false, relay30: true, extendedBandwidth: true, maxFrameRate: 30);
        volatileRate.ConstrainBitrate(6_000_000);
        long vt = Stopwatch.GetTimestamp();
        volatileRate.Observe(20, vt, vt);
        // Drop #1 from 6.0M -> dip down
        for (int i = 1; i <= 4; i++) { vt += Stopwatch.Frequency / 5; volatileRate.Observe(500, vt, vt); }
        int dippedBitrate = volatileRate.Bitrate;
        Check(dippedBitrate < 6_000_000, "first congestion burst lowers bitrate below peak");
        // Brief clean window lets rate probe upward
        for (int i = 1; i <= 40; i++) { vt += Stopwatch.Frequency / 10; volatileRate.Observe(20, vt, vt); }
        int probedBitrate = volatileRate.Bitrate;
        Check(probedBitrate > dippedBitrate, "brief clean window probes upward");
        // Drop #2 after climbing proves inconsistent link -> midpoint ceiling engaged!
        vt += Stopwatch.Frequency / 5;
        volatileRate.Observe(500, vt, vt);
        Check(volatileRate.IsVolatile && volatileRate.LearnedBitrateCeiling is >= 1_400_000 and < 6_000_000,
            $"volatile connection learns midpoint ceiling ({volatileRate.LearnedBitrateCeiling}) strictly below 6 Mbps peak");
        // 15s of clean frames must stay capped at the learned midpoint, NOT climb back to 6 Mbps!
        for (int i = 1; i <= 150; i++) { vt += Stopwatch.Frequency / 10; volatileRate.Observe(20, vt, vt); }
        Check(volatileRate.Bitrate <= volatileRate.LearnedBitrateCeiling && volatileRate.Bitrate < 6_000_000,
            $"volatile connection holds steady at midpoint ({volatileRate.Bitrate}) instead of chasing 6 Mbps");

        // 3. SharedFocusStream escapes 1080p low-FPS slideshow trap to locked 720p@30 in the midpoint band.
        host.videoCapacity = profiles;
        using var volatileStream = new SharedFocusStream(host, request, 0);
        long vCursor = volatileStream.Join().Cursor;
        async Task<FocusPacket> NextVolatile()
        {
            while (true)
            {
                if (volatileStream.Next(vCursor) is { } packet) { vCursor = packet.Format.FrameId; return packet; }
                await Task.Delay(5);
            }
        }
        var vStart = await NextVolatile();
        Check(vStart.Format.Width == 1920, "volatile stream starts at native 1080p");
        long vs = Stopwatch.GetTimestamp();
        volatileStream.Observe(20, vs, vs);
        for (int i = 1; i <= 25; i++)
        {
            vs += Stopwatch.Frequency / 4; // 6.25s of severe congestion pinning cadence <= 12 FPS
            volatileStream.Observe(600, vs, vs);
        }
        var vStepDown = await NextVolatile();
        Check(vStepDown.Format.Width == 1280 && vStepDown.Format.FrameRate == 30 && vStepDown.Bitrate <= 3_000_000,
            $"sustained low-FPS congestion at 1080p steps cleanly down to locked 720p@30 midpoint ({vStepDown.Format.Width}x{vStepDown.Format.Height}@{vStepDown.Format.FrameRate}, br={vStepDown.Bitrate})");

        Console.WriteLine($"Video quality checks passed: {passed}.");

        async Task<FocusPacket> Next()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            FocusPacket? packet;
            while ((packet = shared.Next(cursor)) is null) await Task.Delay(5, deadline.Token);
            cursor = packet.Format.FrameId;
            return packet;
        }

        static void Decode(FocusPacket packet)
        {
            packet.Format.Validate();
            using var decoder = new MediaFoundationVideoCodec(packet.Format.Width, packet.Format.Height,
                encode: false, frameRate: packet.Format.FrameRate);
            if (decoder.ConvertFrame(packet.Data, 1)?.Length != packet.Format.Width * packet.Format.Height * 3 / 2)
                throw new InvalidOperationException("Shared quality transition did not produce a decodable keyframe.");
        }
    }
}
