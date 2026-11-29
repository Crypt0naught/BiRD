using System.Diagnostics;

namespace BetterRemoteDesktop;

internal static class FocusVideoSelfTest
{
    internal static void RunLocal()
    {
        Check(Viewer.PictureZoomShortcut(Keys.Control | Keys.Oemplus) == 1 &&
            Viewer.PictureZoomShortcut(Keys.Control | Keys.Shift | Keys.Oemplus) == 1 &&
            Viewer.PictureZoomShortcut(Keys.Control | Keys.Add) == 1 &&
            Viewer.PictureZoomShortcut(Keys.Control | Keys.OemMinus) == -1 &&
            Viewer.PictureZoomShortcut(Keys.Control | Keys.Subtract) == -1 &&
            Viewer.PictureZoomShortcut(Keys.Control | Keys.Alt | Keys.Add) == 0 &&
            Viewer.PictureZoomShortcut(Keys.Add) == 0,
            "shared picture zoom recognizes keyboard and numpad shortcuts while leaving other remote keys alone");
        Check(new[] { Keys.Oemplus, Keys.Shift | Keys.Oemplus, Keys.Add, Keys.OemMinus, Keys.Subtract }
            .All(key => Viewer.PictureZoomShortcut(Keys.Control | key, fullScreen: true) == 0),
            "Fullscreen leaves Ctrl+Plus and Ctrl+Minus for remote keyboard input");
        bool installContext = WindowsFormsSynchronizationContext.AutoInstall;
        try
        {
            WindowsFormsSynchronizationContext.AutoInstall = false;
            using var viewer = new Viewer(new Connection("127.0.0.1", 1, "", ""), "Zoom fixture", tabbed: true);
            viewer.SetWorkspaceFullScreen(true);
            viewer.ApplyPictureZoomResult(System.Text.Json.JsonSerializer.SerializeToElement(new { applied = false }));
            Check(viewer.IsFullScreen, "an unapplied zoom step leaves Full Screen active");
            viewer.ApplyPictureZoomResult(System.Text.Json.JsonSerializer.SerializeToElement(new { applied = true }));
            Check(!viewer.IsFullScreen, "accepted shared picture zoom turns off the initiating viewer's Full Screen toggle");
        }
        finally { WindowsFormsSynchronizationContext.AutoInstall = installContext; }
        var layout = new DisplayLayout(DisplayLayout.TestPattern, "test-left");
        var zoom = new SharedPictureZoom();
        var anchor = new Point(-400, 160);
        Check(!zoom.Adjust(layout, -1, anchor) && zoom.Revision == 0, "zoom out at the fitted view leaves the display unchanged");
        Check(zoom.Adjust(layout, 1, anchor) && zoom.Region is { } crop &&
            layout.Bounds.Contains(crop) && crop.Contains(anchor) && crop.Width < layout.Bounds.Width,
            "shared zoom anchors in physical pixels on a monitor with a negative origin");
        var initial = zoom.Region!.Value;
        var outside = zoom.Move(new Point(initial.Right + 100, initial.Top - 10), layout.Monitors);
        Check(initial.Contains(outside.Point) && outside.Pan is null, "pointer input outside the displayed crop is bounded without panning");
        var edge = new Point(initial.Right - 1, initial.Top + initial.Height / 2);
        var pan = zoom.Move(edge, layout.Monitors);
        Check(pan.Pan is { } next && next.X > initial.X && next.Size == initial.Size &&
            next.Contains(pan.Point) && pan.Point.X == next.Right - 1 && layout.Bounds.Contains(next),
            "reaching an edge pans within the display while the pointer stays at the same visible edge");
        long beforePan = zoom.Revision;
        zoom.Pan(pan.Pan!.Value);
        Check(zoom.Revision > beforePan && zoom.Adjust(layout, -1, pan.Point) && zoom.Revision == 0 && zoom.Region is null,
            "panning changes the input revision and zooming out restores the fitted view");
        zoom.Adjust(layout, 1, anchor);
        zoom.Validate([DisplayLayout.TestPattern[0]]);
        Check(zoom.Region is null, "removing the zoomed display clears the shared crop");

        var tracker = new FocusTracker { Enabled = true };
        var parent = new Rectangle(-700, -100, 700, 500);
        var dialog = new Rectangle(-500, 50, 320, 240);
        long At(int ms) => (long)(ms / 1000.0 * Stopwatch.Frequency);
        Check(tracker.Observe(null, At(0)) is null && tracker.Enabled, "no window keeps FWZ enabled");
        Check(tracker.Observe(parent, At(10)) == parent, "first active window snaps immediately");
        Check(tracker.Observe(dialog, At(20)) == parent, "transient focus does not flicker");
        Check(tracker.Observe(dialog, At(150)) == dialog, "dialog becomes the focused view");
        Check(tracker.Observe(parent, At(160)) == dialog && tracker.Observe(parent, At(290)) == parent,
            "closing a dialog returns to the foreground parent");
        Check(tracker.Observe(null, At(300)) == parent && tracker.Observe(null, At(430)) is null && tracker.Enabled,
            "desktop fallback leaves FWZ enabled");
        Check(tracker.Observe(dialog, At(440)) == dialog, "next active window resumes zoom after desktop fallback");
        tracker.Enabled = false;
        Check(!tracker.Enabled, "explicit disable turns FWZ off");

        var identity = new FocusTracker { Enabled = true };
        identity.Observe(parent, At(0), 1);
        long revision = identity.TargetRevision;
        identity.Observe(parent, At(10), 2);
        Check(identity.TargetRevision == revision, "transient same-size focus does not trigger a burst");
        identity.Observe(parent, At(140), 2);
        Check(identity.TargetRevision > revision, "same-size window switch changes the settled target");
        revision = identity.TargetRevision;
        identity.Observe(dialog, At(150), 2);
        identity.Observe(dialog, At(280), 2);
        Check(identity.TargetRevision == revision, "moving or resizing one window does not continually restart boosts");

        var boost = new FocusClarityBoost();
        Check(boost.Update(true, true, 1, 3_000_000) && boost.Bitrate(3_000_000) == 6_000_000,
            "FWZ activation doubles the initial keyframe budget");
        Check(!boost.Update(true, true, 1, 3_000_000) && boost.Active,
            "unchanged focus preserves one pending keyframe without stacking");
        boost.CompleteKeyframe();
        Check(boost.Bitrate(3_000_000) == 3_000_000 && !boost.Update(true, true, 1, 3_000_000),
            "the next frame immediately uses the normal profile and cannot rearm the same target");
        Check(boost.Update(true, true, 2, 900_000) && boost.Bitrate(900_000) == 1_800_000,
            "a new window boosts its keyframe relative to the current adaptive budget");
        boost.Update(true, true, 3, 900_000);
        Check(boost.Bitrate(900_000) == 1_800_000, "rapid switches replace the target without multiplying the bitrate");
        boost.CompleteKeyframe();
        Check(boost.Bitrate(900_000) == 900_000, "rapid switches still consume only one keyframe budget");
        boost.Update(true, true, 4, 3_000_000);
        boost.Cancel();
        Check(boost.Bitrate(2_200_000) == 2_200_000 && !boost.Update(true, true, 4, 2_200_000),
            "screenshot-priority cancellation stays cancelled for the current target");
        boost.Update(true, true, 5, 3_000_000);
        boost.Update(true, false, 6, 3_000_000);
        Check(boost.Bitrate(3_000_000) == 3_000_000, "desktop fallback cancels the pending window boost");
        boost.Update(true, true, 7, 5_000_000);
        Check(boost.Bitrate(5_000_000) == 6_000_000, "keyframe boost has a six-megabit ceiling");
        boost.Update(false, true, 7, 3_000_000);
        Check(boost.Bitrate(3_000_000) == 3_000_000, "disabling FWZ cancels immediately");
        var priority = new ScreenshotVideoPriority();
        using var firstPriority = priority.Begin(At(100));
        Check(priority.IsActive(At(2000)), "screenshot priority remains active throughout a transfer");
        using var secondPriority = priority.Begin(At(1000));
        firstPriority.Dispose();
        Check(priority.IsActive(At(2000)), "one completed screenshot does not cancel another concurrent CLI transfer");
        secondPriority.Dispose();
        Check(!priority.IsActive(At(2100)), "completion or failure restores the video profile");
        using var expiredPriority = priority.Begin(At(100));
        Check(!priority.IsActive(At(120100)), "a hung clipboard operation cannot leave video reduced indefinitely");

        foreach (var region in new[] { parent, dialog })
        {
            using var capture = new VideoCapture(true, 640, DisplayLayout.All, region: region);
            var format = capture.Format with { FocusVideo = true, Focused = true, Epoch = 1 };
            format.Validate();
            Check(format.SourceBounds == region && capture.Grab(1) is not null, "host captures the crop before encoding");
            Check(Viewer.MapPoint(new Point(format.Width / 2, format.Height / 2),
                new Size(format.Width, format.Height), format) is { } point && region.Contains(point),
                "negative-origin crop maps pointer into the source window");
        }
        bool rejected = false;
        try { (new VideoFormat(320, 240, 320, 240, 100000, 0)
            { FocusVideo = true, Focused = true, Monitors = DisplayLayout.TestPattern, Monitor = DisplayLayout.All }).Validate(); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "crop outside desktop rejected");

        var screen = DisplayLayout.AllBounds(DisplayLayout.TestPattern);
        foreach (var window in new[] { new Rectangle(0, 0, 1115, 532), new Rectangle(165, 188, 1115, 532), parent, dialog })
        {
            var aligned = FocusVideo.AlignCapture(window, screen, VideoFormat.DetailWidth, VideoFormat.DetailHeight);
            Check(aligned.Contains(window) && screen.Contains(aligned), "native FWZ alignment preserves every window pixel inside the desktop");
            Check(FocusVideo.AlignCapture(aligned, screen, VideoFormat.DetailWidth, VideoFormat.DetailHeight) == aligned,
                "aligned crop stays stable while dragging");
            using var capture = new VideoCapture(true, VideoFormat.DetailWidth, DisplayLayout.All,
                maxHeight: VideoFormat.DetailHeight, region: aligned);
            var format = capture.Format with { FocusVideo = true, Focused = true };
            format.Validate();
            Check(format.Width == aligned.Width && format.Height == aligned.Height && capture.Grab(1) is not null,
                "fitting FWZ windows retain native pixels without encoder alignment resampling");
            var point = new Point(window.Left - aligned.Left + 10, window.Top - aligned.Top + 10);
            Check(Viewer.MapPoint(point, aligned.Size, format) == new Point(window.Left + 10, window.Top + 10),
                "native crop margins preserve input mapping at desktop edges and negative origins");
        }
        var oversized = new Rectangle(0, 0, 1280, 720);
        Check(FocusVideo.AlignCapture(oversized, screen, 640, 480) == oversized,
            "oversized windows keep bounded scaling rather than being cropped");
        var unalignedDesktop = new Rectangle(0, 0, 1115, 532);
        Check(FocusVideo.AlignCapture(unalignedDesktop, unalignedDesktop, 1920, 1088) == unalignedDesktop,
            "alignment never extends outside the desktop when no margin is available");

    }

