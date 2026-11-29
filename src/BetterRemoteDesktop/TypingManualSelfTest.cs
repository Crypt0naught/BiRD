using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed partial class Remote
{
    internal async Task<(JsonElement Metadata, byte[] Packet, int Bitrate)> ReadTypingManualTestFrame(CancellationToken ct)
    {
        var metadata = await Wire.Read<JsonElement>(ssl!, 65536, ct);
        byte[] header = new byte[8]; await ssl!.ReadExactlyAsync(header, ct);
        int length = BinaryPrimitives.ReadInt32BigEndian(header), bitrate = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
        if (length is < 1 or > TypingManualStream.MaximumPacket) throw new InvalidDataException("Invalid manual preview test packet.");
        byte[] png = new byte[length]; await ssl.ReadExactlyAsync(png, ct);
        return (metadata, png, bitrate);
    }
}

public sealed partial class Host
{
    internal static async Task TestTypingManual()
    {
        int checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }
        var desktop = DisplayLayout.AllBounds(DisplayLayout.TestPattern);
        Request Area(int x = -700, int y = -100, int width = 321, int height = 49, string? link = null) =>
            new(TypingManualStream.Operation, X: x, Y: y, Width: width, CaptureHeight: height, ViewerLink: link);
        Check(TypingManualStream.Region(Area(), desktop) == new Rectangle(-700, -100, 321, 49), "manual ROI preserves odd native dimensions and negative monitor coordinates");
        foreach (var bad in new[] { Area(width: 0), Area(width: -1), Area(width: 1921), Area(height: 0), Area(height: 513),
            Area(x: int.MaxValue), Area(y: int.MaxValue), Area(x: int.MinValue), Area(y: int.MinValue), Area(x: 1200), Area(y: 710) })
        {
            bool refused = false; try { TypingManualStream.Region(bad, desktop); } catch (ArgumentException) { refused = true; }
            Check(refused, "invalid, overflowing or off-screen manual ROI is refused");
        }

