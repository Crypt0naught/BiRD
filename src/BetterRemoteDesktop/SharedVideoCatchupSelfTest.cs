using System.Net;
using System.Net.Sockets;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    internal static async Task TestSharedCatchupWire()
    {
        int checks = 0;
        void Check(bool pass, string label) { if (!pass) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }
        H264RandomAccessSelfTest.Run();
        using (var fourByThree = new VideoCapture(true, 854, "test-left", maxHeight: 480))
            Check(fourByThree.Format is { Width: 640, Height: 480 }, "the 480p profile preserves the 4:3 monitor");
        using (var widescreen = new VideoCapture(true, 854, "test-primary", maxHeight: 480))
            Check(widescreen.Format is { Width: 848, Height: 480 }, "the 480p profile preserves the widescreen monitor within encoder alignment");
        using (var portrait = new VideoCapture(true, 854, maxHeight: 480, region: new Rectangle(0, 0, 480, 800)))
            Check(portrait.Format is { Width: 288, Height: 480 }, "the 480p bounding profile preserves portrait geometry");
        using (var small = new VideoCapture(true, 854, maxHeight: 480, region: new Rectangle(0, 0, 300, 200)))
            Check(small.Format is { Width: 288, Height: 192 } && small.Format.SourceWidth == 300 && small.Format.SourceHeight == 200,
                "the profile does not enlarge a smaller source to meet the bounding box");
        var passing = new HostVideoProfile(1280, 720, 4_500_000, 37, 30, true);
        Check(passing.Valid() && !(passing with { SustainedFps = 29.99 }).Valid() &&
            !(passing with { P95EncodeMs = 34 }).Valid(), "a profile qualifies only at sustained 30 fps with headroom for slow frames");
        var capacity = new HostVideoCapacity(DateTimeOffset.UtcNow, 3, [passing]);
        Check(capacity.BestFor(1280, 720) == passing && capacity.BestFor(854, 480) is null,
            "an unqualified fallback is excluded from the list of 30 fps encoder profiles");
        await TestSharedRegions(Check);
        await TestSharedBitrateFloor(Check);
        await TestReadableCaptureCadence(Check);
        await TestNativeCaptureOverrun(Check);
        var presentation = new VideoPresentationHealth();
        long baseTime = System.Diagnostics.Stopwatch.GetTimestamp();
        long step = System.Diagnostics.Stopwatch.Frequency / 30;
        for (int i = 0; i < 32; i++) presentation.Observe(baseTime + step * i, i == 5 ? 30 : 0);
        Check(presentation.FallbackLevel == 0, "one burst of skipped frames does not resize the shared video");
        for (int i = 32; i < 160; i++) presentation.Observe(baseTime + step * i, 1);
        Check(presentation.FallbackLevel == 3, "sustained skips progress through all three fallback levels");
        for (int i = 160; i < 1400; i++) presentation.Observe(baseTime + step * i, 0);
        Check(presentation.FallbackLevel == 0, "sustained clean playback restores resolution one step at a time");
        foreach (int fps in new[] { 4, 6 })
        {
            var lowCadence = new VideoPresentationHealth();
            long interval = System.Diagnostics.Stopwatch.Frequency / fps;
            for (int i = 0; i < fps * 10; i++) lowCadence.Observe(baseTime + interval * i, 1);
            Check(lowCadence.FallbackLevel == 3,
                $"sustained skips at {fps} FPS retain enough evidence to lower resolution");
            for (int i = fps * 10; i < fps * 70; i++) lowCadence.Observe(baseTime + interval * i, 0);
            Check(lowCadence.FallbackLevel == 0,
                $"clean playback at {fps} FPS retains enough evidence to restore resolution");
            var burst = new VideoPresentationHealth();
            for (int i = 0; i < fps * 10; i++) burst.Observe(baseTime + interval * i, i == 0 ? 30 : 0);
            Check(burst.FallbackLevel == 0, $"one skip burst at {fps} FPS still cannot lower resolution");
        }
        string root = Path.Combine(Path.GetTempPath(), "brd-catchup-test-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Task? hosting = null;
        try
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
            var identity = Identity.Create(root, port);
            var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            var host = new Host(root, IPAddress.Loopback, true, false, false);
            hosting = host.Run(stop.Token);
            var setup = new VideoSessionSetup { EnableFocusVideo = true, AllowHevc = false };
            await using var slow = await setup.Open(connection, 1600, 550_000, timeout.Token, DisplayLayout.All);
            await using var fast = await setup.Open(connection, 1600, 550_000, timeout.Token, DisplayLayout.All);
            using var pumpStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            int healthyFrames = 0, healthyWidth = 0; long healthyEpoch = 0, healthyFrameId = 0;
            Task pump = Task.Run(async () =>
            {
                using var decoder = new FocusVideoSelfTest.Decoder();
                try
                {
                    for (long sequence = 1; ; sequence++)
                    {
                        var format = await fast.Video.ReadFocusFormat(pumpStop.Token);
                        var (packet, _, _) = await fast.Video.ReadVideoFrame(pumpStop.Token);
                        decoder.Decode(format, packet, sequence);
                        Volatile.Write(ref healthyEpoch, format.Epoch);
                        Volatile.Write(ref healthyWidth, format.Width);
                        Volatile.Write(ref healthyFrameId, format.FrameId);
                        Interlocked.Increment(ref healthyFrames);
                        await fast.Video.AcknowledgeVideo(sequence, pumpStop.Token);
                    }
                }
                catch (OperationCanceledException) when (pumpStop.IsCancellationRequested) { }
            });
            try
            {
                using var decoder = new FocusVideoSelfTest.Decoder();
                long sequence = 0;
                async Task<VideoFormat> ReadSlow(bool skip = false)
                {
                    var format = await slow.Video.ReadFocusFormat(timeout.Token);
                    var (packet, _, _) = await slow.Video.ReadVideoFrame(timeout.Token);
                    decoder.Decode(format, packet, ++sequence);
                    if (skip) slow.Video.SkipVideoFrame();
                    await slow.Video.AcknowledgeVideo(sequence, timeout.Token);
                    return format;
                }
                VideoFormat baseline;
                do { baseline = await ReadSlow(); }
                while (Volatile.Read(ref healthyFrames) < 2 || baseline.Epoch != Volatile.Read(ref healthyEpoch));
                int before = Volatile.Read(ref healthyFrames);
                var pause = System.Diagnostics.Stopwatch.StartNew();
                // Count from the delayed reader's actual cursor: the healthy reader
                // may still be decoding queued pictures behind that cursor initially.
                long evictedThrough = baseline.FrameId + 24; // Eight in flight + twelve retained + margin.
                while (Volatile.Read(ref healthyFrameId) < evictedThrough && pause.ElapsedMilliseconds < 2800 && !pump.IsCompleted)
                    await Task.Delay(10, timeout.Token); // Advance past history + in-flight, within the four-second receipt deadline.
                Check(Volatile.Read(ref healthyFrameId) >= evictedThrough && !pump.IsCompleted,
                    $"the healthy TLS subscriber advances beyond the delayed subscriber's bounded history (advanced={Volatile.Read(ref healthyFrames) - before}, pump={pump.Status})");
                bool skipped = false; long cursor = baseline.FrameId;
                for (int i = 0; i < 30 && !skipped; i++)
                {
                    var frame = await ReadSlow();
                    skipped = frame.FrameId > cursor + 1;
                    Check(frame.Epoch == baseline.Epoch, "catch-up does not restart either subscriber's shared encoder epoch");
                    cursor = frame.FrameId;
                }
                Check(skipped, "the same authenticated TLS connection resumes past evicted frames with valid decoder output");
                for (int i = 0; i < 3; i++) await ReadSlow();
                Check(!pump.IsCompleted && Volatile.Read(ref healthyEpoch) == baseline.Epoch,
                    "both subscribers keep decoding and monotonically acknowledging after the skipped backlog");
                Check(baseline.FrameRate == 30 && baseline.Width == 1600 && slow.Format.FrameFeedback,
                    "ordinary shared playback negotiates a 30 FPS encoder and frame feedback");
                int previousWidth = baseline.Width;
                foreach (int expectedWidth in new[] { 1280, 848 })
                {
                    var timing = System.Diagnostics.Stopwatch.StartNew();
                    VideoFormat resized;
                    do { resized = await ReadSlow(skip: true); }
                    while (resized.Width == previousWidth && timing.ElapsedMilliseconds < 3000);
                    // Eight skip reports at the backed-off 4 FPS cadence need
                    // about two seconds, plus one capture/receipt interval.
                    Check(resized.Width == expectedWidth && resized.FrameRate == 30 && resized.SourceBounds == baseline.SourceBounds &&
                        timing.ElapsedMilliseconds < 3000, $"shared playback steps to {resized.Width}×{resized.Height} in {timing.ElapsedMilliseconds} ms on the same connection");
                    previousWidth = expectedWidth;
                }
                // Continue reporting skips beyond the final resize: the next
                // fallback level must retain 480p on both existing connections.
                for (int i = 0; i < 20; i++)
                {
                    var floor = await ReadSlow(skip: true);
                    Check(floor.Width == 848 && floor.Height == 336 && floor.SourceBounds == baseline.SourceBounds,
                        "sustained skip feedback cannot shrink the shared stream below its 480p bounding profile");
                }
                while (Volatile.Read(ref healthyWidth) != 848 && !pump.IsCompleted) await ReadSlow();
                Check(!pump.IsCompleted, "both viewers follow the new resolution over their original sockets");
                if (baseline.Encoder?.Hardware == true)
                {
                    long beforeFailureEpoch = Volatile.Read(ref healthyEpoch);
                    int injected = 0;
                    var phases = new List<string>();
                    host.sharedEncoderFailureTest = phase =>
                    {
                        if (injected >= 3) return;
                        phases.Add(phase);
                        injected++;
                        throw new System.Runtime.InteropServices.COMException("Injected hardware device failure", unchecked((int)0x887a0005));
                    };
                    VideoFormat recovered;
                    do { recovered = await ReadSlow(); }
                    while (host.hardwareEncoderStatus is not { Recovering: false, Failures: 3 } ||
                        recovered.Epoch <= beforeFailureEpoch || recovered.Epoch != Volatile.Read(ref healthyEpoch));
                    host.sharedEncoderFailureTest = null;
                    Check(phases.Contains("Encode") && phases.Contains("Open"),
                        "actual shared-stream recovery handles runtime and replacement-open failures");
                    Check(recovered.Encoder?.Hardware == true && !pump.IsCompleted && host.sharedVideo?.Viewers == 2,
                        "both original TLS subscriptions decode a new hardware epoch after bounded retries");
                    Check(host.hardwareEncoderStatus is { Recovering: false, Failures: 3, HResult: unchecked((int)0x887a0005) },
                        "hardware recovery retains failure evidence after successful output");
                    VideoCodecSupport.DisableHardware(encode: true, hevc: false);
                    using var hardware = host.encoders.Open(320, 176, true, false, 15, 1_000_000);
                    Check(hardware.Backend.Hardware,
                        "a stale process-wide hardware failure cannot select a software encoder");
                }
            }
            finally { pumpStop.Cancel(); await pump; }
        }
        finally
        {
            stop.Cancel(); if (hosting is not null) await hosting;
            if (Directory.Exists(root))
            {
                foreach (string file in Directory.GetFiles(root)) File.Delete(file);
                Directory.Delete(root);
            }
        }
        Console.WriteLine($"Shared catch-up checks passed: {checks}; disposable loopback TLS and synthetic desktop only.");
    }

    private static async Task TestNativeCaptureOverrun(Action<bool, string> check)
    {
        var codecs = await VideoCodecSupport.Encoders;
        if (!codecs.HardwareNames.Contains("h264"))
        {
            Console.WriteLine("SKIP native capture-overrun integration: no qualified H.264 hardware encoder.");
            return;
        }
        var cropRegion = new Rectangle(10, 10, 100, 100);
        using (var crop = new VideoCapture(true, 96, region: cropRegion, minimumSize: codecs.HardwareMinimum))
        using (var hardware = codecs.Open(crop.Format.Width, crop.Format.Height, true, false, 15, 1_000_000))
        using (var decoded = new MediaFoundationVideoCodec(crop.Format.Width, crop.Format.Height, false))
        {
            check(crop.Format.SourceBounds.Contains(cropRegion) && crop.Format.Width <= crop.Format.SourceWidth &&
                crop.Format.Height <= crop.Format.SourceHeight && crop.Format.Width >= codecs.HardwareMinimum.Width &&
                crop.Format.Height >= codecs.HardwareMinimum.Height,
                "a tiny crop stays within source coordinates and the measured hardware minimum");
            var pixels = crop.Grab(1, heartbeat: true)!;
            var packet = hardware.ConvertFrame(pixels, 1)!;
            check(hardware.Backend.Hardware && decoded.ConvertFrame(packet, 1)?.Length == pixels.Length,
                "the promoted tiny capture encodes on hardware and immediately decodes");
        }
        var host = new Host("", IPAddress.Loopback, true, false, false)
        {
            encoders = codecs,
            videoCapacity = new(DateTimeOffset.UtcNow, 3, [
                new(854, 480, 2_200_000, 100, 10, true),
                new(1280, 720, 4_500_000, 60, 16, true),
                new(1920, 1080, 10_000_000, 40, 25, true)])
        };
        var request = new Request(VideoStream.Operation, Width: 848, Monitor: "test-primary");
        var tv = new ControlLease.Session { VideoProfile = request };
        host.viewerRegistry.Add(tv, "fixture");
        ViewerRegistry.Identify(tv, "Fixture TV · Perch", null, clientVersion: "0.1.28");
        host.viewerRegistry.Attach(tv.ViewerLink, "fixture");
        using var shared = new SharedFocusStream(host, request, 0);
        long cursor = shared.Join().Cursor;
        shared.Join();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var native = await Next();
        check(native.Format is { Width: 1280, Height: 720, FrameRate: 30 } && native.Format.Encoder?.Hardware == true,
            "qualified hardware starts the shared synthetic desktop at its native 720p30");
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        shared.ObserveFrameWork(100, now);
        for (int i = 0; i < 5; i++) shared.ObserveFrameWork(10, now);
        check((await Next()).Format is { Height: 720, FrameRate: 30 },
            "one slow capture does not demote a healthy native hardware stream");
        for (int i = 0; i < 5; i++) shared.ObserveFrameWork(100, now);
        check((await Next()).Format.FrameRate == 15,
            "sustained capture overruns lower cadence even with hardware encoding");
        for (int i = 0; i < 5; i++) shared.ObserveFrameWork(100, now);
        var lowered = await Next();
        check(lowered.Format.Width <= 854 && lowered.Format.FrameRate == 15 &&
            lowered.Format.SourceBounds == native.Format.SourceBounds,
            "continued capture overload retains the readable TV profile without cropping the desktop");
        check(ReferenceEquals(lowered, shared.Next(lowered.Format.FrameId - 1)) && shared.Viewers == 2,
            "both existing subscribers receive the same fallback picture without leaving the shared stream");

        async Task<FocusPacket> Next()
        {
            FocusPacket? next;
            while ((next = shared.Next(cursor)) is null) await Task.Delay(5, deadline.Token);
            cursor = next.Format.FrameId;
            return next;
        }
    }

    private static async Task TestReadableCaptureCadence(Action<bool, string> check)
    {
        var host = new Host("", IPAddress.Loopback, true, false, false)
        {
            videoCapacity = new(DateTimeOffset.UtcNow, 3, [
                new(854, 480, 2_200_000, 200, 5, false),
                new(1280, 720, 4_500_000, 120, 9, false),
                new(1920, 1080, 10_000_000, 60, 16, false)])
        };
        using var shared = new SharedFocusStream(host,
            new Request(VideoStream.Operation, Width: 1920, VideoDetail: true), 0);
        long cursor = shared.Join().Cursor;
        shared.Join();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var original = await Next();
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < 5; i++) shared.ObserveFrameWork(40, now);
        var readable = await Next();
        check(readable.Format.Width == original.Format.Width && readable.Format.Width > 854 &&
            readable.Format.FrameRate == 15,
            "a benchmark-qualified desktop preserves detail at 15 FPS when capture misses 30 FPS");
        for (int i = 0; i < 5; i++) shared.ObserveFrameWork(100, now);
        var overloaded = await Next();
        check(overloaded.Format.Width <= 854 && overloaded.Format.FrameRate == 15 && overloaded.RandomAccess &&
            overloaded.Format.SourceBounds == original.Format.SourceBounds,
            "sustained desktop overload releases the detail floor for a smaller independently decodable shared picture");
        check(shared.Viewers == 2 && ReferenceEquals(overloaded, shared.Next(overloaded.Format.FrameId - 1)),
            "both existing desktop subscribers share the same overload transition without disconnecting");
        using (var decoder = new MediaFoundationVideoCodec(overloaded.Format.Width, overloaded.Format.Height,
            encode: false, frameRate: overloaded.Format.FrameRate))
            check(decoder.ConvertFrame(overloaded.Data, 1)?.Length == overloaded.Format.Width * overloaded.Format.Height * 3 / 2,
                "the overload transition decodes immediately at its new resolution");
        // Observe real delivery cadence for longer than the old 200ms cap, without
        // supplying clean network receipts that could hide a capture-policy limit.
        long cadenceStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        int delivered = 0;
        while (System.Diagnostics.Stopwatch.GetElapsedTime(cadenceStarted).TotalMilliseconds < 1200)
        {
            await Next();
            delivered++;
        }
        check(delivered >= 9, "the smaller desktop stream is not trapped at the old five-frame-per-second cap");
        host.focus.Enabled = true;
        var reading = await Next();
        check(reading.Format.Focused && reading.Format.Width == VideoFormat.DetailWidth && reading.Format.FrameRate == 15,
            "explicit FWZ reading mode keeps full detail during a motion-overload hold");
        host.focus.Enabled = false;
        check((await Next()).Format is { Focused: false, Width: <= 854 },
            "leaving FWZ restores the smaller motion profile while the overload hold is active");
        // Let the existing bounded overload hold expire before independently
        // checking congestion's readable floor and clean-detail restoration.
        await Task.Delay(TimeSpan.FromSeconds(8), deadline.Token);
        check((await Next()).Format.Width == original.Format.Width,
            "the qualified desktop detail floor returns after the capture-overload hold expires");
        now = System.Diagnostics.Stopwatch.GetTimestamp();
        var cloud = new ControlLease.Session { VideoProfile = new Request(VideoStream.Operation, Width: 1920, VideoDetail: true, VideoRelay30: true) };
        host.viewerRegistry.Add(cloud, "fixture");
        ViewerRegistry.Identify(cloud, "Windows cloud viewer", null, clientVersion: "1.0.59");
        host.viewerRegistry.Attach(cloud.ViewerLink, "fixture");
        var cloudSubscriber = new VideoSubscriber(cloud.VideoProfile with { VideoFrameFeedback = true });
        shared.AddSubscriber(cloudSubscriber);
        long step = System.Diagnostics.Stopwatch.Frequency / 30;
        for (int i = 0; i < 160; i++) shared.ObserveSubscriber(cloudSubscriber, null, now + i * step, now + i * step, false, 1);
        var cloudFloor = await Next();
        check(cloudFloor.Format.Width >= 1280 && cloudFloor.Bitrate >= 2_200_000 &&
            cloudFloor.Format.SourceBounds == original.Format.SourceBounds,
            "desktop-only Cloud congestion preserves the 720p ceiling's readable pixels and bitrate floor");
        using (var limitedRequest = new SharedFocusStream(host, new Request(VideoStream.Operation, Width: 320), 0))
            check(limitedRequest.Join().Format.Width >= 1280,
                "a Windows reconnect's low startup request cannot pin a qualified Host below the desktop floor");
        var android = new ControlLease.Session { VideoProfile = new Request(VideoStream.Operation, Width: 1920, VideoDetail: true) };
        host.viewerRegistry.Add(android, "fixture");
        ViewerRegistry.Identify(android, "Fixture · BiRD Watcher", null, clientVersion: "0.1.41");
        host.viewerRegistry.Attach(android.ViewerLink, "fixture");
        var androidFallback = await Next();
        check(host.viewerRegistry.HasAndroidViewer && androidFallback.Format.Width <= 854 && androidFallback.Bitrate >= 1_000_000,
            "an actual legacy Android subscription enables the lower shared fallback with the 1 Mbps target");
        host.viewerRegistry.Detach(android);
        check((await Next()).Format.Width == cloudFloor.Format.Width,
            "the desktop-only resolution floor returns when Android stops streaming");

        async Task<FocusPacket> Next()
        {
            FocusPacket? next;
            while ((next = shared.Next(cursor)) is null) await Task.Delay(5, deadline.Token);
            cursor = next.Format.FrameId;
            return next;
        }
    }

    private static async Task TestSharedBitrateFloor(Action<bool, string> check)
    {
        var host = new Host("", IPAddress.Loopback, true, false, false);
        using (var startup = new SharedFocusStream(host,
            new Request(VideoStream.Operation, Width: 320, VideoBitrate: 120_000), 0))
        {
            var initial = await Next(startup, startup.Join().Cursor);
            check(initial.Bitrate == 1_000_000,
                "an ordinary low-bitrate request starts with a 1 Mbps encoded target");
        }
        using var shared = new SharedFocusStream(host,
            new Request(VideoStream.Operation, Width: 320, VideoBitrate: 2_200_000, VideoRelay30: true), 0);
        var first = await Next(shared, shared.Join().Cursor);
        long observed = System.Diagnostics.Stopwatch.GetTimestamp();
        shared.Observe(10, observed, observed);
        for (int i = 1; i <= 12; i++)
        {
            long at = observed + i * System.Diagnostics.Stopwatch.Frequency / 10;
            shared.Observe(1000, at, at);
        }
        var congested = await Next(shared, first.Format.FrameId);
        check(congested.Bitrate == 1_000_000 && congested.Format.Epoch == first.Format.Epoch,
            "sustained receipt congestion retains the 1 Mbps target without restarting the shared encoder");
        var cadence = System.Diagnostics.Stopwatch.StartNew();
        var later = await Next(shared, congested.Format.FrameId);
        check(cadence.ElapsedMilliseconds >= 150 && later.Bitrate == 1_000_000,
            "congested shared video still backs off capture cadence below 30 FPS at the bitrate floor");
        check(ReferenceEquals(later, shared.Next(congested.Format.FrameId)),
            "multiple subscribers reuse the same encoded packet at the shared floor");
        using (host.screenshotVideoPriority.Begin(System.Diagnostics.Stopwatch.GetTimestamp()))
        {
            var screenshot = await Next(shared, later.Format.FrameId);
            check(screenshot.Bitrate <= ScreenshotVideoPriority.VideoBitrate && screenshot.Format.Epoch == later.Format.Epoch,
                "screenshot transfer priority temporarily yields below the normal video floor");
            later = screenshot;
        }
        var restored = await Next(shared, later.Format.FrameId);
        check(restored.Bitrate == 1_000_000 && restored.Format.Epoch > later.Format.Epoch,
            "screenshot completion restores the 1 Mbps target with a fresh picture");

        var legacyHost = new Host("", IPAddress.Loopback, true, false, false)
        {
            videoCapacity = new(DateTimeOffset.UtcNow, 1, [new(320, 240, 900_000, 40, 25, true)])
        };
        using var legacy = new SharedFocusStream(legacyHost,
            new Request(VideoStream.Operation, Width: 320, VideoBitrate: 2_200_000, VideoRelay30: true), 0);
        var capped = await Next(legacy, legacy.Join().Cursor);
        check(capped.Format.Width == 848 && capped.Format.Height == 480 && capped.Bitrate == 900_000,
            "a legacy sub-480p capacity record retains its bitrate ceiling without shrinking shared video");

        async Task<FocusPacket> Next(SharedFocusStream stream, long cursor)
        {
            // Each read has its own bound, including the screenshot's low-FPS interval.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            FocusPacket? packet;
            while ((packet = stream.Next(cursor)) is null) await Task.Delay(5, timeout.Token);
            return packet;
        }
    }

    private static async Task TestSharedRegions(Action<bool, string> check)
    {
        const int width = 272, height = 208;
        var format = new VideoFormat(width, height, width, height, 0, 0)
            { FocusVideo = true, RegionBatch = true, RegionReset = true, Epoch = 1, FrameId = 1 };
        var canvas = new byte[width * height * 3 / 2];
        var changes = new DesktopRegions.Changes();
        var decoder = new DesktopRegions.Decoder();
        changes.Dense(canvas, width, height);
        var baseline = decoder.Apply(DesktopRegions.Encode(canvas, width, height, true, changes.Tiles), format);
        canvas[5] = 10;
        canvas[width * height + 64] = 20;
        canvas[^1] = 30;
        check(!changes.Dense(canvas, width, height) && changes.Tiles.SequenceEqual([0, 1, 19]),
            "sparse luma and chroma changes collect into one ordered batch including clipped edge tiles");
        byte[] batch = DesktopRegions.Encode(canvas, width, height, false, changes.Tiles);
        format = format with { RegionReset = false, FrameId = 2 };
        check(decoder.Apply(batch, format).SequenceEqual(canvas) && baseline.All(value => value == 0),
            "a shared region batch reconstructs the complete desktop without mutating displayed frames");
        bool rejected = false;
        try { decoder.Apply(batch, format with { FrameId = 4 }); }
        catch (InvalidDataException) { rejected = true; }
        check(rejected, "a missing region batch requires a fresh full picture");
        canvas.AsSpan().Fill(90);
        check(changes.Dense(canvas, width, height), "full-screen motion exceeds the sparse region budget");

        var host = new Host("", IPAddress.Loopback, true, false, false)
        { videoCapacity = new(DateTimeOffset.UtcNow, 3, [new(854, 480, 2_200_000, 40, 30, false)]) };
        var request = new Request(VideoStream.Operation, Width: 1920, VideoDetail: true, VideoBitrate: 2_200_000);
        using var shared = new SharedFocusStream(host, request, 0);
        var first = shared.Join(regions: true);
        var second = shared.Join(regions: true);
        long cursor = first.Cursor;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        FocusPacket reset;
        do { reset = await Next(); } while (!reset.Format.RegionBatch);
        check(first.Cursor == second.Cursor && reset.Format.RegionReset && reset.RandomAccess &&
            ReferenceEquals(reset, shared.Next(reset.Format.FrameId - 1)), "two compatible viewers receive the same independently decodable region reset");
        var delta = await Next();
        check(delta.Format.RegionBatch && !delta.Format.RegionReset && ReferenceEquals(delta, shared.Next(delta.Format.FrameId - 1)),
            "two compatible viewers reuse the same encoded region delta");
        shared.Join(regions: true);
        check((await Next()).Format.RegionReset, "a late viewer requests one shared full region picture");
        shared.Join();
        var legacy = await Next();
        check(!legacy.Format.RegionBatch && legacy.RandomAccess, "an older viewer switches everyone to one decodable H.264 stream");

        host.videoCapacity = new(DateTimeOffset.UtcNow, 3, []);
        var compatibility = await Next();
        check(compatibility.Format is { FrameRate: 15, Width: 848, Height: 480 }, "the unqualified encoder starts with 480p compatibility");
        long captureTime = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < 5; i++) shared.ObserveFrameWork(100, captureTime);
        var lower = await Next();
        check(lower.Format is { FrameRate: 15, Width: 848, Height: 480 } &&
            lower.Format.SourceBounds == compatibility.Format.SourceBounds,
            "repeated host capture overruns retain the 480p shared profile and source geometry");

        async Task<FocusPacket> Next()
        {
            FocusPacket? next;
            while ((next = shared.Next(cursor)) is null) await Task.Delay(5, deadline.Token);
            cursor = next.Format.FrameId;
            return next;
        }
    }
}