    internal static async Task Run(Connection connection, CancellationToken ct)
    {
        RunLocal();
        var setup = new VideoSessionSetup { EnableFocusVideo = true };
        var first = await setup.OpenVideo(connection, 640, 550_000, null, ct);
        await using var firstVideo = first.Video;
        var second = await setup.OpenVideo(connection, 640, 550_000, null, ct);
        await using var secondVideo = second.Video;
        Check(first.Format.FocusVideo && second.Format.FocusVideo, "new viewers negotiate dynamic metadata");
        long firstSequence = 0, secondSequence = 0;
        using var firstDecoder = new Decoder();
        using var secondDecoder = new Decoder();
        var left = await Read(firstVideo, ++firstSequence, firstDecoder);
        var right = await Read(secondVideo, ++secondSequence, secondDecoder);
        int matched = 0;
        for (int attempt = 0; attempt < 12 && matched < 3; attempt++)
        {
            if (left.Format.FrameId < right.Format.FrameId) left = await Read(firstVideo, ++firstSequence, firstDecoder);
            else if (right.Format.FrameId < left.Format.FrameId) right = await Read(secondVideo, ++secondSequence, secondDecoder);
            else
            {
                Check(left.Format.Epoch == right.Format.Epoch && left.Data.SequenceEqual(right.Data),
                    "both viewers receive the same encoded access unit");
                matched++;
                if (matched < 3)
                {
                    left = await Read(firstVideo, ++firstSequence, firstDecoder);
                    right = await Read(secondVideo, ++secondSequence, secondDecoder);
                }
            }
        }
        Check(matched == 3, "shared stream stays synchronized across multiple frames");

        async Task<(VideoFormat Format, byte[] Data)> Read(Remote remote, long sequence, Decoder decoder)
        {
            var format = await remote.ReadFocusFormat(ct);
            format.Validate();
            var (packet, _, _) = await remote.ReadVideoFrame(ct);
            decoder.Decode(format, packet, sequence);
            await remote.AcknowledgeVideo(sequence, ct);
            return (format, packet);
        }
    }

