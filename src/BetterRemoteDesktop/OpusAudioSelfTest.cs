using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Numerics;
using System.Collections.Concurrent;
using System.Threading.Channels;
using static BetterRemoteDesktop.HostConnectionDiagnostics;

namespace BetterRemoteDesktop;

internal static class OpusAudioSelfTest
{
    internal static async Task Run(string? fixture = null)
    {
        await using var fixtureStream = fixture is null ? null : new FileStream(fixture, FileMode.CreateNew, FileAccess.Write);
        int checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
        CheckDiagnosticsGrant(Check);

        foreach (int rate in new[] { 8000, 44100, 48000, 96000, 192000 })
        {
            using var encoder = new OpusAudio.Encoder();
            using var decoder = new OpusAudio.Decoder();
            int sourceFrames = rate * 2, packets = 0;
            long bytes = 0, energy = 0;
            Complex left440 = 0, right880 = 0, left880 = 0, right440 = 0;
            long previousTime = 0;
            for (int start = 0; start < sourceFrames;)
            {
                int count = Math.Min(sourceFrames - start, packets % 2 == 0 ? 137 : 4096);
                byte[] pcm = new byte[count * 4];
                for (int sample = 0; sample < count; sample++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(sample * 4), (short)(12000 * Math.Sin(2 * Math.PI * 440 * (start + sample) / rate)));
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(sample * 4 + 2), (short)(12000 * Math.Sin(2 * Math.PI * 880 * (start + sample) / rate)));
                }
                long time = TimeSpan.TicksPerSecond + (long)start * TimeSpan.TicksPerSecond / rate;
                foreach (var (stamp, packet) in encoder.Encode(time, pcm, rate))
                {
                    Check(stamp > previousTime, "Opus packet timestamps advance.");
                    previousTime = stamp;
                    Check(packet.Length == OpusAudio.Bitrate / 8 / 50, "Opus uses its bounded 96 kbps target.");
                    byte[] decoded = decoder.Decode(packet);
                    Check(decoded.Length == OpusAudio.Frames * 4, "Each packet decodes to 20 ms stereo PCM.");
                    var samples = MemoryMarshal.Cast<byte, short>(decoded.AsSpan());
                    for (int i = 0; i < samples.Length; i += 2)
                    {
                        int sample = packets * OpusAudio.Frames + i / 2;
                        energy += (long)samples[i] * samples[i] + (long)samples[i + 1] * samples[i + 1];
                        var phase440 = Complex.FromPolarCoordinates(1, -2 * Math.PI * 440 * sample / OpusAudio.Rate);
                        var phase880 = Complex.FromPolarCoordinates(1, -2 * Math.PI * 880 * sample / OpusAudio.Rate);
                        left440 += samples[i] * phase440;
                        left880 += samples[i] * phase880;
                        right880 += samples[i + 1] * phase880;
                        right440 += samples[i + 1] * phase440;
                    }
                    packets++;
                    bytes += packet.Length;
                    if (fixtureStream is not null && rate == 48000)
                        await AudioStream.Write(fixtureStream, stamp, packet, CancellationToken.None);
                }
                start += count;
            }
            Check(packets is >= 99 and <= 100, "Resampling preserves two seconds of captured audio.");
            Check(energy > 1_000_000, "Decoded audio contains the captured signal.");
            Check(left440.Magnitude > left880.Magnitude * 10 && right880.Magnitude > right440.Magnitude * 10,
                "Resampled and decoded stereo channels retain their independent test tones.");
            Check(bytes < sourceFrames * 4 / 2, "Compression reduces bandwidth at every supported capture rate.");
            Console.WriteLine($"PASS Opus stereo {rate} Hz capture: {packets} packets, {bytes} bytes");
        }

        // B1 regression: OpusAudio.Decoder.Decode must return distinct, non-aliased PCM arrays per packet.
        using (var enc = new OpusAudio.Encoder())
        using (var dec = new OpusAudio.Decoder())
        {
            byte[] pcmA = new byte[OpusAudio.Frames * 4];
            byte[] pcmB = new byte[OpusAudio.Frames * 4];
            for (int i = 0; i < OpusAudio.Frames; i++)
            {
                short sA = (short)(14000 * Math.Sin(2 * Math.PI * 440 * i / OpusAudio.Rate));
                short sB = (short)(14000 * Math.Sin(2 * Math.PI * 1320 * i / OpusAudio.Rate));
                BinaryPrimitives.WriteInt16LittleEndian(pcmA.AsSpan(i * 4), sA);
                BinaryPrimitives.WriteInt16LittleEndian(pcmA.AsSpan(i * 4 + 2), sA);
                BinaryPrimitives.WriteInt16LittleEndian(pcmB.AsSpan(i * 4), sB);
                BinaryPrimitives.WriteInt16LittleEndian(pcmB.AsSpan(i * 4 + 2), sB);
            }
            var pA = enc.Encode(TimeSpan.TicksPerSecond, pcmA, OpusAudio.Rate)[0].Packet;
            var pB = enc.Encode(TimeSpan.TicksPerSecond + TimeSpan.TicksPerMillisecond * 20, pcmB, OpusAudio.Rate)[0].Packet;
            byte[] d1 = dec.Decode(pA);
            byte[] d1Snapshot = d1.ToArray();
            byte[] d2 = dec.Decode(pB);
            Check(!ReferenceEquals(d1, d2) && d1.AsSpan().SequenceEqual(d1Snapshot) && !d1.AsSpan().SequenceEqual(d2),
                "OpusAudio.Decoder.Decode returns distinct non-aliased buffers across consecutive packets.");
            Console.WriteLine("PASS OpusAudio.Decoder returns distinct non-aliased PCM buffers per packet");
        }

        using (var encoder = new OpusAudio.Encoder())
        {
            var partial = encoder.Encode(TimeSpan.TicksPerSecond, new byte[480 * 4], 48000);
            Check(partial.Count == 0, "A half-frame waits for more capture samples.");
            encoder.ResetCapture();
            var fresh = encoder.Encode(TimeSpan.TicksPerSecond * 2, new byte[960 * 4], 48000);
            Check(fresh.Count == 1 && fresh[0].Timestamp == TimeSpan.TicksPerSecond * 2, "Output replacement discards partial stale audio.");
            encoder.Encode(TimeSpan.TicksPerSecond * 3, new byte[480 * 4], 48000);
            Check(encoder.Encode(TimeSpan.TicksPerSecond * 4, new byte[480 * 4], 48000).Count == 0, "A capture gap discards partial audio.");
        }
        using (var encoder = new OpusAudio.Encoder())
        {
            long start = TimeSpan.TicksPerSecond;
            long ms = TimeSpan.TicksPerMillisecond;
            byte[] halfFrame = new byte[480 * 4];
            int[] captureMs = [0, 16, 12, 35, 32, 56];
            var stamps = captureMs.SelectMany(offset => encoder.Encode(start + offset * ms, halfFrame, 48000))
                .Select(frame => frame.Timestamp);
            Check(stamps.SequenceEqual([start, start + 20 * ms, start + 40 * ms]),
                "WASAPI packet timestamp jitter must not add gaps or overlaps to shared Opus frames.");
            var afterGap = encoder.Encode(start + 150 * ms, new byte[960 * 4], 48000);
            Check(afterGap.Count == 1 && afterGap[0].Timestamp == start + 150 * ms,
                "A real capture gap reanchors the shared Opus timeline.");
            Console.WriteLine("PASS jittery capture timestamps produce steady 20 ms Opus frames and retain real gaps");
        }

        Check(!JsonSerializer.Serialize(new Request(AudioStream.Operation), Wire.Json).Contains("audioCodec"), "Legacy requests preserve their shape.");
        Check(JsonSerializer.Serialize(new Request(AudioStream.Operation, AudioCodec: OpusAudio.Codec), Wire.Json).Contains("\"audioCodec\":\"opus\""), "Updated viewers offer Opus on the existing audio route.");
        var legacy = Remote.ParseAudioFormat(JsonSerializer.SerializeToElement(new { sampleRate = 44100 }));
        Check(legacy.SampleRate == 44100 && !legacy.Opus, "Updated viewers accept legacy PCM hosts.");
        var compressed = Remote.ParseAudioFormat(JsonSerializer.SerializeToElement(new { sampleRate = 48000, codec = "opus", channels = 2, frameMs = 20 }));
        Check(compressed.Opus, "Updated viewers recognize the agreed Opus format.");
        Check(!Remote.SupportsSynchronizedAudio(JsonSerializer.SerializeToElement(new { sharedOpus = true })) &&
            !Remote.SupportsSynchronizedAudio(JsonSerializer.SerializeToElement(new { sharedOpus = false, playoutDelayMs = 400 })) &&
            Remote.SupportsSynchronizedAudio(JsonSerializer.SerializeToElement(new { sharedOpus = true, playoutDelayMs = 400 })),
            "Shared playout requires an explicit Host format and a recognized delay.");
        CheckScheduledPlayback();
        Check(!AudioStream.IsStale(1000, 1000 + AudioStream.MaxQueuedAudioAge.Ticks) &&
            AudioStream.IsStale(1000, 1001 + AudioStream.MaxQueuedAudioAge.Ticks),
            "Slow transport drops queued audio once it is past the playback latency limit.");
        foreach (object malformed in new object[] {
            new { sampleRate = 44100, codec = "opus", channels = 2, frameMs = 20 },
            new { sampleRate = 48000, codec = "aac", channels = 2, frameMs = 20 },
            new { sampleRate = 48000, codec = "opus", channels = 1, frameMs = 20 },
            new { sampleRate = 48000, codec = "opus", channels = 2, frameMs = 60 }
        })
        {
            try { Remote.ParseAudioFormat(JsonSerializer.SerializeToElement(malformed)); throw new InvalidOperationException("Invalid codec negotiation accepted."); }
            catch (InvalidDataException) { checks++; }
        }

        foreach (bool opus in new[] { false, true })
        {
            using var packet = new MemoryStream();
            byte[] payload = opus ? new byte[241] : new byte[8];
            await AudioStream.Write(packet, 42, payload, CancellationToken.None);
            packet.Position = 0;
            var decoded = await AudioStream.Read(packet, CancellationToken.None, opus);
            Check(decoded.Timestamp == 42 && decoded.Samples.SequenceEqual(payload), "PCM and Opus framing preserve exact payloads.");
            packet.SetLength(0);
            await AudioStream.Write(packet, 42, [], CancellationToken.None);
            packet.Position = 0;
            Check((await AudioStream.Read(packet, CancellationToken.None, opus)).Samples.Length == 0, "Silence keepalive remains empty.");
        }
        foreach (int length in new[] { -1, OpusAudio.MaxPacket + 1, int.MaxValue })
        {
            byte[] header = new byte[12];
            BinaryPrimitives.WriteInt64BigEndian(header, 42);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8), length);
            try { await AudioStream.Read(new MemoryStream(header), CancellationToken.None, opus: true); throw new InvalidOperationException("Unbounded audio allocation accepted."); }
            catch (InvalidDataException) { checks++; }
        }
        await SharedAudio();
        await CompareLivePackets();
        await CaptureRecovery(replacementWorks: true);
        await CaptureRecovery(replacementWorks: false);
        await CaptureRecovery(replacementWorks: true, nativeMixOnly: true);

        var recovery = new AudioCapture.DiscontinuityRecovery();
        long second = TimeSpan.TicksPerSecond;
        Check(!recovery.ShouldReopen(0) && !recovery.ShouldReopen(1) &&
            !recovery.ShouldReopen(2) && !recovery.ShouldReopen(3 * second), "isolated or spaced-out capture glitches do not reopen audio");
        recovery.SourceChanged();
        Check(!recovery.ShouldReopen(4 * second) && !recovery.ShouldReopen(4 * second + 1) &&
            !recovery.ShouldReopen(4 * second + 2) && recovery.ShouldReopen(4 * second + 3), "four closely spaced capture glitches reopen audio");
        recovery.SourceChanged();
        Check(!recovery.ShouldReopen(5 * second) && !recovery.ShouldReopen(6 * second) &&
            !recovery.ShouldReopen(7 * second) && !recovery.ShouldReopen(8 * second), "recovery is throttled even if the endpoint changes");
        Check(!recovery.ShouldReopen(35 * second) && !recovery.ShouldReopen(35 * second + 1) &&
            !recovery.ShouldReopen(35 * second + 2) && recovery.ShouldReopen(35 * second + 3), "persistent capture glitches can recover after cooldown");
        Console.WriteLine($"Opus audio checks passed: {checks}.");
    }

    private static async Task CompareLivePackets()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-audio-compare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string output = Path.Combine(root, "comparison.zip");
            var source = new FixtureSource();
            var capture = new AudioCapture(source, () => source.EndpointId, () => { }, null, comparisonDirectory: root);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task comparison = AudioComparison.Request(root, output);
            using var viewer = capture.Subscribe()!;
            using var sink = new FixtureSink();
            Task send = viewer.Send(sink, timeout.Token);
            try
            {
                long start = AudioStream.ClockNow;
                byte[] pcm = new byte[AacAudio.Frames * 4];
                for (int i = 0; i < AacAudio.Frames; i++)
                {
                    short sample = (short)(12_000 * Math.Sin(2 * Math.PI * 440 * i / AacAudio.Rate));
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4), sample);
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4 + 2), sample);
                }
                var wire = new List<byte>();
                int emitted = 0;
                const int submitted = 4;
                for (int i = 0; i < submitted; i++)
                    source.Input.Enqueue((start + AudioPlayout.FrameTicks((long)i * AacAudio.Frames, AacAudio.Rate), pcm, i == 0));
                while (true)
                {
                    byte[] packet = await sink.Packets.Reader.ReadAsync(timeout.Token);
                    if (BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(8)) == 0) break;
                    wire.AddRange(packet);
                    emitted++;
                }
                capture.Stop();
                await comparison.WaitAsync(timeout.Token);
                using var zip = System.IO.Compression.ZipFile.OpenRead(output);
                byte[] expected = [.. pcm, .. pcm, .. pcm, .. pcm];
                if (emitted is < 2 or > submitted || !Read("01-Windows-capture.wav").AsSpan(44).SequenceEqual(expected) ||
                    !Read("02-AAC-LC-input.wav").AsSpan(44).SequenceEqual(expected.AsSpan(0, emitted * pcm.Length)) ||
                    !Read("aac-lc-packets.bin").SequenceEqual(wire))
                    throw new InvalidOperationException("Comparison did not record the actual PCM and packets sent to the viewer.");
                byte[] decoded = Read("03-AAC-LC-decoded.wav");
                using var timing = JsonDocument.Parse(Read("timing.json"));
                if (decoded.Length != emitted * pcm.Length + 44 || !decoded.AsSpan(44).ContainsAnyExcept((byte)0) ||
                    !timing.RootElement.GetProperty("captured")[0].GetProperty("discontinuity").GetBoolean() ||
                    !timing.RootElement.GetProperty("endedEarly").GetBoolean() ||
                    Directory.EnumerateFiles(root, "audio-comparison-*").Any())
                    throw new InvalidOperationException("Comparison lost decoded audio, capture evidence, or temporary file cleanup.");
                byte[] Read(string name)
                {
                    using var entry = zip.GetEntry(name)!.Open();
                    using var buffer = new MemoryStream();
                    entry.CopyTo(buffer);
                    return buffer.ToArray();
                }
            }
            finally { capture.Stop(); await send; }
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine("PASS comparison archives exact live AAC-LC input and wire packets, Windows capture, decoded sound and timing");
    }

    private static void CheckDiagnosticsGrant(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-audio-grant-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var endpoint = new CloudEndpoint("Fixture", "wss://test.invalid/nest", "machine-1", new string('a', 64));
            File.WriteAllText(CloudTransport.SettingsPath(root), JsonSerializer.Serialize(new CloudHostSettings([endpoint]), Wire.Json));
            var now = DateTimeOffset.UtcNow;
            check(AudioDiagnosticsGrant.Read(root, now) is null, "Remote audio diagnostics start disabled.");
            var grant = AudioDiagnosticsGrant.Arm(root, "codex", null, 20, now);
            var challenge = new string('A', 64);
            var proof = NestControlProof.Issue(endpoint.HostId, endpoint.Key, "codex", challenge, now);
            var account = proof.Verify([endpoint], challenge, now);
            check(AudioDiagnosticsGrant.Read(root, now) == grant && grant.Allows(account, proof.HostId),
                "A current grant authorizes its verified Nest account and Host enrollment.");
            check(!grant.Allows(proof.Verify([endpoint], new string('B', 64), now), proof.HostId) &&
                !grant.Allows(account! with { Name = "other" }, proof.HostId) &&
                !grant.Allows(account! with { Nest = new Uri("wss://other.invalid/nest") }, proof.HostId) &&
                !grant.Allows(account, "machine-2"), "The grant rejects another connection, account, Nest or Host.");
            check(AudioDiagnosticsGrant.Read(root, now.AddMinutes(20)) is null, "Remote recording authorization expires.");
            AudioDiagnosticsGrant.Disarm(root);
            check(AudioDiagnosticsGrant.Read(root, now) is null, "Disarming immediately removes remote authorization.");
        }
        finally
        {
            File.Delete(CloudTransport.SettingsPath(root));
            AudioDiagnosticsGrant.Disarm(root);
            Directory.Delete(root);
        }
    }

    private static void CheckScheduledPlayback()
    {
        const long ms = TimeSpan.TicksPerMillisecond;
        const int frames = 960, rate = 48000;
        long capture = 15_000 * ms;
        var clock = new AudioPlayout.Clock(new(200 * ms, 12 * ms));
        long localTarget = clock.Target(capture);
        long lateViewerTarget = new AudioPlayout.Clock(new(-800 * ms, 45 * ms)).Target(capture);
        if (localTarget + 200 * ms != lateViewerTarget - 800 * ms)
            throw new Exception("Late viewer's audio target shifted the shared capture timeline.");
        var first = AudioPlayout.Plan(localTarget, localTarget - 10 * ms, frames, 5000, rate);
        var second = AudioPlayout.Plan(lateViewerTarget, lateViewerTarget - 50 * ms, frames, 5000, rate);
        if (first != (480, 0, false) || second != (2400, 0, false))
            throw new Exception("Independent output queues did not align to the same Host frame.");
        long now = AudioStream.ClockNow;
        if (clock.Observe(new(220 * ms, 100 * ms), now) ||
            !clock.Observe(new(205 * ms, 13 * ms), now) ||
            clock.TargetAt(capture, now + 2000 * ms) != localTarget - 2 * ms ||
            clock.TargetAt(capture, now + 6000 * ms) != localTarget - 5 * ms)
            throw new Exception("Clock refresh did not reject queued probes and slew cleanly.");
        if (AudioPlayout.Plan(localTarget, localTarget + 8 * ms, frames, 5000, rate) != (0, 384, false) ||
            AudioPlayout.Plan(localTarget, localTarget + 21 * ms, frames, 0, rate) != (0, frames, false) ||
            AudioPlayout.Plan(localTarget, localTarget - 10 * ms, frames, 1024, rate) != (0, 0, true) ||
            AudioPlayout.Plan(localTarget, localTarget - 90 * ms, frames, 5000, rate) != (0, 0, true) ||
            AudioPlayout.Plan(localTarget, localTarget - 3000 * ms, frames, 5000, rate) != (0, frames, false))
            throw new Exception("Synchronized audio did not bound late and early packet corrections.");
        Console.WriteLine("PASS scheduled audio aligns independent output queues, trims late samples and bounds waits");
    }

    private static async Task SharedAudio()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var source = new FixtureSource();
        var events = new ConcurrentQueue<(AudioEvent Event, AudioSnapshot? Snapshot)>();
        var capture = new AudioCapture(source, () => source.EndpointId, () => { }, null,
            (reason, snapshot, _, _) => events.Enqueue((reason, snapshot)));
        using var first = capture.Subscribe()!;
        using var second = capture.Subscribe()!;
        using var slow = capture.Subscribe()!;
        using var a = new FixtureSink();
        using var b = new FixtureSink();
        using var blocked = new FixtureSink(block: true);
        var firstSend = first.Send(a, deadline.Token);
        var secondSend = second.Send(b, deadline.Token);
        var slowSend = slow.Send(blocked, deadline.Token);
        try
        {
            long firstCapture = AudioStream.ClockNow;
            long Stamp(int frame) => firstCapture + AudioPlayout.FrameTicks((long)frame * AacAudio.Frames, AacAudio.Rate);
            byte[] pcm = new byte[AacAudio.Frames * 4];
            source.Input.Enqueue((Stamp(0), pcm, false));
            source.Input.Enqueue((Stamp(1), pcm, false));
            for (int i = 0; i < 18; i++)
            {
                source.Input.Enqueue((Stamp(i + 2), pcm, false));
                byte[] packet = await a.Packets.Reader.ReadAsync(deadline.Token);
                byte[] copy = await b.Packets.Reader.ReadAsync(deadline.Token);
                if (!packet.SequenceEqual(copy) || BinaryPrimitives.ReadInt64BigEndian(packet) != Stamp(i))
                    throw new InvalidOperationException("Shared audio viewers received different source packets.");
            }
            if (slowSend.IsCompleted || blocked.Packets.Reader.TryRead(out _))
                throw new InvalidOperationException("The stalled viewer was not isolated from the active subscribers.");
        }
        finally
        {
            capture.Stop();
            await Task.WhenAll(firstSend, secondSend, slowSend);
        }
        if (events.Any(e => e.Event is AudioEvent.CaptureDiscontinuity or AudioEvent.CaptureReopened) ||
            events.Where(e => e.Event == AudioEvent.ViewerQueueDrops).Single().Snapshot is not { QueueOverruns: > 0, CaptureId: not null })
            throw new InvalidOperationException("Audio backlog must be diagnosed per viewer without reporting a capture discontinuity.");
        Console.WriteLine("PASS shared AAC-LC capture sends identical timestamped packets while a slow viewer's queue fills");
    }

    private static async Task CaptureRecovery(bool replacementWorks, bool nativeMixOnly = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var initial = new FixtureSource();
        var replacement = new FixtureSource(nativeMixOnly ? AacAudio.LegacyRate : AacAudio.Rate);
        var expected = replacementWorks ? AudioEvent.CaptureReopened : AudioEvent.CaptureReopenFailed;
        var reopened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new AudioCapture(initial, () => initial.EndpointId, () => { }, null,
            (reason, _, _, _) => { if (reason == expected) reopened.TrySetResult(); },
            (id, rate) =>
            {
                if (id != initial.EndpointId) throw new ArgumentException("The same selected output should be reopened.");
                if (rate == AacAudio.Rate && nativeMixOnly)
                    throw new COMException("Synthetic 44.1 kHz format rejection.", unchecked((int)0x88890008));
                if (rate != (nativeMixOnly ? 0 : AacAudio.Rate))
                    throw new ArgumentException("The reopened output should follow the preferred capture format policy.");
                return replacementWorks ? replacement : throw new ExternalException("Synthetic device open failure.", -1);
            });
        using var viewer = capture.Subscribe()!;
        using var sink = new FixtureSink();
        var send = viewer.Send(sink, deadline.Token);
        try
        {
            for (int i = 0; i < AudioCapture.DiscontinuityRecovery.Threshold; i++)
                initial.Input.Enqueue((AudioStream.ClockNow, new byte[AacAudio.Frames * 4], true));
            await reopened.Task.WaitAsync(deadline.Token);
            if (initial.Disposed != replacementWorks) throw new InvalidOperationException("A failed reopen must keep the prior source.");

            var active = replacementWorks ? replacement : initial;
            long timestamp = AudioStream.ClockNow + 100 * TimeSpan.TicksPerMillisecond;
            int frames = active.SampleRate / 50;
            for (int i = 0; i < 5; i++)
                active.Input.Enqueue((timestamp + AudioPlayout.FrameTicks((long)i * frames, active.SampleRate), new byte[frames * 4], false));
            while (BinaryPrimitives.ReadInt64BigEndian(await sink.Packets.Reader.ReadAsync(deadline.Token)) != timestamp) { }
        }
        finally
        {
            capture.Stop();
            await send;
        }
        Console.WriteLine(nativeMixOnly ? "PASS native-rate capture fallback preserves the shared AAC-LC timeline" :
            replacementWorks ? "PASS repeated capture glitches reopen the output and preserve the viewer connection" :
            "PASS a failed capture reopen preserves the current output and viewer connection");
    }

    private sealed class FixtureSource(int sampleRate = AacAudio.Rate) : IAudioCaptureSource
    {
        internal readonly ConcurrentQueue<(long Timestamp, byte[] Samples, bool Discontinuity)> Input = new();
        public int SampleRate { get; } = sampleRate;
        public string PlaybackName => "Fixture";
        public string EndpointId => "Fixture";
        internal bool Disposed { get; private set; }
        public (long Timestamp, byte[] Samples, bool Discontinuity)? Read() => Input.TryDequeue(out var packet) ? packet : null;
        public void Dispose() => Disposed = true;
    }

    private sealed class FixtureSink(bool block = false) : MemoryStream
    {
        internal readonly Channel<byte[]> Packets = Channel.CreateUnbounded<byte[]>();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (block) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            else Packets.Writer.TryWrite(buffer.ToArray());
        }
    }
}
