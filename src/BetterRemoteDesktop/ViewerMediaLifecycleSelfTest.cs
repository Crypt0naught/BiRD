using System.Net;
using System.Net.Sockets;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    // No Viewer/Form, local cursor, input injection, real clipboard or audio
    // device. The real TLS Host sends its synthetic encoded desktop packets.
    internal static async Task TestViewerMediaLifecycle()
    {
        string fixture = Path.Combine(Path.GetTempPath(), "bird-media-fixture-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        Task? hosting = null;
        var tabs = new List<MediaFixtureTab>();
        try
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
            var identity = Identity.Create(fixture, port);
            var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            var host = new Host(fixture, IPAddress.Loopback, true, false, false) { DesktopTestSource = () => "Default" };
            hosting = host.Run(stop.Token);
            for (int i = 0; i < 2; i++)
            {
                var setup = new VideoSessionSetup();
                var session = await setup.OpenInput(connection, timeout.Token);
                tabs.Add(new MediaFixtureTab(session, timeout.Token));
            }
            var first = tabs[0]; var second = tabs[1];
            Check(!first.Session.HasVideo && !second.Session.HasVideo && host.videoSlot.CurrentCount == 16,
                "authenticated hidden connections open no video subscription or decoder");
            // Assign a fixture-only lease directly: never execute the native
            // input Claim path, even on this synthetic Host.
            ControlLease.Session owner;
            lock (host.inputGate)
            {
                owner = host.viewerRegistry.Attach(first.Session.Input.ViewerLink, TransferResumeStore.Owner(identity.Token));
                host.viewerRegistry.Detach(owner);
                host.control.Take(owner);
            }
            first.AudioIntent = true;
            first.Lifetime.SetVisible(true); second.Lifetime.SetVisible(true);
            foreach (var tab in tabs) tab.Start();
            await Until(() => host.videoSlot.CurrentCount == 14 && first.Frames > 1 && second.Frames > 1);
            Check(first.VideoOpens == 1 && second.VideoOpens == 1,
                "two visible viewers have exactly two real TLS video subscriptions");
            int clipboardGeneration = first.Clipboard.Generation;
            var firstWire = first.Session.Input;
            first.Lifetime.SetVisible(false);
            await Until(() => host.videoSlot.CurrentCount == 15 && first.ActiveVideo == 0);
            Check(!first.Lifetime.HostPollDue(true, true, TimeSpan.FromMilliseconds(500)) &&
                first.Lifetime.HostPollDue(false, true, TimeSpan.FromSeconds(2)),
                "hidden clipboard wakeups do not poll cursor/UI state; the low-rate lease heartbeat stays due");
            int frozen = first.Frames, other = second.Frames;
            for (int i = 0; i < 3; i++)
            {
                var state = await firstWire.Call(new Request(ControlLease.Poll), timeout.Token);
                Check(state.GetProperty("granted").GetBoolean(), "hidden input wire still renews the existing controller lease");
                await Task.Delay(35, timeout.Token);
            }
            Check(first.Frames == frozen && second.Frames > other && first.VideoOpens == 1,
                "hiding one tab closes only its server video slot and stops its frame loop");
            Check(ReferenceEquals(host.control.Owner, owner) && ReferenceEquals(first.Session.Input, firstWire) &&
                first.Clipboard.IsCurrent(clipboardGeneration) && first.AudioIntent && first.RecoveryAttempts == 1,
                "intentional pause preserves authenticated input, clipboard intent, audio intent and lease without transport recovery");
            first.Lifetime.SetVisible(true);
            await Until(() => host.videoSlot.CurrentCount == 14 && first.Frames > frozen);
            Check(first.VideoOpens == 2 && first.MaximumVideo == 1 && ReferenceEquals(host.control.Owner, owner),
                "reactivation opens exactly one new video socket without acquiring control");
            first.Lifetime.SetVisible(true);
            await Task.Delay(75, timeout.Token);
            Check(first.VideoOpens == 2, "repeated activation cannot create a duplicate video reader");
            for (int i = 0; i < 4; i++) { first.Lifetime.SetVisible(false); first.Lifetime.SetVisible(true); }
            await Until(() => first.VideoOpens == 3 && first.ActiveVideo == 1);
            Check(first.MaximumVideo == 1 && first.RecoveryAttempts == 1,
                "rapid tab switches retire the old stream before one replacement and never reconnect the command session");
            first.Lifetime.SetVisible(false);
            await Until(() => first.ActiveVideo == 0);
            using var stale = first.Lifetime.Activity(timeout.Token);
            first.Lifetime.SetVisible(true);
            Check(stale.IsCancellationRequested, "a hidden candidate remains canceled after the tab is visible again");
            first.Lifetime.SetVisible(false);
            await Until(() => first.ActiveVideo == 0);
            int opensBeforeClose = first.VideoOpens;
            await first.Close();
            Check(first.VideoOpens == opensBeforeClose, "closing a suspended connection never opens another video socket");
            using var fatal = new ViewerMediaLifecycle(); fatal.SetVisible(true);
            bool failed = false;
            try { await fatal.Run(_ => throw new IOException("fixture transport failure"), timeout.Token); }
            catch (IOException) { failed = true; }
            Check(failed, "a real visible transport failure escapes video suspension into bounded recovery");
            using (var probeStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
            {
                int probes = 0;
                var saved = connection with { Route = "local-first", Cloud = [new("Fixture", "ws://127.0.0.1:1/relay", "fixture", "fixture")] };
                var routes = new ViewerRouteMigration(saved, proxyConfigured: () => false, delay: (_, ct) =>
                {
                    if (probes != 0) probeStop.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                });
                try
                {
                    await routes.WaitForDirect<VideoSession>(_ => { probes++; throw new ViewerMediaSuspendedException(); }, () => true, probeStop.Token);
                }
                catch (OperationCanceledException) when (probeStop.IsCancellationRequested) { }
                Check(probes == 1 && !routes.CoolingDown,
                    "suspending an in-flight route candidate never records a transport failure or retry backoff");
            }
            using (var minimized = new ViewerMediaLifecycle())
            using (var probeStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
            {
                int waits = 0, probes = 0;
                var manual = new ViewerManualRoutes(); manual.TryRequest("direct");
                var routes = new ViewerRouteMigration(connection, proxyConfigured: () => false, delay: (_, ct) =>
                {
                    if (++waits == 3) probeStop.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                });
                Task<MediaFixtureRoute> Open(Connection _, CancellationToken ct)
                { probes++; return Task.FromResult(new MediaFixtureRoute()); }
                try { await routes.WaitForRoute(Open, () => minimized.Visible, probeStop.Token, manual); }
                catch (OperationCanceledException) when (probeStop.IsCancellationRequested) { }
                Check(probes == 0 && waits == 3 && manual.Current is not null && !routes.CoolingDown,
                    "a pending manual route waits while minimized without opening or failing video candidates");
                minimized.SetVisible(true);
                await using var candidate = await routes.WaitForRoute(Open, () => minimized.Visible, timeout.Token, manual);
                Check(probes == 1, "restoring a minimized viewer permits exactly one pending manual candidate");
            }
            // Each visible surface owns its own policy; a grid must not use a
            // single global selected-viewer gate that blanks its other tiles.
            foreach (int count in new[] { 1, 4, 9 })
            {
                using var gridStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var policies = Enumerable.Range(0, count).Select(_ => new ViewerMediaLifecycle()).ToArray();
                int active = 0;
                var tasks = policies.Select(policy =>
                {
                    policy.SetVisible(true);
                    return policy.Run(async ct => { Interlocked.Increment(ref active); await Task.Delay(Timeout.Infinite, ct); }, gridStop.Token);
                }).ToArray();
                Check(active == count, $"all {count} visible grid tiles can stream independently");
                gridStop.Cancel();
                foreach (var task in tasks) try { await task; } catch (OperationCanceledException) { }
                foreach (var policy in policies) policy.Dispose();
            }
            // Regression: if SharedFocusStream keeps returning null (e.g. headless display or
            // encoder recovery across a desktop change where no frozen keyframe can be replayed)
            // with 0 frames sent to a newly joined viewer, disconnecting that viewer must still
            // immediately exit ServeFocusedVideo, release videoSlot, detach viewerRegistry, and
            // dispose sharedVideo once the last subscriber leaves (no 16/16 zombie slot leak).
            await second.Close();
            await Until(() => host.videoSlot.CurrentCount == 16 && host.viewerRegistry.Snapshot(null).Count == 0 && host.sharedVideo is null);
            await using (var stallInput1 = await Remote.Open(connection, timeout.Token))
            await using (var stallInput2 = await Remote.Open(connection, timeout.Token))
            {
                await stallInput1.Call(new Request(ViewerRegistry.Register, Text: "StallViewer1"), timeout.Token);
                await stallInput2.Call(new Request(ViewerRegistry.Register, Text: "StallViewer2"), timeout.Token);
                var stallVideo1 = await Remote.Open(connection, timeout.Token);
                try
                {
                    await stallVideo1.BeginVideo(timeout.Token, 640, 550_000, codecs: ["h264"], focusVideo: true, viewerLink: stallInput1.ViewerLink);
                    _ = await stallVideo1.ReadFocusFormat(timeout.Token);
                    _ = await stallVideo1.ReadVideoFrame(timeout.Token);
                    await stallVideo1.AcknowledgeVideo(1, timeout.Token);
                    // Switch desktop generation + fail encoder so sharedVideo advances to the new desktop
                    // and enters RecoverHardwareEncoder where EncoderRecoveryFrame returns null continuously.
                    host.DesktopTestSource = () => "Winlogon";
                    host.sharedEncoderFailureTest = _ => throw new System.Runtime.InteropServices.COMException("Injected headless encoder stall", unchecked((int)0x887a0005));
                    await Until(() => host.hardwareEncoderStatus is { Recovering: true, Failures: >= 1 });
                    var stallVideo2 = await Remote.Open(connection, timeout.Token);
                    try
                    {
                        await stallVideo2.BeginVideo(timeout.Token, 640, 550_000, codecs: ["h264"], focusVideo: true, viewerLink: stallInput2.ViewerLink);
                        await Until(() => host.videoSlot.CurrentCount == 14 && host.viewerRegistry.Snapshot(null).Count == 2);
                    }
                    finally { await stallVideo2.DisposeAsync(); }
                    // With 0 frames sent to stallVideo2, closing its socket must release its slot immediately.
                    await Until(() => host.videoSlot.CurrentCount == 15 && host.viewerRegistry.Snapshot(null).Count == 1);
                    Check(true, "disconnecting a zero-frame stalled viewer releases videoSlot and viewerRegistry immediately");
                }
                finally
                {
                    await stallVideo1.DisposeAsync();
                    host.sharedEncoderFailureTest = null;
                    host.DesktopTestSource = () => "Default";
                }
                await Until(() => host.videoSlot.CurrentCount == 16 && host.viewerRegistry.Snapshot(null).Count == 0 && host.sharedVideo is null);
                Check(true, "disconnecting the final stalled viewer disposes sharedVideo and restores all 16 video slots");
                await using var recovered = await Remote.Open(connection, timeout.Token);
                await recovered.BeginVideo(timeout.Token, 640, 550_000, codecs: ["h264"], focusVideo: true, viewerLink: stallInput1.ViewerLink);
                var fmt = await recovered.ReadFocusFormat(timeout.Token);
                var pkt = await recovered.ReadVideoFrame(timeout.Token);
                Check(fmt.Width > 0 && pkt.Data.Length > 0, "a fresh viewer streams normally after stalled subscribers clean up");
            }
            Console.WriteLine("Media lifecycle checks passed; real loopback TLS/synthetic packets, no Forms, mouse, keyboard, clipboard or audio device.");
        }
        finally
        {
            foreach (var tab in tabs) await tab.DisposeAsync();
            stop.Cancel();
            if (hosting is not null) try { await hosting; } catch (OperationCanceledException) { }
            if (Directory.Exists(fixture))
            {
                string absolute = Path.GetFullPath(fixture);
                if (Path.GetDirectoryName(absolute) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
                    !Path.GetFileName(absolute).StartsWith("bird-media-fixture-", StringComparison.Ordinal)) throw new IOException("Unexpected fixture cleanup path.");
                Directory.Delete(absolute, recursive: true);
            }
        }

        async Task Until(Func<bool> ready)
        {
            while (!ready())
            {
                foreach (var tab in tabs) if (tab.Running is { IsFaulted: true } failure) await failure;
                await Task.Delay(15, timeout.Token);
            }
        }
        static void Check(bool value, string message)
        { if (!value) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
    }

    private sealed class MediaFixtureRoute : IAsyncDisposable
    { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }

    private sealed class MediaFixtureTab(VideoSession session, CancellationToken timeout) : IAsyncDisposable
    {
        internal VideoSession Session { get; } = session;
        internal ViewerMediaLifecycle Lifetime { get; } = new();
        internal ClipboardSyncState Clipboard { get; } = new();
        internal bool AudioIntent;
        internal int Frames, VideoOpens, ActiveVideo, MaximumVideo, RecoveryAttempts;
        internal Task? Running;
        private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(timeout);
        internal void Start() => Running = VideoReconnect.Run(async (connected, ct) =>
        {
            Interlocked.Increment(ref RecoveryAttempts);
            await Lifetime.Run(async visible =>
            {
                await using var video = await Remote.Open(Session.Input.PinnedRoute, visible);
                _ = await video.BeginVideo(visible, 640, 550_000, codecs: ["h264"], focusVideo: true, viewerLink: Session.Input.ViewerLink);
                VideoOpens++;
                int active = Interlocked.Increment(ref ActiveVideo);
                MaximumVideo = Math.Max(MaximumVideo, active);
                try
                {
                    for (long sequence = 1; ; sequence++)
                    {
                        _ = await video.ReadFocusFormat(visible);
                        var packet = await video.ReadVideoFrame(visible);
                        if (packet.Data.Length == 0) throw new InvalidDataException("Synthetic packet was empty.");
                        visible.ThrowIfCancellationRequested();
                        Interlocked.Increment(ref Frames);
                        connected();
                        await video.AcknowledgeVideo(sequence, visible);
                    }
                }
                finally { Interlocked.Decrement(ref ActiveVideo); }
            }, ct);
        }, _ => { }, stop.Token);
        internal async Task Close()
        {
            stop.Cancel();
            if (Running is not null) try { await Running; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        public async ValueTask DisposeAsync()
        {
            try { await Close(); }
            finally { Lifetime.Dispose(); stop.Dispose(); await Session.DisposeAsync(); }
        }
    }
}
