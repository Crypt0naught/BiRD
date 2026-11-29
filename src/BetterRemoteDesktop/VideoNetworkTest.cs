using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

// The relay forwards opaque TLS bytes and can only reach this test's loopback host.
public static class VideoNetworkTest
{
    internal static async Task Run(Connection connection)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(95));
        await using var relay = new Relay(connection.Port);
        var frames = Channel.CreateUnbounded<(int Session, long Sequence, int Bitrate)>();
        int session = 0;
        long h264Bytes = 0;
        const int sampleFrames = 24;
        var sessionSetup = new VideoSessionSetup { AllowHevc = false };
        int restartBitrate = VideoRate.InitialBitrate;
        Task playback = VideoReconnect.Run(async (connected, ct) =>
        {
            await using var remote = await sessionSetup.Open(connection with { Port = relay.Port }, 960, restartBitrate, ct);
            await VideoStream.Play(remote.Video, remote.Format, frame =>
            {
                var (pixels, sequence, bitrate, bytes, _) = frame;
                if (sequence == 1) { connected(); session++; }
                if (pixels[0] == 0) throw new InvalidDataException("Test stream decoded an empty image.");
                if (session == 1 && sequence <= sampleFrames) h264Bytes += bytes;
                restartBitrate = bitrate;
                frames.Writer.TryWrite((session, sequence, bitrate));
            }, ct);
        }, _ => { }, stop.Token);

        async Task<(int Session, long Sequence, int Bitrate)> WaitFor(
            string phase, Func<(int Session, long Sequence, int Bitrate), bool> matches, int seconds)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            (int Session, long Sequence, int Bitrate) last = default;
            while (true)
            {
                var read = frames.Reader.ReadAsync(limit.Token).AsTask();
                if (await Task.WhenAny(read, playback) == playback)
                {
                    limit.Cancel();
                    await playback;
                    throw new InvalidOperationException("Playback ended during the network test.");
                }
                try { last = await read; }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException($"Network test timed out during {phase}. Last frame: {last}.");
                }
                if (matches(last)) return last;
            }
        }

        try
        {
            var fast = await WaitFor("unrestricted link", f => f.Bitrate >= 900_000, 15);
            relay.Slow = true;
            var slow = await WaitFor("constrained link", f => f.Bitrate <= 350_000, 10);
            relay.Slow = false;
            var recovered = await WaitFor("link recovery", f => f.Bitrate > slow.Bitrate, 18);
            if (fast.Session != slow.Session || slow.Session != recovered.Session)
                throw new InvalidOperationException("The constrained stream reconnected instead of adapting.");

            var outage = Stopwatch.StartNew();
            relay.Offline = true;
            await Task.Delay(VideoReconnect.RecoveryWindow, stop.Token);
            relay.Offline = false;
            var reconnected = await WaitFor("first frame after outage", f => f.Session > fast.Session && f.Sequence == 1, 5);
            double firstFrameSeconds = outage.Elapsed.TotalSeconds;
            await WaitFor("continuous frames after outage", f => f.Session == reconnected.Session && f.Sequence >= 5, 5);
            var silentStall = Stopwatch.StartNew();
            relay.Blackhole = true;
            await Task.Delay(TimeSpan.FromSeconds(6), stop.Token);
            relay.Blackhole = false;
            await WaitFor("first frame after silent stall", f => f.Session > reconnected.Session && f.Sequence == 1, 12);
            double firstAfterStall = silentStall.Elapsed.TotalSeconds;

            long jpegBytes = 0;
            await using (var legacy = await Remote.Open(connection, stop.Token))
                for (int i = 0; i < sampleFrames; i++)
                {
                    var data = await legacy.Call(new Request("screenshot", Quality: 65, Width: 960), stop.Token);
                    jpegBytes += Convert.FromBase64String(data.GetProperty("jpeg").GetString()!).Length;
                }
            Program.Print(new
            {
                networkTest = "loopback TLS relay",
                relayDownstreamBitsPerSecond = 80_000,
                relayDelayMsPerDownstreamRead = 240,
                fastKbps = fast.Bitrate / 1000,
                constrainedKbps = slow.Bitrate / 1000,
                recoveringKbps = recovered.Bitrate / 1000,
                forcedOutageSeconds = VideoReconnect.RecoveryWindow.TotalSeconds,
                firstDecodedFrameSecondsAfterDrop = Math.Round(firstFrameSeconds, 2),
                silentStallSeconds = 6,
                firstDecodedFrameSecondsAfterStallBegan = Math.Round(firstAfterStall, 2),
                sampleFrames,
                h264MediaBytes = h264Bytes,
                jpegMediaBytes = jpegBytes
            });
        }
        finally
        {
            stop.Cancel();
            try { await playback; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    public static async Task RunCloud(Connection first, Connection second, CancellationToken ct)
    {
        await using (var legacy = await Remote.Open(second, ct))
        {
            bool rejected = false;
            try { await legacy.Call(new Request(VideoStream.Operation, Width: 1280, VideoDetail: true), ct); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Update this viewer")) { rejected = true; }
            Check(rejected, "old viewers are asked to update instead of starting a separate encoder");
        }

        var measured = await Task.WhenAll(Measure(first, 0), Measure(first, 0), Measure(second, 90, framePressure: true));
        Check(measured.All(sample => sample.Fps > 11.2 && sample.Fps <= 31) && Math.Abs(measured[0].Fps - measured[1].Fps) < 2,
            $"three concurrent Cloud viewers decode at {string.Join(", ", measured.Select(sample => $"{sample.Fps:F1} FPS at a {sample.TargetKbps} kb/s encoder target"))} (one with 90 ms delayed receipts)");
        Check(measured[2].Resized, "the delayed-receipt viewer decodes a shared resolution change on its original connection");

        static void Check(bool passed, string description)
        {
            if (!passed) throw new InvalidOperationException(description);
            Console.WriteLine("PASS " + description);
        }

        async Task<(double Fps, int TargetKbps, bool Resized)> Measure(Connection pairing, int delayMs, bool framePressure = false)
        {
            await using var viewer = await Remote.Open(pairing, ct);
            VideoFormat format;
            using var sample = CancellationTokenSource.CreateLinkedTokenSource(ct);
            format = await viewer.BeginVideo(ct, width: 1280, codecs: ["h264"]);
            if (!viewer.UsesRelay || format.FrameRate != VideoFormat.RelayFrameRate)
                throw new InvalidOperationException("Expected the 30 FPS Cloud profile.");

            Stopwatch? watch = null;
            int frames = 0, targetKbps = 0, pressureFrames = 0;
            bool resized = false;
            const int warmupSeconds = 2, sampleSeconds = 5;
            try
            {
                if (delayMs == 0)
                    await VideoStream.Play(viewer, format, CountFrame, sample.Token);
                else
                    await PlayWithDelayedReceipts(viewer, format, delayMs, CountFrame, sample.Token);
            }
            catch (OperationCanceledException) when (sample.IsCancellationRequested && !ct.IsCancellationRequested) { }
            return (frames / (double)sampleSeconds, targetKbps, resized);

            void CountFrame(DecodedFrame frame)
            {
                // A short startup burst forces one shared-resolution fallback.
                if (framePressure && pressureFrames++ < 25) viewer.SkipVideoFrame();
                targetKbps = frame.Bitrate / 1000;
                resized |= frame.Format is { } current && current.Width != format.Width;
                if (watch is null)
                {
                    watch = Stopwatch.StartNew();
                    sample.CancelAfter(TimeSpan.FromSeconds(warmupSeconds + sampleSeconds));
                }
                else if (watch.Elapsed.TotalSeconds >= warmupSeconds) frames++;
            }
        }
    }

    private static async Task PlayWithDelayedReceipts(Remote viewer, VideoFormat format, int delayMs, Action<DecodedFrame> present, CancellationToken ct)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = Channel.CreateUnbounded<(long Sequence, long Received)>();
        Task writer = SendReceipts();
        try
        {
            // Keep format and decoder changes while delaying only receipt delivery.
            await foreach (var frame in VideoStream.Frames(viewer, format, active.Token, acknowledge: (sequence, token) =>
                pending.Writer.WriteAsync((sequence, Stopwatch.GetTimestamp()), token).AsTask()))
                present(frame);
        }
        finally
        {
            active.Cancel();
            try { await writer; }
            catch (OperationCanceledException) when (active.IsCancellationRequested) { }
        }

        async Task SendReceipts()
        {
            try
            {
                await foreach (var (sequence, received) in pending.Reader.ReadAllAsync(active.Token))
                {
                    var wait = TimeSpan.FromMilliseconds(delayMs) - Stopwatch.GetElapsedTime(received);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, active.Token);
                    await viewer.AcknowledgeVideo(sequence, active.Token);
                }
            }
            finally { active.Cancel(); }
        }
    }

    private sealed class Relay : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly object gate = new();
        private readonly HashSet<TcpClient> clients = [];
        private readonly Task accepting;
        private bool offline;
        internal volatile bool Slow;
        internal volatile bool Blackhole;
        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        internal Relay(int hostPort)
        {
            listener.Start();
            accepting = Accept(hostPort);
        }
        internal bool Offline
        {
            set
            {
                lock (gate)
                {
                    offline = value;
                    if (offline)
                        foreach (var client in clients) client.Dispose();
                }
            }
        }

        private async Task Accept(int hostPort)
        {
            var active = new List<Task>();
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(stop.Token);
                    active.RemoveAll(t => t.IsCompletedSuccessfully);
                    active.Add(Forward(client, hostPort));
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { await Task.WhenAll(active); }
        }

        private async Task Forward(TcpClient client, int hostPort)
        {
            using (client)
            using (var host = new TcpClient { NoDelay = true })
            using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                lock (gate)
                {
                    if (offline) return;
                    clients.Add(client);
                }
                try
                {
                    client.NoDelay = true;
                    await host.ConnectAsync(IPAddress.Loopback, hostPort, lifetime.Token);
                    var downstream = Copy(host.GetStream(), client.GetStream(), true, lifetime.Token);
                    var upstream = Copy(client.GetStream(), host.GetStream(), false, lifetime.Token);
                    await Task.WhenAny(downstream, upstream);
                    lifetime.Cancel();
                    await Task.WhenAll(downstream, upstream);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
                finally { lock (gate) clients.Remove(client); }
            }
        }

        private async Task Copy(Stream source, Stream target, bool downstream, CancellationToken ct)
        {
            var buffer = new byte[4096];
            int count;
            while ((count = await source.ReadAsync(buffer, ct)) != 0)
            {
                if (Blackhole) continue;
                if (downstream && Slow)
                    await Task.Delay(TimeSpan.FromMilliseconds(240 + count / 10.0), ct);
                await target.WriteAsync(buffer.AsMemory(0, count), ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            try { await accepting; }
            finally { listener.Stop(); stop.Dispose(); }
        }
    }
}
