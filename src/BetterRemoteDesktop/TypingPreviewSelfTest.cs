using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed partial class Remote
{
    internal async Task<(JsonElement Metadata, byte[] Packet, int Bitrate)> ReadTypingTestFrame(CancellationToken ct)
    {
        var metadata = await Wire.Read<JsonElement>(ssl!, 65536, ct);byte[] header = new byte[8];await ssl!.ReadExactlyAsync(header, ct);
        int length = BinaryPrimitives.ReadInt32BigEndian(header), bitrate = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
        if (length is < 0 or > MediaFoundationVideoCodec.MaxPacket) throw new InvalidDataException("Invalid typing test packet.");
        byte[] packet = new byte[length];await ssl.ReadExactlyAsync(packet, ct);return (metadata, packet, bitrate);
    }
}

public sealed partial class Host
{
    internal static async Task TestTypingPreview()
    {
        int checks = 0;void Check(bool pass, string label) { if (!pass) throw new InvalidOperationException(label);checks++;Console.WriteLine("PASS " + label); }
        var area = new Rectangle(-1920, -200, 3840, 1280);var planner = new TypingPreviewGeometry();
        TypingCaret Caret(int x, int y, nint window = 1) => new(new(x, y, 1, 20), new(-100, 0, 800, 500), window);
        var initial = planner.Update(Caret(0, 50), area, 16);
        var unchanged = planner.Update(Caret(10, 50), area, 16);
        Check(initial == unchanged, "typing strip does not recenter for each character");
        var right = planner.Update(Caret(initial.Right + 5, 50), area, 16);
        Check(right.X > initial.X && right.Y == initial.Y && right.Contains(Caret(initial.Right + 5, 50).Bounds), "strip moves horizontally only beyond its visible edge");
        var line = planner.Update(Caret(right.X + 10, 90), area, 16);
        Check(line.X == right.X && line.Y != right.Y && line.Contains(Caret(right.X + 10, 90).Bounds), "new line or Shift+Enter changes the vertical row without horizontal recentering");
        Check(initial.Width % 16 == 0 && initial.Height % 16 == 0 && initial.Width * initial.Height < 1280 * 720 / 10, "caret region stays aligned and much smaller than a desktop");
        var fractionalPlanner = new TypingPreviewGeometry();
        var fractional = fractionalPlanner.Update(Caret(0, 50), area, 15.3);
        int visibleRight = fractional.X + (int)Math.Floor(20 * 15.3);
        var justOutside = fractionalPlanner.Update(Caret(visibleRight, 50), area, 15.3);
        Check(justOutside.X > fractional.X && justOutside.X + (int)Math.Floor(20 * 15.3) >= visibleRight + 1,
            "encoder alignment padding cannot hide the caret beyond the phone's visible edge");
        foreach (double bad in new[] { double.NaN, double.PositiveInfinity, 0, 65 })
        { bool refused = false;try { planner.Update(Caret(0, 50), area, bad); } catch (ArgumentException) { refused = true; }Check(refused, "invalid typing aspect is rejected"); }

        string root = Path.Combine(Path.GetTempPath(), "brd-typing-test-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource();using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));Task? hosting = null;
        try
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0);reservation.Start();int port = ((IPEndPoint)reservation.LocalEndpoint).Port;reservation.Stop();
            var identity = Identity.Create(root, port);var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            TypingCaret? target = new(new(100, 80, 1, 20), new(0, 0, 1000, 600), 1);
            var host = new Host(root, IPAddress.Loopback, true, false, false) { typingTestSource = () => Volatile.Read(ref target) };
            hosting = host.Run(stop.Token);
            await using var primary = await Remote.Open(connection, timeout.Token);
            await primary.Call(new Request("viewer-register", Text: "Typing fixture"), timeout.Token);
            await using (var invalid = await Remote.Open(connection, timeout.Token))
            {
                bool refused = false;try { await invalid.Call(new Request(TypingPreviewStream.Operation, TypingAspect: 16, ViewerLink: new string('A', 64)), timeout.Token); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException) { refused = true; }
                Check(refused, "typing stream requires the viewer's real authenticated link");
            }
            var setup = new VideoSessionSetup { EnableFocusVideo = true, AllowHevc = false };
            await using var full = await setup.Open(connection, 640, 550_000, timeout.Token);
            using var pumpStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            int desktopFrames = 0;Rectangle? desktopBounds = null;
            Task pump = Task.Run(async () =>
            {
                try { for (long sequence = 1; ; sequence++) { var format = await full.Video.ReadFocusFormat(pumpStop.Token);await full.Video.ReadVideoFrame(pumpStop.Token);desktopBounds = format.SourceBounds;Interlocked.Increment(ref desktopFrames);await full.Video.AcknowledgeVideo(sequence, pumpStop.Token); } }
                catch (OperationCanceledException) when (pumpStop.IsCancellationRequested) { }
            });
            try
            {
                await using var typing = await Remote.Open(connection, timeout.Token);
                await typing.Call(new Request(TypingPreviewStream.Operation, ViewerLink: primary.ViewerLink, TypingAspect: 16), timeout.Token);await typing.AcknowledgeVideo(0, timeout.Token);
                using var decoder = new FocusVideoSelfTest.Decoder();long sequence = 0;
                async Task<VideoFormat> ReadAt(int x, int y)
                {
                    for (int attempt = 0; attempt < 30; attempt++)
                    {
                        var frame = await typing.ReadTypingTestFrame(timeout.Token);await typing.AcknowledgeVideo(++sequence, timeout.Token);
                        if (frame.Packet.Length == 0) continue;
                        var format = frame.Metadata.Deserialize<VideoFormat>(Wire.Json)!;format.Validate();decoder.Decode(format, frame.Packet, sequence);
                        if (format.Caret?.X == x && format.Caret.Y == y) { Check(frame.Bitrate == TypingPreviewStream.Bitrate, "typing stream uses its own low bandwidth budget");return format; }
                    }
                    throw new InvalidOperationException("Typing target did not update.");
                }
                var first = await ReadAt(100, 80);Volatile.Write(ref target, new(new(120, 80, 1, 20), new(0, 0, 1000, 600), 1));
                var second = await ReadAt(120, 80);Check(second.Epoch == first.Epoch && second.OriginX == first.OriginX, "real TLS/H.264 preview retains its capture while typing inside the row");
                int edge = second.OriginX + second.SourceWidth + 5;Volatile.Write(ref target, new(new(edge, 80, 1, 20), new(0, 0, 1000, 600), 1));
                var moved = await ReadAt(edge, 80);Check(moved.Epoch > second.Epoch && moved.OriginX > second.OriginX, "crossing the edge starts a fresh independently decodable region");
                Volatile.Write(ref target, new(new(moved.OriginX + 10, 120, 1, 20), new(0, 0, 1000, 600), 1));
                var newline = await ReadAt(moved.OriginX + 10, 120);Check(newline.OriginY != moved.OriginY && newline.OriginX == moved.OriginX, "new-row coordinates reach the decoder without moving sideways");
                Volatile.Write(ref target, null);bool unavailable = false;
                for (int attempt = 0; attempt < 20 && !unavailable; attempt++) { var frame = await typing.ReadTypingTestFrame(timeout.Token);await typing.AcknowledgeVideo(++sequence, timeout.Token);unavailable = frame.Packet.Length == 0 && frame.Metadata.TryGetProperty("available", out var a) && a.ValueKind == JsonValueKind.False; }
                Check(unavailable, "missing caret sends an explicit unavailable state instead of stale text pixels");
                Volatile.Write(ref target, new(new(-99999, 80, 1, 20), new(0, 0, 1000, 600), 1));unavailable = false;
                for (int attempt = 0; attempt < 20 && !unavailable; attempt++) { var frame = await typing.ReadTypingTestFrame(timeout.Token);await typing.AcknowledgeVideo(++sequence, timeout.Token);unavailable = frame.Packet.Length == 0 && frame.Metadata.TryGetProperty("available", out var a) && a.ValueKind == JsonValueKind.False; }
                Check(unavailable, "off-screen provider geometry reports unavailable without faulting the subscriber");
                Volatile.Write(ref target, new(new(moved.OriginX + 10, 120, 1, 20), new(0, 0, 1000, 600), 1));
                var resumed = await ReadAt(moved.OriginX + 10, 120);
                Check(resumed.TypingPreview, "the same authenticated typing stream recovers after an invalid caret");
                Check(!host.focus.Enabled && desktopFrames > 0 && desktopBounds == full.Format.SourceBounds, "another viewer retains its full desktop and shared FWZ state");
            }
            finally { pumpStop.Cancel();try { await pump; } catch (IOException) when (pumpStop.IsCancellationRequested) { } }
            Console.WriteLine($"Typing preview tests passed: {checks}. Synthetic capture; no desktop input or real text read.");
        }
        finally
        {
            stop.Cancel();if (hosting is not null) try { await hosting; } catch (OperationCanceledException) { }
            if (Directory.Exists(root) && Path.GetFileName(root).StartsWith("brd-typing-test-", StringComparison.Ordinal) && Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath())) Directory.Delete(root, true);
        }
    }
}
