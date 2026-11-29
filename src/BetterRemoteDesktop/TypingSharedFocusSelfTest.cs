using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    internal static async Task TestTypingSharedFocus()
    {
        int checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }
        const string firstScope = "00000000-0000-4000-8000-000000000001", secondScope = "00000000-0000-4000-8000-000000000002";
        var desktop = DisplayLayout.AllBounds(DisplayLayout.TestPattern);
        var region = new Rectangle(-700, -100, 321, 49);
        Request On(string scope = firstScope, Rectangle? box = null) { var b = box ?? region; return new(FocusVideo.TypingFocus, Text: "on", X: b.X, Y: b.Y, Width: b.Width, CaptureHeight: b.Height, TypingFocusId: scope); }
        Request Off(string scope = firstScope) => new(FocusVideo.TypingFocus, Text: "off", TypingFocusId: scope);

        var tracker = new FocusTracker(); var fixtureOwner = new ControlLease.Session(); var otherOwner = new ControlLease.Session();
        tracker.SetTyping(fixtureOwner, firstScope, region);
        Check(tracker.Enabled && tracker.HasTarget && tracker.Read(DisplayLayout.TestPattern) == region, "typing override supplies a settled shared target without enabling regular FWZ");
        long revision = tracker.TargetRevision; tracker.SetTyping(fixtureOwner, firstScope, region);
        Check(tracker.TargetRevision == revision, "duplicate commit does not rearm the keyframe or restart the encoder");
        Check(!tracker.ClearTyping(otherOwner, firstScope) && !tracker.ClearTyping(fixtureOwner, secondScope), "wrong owner and old keyboard scope cannot clear the selected region");
        tracker.ClearTyping(fixtureOwner, firstScope);
        Check(!tracker.Enabled && tracker.TypingFocusId is null, "closing typing restores an originally disabled regular FWZ state");
        tracker.Enabled = true; tracker.SetTyping(fixtureOwner, firstScope, region); tracker.ClearTyping(fixtureOwner, firstScope);
        Check(tracker.Enabled && tracker.TypingFocusId is null, "closing typing restores an originally enabled regular FWZ state");
        tracker.SetTyping(fixtureOwner, firstScope, region); tracker.Enabled = false;
        Check(!tracker.Enabled && tracker.TypingFocusId is null, "explicit FWZ toggle revokes the temporary typing override");
        tracker.SetTyping(fixtureOwner, firstScope, region); tracker.ValidateTyping(new Rectangle(0, 0, 100, 100));
        Check(!tracker.Enabled && tracker.TypingFocusId is null, "display-layout invalidation clears typing before selecting the shared profile");
        foreach (var box in new[] { new Rectangle(-799, -119, 1, 1), new Rectangle(1279, 719, 1, 1), region })
        {
            var aligned = FocusVideo.AlignTypingCapture(box, desktop, 1920, 1088);
            Check(aligned.Contains(box) && desktop.Contains(aligned) && aligned.Width >= 96 && aligned.Height >= 96,
                "tiny and odd typing boxes retain 96-pixel hardware-decoder padding inside the desktop");
        }
        Check(FocusVideo.AlignTypingCapture(new Rectangle(685, 803, 555, 77), new Rectangle(0, 0, 1920, 1080), 1920, 1088) ==
            new Rectangle(685, 803, 560, 96), "the observed 555x77 text box uses the smallest 16-aligned hardware-compatible 560x96 capture");
        var boundaryHost = new Host("", IPAddress.Loopback, true, false, false);
        boundaryHost.control.Take(fixtureOwner);
        var minimumRequest = On(box: new Rectangle(0, 0, 16, 16));
        foreach (var size in new[] { new Size(95, 96), new Size(96, 95) })
        {
            bool refused = false;
            try { boundaryHost.ApplyTypingFocus(minimumRequest, fixtureOwner, new Rectangle(Point.Empty, size)); }
            catch (ArgumentException) { refused = true; }
            Check(refused && !boundaryHost.focus.Enabled, "production typing handler rejects a desktop axis below the 96-pixel hardware minimum");
        }
        boundaryHost.ApplyTypingFocus(minimumRequest, fixtureOwner, new Rectangle(0, 0, 96, 96));
        Check(boundaryHost.focus.TypingFocusId == firstScope &&
            FocusVideo.AlignTypingCapture(new Rectangle(0, 0, 16, 16), new Rectangle(0, 0, 96, 96), 1920, 1088) == new Rectangle(0, 0, 96, 96),
            "production typing handler accepts the exact 96-pixel desktop boundary with a padded 16-pixel selection");
        boundaryHost.ApplyTypingFocus(Off(), fixtureOwner, default);
        Check(!boundaryHost.focus.Enabled && boundaryHost.focus.TypingFocusId is null, "scoped off cleanup remains valid without capture bounds");

        string root = Path.Combine(Path.GetTempPath(), "brd-shared-typing-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        Task? hosting = null;
        try
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
            var identity = Identity.Create(root, port);
            var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            var host = new Host(root, IPAddress.Loopback, true, false, false) { typingSharedFocusTest = true };
            hosting = host.Run(stop.Token);
            await using var primary = await Remote.Open(connection, timeout.Token);
            await using var observer = await Remote.Open(connection, timeout.Token);
            Check(primary.SupportsTypingSharedFocus && observer.SupportsTypingSharedFocus, "authenticated TLS hello advertises shared typing-focus capability");
            var credential = TransferResumeStore.Owner(identity.Token);
            ControlLease.Session owner, watcher;
            var account = new ControlAccount(new Uri("https://fixture.invalid"), "Fixture owner");
            lock (host.inputGate)
            {
                owner = host.viewerRegistry.Attach(primary.ViewerLink, credential); host.viewerRegistry.Detach(owner);
                watcher = host.viewerRegistry.Attach(observer.ViewerLink, credential); host.viewerRegistry.Detach(watcher);
                host.control.Take(owner, account);
            }
            async Task Reject(Remote wire, Request request, string label)
            {
                bool refused = false;
                try { await wire.Call(request, timeout.Token); } catch (InvalidOperationException) { refused = true; }
                Check(refused, label);
            }
            await Reject(observer, On(), "passive authenticated viewer cannot focus the shared encoder");
            await Reject(primary, On() with { TypingFocusId = "bad-scope" }, "malformed keyboard scope is refused");
            await Reject(primary, On() with { Width = 1921 }, "oversized typing region is refused before shared-state mutation");
            await Reject(primary, On() with { X = int.MaxValue }, "overflowing typing coordinates are refused");
            await Reject(primary, On() with { Y = 719 }, "typing region extending beyond the desktop is refused");
            Check(!host.focus.Enabled && host.typingSlots.CurrentCount == 4, "rejections allocate no separate preview stream or capture slots");

            await using var firstVideo = await Remote.Open(connection, timeout.Token);
            await firstVideo.BeginVideo(timeout.Token, 640, 550_000, codecs: ["h264"], viewerLink: primary.ViewerLink);
            await using var secondVideo = await Remote.Open(connection, timeout.Token);
            await secondVideo.BeginVideo(timeout.Token, 640, 550_000, codecs: ["h264"], viewerLink: observer.ViewerLink);
            using var firstDecoder = new FocusVideoSelfTest.Decoder(); using var secondDecoder = new FocusVideoSelfTest.Decoder();
            long firstSequence = 0, secondSequence = 0;
            async Task<(VideoFormat Format, byte[] Packet)> Read(Remote wire, bool first)
            {
                var format = await wire.ReadFocusFormat(timeout.Token); format.Validate();
                var frame = await wire.ReadVideoFrame(timeout.Token);
                long sequence = first ? ++firstSequence : ++secondSequence;
                (first ? firstDecoder : secondDecoder).Decode(format, frame.Data, sequence);
                await wire.AcknowledgeVideo(sequence, timeout.Token);
                return (format, frame.Data);
            }
            async Task<VideoFormat> Match(Func<VideoFormat, bool> accept)
            {
                var pair = await Task.WhenAll(Read(firstVideo, true), Read(secondVideo, false));
                var a = pair[0]; var b = pair[1];
                for (int attempt = 0; attempt < 100; attempt++)
                {
                    if (a.Format.FrameId < b.Format.FrameId) a = await Read(firstVideo, true);
                    else if (b.Format.FrameId < a.Format.FrameId) b = await Read(secondVideo, false);
                    else if (accept(a.Format) && accept(b.Format))
                    {
                        Check(a.Format.Epoch == b.Format.Epoch && a.Packet.SequenceEqual(b.Packet), "both viewers receive the identical shared encoded access unit and epoch");
                        return a.Format;
                    }
                    else { pair = await Task.WhenAll(Read(firstVideo, true), Read(secondVideo, false)); a = pair[0]; b = pair[1]; }
                }
                throw new InvalidOperationException("Shared typing viewers did not reach the requested state.");
            }
            var normal = await Match(f => !f.TypingPreview && !f.Focused);
            SharedFocusStream shared; lock (host.focusStreamsGate) shared = host.sharedVideo!;
            await primary.Call(On(), timeout.Token);
            var typed = await Match(f => f.TypingFocusId == firstScope && f.SourceBounds.Contains(region));
            Check(typed.TypingPreview && typed.Focused && typed.FocusVideo && typed.Epoch > normal.Epoch,
                "primary wire changes both existing viewers to one shared typing crop and fresh decoding epoch");
            Check(typed.Width == typed.SourceWidth && typed.Height == typed.SourceHeight && typed.SourceBounds == FocusVideo.AlignTypingCapture(region, desktop, 1920, 1088),
                "shared typing frame keeps native text pixels with bounded H264 alignment padding");
            Check(ReferenceEquals(shared, host.sharedVideo) && shared.Viewers == 2 && host.typingSlots.CurrentCount == 4,
                "typing reuses the existing shared stream with exactly two subscriptions and zero extra typing streams");
            lock (host.focusStreamsGate)
                Check(shared.HasScreenshotKeyframe(firstScope), "typing activation uses the existing screenshot-sourced boosted random-access keyframe");
            await primary.Call(On(secondScope, new Rectangle(100, 200, 320, 16)), timeout.Token);
            var moved = await Match(f => f.TypingFocusId == secondScope && f.SourceBounds.Contains(new Rectangle(100, 200, 320, 16)));
            Check(moved.SourceHeight == 96 && moved.Epoch > typed.Epoch, "small committed text row refreshes both decoders through the same hardware-compatible encoder path");
            await primary.Call(Off(firstScope), timeout.Token);
            Check(host.focus.TypingFocusId == secondScope, "delayed close from the previous keyboard opening leaves the newer shared target intact");
            await primary.Call(Off(secondScope), timeout.Token);
            var restored = await Match(f => !f.TypingPreview && !f.Focused);
            Check(restored.SourceBounds == normal.SourceBounds && ReferenceEquals(shared, host.sharedVideo), "keyboard dismissal restores normal video on both existing subscriptions");
            lock (host.inputGate) host.focus.Enabled = true;
            await primary.Call(On(), timeout.Token); await primary.Call(Off(), timeout.Token);
            Check(host.focus.Enabled && host.focus.TypingFocusId is null, "wire close preserves regular FWZ that was active before keyboard opening");
            await primary.Call(On(), timeout.Token);
            lock (host.inputGate) host.control.Ask(watcher, account, host.ReleaseHandoffInputs);
            Check(host.control.Owner == watcher && host.focus.TypingFocusId is null && host.focus.Enabled,
                "same-account controller handoff clears only the outgoing typing override and restores prior FWZ");
            await observer.Call(On(secondScope), timeout.Token);
            await primary.Call(Off(), timeout.Token);
            Check(host.focus.TypingFocusId == secondScope, "old controller's delayed cleanup cannot clear the new controller's typing target");
            lock (host.inputGate) host.ReleaseControl(watcher);
            Check(!host.focus.Enabled && host.focus.TypingFocusId is null, "controller release clears typing and follows existing shared-FWZ release behavior");
            lock (host.inputGate)
            {
                host.control.Take(owner); host.ApplyTypingFocus(On(), owner, desktop);
                owner.Activity = Stopwatch.GetTimestamp() - 16L * Stopwatch.Frequency;
                host.ExpireControl();
            }
            Check(host.control.Owner is null && !host.focus.Enabled && host.focus.TypingFocusId is null, "actual control lease expiry clears the shared typing override");
            lock (host.inputGate) { host.control.Take(owner); host.ApplyTypingFocus(On(), owner, desktop); host.ResetDesktopInput(); }
            Check(host.control.Owner is null && !host.focus.Enabled && host.focus.TypingFocusId is null, "desktop revocation removes shared typing focus and controller together");
            lock (host.inputGate) { host.control.Take(owner); host.ApplyTypingFocus(On(), owner, desktop); }
            await primary.DisposeAsync();
            var disconnected = Stopwatch.StartNew();
            while (host.control.Owner == owner && disconnected.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(10, timeout.Token);
            Check(host.control.Owner is null && !host.focus.Enabled && host.focus.TypingFocusId is null, "closing the authenticated primary wire releases its controller and shared typing target");
            Check(host.typingSlots.CurrentCount == 4 && ReferenceEquals(shared, host.sharedVideo), "all shared focus transitions leave legacy preview slots unused and shared stream identity unchanged");
            Console.WriteLine($"Shared typing focus tests passed: {checks}. Synthetic TLS and shared H264 only; no desktop capture or input.");
        }
        finally
        {
            stop.Cancel(); if (hosting is not null) try { await hosting; } catch (OperationCanceledException) { }
            if (Directory.Exists(root) && Path.GetFileName(root).StartsWith("brd-shared-typing-", StringComparison.Ordinal) &&
                Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath())) Directory.Delete(root, true);
        }
    }
}