        string root = Path.Combine(Path.GetTempPath(), "brd-manual-preview-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Task? hosting = null; Host? host = null;
        try
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
            var identity = Identity.Create(root, port);
            var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            int generation = 0; bool noise = false;
            Color Pixel(int x, int y, int version) => Color.FromArgb((x + 2560) & 255, (y + 2560) & 255, (x * 17 + y * 31 + version * 37) & 255);
            host = new Host(root, IPAddress.Loopback, true, false, false)
            {
                typingTestSource = () => null,
                typingManualTestSource = region =>
                {
                    var image = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb);
                    if (Volatile.Read(ref noise))
                    {
                        var bytes = new byte[region.Width * region.Height * 4]; new Random(7).NextBytes(bytes);
                        for (int n = 3; n < bytes.Length; n += 4) bytes[n] = 255;
                        var bits = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                        try { Marshal.Copy(bytes, 0, bits.Scan0, bytes.Length); } finally { image.UnlockBits(bits); }
                    }
                    else
                    {
                        int current = Volatile.Read(ref generation);
                        for (int y = 0; y < region.Height; y++) for (int x = 0; x < region.Width; x++)
                            image.SetPixel(x, y, Pixel(region.X + x, region.Y + y, current));
                    }
                    return image;
                }
            };
            hosting = host.Run(stop.Token);
            await using var primary = await Remote.Open(connection, timeout.Token);
            Check(primary.SupportsTypingManualPreview, "actual authenticated TLS hello advertises manual PNG preview version1");
            await primary.Call(new Request(ViewerRegistry.Register, Text: "Manual preview fixture"), timeout.Token);
            var heldOwner = new ControlLease.Session(); lock (host.inputGate) host.control.Take(heldOwner);
            bool focusBefore = host.focus.Enabled;
            async Task<Remote> Open(Request request, bool acknowledge = true)
            {
                var remote = await Remote.Open(connection, timeout.Token);
                try
                {
                    var reply = await remote.Call(request with { ViewerLink = request.ViewerLink ?? primary.ViewerLink }, timeout.Token);
                    Check(reply.GetProperty("typingManualPreview").GetInt32() == 1 && reply.GetProperty("codec").GetString() == "png", "manual setup explicitly selects lossless PNG");
                    if (acknowledge) await remote.AcknowledgeVideo(0, timeout.Token);
                    return remote;
                }
                catch { await remote.DisposeAsync(); throw; }
            }
            async Task RejectWire(Request request, string label)
            {
                await using var remote = await Remote.Open(connection, timeout.Token);
                bool refused = false;
                try { await remote.Call(request with { ViewerLink = request.ViewerLink ?? primary.ViewerLink }, timeout.Token); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException) { refused = true; }
                Check(refused, label);
            }
            await RejectWire(Area(link: new string('A', 64)), "manual stream rejects a fabricated viewer link");
            await RejectWire(Area(width: 1921), "wire rejects excessive manual dimensions before allocating a slot");
            await RejectWire(Area(x: int.MaxValue), "wire rejects overflowing coordinates before capture");
            await using (var manual = await Open(Area()))
            {
                var first = await manual.ReadTypingManualTestFrame(timeout.Token);
                Check(first.Metadata.GetProperty("manual").GetBoolean() && first.Metadata.GetProperty("available").GetBoolean() &&
                    first.Metadata.GetProperty("typingPreview").GetBoolean() && !first.Metadata.TryGetProperty("caret", out _), "manual frame is explicit and never fabricates caret geometry");
                Check(first.Metadata.GetProperty("width").GetInt32() == 321 && first.Metadata.GetProperty("height").GetInt32() == 49 &&
                    first.Metadata.GetProperty("sourceWidth").GetInt32() == 321 && first.Metadata.GetProperty("sourceHeight").GetInt32() == 49 &&
                    first.Metadata.GetProperty("originX").GetInt32() == -700 && first.Metadata.GetProperty("originY").GetInt32() == -100,
                    "first TLS frame carries exact native dimensions and source origin");
                using (var input = new MemoryStream(first.Packet)) using (var decoded = new Bitmap(input))
                    Check(decoded.Size == new Size(321, 49) && decoded.GetPixel(0, 0) == Pixel(-700, -100, 0) &&
                        decoded.GetPixel(320, 48) == Pixel(-380, -52, 0), "first PNG decodes to exact synthetic screenshot pixels without resampling or chroma loss");
                Check(first.Bitrate == 0 && first.Metadata.GetProperty("frameId").GetInt64() == 1, "PNG declares no fictitious bitrate budget and starts receipt sequence1");
                await manual.AcknowledgeVideo(1, timeout.Token);
                var idle = Stopwatch.StartNew(); var heartbeat = await manual.ReadTypingManualTestFrame(timeout.Token);
                Check(idle.Elapsed >= TimeSpan.FromMilliseconds(1000) && heartbeat.Metadata.GetProperty("heartbeat").GetBoolean() &&
                    heartbeat.Packet.SequenceEqual(first.Packet), "unchanged content is suppressed until the bounded PNG keepalive");
                await manual.AcknowledgeVideo(2, timeout.Token);
                Volatile.Write(ref generation, 1);
                var changed = await manual.ReadTypingManualTestFrame(timeout.Token);
                Check(changed.Metadata.GetProperty("frameId").GetInt64() == 3 && !changed.Metadata.GetProperty("heartbeat").GetBoolean(), "changed pixels advance contiguous frame and receipt sequence without a stream restart");
                using (var input = new MemoryStream(changed.Packet)) using (var decoded = new Bitmap(input))
                    Check(decoded.GetPixel(0, 0) == Pixel(-700, -100, 1), "changed PNG preserves exact source text colors");
                await manual.AcknowledgeVideo(3, timeout.Token);
                Check(ReferenceEquals(host.control.Owner, heldOwner) && host.focus.Enabled == focusBefore, "manual preview neither claims existing control nor mutates global focused encoding");

                await using var extra1 = await Open(Area(x: 10, y: 10), acknowledge: false);
                await using var extra2 = await Open(Area(x: 20, y: 20), acknowledge: false);
                await using var automatic = await Remote.Open(connection, timeout.Token);
                await automatic.Call(new Request(TypingPreviewStream.Operation, ViewerLink: primary.ViewerLink, TypingAspect: 16), timeout.Token);
                Check(host.typingSlots.CurrentCount == 0, "automatic H264 and manual PNG streams share the four-subscriber budget");
                await RejectWire(Area(), "fifth typing subscriber is refused without disturbing existing streams");
            }
            async Task Slots(int count)
            {
                var wait = Stopwatch.StartNew(); while (host.typingSlots.CurrentCount != count && wait.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(25, timeout.Token);
                Check(host.typingSlots.CurrentCount == count, "disconnect releases only its reserved typing slots");
            }
            await Slots(4);
            await using (var badReceipt = await Open(Area(), acknowledge: false))
            {
                await badReceipt.AcknowledgeVideo(99, timeout.Token);
                bool refused = false; try { await badReceipt.ReadTypingManualTestFrame(timeout.Token); } catch (IOException) { refused = true; }
                Check(refused, "out-of-order initial receipt closes the subscriber before capture");
            }
            await Slots(4);
            await using (var codex = await Remote.Open(connection, timeout.Token))
            {
                await codex.Call(new Request(ViewerRegistry.Register, Text: "Synthetic Codex", ClientKind: "codex"), timeout.Token);
                lock (host.inputGate) host.codexExclusions.Add("synthetic-exclusion");
                try { await RejectWire(Area(link: codex.ViewerLink), "Not For Codex policy also protects manual observer streams"); }
                finally { lock (host.inputGate) host.codexExclusions.Clear(); }
            }
            lock (host.inputGate) host.control.Heartbeat(heldOwner);
            Volatile.Write(ref noise, true);
            await using (var large = await Open(Area(-800, -120, 1919, 511)))
            {
                var frame = await large.ReadTypingManualTestFrame(timeout.Token);
                Check(frame.Packet.Length > MediaFoundationVideoCodec.MaxPacket && frame.Packet.Length <= TypingManualStream.MaximumPacket,
                    "native PNG has its own bounded packet allowance rather than the smaller H264 access-unit limit");
                using (var input = new MemoryStream(frame.Packet)) using (var decoded = new Bitmap(input))
                    Check(decoded.Size == new Size(1919, 511), "large odd-sized native PNG decodes without encoder alignment");
                await large.AcknowledgeVideo(1, timeout.Token);
            }
            await Slots(4);
            Check(ReferenceEquals(host.control.Owner, heldOwner) && host.focus.Enabled == focusBefore, "control ownership and other viewer focus state survive all manual subscribers");
            Volatile.Write(ref noise, false);
            await using var ending = await Open(Area());
            await ending.ReadTypingManualTestFrame(timeout.Token);
            Check(host.typingSlots.CurrentCount == 3, "shutdown fixture has an active subscriber waiting for its frame receipt");
            stop.Cancel(); await hosting; hosting = null;
            Check(host.typingSlots.CurrentCount == 4, "service cancellation leaves no manual preview slot reserved");
            Console.WriteLine($"Manual typing preview tests passed: {checks}. Synthetic TLS and PNG only; no desktop pixels or input.");
        }
        finally
        {
            stop.Cancel(); if (hosting is not null) try { await hosting; } catch (OperationCanceledException) { }
            if (Directory.Exists(root) && Path.GetFileName(root).StartsWith("brd-manual-preview-", StringComparison.Ordinal) &&
                Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath())) Directory.Delete(root, true);
        }
    }
}