    internal sealed class Decoder : IDisposable
    {
        private MediaFoundationVideoCodec? codec;
        private long epoch = -1, decoderSequence;
        internal int DeferredOutputFrames => codec?.DeferredOutputFrames ?? 0;
        internal byte[] Decode(VideoFormat format, byte[] packet, long sequence)
        {
            if (epoch != format.Epoch)
            {
                codec?.Dispose();
                codec = new MediaFoundationVideoCodec(format.Width, format.Height, encode: false, frameRate: format.FrameRate);
                epoch = format.Epoch;
                decoderSequence = 0;
            }
            var pixels = codec!.ConvertFrame(packet, ++decoderSequence);
            Check(pixels is not null && pixels.Length == format.Width * format.Height * 3 / 2,
                $"each subscriber can decode its stream, including join keyframes (epoch {format.Epoch}, frame {format.FrameId}, {format.FrameRate} FPS, pixels {pixels?.Length}, encoder {format.Encoder}, bytes {packet.Length})");
            return pixels!;
        }
        public void Dispose() => codec?.Dispose();
    }
    internal static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FWZ test failed: " + name);
    }
}
public sealed partial class Host
{
    internal static async Task TestSharedFocus()
    {
        var host = new Host("", System.Net.IPAddress.Loopback, true, false, false);
        using var shared = new SharedFocusStream(host, new Request(VideoStream.Operation, Width: 640, VideoBitrate: 550_000), 0);
        var first = shared.Join();
        using var firstDecoder = new FocusVideoSelfTest.Decoder();
        using var secondDecoder = new FocusVideoSelfTest.Decoder();
        var packet = await Next(first.Cursor);
        firstDecoder.Decode(packet.Format, packet.Data, 1);
        var second = shared.Join();
        var joined = await Next(second.Cursor);
        var same = await Next(packet.Format.FrameId);
        Check(ReferenceEquals(joined, same), "compatible viewers reuse one immutable encoded packet");
        Check(joined.Format.Epoch > packet.Format.Epoch, "joining starts a fresh keyframe for both subscribers");
        firstDecoder.Decode(joined.Format, joined.Data, 2);
        secondDecoder.Decode(same.Format, same.Data, 1);

        host.focus.Enabled = true; // Synthetic host has no active window.
        var desktop = await Next(joined.Format.FrameId);
        Check(desktop.Format.Focused && host.focus.Enabled && desktop.Format.SourceBounds == DisplayLayout.AllBounds(DisplayLayout.TestPattern),
            "no active window streams the full desktop without disabling FWZ");
        desktop.Format.Validate();
        firstDecoder.Decode(desktop.Format, desktop.Data, 3);
        secondDecoder.Decode(desktop.Format, desktop.Data, 2);
        Check(desktop.Format.Epoch > joined.Format.Epoch, "changing crop dimensions resets both decoders");
        host.focus.Enabled = false;
        var normal = await Next(desktop.Format.FrameId);
        Check(!normal.Format.Focused && normal.Format.SourceBounds == DisplayLayout.TestPattern[0].Bounds,
            "explicit disable restores the selected monitor");
        firstDecoder.Decode(normal.Format, normal.Data, 4);
        secondDecoder.Decode(normal.Format, normal.Data, 3);
        using (var wire = new MemoryStream())
        {
            await Wire.Write(wire, normal.Format, CancellationToken.None);
            await VideoStream.WritePacket(wire, normal.Data, normal.Bitrate, normal.Timestamp, CancellationToken.None);
            wire.Position = 0;
            var metadata = await Wire.Read<VideoFormat>(wire, 65536, CancellationToken.None);
            var (bytes, _, _) = await VideoStream.ReadPacket(wire, CancellationToken.None);
            Check(metadata == normal.Format || (metadata.SourceBounds == normal.Format.SourceBounds && metadata.FrameId == normal.Format.FrameId),
                "frame metadata round trips through wire framing");
            Check(bytes.SequenceEqual(normal.Data), "encoded packet framing round trips");
        }
        long cursor = normal.Format.FrameId;
        long healthySequence = 4;
        for (int i = 0; i < 18; i++)
        {
            var advanced = await Next(cursor); cursor = advanced.Format.FrameId;
            firstDecoder.Decode(advanced.Format, advanced.Data, ++healthySequence);
        }
        var caughtUp = await Next(normal.Format.FrameId);
        Check(caughtUp.RandomAccess && caughtUp.Format.FrameId > normal.Format.FrameId + 1,
            "a lagging subscriber skips its evicted backlog only at a verified random-access packet");
        Check(caughtUp.Format.Epoch == normal.Format.Epoch,
            "subscriber catch-up retains the shared encoder and decoder epoch");
        secondDecoder.Decode(caughtUp.Format, caughtUp.Data, 4);
        if (caughtUp.Format.FrameId > cursor)
        { firstDecoder.Decode(caughtUp.Format, caughtUp.Data, ++healthySequence); cursor = caughtUp.Format.FrameId; }
        var followUp = await Next(cursor);
        firstDecoder.Decode(followUp.Format, followUp.Data, ++healthySequence);
        secondDecoder.Decode(followUp.Format, followUp.Data, 5);
        Check(followUp.Format.Epoch == normal.Format.Epoch,
            "both healthy and caught-up decoders continue with the same reference chain");

        var layout = new DisplayLayout(DisplayLayout.TestPattern, null);
        lock (host.inputGate) host.pictureZoom.Adjust(layout, 1, new Point(640, 360));
        var zoomed = await Next(followUp.Format.FrameId);
        zoomed.Format.Validate();
        Check(zoomed.Format.PictureZoomRevision > 0 && zoomed.Format.SourceBounds == host.pictureZoom.Region &&
            ReferenceEquals(zoomed, await Next(followUp.Format.FrameId)), "both viewers receive the same shared picture zoom crop");
        firstDecoder.Decode(zoomed.Format, zoomed.Data, ++healthySequence);
        secondDecoder.Decode(zoomed.Format, zoomed.Data, 6);
        Rectangle zoomRegion = zoomed.Format.SourceBounds;
        lock (host.inputGate)
        {
            var edge = new Point(zoomRegion.Right - 1, zoomRegion.Top + zoomRegion.Height / 2);
            host.pictureZoom.Pan(host.pictureZoom.Move(edge, layout.Monitors).Pan!.Value);
        }
        var panned = await Next(zoomed.Format.FrameId);
        panned.Format.Validate();
        Check(panned.Format.Epoch == zoomed.Format.Epoch && panned.Format.SourceBounds.X > zoomRegion.X &&
            panned.Format.PictureZoomRevision > zoomed.Format.PictureZoomRevision &&
            ReferenceEquals(panned, await Next(zoomed.Format.FrameId)), "edge pan moves both viewers without restarting their decoder");
        firstDecoder.Decode(panned.Format, panned.Data, ++healthySequence);
        secondDecoder.Decode(panned.Format, panned.Data, 7);
        lock (host.inputGate) host.pictureZoom.Clear();
        var reset = await Next(panned.Format.FrameId);
        Check(reset.Format.PictureZoomRevision == 0 && reset.Format.SourceBounds == layout.Bounds,
            "leaving shared picture zoom restores the selected monitor for both viewers");

        foreach (bool cloud in new[] { false, true })
        {
            var readingHost = new Host("", System.Net.IPAddress.Loopback, true, false, false);
            var request = new Request(VideoStream.Operation, Width: cloud ? 1600 : 1920,
                VideoDetail: true, VideoFast: !cloud, VideoRelay30: cloud, VideoHighBandwidth: cloud);
            using var readingStream = new SharedFocusStream(readingHost, request, 0);
            using var readingDecoder = new FocusVideoSelfTest.Decoder();
            long readingSequence = 0;
            readingHost.focus.Enabled = true;
            var reading = await NextReading(0);
            Check(reading.Format is { Focused: true, Width: 1920, FrameRate: 15 } && reading.Bitrate == 6_000_000,
                "FWZ selects full detail with a temporary burst on direct and cloud routes");
            readingDecoder.Decode(reading.Format, reading.Data, ++readingSequence);
            long readingCursor = reading.Format.FrameId;
            Check(reading.BoostedKeyframe, "the activation keyframe is the boosted frame");
            var settled = await NextReading(readingCursor);
            readingCursor = settled.Format.FrameId;
            readingDecoder.Decode(settled.Format, settled.Data, ++readingSequence);
            Check(settled.Bitrate == 3_000_000 && !settled.BoostedKeyframe && settled.Format.Epoch == reading.Format.Epoch,
                "the very next frame restores bitrate without a decoder reset");
            readingHost.focus.Observe(new Rectangle(0, 0, 640, 480), Stopwatch.GetTimestamp(), 1);
            var reboosted = await NextReading(readingCursor);
            readingCursor = reboosted.Format.FrameId;
            readingDecoder.Decode(reboosted.Format, reboosted.Data, ++readingSequence);
            Check(reboosted.Bitrate == 6_000_000 && reboosted.ScreenshotKeyframe && reboosted.BoostedKeyframe,
                "a settled new target rearms the burst and sources its keyframe through screenshot capture");
            using var copyPriority = readingHost.screenshotVideoPriority.Begin(Stopwatch.GetTimestamp());
            var copying = await NextReading(readingCursor);
            readingCursor = copying.Format.FrameId;
            readingDecoder.Decode(copying.Format, copying.Data, ++readingSequence);
            Check(copying.Bitrate == ScreenshotVideoPriority.VideoBitrate && copying.Format.Epoch == reboosted.Format.Epoch,
                "screenshot priority lowers follow-up video without changing the crop or decoder");
            copyPriority.Dispose();
            var copied = await NextReading(readingCursor);
            readingCursor = copied.Format.FrameId;
            readingDecoder.Decode(copied.Format, copied.Data, ++readingSequence);
            Check(copied.Bitrate == 3_000_000 && copied.Format.Epoch > copying.Format.Epoch,
                "screenshot completion restores the saved video rate with a fresh picture on direct and cloud routes");
            var laterViewer = readingStream.Join();
            var joinedFocus = await NextReading(laterViewer.Cursor);
            readingCursor = joinedFocus.Format.FrameId;
            using (var laterDecoder = new FocusVideoSelfTest.Decoder())
                laterDecoder.Decode(joinedFocus.Format, joinedFocus.Data, 1);
            Check(joinedFocus.ScreenshotKeyframe && joinedFocus.Bitrate == 3_000_000,
                "joining a focused stream starts with a screenshot-sourced keyframe without rearming the boost");
            readingHost.focus.Enabled = false;
            var restored = await NextReading(readingCursor);
            Check(!restored.Format.Focused && restored.Format.FrameRate == (cloud ? 30 : 60),
                "leaving FWZ restores the normal route's motion cadence");

            async Task<FocusPacket> NextReading(long after)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (true)
                {
                    var value = readingStream.Next(after);
                    if (value is not null && value.Format.Focused == readingHost.focus.Enabled)
                    {
                        // Exercise the packet limits the Viewer derives from each
                        // frame's metadata, not only direct encoder/decoder calls.
                        using var wire = new MemoryStream();
                        await Wire.Write(wire, value.Format, timeout.Token);
                        await VideoStream.WritePacket(wire, value.Data, value.Bitrate, value.Timestamp, timeout.Token);
                        wire.Position = 0;
                        var metadata = await Wire.Read<VideoFormat>(wire, 65536, timeout.Token);
                        metadata.Validate();
                        var received = await VideoStream.ReadPacket(wire, timeout.Token,
                            metadata.FrameRate == 60, metadata.Timed, metadata.ExtendedBandwidth);
                        Check(received.Bitrate == value.Bitrate && received.Data.SequenceEqual(value.Data),
                            "boost, steady-state and screenshot-priority packets satisfy Viewer framing limits");
                        return value;
                    }
                    if (value is not null) after = value.Format.FrameId;
                    await Task.Delay(20, timeout.Token);
                }
            }
        }

