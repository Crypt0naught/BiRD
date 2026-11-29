using System.Net;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    internal static async Task TestSharedPresence()
    {
        var host = new Host("", IPAddress.Loopback, true, false, false);
        host.encoders = await VideoCodecSupport.Encoders;
        var controller = new ControlLease.Session();
        var spectator = new ControlLease.Session();
        var probe = new ControlLease.Session();
        host.viewerRegistry.Add(controller, "credential");
        host.viewerRegistry.Add(spectator, "credential");
        host.viewerRegistry.Add(probe, "credential");
        Check(host.viewerRegistry.Snapshot(null).Count == 0, "status/input channels do not count as viewers");
        ViewerRegistry.Identify(controller, "Local controller", null);
        ViewerRegistry.Identify(controller, "Local controller", null, "codex");
        Check(host.viewerRegistry.Snapshot(controller).Controller is { ClientKind: "codex", Verified: false },
            "explicit Codex identity reaches controller presence without claiming account verification");
        ViewerRegistry.Identify(spectator, "Cloud observer", null);
        bool rejected = false;
        try { host.viewerRegistry.Attach(controller.ViewerLink, "different credential"); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "viewer linkage is scoped to its authenticated credential");
        controller.VideoProfile = new Request(VideoStream.Operation, Width: 1920, Monitor: DisplayLayout.All, VideoDetail: true, VideoFast: true, VideoBitrate: 5_000_000);
        host.viewerRegistry.Attach(controller.ViewerLink, "credential");
        host.control.Take(controller);
        using var shared = new SharedFocusStream(host, controller.VideoProfile, 0);
        var joined = shared.Join();
        long cursor = joined.Cursor;
        using var decoder = new FocusVideoSelfTest.Decoder();
        long sequence = 0;
        var direct = await Next();
        Check(direct.Format.FrameRate == 60 && direct.Format.Width == 1920, "direct controller sets shared detail and 60 FPS profile");

        spectator.VideoProfile = new Request(VideoStream.Operation, Width: 1920, VideoDetail: true, VideoCast: true);
        host.viewerRegistry.Attach(spectator.ViewerLink, "credential");
        shared.Join();
        var cast = await Next();
        Check(cast.Format.FrameRate == 30 && cast.Format.Width == direct.Format.Width && cast.Format.SourceBounds == direct.Format.SourceBounds &&
            ReferenceEquals(cast, shared.Next(cast.Format.FrameId - 1)),
            "casting starts at the normal shared profile without a fixed 480p cap");
        var castSubscriber = new VideoSubscriber(spectator.VideoProfile with { VideoFrameFeedback = true });
        shared.AddSubscriber(castSubscriber);
        long skippedSince = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i <= 128; i++)
        {
            long at = skippedSince + i * System.Diagnostics.Stopwatch.Frequency / 30;
            shared.ObserveSubscriber(castSubscriber, controller.ViewerLink, at, at, boosted: false, skipped: 1);
        }
        var lowest = await Next();
        Check(lowest.Format is { FrameRate: 15, Width: 848, Height: 336 } &&
            lowest.Format.SourceBounds == direct.Format.SourceBounds &&
            ReferenceEquals(lowest, shared.Next(lowest.Format.FrameId - 1)),
            "persistent casting skips still reach the shared aspect-correct 480p fallback");
        shared.RemoveSubscriber(castSubscriber);
        host.viewerRegistry.Detach(spectator);
        Check((await Next()).Format.Width == direct.Format.Width, "disconnecting the cast restores the controller profile");

        spectator.VideoProfile = new Request(VideoStream.Operation, Width: 320, VideoBitrate: 120_000, VideoRelay30: true);
        host.viewerRegistry.Attach(spectator.ViewerLink, "credential");
        host.viewerRegistry.Attach(spectator.ViewerLink, "credential");
        Check(host.viewerRegistry.Snapshot(controller).Count == 2, "video reconnect overlap counts one person");
        host.viewerRegistry.Detach(spectator);
        shared.Join();
        var capped = await Next();
        Check(capped.Format is { FrameRate: 30, Width: 1280, Height: 512 } && capped.Format.SourceBounds == direct.Format.SourceBounds &&
            capped.Bitrate <= 4_500_000, "cloud observer caps everyone at 720p and 30 FPS with the original ultrawide desktop bounds");
        long latencyStart = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < 10; i++)
        {
            long at = latencyStart + i * System.Diagnostics.Stopwatch.Frequency / 30;
            shared.Observe(90, at, at);
        }
        Check((await Next()).Bitrate == capped.Bitrate, "normal 90 ms receipt latency does not collapse shared bitrate");
        Check(capped.Format.Epoch > direct.Format.Epoch, "FPS change starts a decodable epoch");
        Check(ReferenceEquals(capped, shared.Next(capped.Format.FrameId - 1)), "observers reuse the identical encoded packet");
        var roster = host.viewerRegistry.Snapshot(controller);
        Check(roster.Count == 2 && roster.Controller?.Name == "Local controller" && roster.Viewers.Count(v => v.Controlling) == 1,
            "all viewers see the host's controlling user");
        Check(roster.Viewers.All(v => !v.Verified), "reported Windows names are not presented as verified accounts");
        Check(!System.Text.Json.JsonSerializer.Serialize(roster, Wire.Json).Contains(controller.ViewerLink), "roster does not expose linkage credentials");

        host.viewerRegistry.Detach(spectator);
        var restored = await Next();
        Check(restored.Format.FrameRate == 60 && restored.Format.Width == direct.Format.Width,
            "last cloud departure restores controller cadence and resolution");
        host.videoCapacity = new(DateTimeOffset.UtcNow, 3, [new(854, 480, 2_200_000, 37, 30, true)]);
        var benchmarkCapped = await Next();
        Check(benchmarkCapped.Format is { FrameRate: 30, Width: 848, Height: 336 } &&
            benchmarkCapped.Format.SourceBounds == direct.Format.SourceBounds && benchmarkCapped.Bitrate <= 2_200_000,
            "the Host caps resolution and bitrate at its highest qualifying profile");
        host.videoCapacity = new(DateTimeOffset.UtcNow, 3, []);
        var compatibility = await Next();
        Check(compatibility.Format is { FrameRate: 15, Width: 848, Height: 336 },
            "the Host retains 15 FPS compatibility when no 30 FPS profile qualifies");
        host.videoCapacity = null;
        host.viewerRegistry.Attach(spectator.ViewerLink, "credential");
        host.control.Drop(controller);
        host.control.Take(spectator);
        var transferred = await Next();
        Check(transferred.Format.Width == 848 && transferred.Format.FrameRate == 30,
            "control handoff retains the readable floor on the same stream");
        Check(host.viewerRegistry.Snapshot(spectator).Controller?.Name == "Cloud observer", "roster changes controller on handoff");
        Check(host.viewerRegistry.Snapshot(spectator).Controller?.ClientKind is null,
            "Codex badge clears when a human viewer takes control");
        host.control.Drop(spectator);
        Check(host.viewerRegistry.Snapshot(null).Controller is null, "release clears green control state while viewers remain");
        host.viewerRegistry.Detach(controller);
        host.viewerRegistry.Detach(spectator);
        Check(host.viewerRegistry.Snapshot(null).Count == 0, "disconnect removes all viewers");
        host.viewerRegistry.Remove(probe);
        rejected = false;
        try { host.viewerRegistry.Attach(probe.ViewerLink, "credential"); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "closed input session cannot be linked by a later video connection");
        var activityClock = new ActivityClock();
        var activityRegistry = new ViewerRegistry(activityClock);
        var cli = new ControlLease.Session();
        ViewerRegistry.Identify(cli, "CLI operator", null, "cli"); activityRegistry.Add(cli, "fixture"); activityRegistry.RecordActivity(cli);
        Check(activityRegistry.Snapshot(null) is { BadgeActor.ClientKind: "cli", BadgeActive: false, Controller: null, Count: 0 },
            "ordinary CLI activity gets a normal badge without claiming control or adding viewers");
        Check(activityRegistry.TrayActivity(null) == "", "untagged CLI status does not claim local Codex activity");
        activityRegistry.Remove(cli);
        Check(activityRegistry.Snapshot(null) is { Activity.Connected: false, BadgeActor: not null, BadgeActive: false },
            "short CLI commands remain visible briefly after disconnect without a green glow");
        activityClock.Now += TimeSpan.FromSeconds(11);
        Check(activityRegistry.Snapshot(null).BadgeActor is null, "recent CLI activity expires after ten seconds");
        var linked = new ControlLease.Session { Agent = new AgentConversation(Guid.NewGuid().ToString(), "Activity fixture") };
        ViewerRegistry.Identify(linked, "Linked agent", null, "codex"); activityRegistry.Add(linked, "fixture");
        var human = new ControlLease.Session { DisplayName = "Human controller" }; activityRegistry.Add(human, "fixture");
        Check(activityRegistry.Snapshot(null) is { BadgeActive: true, Controller: null }, "persistent observer connection glows without taking control");
        Check(activityRegistry.Snapshot(human) is { BadgeActive: true, Controller.Name: "Human controller" },
            "Codex connection glow does not replace the actual controller identity");
        Check(activityRegistry.TrayActivity(null) == "Agentic connected · Linked agent" &&
            activityRegistry.TrayActivity(linked) == "Agentic has control · Linked agent" &&
            activityRegistry.TrayActivity(human) == "Remote control · Human controller",
            "the tray distinguishes Codex observation and control and gives precedence to the human controller");
        human.Identity = new(new Uri("https://nest.example.test/relay"), "nest-operator");
        Check(activityRegistry.TrayActivity(human) == "Remote control · nest-operator",
            "the tray uses the authenticated account name when the device label differs");
        human.Identity = null;
        activityRegistry.Add(cli, "fixture");
        Check(activityRegistry.Snapshot(cli) is { BadgeActive: true, Controller.Name: "CLI operator" },
            "a concurrent one-shot command does not extinguish the persistent connection glow");
        cli.FileTransferring = true;
        Check(activityRegistry.Snapshot(human) is { BadgeActive: true, CodexTransferring: true, Controller.Name: "Human controller", Activity.Actor.AgentThread: not null },
            "a concurrent CLI file transfer animates the badge tab while preserving persistent glow and human control");
        cli.FileTransferring = false;
        Check(!activityRegistry.Snapshot(human).CodexTransferring, "completion clears file transfer loading state");
        cli.FileTransferring = true; cli.FileTransferExpires = activityClock.Now + TimeSpan.FromSeconds(10);
        activityClock.Now += TimeSpan.FromSeconds(11);
        Check(!activityRegistry.Snapshot(human).CodexTransferring, "abandoned resumable transfer loading state expires with its checkpoint window");
        cli.FileTransferExpires = null;
        cli.FileTransferring = true;
        activityRegistry.Remove(cli);
        Check(!activityRegistry.Snapshot(human).CodexTransferring, "disconnect clears file transfer loading state without losing another persistent connection");
        activityRegistry.Remove(linked);
        Check(activityRegistry.Snapshot(null) is { BadgeActive: false, Activity.Connected: false }, "persistent connection loses its glow immediately on disconnect");
        Check(activityRegistry.TrayActivity(null) == "", "the tray hides when the Codex observer disconnects");
        activityRegistry.Attach(human.ViewerLink, "fixture");
        Check(activityRegistry.TrayActivity(null) == "Remote viewer · Human controller", "the tray identifies a passive remote viewer");
        activityRegistry.Detach(human);
        activityRegistry.Add(cli, "fixture");
        activityRegistry.RecordTool(cli, new(Guid.NewGuid().ToString("N"), "cli", "status", Guid.NewGuid().ToString()));
        activityRegistry.Remove(cli);
        Check(activityRegistry.TrayActivity(null) == "Recent Agentic CLI activity · CLI operator", "short Codex CLI calls remain visible long enough to notice");
        activityClock.Now += TimeSpan.FromSeconds(11);
        Check(activityRegistry.TrayActivity(null) == "", "the tray hides when the recent CLI call expires");
        DateTime now = activityClock.Now.UtcDateTime;
        string serviceActivity = TrayActivityDisplay.EncodeServiceActivity("Remote control · Human controller", now);
        Check(TrayActivityDisplay.DecodeServiceActivity(serviceActivity, now) == "Remote control · Human controller" &&
            TrayActivityDisplay.DecodeServiceActivity(serviceActivity, now + TrayActivityDisplay.ServiceLifetime) == "" &&
            TrayActivityDisplay.DecodeServiceActivity("invalid", now) == "",
            "the tray discards missing or expired service activity");

        async Task<FocusPacket> Next()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                if (shared.Next(cursor) is { } packet)
                {
                    cursor = packet.Format.FrameId;
                    decoder.Decode(packet.Format, packet.Data, ++sequence);
                    return packet;
                }
                await Task.Delay(20, timeout.Token);
            }
        }
        static void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("Shared presence test failed: " + name);
            Console.WriteLine("PASS " + name);
        }
    }
    private sealed class ActivityClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
