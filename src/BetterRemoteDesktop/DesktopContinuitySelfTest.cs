using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    internal static async Task TestDesktopContinuity()
    {
        int checks = 0;
        void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); checks++; Console.WriteLine("PASS " + name); }
        string root = Path.Combine(Path.GetTempPath(), "brd-desktop-continuity-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Task? hosting = null;
        int state = 0;
        try
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
            var identity = Identity.Create(root, port);
            var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            var host = new Host(root, IPAddress.Loopback, true, false, false)
            {
                DesktopTestSource = () => Volatile.Read(ref state) switch
                { 0 => "Default", 1 => "Winlogon", 2 => throw new InvalidOperationException("Temporary desktop gap"),
                    4 => throw new ConsoleSessionChangedException(), _ => "Default" }
            };
            hosting = host.Run(stop.Token);
            await using var primary = await Remote.Open(connection, timeout.Token);
            await using var observer = await Remote.Open(connection, timeout.Token);
            await primary.Call(new Request(ViewerRegistry.Register, Text: "Viewer", FollowDesktopControl: true), timeout.Token);
            await observer.Call(new Request("status"), timeout.Token);
            var credential = TransferResumeStore.Owner(identity.Token);
            ControlLease.Session owner;
            lock (host.inputGate)
            {
                owner = host.viewerRegistry.Attach(primary.ViewerLink, credential); host.viewerRegistry.Detach(owner);
                host.control.Take(owner);
                host.focus.SetTyping(owner, "00000000-0000-4000-8000-000000000001", new Rectangle(10, 10, 100, 100));
            }
            await using var a = await Remote.Open(connection, timeout.Token);
            await a.BeginVideo(timeout.Token, 640, 550_000, codecs: ["h264"], viewerLink: primary.ViewerLink);
            await using var b = await Remote.Open(connection, timeout.Token);
            await b.BeginVideo(timeout.Token, 640, 550_000, codecs: ["h264"], viewerLink: observer.ViewerLink);
            using var decoderA = new FocusVideoSelfTest.Decoder();
            using var decoderB = new FocusVideoSelfTest.Decoder();
            long sequenceA = 0, sequenceB = 0;
            async Task<(VideoFormat Format, byte[] Bytes)> Read(Remote wire, bool first)
            {
                var format = await wire.ReadFocusFormat(timeout.Token);
                var frame = await wire.ReadVideoFrame(timeout.Token);
                long sequence = first ? ++sequenceA : ++sequenceB;
                (first ? decoderA : decoderB).Decode(format, frame.Data, sequence);
                await wire.AcknowledgeVideo(sequence, timeout.Token);
                return (format, frame.Data);
            }
            async Task<VideoFormat> Match(Func<VideoFormat, bool> accept)
            {
                var pair = await Task.WhenAll(Read(a, true), Read(b, false));
                var left = pair[0]; var right = pair[1];
                for (int i = 0; i < 100; i++)
                {
                    if (left.Format.FrameId < right.Format.FrameId) left = await Read(a, true);
                    else if (right.Format.FrameId < left.Format.FrameId) right = await Read(b, false);
                    else if (accept(left.Format) && accept(right.Format))
                    {
                        Check(left.Bytes.SequenceEqual(right.Bytes) && left.Format.Epoch == right.Format.Epoch,
                            "two unchanged subscriptions decode the identical shared access unit");
                        return left.Format;
                    }
                    else { pair = await Task.WhenAll(Read(a, true), Read(b, false)); left = pair[0]; right = pair[1]; }
                }
                throw new InvalidOperationException("Viewers did not converge after a desktop transition.");
            }
            var before = await Match(_ => true);
            SharedFocusStream shared; lock (host.focusStreamsGate) shared = host.sharedVideo!;
            Volatile.Write(ref state, 1);
            async Task<string?> InputError(long generation)
            {
                try { await primary.Call(new Request("key", Text: "A", DesktopGeneration: generation), timeout.Token); }
                catch (InvalidOperationException ex) { return ex.Message; }
                return null;
            }
            const string staleInput = "Windows switched desktops. Wait for the updated picture.";
            Check(await InputError(before.DesktopGeneration) == staleInput,
                "input from the old picture is rejected rather than replayed on the secure desktop");
            var poll = await primary.Call(new Request(ControlLease.Poll), timeout.Token);
            Check(poll.GetProperty("granted").GetBoolean() && host.control.Owner == owner,
                "the same viewer retains its lease on the secure desktop without another claim");
            Check(!host.focus.Enabled && host.focus.TypingFocusId is null, "desktop switch clears typing focus");
            Check(await InputError(before.DesktopGeneration) == staleInput && await InputError(0) == staleInput,
                "stale and unbound inputs are rejected even after the viewer polls");
            var secure = await Match(f => f.Epoch > before.Epoch && !f.TypingPreview);
            Check(ReferenceEquals(shared, host.sharedVideo) && shared.Viewers == 2,
                "desktop switch retains one shared stream and both media subscriptions");
            Check(secure.Width > 0 && secure.Height > 0, "both existing decoders accept the new desktop keyframe");
            long secureGeneration = host.desktopGeneration;
            Check(secure.DesktopGeneration == secureGeneration && secureGeneration != before.DesktopGeneration,
                "secure picture carries the new desktop generation");
            Check(await InputError(secure.DesktopGeneration) == "Input disabled on synthetic test host.",
                "input bound to the new picture passes the desktop fence");
            FocusPacket securePacket;
            lock (host.focusStreamsGate) securePacket = shared.LastRandomAccessPacket!;
            bool guestDenied = false;
            try { ValidateVideoDesktop(securePacket, secureGeneration - 1, followsDesktop: false); }
            catch (DesktopChangedException) { guestDenied = true; }
            Check(guestDenied, "presentation delivery rejects a packet captured on the secure generation");
            ValidateVideoDesktop(securePacket, secureGeneration, followsDesktop: false);
            ValidateVideoDesktop(securePacket, secureGeneration - 1, followsDesktop: true);
            Check(true, "packet fence allows its pinned generation and trusted following subscriptions");

            Volatile.Write(ref state, 2);
            poll = await primary.Call(new Request(ControlLease.Poll), timeout.Token);
            Check(poll.GetProperty("granted").GetBoolean() && host.control.Owner == owner,
                "temporary desktop unavailability preserves the existing lease during polling");
            Check(await InputError(secure.DesktopGeneration) == "The console desktop is unavailable.",
                "no input is accepted while the console desktop is unavailable");
            var gap = Stopwatch.StartNew();
            int frozen = 0;
            while (gap.Elapsed < TimeSpan.FromSeconds(5))
            {
                var pair = await Task.WhenAll(Read(a, true), Read(b, false));
                Check(pair.All(p => p.Format.Epoch == secure.Epoch && p.Format.DesktopGeneration == secureGeneration),
                    "desktop gap uses frozen pictures tied to the secure desktop generation");
                frozen++;
            }
            Check(frozen >= 2, "frozen random-access pictures survive the normal four-second receipt timeout");
            await primary.Call(new Request(ControlLease.Poll), timeout.Token);
            Volatile.Write(ref state, 3);
            await primary.Call(new Request("status"), timeout.Token);
            await observer.Call(new Request("status"), timeout.Token);
            var restored = await Match(f => f.Epoch > secure.Epoch);
            Check(restored.SourceBounds == secure.SourceBounds && restored.Epoch > secure.Epoch,
                "same-sized Default desktop rebuilds capture and emits a fresh epoch");
            Check((await primary.Call(new Request(ControlLease.Poll), timeout.Token)).GetProperty("granted").GetBoolean() &&
                restored.DesktopGeneration != secureGeneration && await InputError(secureGeneration) == staleInput,
                "the lease survives the return while input from the secure picture is fenced");
            Check(ReferenceEquals(shared, host.sharedVideo) && shared.Viewers == 2,
                "Default to Winlogon to unavailable to Default retains both original subscriptions");
            Check(host.viewerRegistry.Snapshot(null).Count == 2 && host.typingSlots.CurrentCount == 4,
                "no duplicate viewers or separate typing streams were created");
            // A returned normal desktop must not authorize an old secure-origin cached packet.
            guestDenied = false;
            try { ValidateVideoDesktop(securePacket, host.desktopGeneration, followsDesktop: false); }
            catch (DesktopChangedException) { guestDenied = true; }
            Check(guestDenied, "packet-origin fence still rejects secure history after normal desktop returns");

            Volatile.Write(ref state, 2);
            await primary.Call(new Request(ControlLease.Release), timeout.Token);
            Check(host.control.Owner is null, "the viewer can still give up control while the desktop is unavailable");
            Volatile.Write(ref state, 3);
            await observer.Call(new Request(ViewerRegistry.Register, Text: "Agent", ClientKind: "codex", FollowDesktopControl: true), timeout.Token);
            await observer.Call(new Request(ControlLease.Claim), timeout.Token);
            Volatile.Write(ref state, 1);
            poll = await observer.Call(new Request(ControlLease.Poll), timeout.Token);
            Check(!poll.GetProperty("granted").GetBoolean(), "a Codex connection still loses control on a desktop switch");
            await observer.Call(new Request(ViewerRegistry.Register, Text: "Older viewer"), timeout.Token);
            await observer.Call(new Request(ControlLease.Claim), timeout.Token);
            Volatile.Write(ref state, 3);
            poll = await observer.Call(new Request(ControlLease.Poll), timeout.Token);
            Check(!poll.GetProperty("granted").GetBoolean(), "a viewer without desktop-bound input still loses control on a desktop switch");

            var raceHost = new Host("", IPAddress.Loopback, true, false, false) { DesktopTestSource = () => "Default" };
            long raceGeneration = raceHost.OnDesktop(() => raceHost.desktopGeneration);
            using var raceStream = new SharedFocusStream(raceHost, new Request(VideoStream.Operation, Width: 640, VideoBitrate: 550_000), raceGeneration);
            var oldPacket = raceStream.LastRandomAccessPacket!;
            // This 550 kbps fixture schedules 12 FPS (83ms), independently of
            // its 15 FPS codec format. Ensure Next reaches capture, not its timer gate.
            await Task.Delay(200, timeout.Token);
            int probes = 0;
            raceHost.DesktopTestSource = () => ++probes < 4 ? "Default" : "Winlogon";
            bool fenced = false;
            try { raceStream.Next(long.MaxValue); } catch (DesktopChangedException) { fenced = true; }
            Check(fenced && ReferenceEquals(oldPacket, raceStream.LastRandomAccessPacket),
                "switch during native capture is fenced before encoding or publishing pixels");
            raceHost.DesktopTestSource = () => "Winlogon";
            FocusPacket? recovered = null;
            for (int i = 0; i < 20 && recovered is null; i++)
            { recovered = raceStream.Next(long.MaxValue); if (recovered is null) await Task.Delay(80, timeout.Token); }
            Check(recovered is { RandomAccess: true } && recovered.Format.Epoch > oldPacket.Format.Epoch,
                "capture race recovery restarts the encoder with a verified independent keyframe");
            Volatile.Write(ref state, 4);
            bool sessionFatal = false;
            try { host.OnDesktop(() => true); } catch (ConsoleSessionChangedException) { sessionFatal = true; }
            Check(sessionFatal, "a real Windows session change is not converted into retryable desktop unavailability");
            bool transportClosed = false;
            try { await primary.Call(new Request(ControlLease.Poll), timeout.Token); }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { transportClosed = true; }
            Check(transportClosed, "a real session change closes primary TLS instead of returning a successful frozen control poll");
            Console.WriteLine($"Desktop continuity checks passed: {checks}. Synthetic desktop source, authenticated TLS, two real H264 decoders; no live desktop or input.");
        }
        finally
        {
            stop.Cancel();
            if (hosting is not null) try { await hosting; } catch (OperationCanceledException) { }
            if (Directory.Exists(root) && Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
                Path.GetFileName(root).StartsWith("brd-desktop-continuity-", StringComparison.Ordinal)) Directory.Delete(root, true);
        }
    }
}