        var startupHost = new Host("", System.Net.IPAddress.Loopback, true, false, false);
        startupHost.focus.Enabled = true;
        using (var startup = new SharedFocusStream(startupHost,
            new Request(VideoStream.Operation, Width: 1920, VideoBitrate: 3_000_000), 0))
        {
            long startupCursor = startup.Join().Cursor;
            using var startupDecoder = new FocusVideoSelfTest.Decoder();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            for (int index = 0; index < 2; index++)
            {
                FocusPacket? delivered;
                while ((delivered = startup.Next(startupCursor)) is null) await Task.Delay(10, deadline.Token);
                startupCursor = delivered.Format.FrameId;
                startupDecoder.Decode(delivered.Format, delivered.Data, index + 1);
                Check(delivered.Bitrate == (index == 0 ? 6_000_000 : 3_000_000) && delivered.BoostedKeyframe == (index == 0),
                    "starting with FWZ enabled reserves the boost for the first delivered keyframe only");
            }
        }

        var interactive = new Host("", System.Net.IPAddress.Loopback, false, false, false);
        var owner = new ControlLease.Session();
        var observer = new ControlLease.Session();
        interactive.control.Take(owner);
        interactive.Handle(new Request(FocusVideo.Toggle, Text: "on"), owner, null);
        bool observerRejected = false;
        try { interactive.Handle(new Request(FocusVideo.Toggle, Text: "off"), observer, null); }
        catch (InvalidOperationException) { observerRejected = true; }
        Check(observerRejected && interactive.focus.Enabled, "passive viewer cannot change shared focus");
        interactive.ReleaseControl(owner);
        Check(!interactive.focus.Enabled, "control release cleans up shared focus");
        interactive.control.Take(owner);
        interactive.Handle(new Request(FocusVideo.Toggle, Text: "on"), owner, null);
        interactive.ResetDesktopInput();
        Check(!interactive.focus.Enabled && interactive.control.Owner is null, "desktop changes revoke focus and control together");

        async Task<FocusPacket> Next(long after)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (true)
            {
                if (shared.Next(after) is { } value) return value;
                await Task.Delay(20, timeout.Token);
            }
        }
        static void Check(bool condition, string description) => FocusVideoSelfTest.Check(condition, description);
    }
}
