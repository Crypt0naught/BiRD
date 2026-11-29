using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
using System.IO.Compression;

namespace BetterRemoteDesktop;

public static partial class Program
{
    private static async Task AudioRestartBaseline(Options options, CancellationToken ct)
    {
        await using var remote = await Remote.Open(await ResolveRemoteConnection(options, ct), ct, progress: null, audio: true);
        var format = await remote.BeginAudio(ct);
        if (format.Codec != AacAudio.Codec || !AacAudio.IsSupportedRate(format.SampleRate)) throw new InvalidOperationException("Expected AAC-LC at 48000 or 44100 Hz.");
        using var decoder = new AacAudioDecoder(format.SampleRate); using var pcm = new MemoryStream(); using var wire = new MemoryStream();
        var timing = new List<object>(); var began = DateTimeOffset.UtcNow; long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(12))
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct); read.CancelAfter(TimeSpan.FromSeconds(4));
            var (timestamp, packet) = await remote.ReadAudio(read.Token, AacAudio.Codec);
            if (packet.Length == 0) continue;
            await AudioStream.Write(wire, timestamp, packet, ct);
            timing.Add(new { timestamp, bytes = packet.Length, received = AudioStream.ClockNow });
            if (decoder.Decode(packet, timestamp) is { } decoded) pcm.Write(decoded.Samples);
        }
        using var file = new FileStream(options.Required("out"), FileMode.CreateNew, FileAccess.Write);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        using (var output = zip.CreateEntry("decoded.wav").Open())
        using (var writer = new BinaryWriter(output)) {
            writer.Write("RIFF"u8); writer.Write((int)pcm.Length + 36); writer.Write("WAVEfmt "u8); writer.Write(16);
            writer.Write((short)1); writer.Write((short)2); writer.Write(format.SampleRate); writer.Write(format.SampleRate * 4); writer.Write((short)4); writer.Write((short)16);
            writer.Write("data"u8); writer.Write((int)pcm.Length); writer.Write(pcm.ToArray());
        }
        using (var output = zip.CreateEntry("wire.bin").Open()) { wire.Position = 0; wire.CopyTo(output); }
        using (var output = zip.CreateEntry("timing.json").Open()) await JsonSerializer.SerializeAsync(output,
            new { startedUtc = began, endedUtc = DateTimeOffset.UtcNow, codec = format.Codec, sampleRate = format.SampleRate, timing,
                note = "Existing shared stream received and decoded by a new subscriber; does not reopen Host capture." }, cancellationToken: ct);
        Print(new { saved = options.Required("out"), packets = timing.Count });
    }
    // Opt-in integration check: two real network subscribers/decoders, no local playback.
    private static async Task AudioRestartLiveCheck(Options options, CancellationToken ct)
    {
        var connection = await ResolveRemoteConnection(options, ct);
        await using var command = await Remote.Open(connection, ct);
        if (!command.SupportsAudioRestart) throw new InvalidOperationException("Update this Host to support shared audio restart.");
        await RegisterCli(command, options, "codex", ct);
        // Claim only a free lease; never request transfer from another controller.
        await command.Call(new Request(ControlLease.Claim), ct);
        using var recording = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var first = await Remote.Open(connection, ct, progress: null, audio: true);
        await using var second = await Remote.Open(connection, ct, progress: null, audio: true);
        var f = await first.BeginAudio(ct); var s = await second.BeginAudio(ct);
        if (f.Codec != AacAudio.Codec || s.Codec != AacAudio.Codec || !AacAudio.IsSupportedRate(f.SampleRate) || s.SampleRate != f.SampleRate || f.Clock is null || s.Clock is null)
            throw new InvalidOperationException("Both subscribers must negotiate synchronized AAC-LC at the same supported rate.");
        var a = new ConcurrentDictionary<long, AudioCheckPacket>(); var b = new ConcurrentDictionary<long, AudioCheckPacket>();
        var arrivalsA = new ConcurrentDictionary<long, long>(); var arrivalsB = new ConcurrentDictionary<long, long>();
        var clockA = new AudioPlayout.Clock(f.Clock); var clockB = new AudioPlayout.Clock(s.Clock);
        async Task Receive(Remote remote, AudioPlayout.Clock clock, ConcurrentDictionary<long, AudioCheckPacket> packets,
            ConcurrentDictionary<long, long> arrivals)
        {
            using var decoder = new AacAudioDecoder(f.SampleRate);
            long previous = 0;
            var hashes = new Dictionary<long, string>();
            try
            {
                while (!recording.IsCancellationRequested)
                {
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(recording.Token);
                    read.CancelAfter(TimeSpan.FromSeconds(4));
                    var (timestamp, encoded) = await remote.ReadAudio(read.Token, AacAudio.Codec);
                    if (encoded.Length == 0) continue;
                    if (timestamp <= previous) throw new InvalidDataException("Audio timestamps stopped advancing across restart.");
                    previous = timestamp;
                    arrivals[timestamp] = AudioStream.ClockNow;
                    hashes.Add(timestamp, Convert.ToHexString(SHA256.HashData(encoded)));
                    if (decoder.Decode(encoded, timestamp) is { } pcm)
                    {
                        packets[pcm.Timestamp] = new(hashes[pcm.Timestamp], Convert.ToHexString(SHA256.HashData(pcm.Samples)), clock.Target(pcm.Timestamp));
                        hashes.Remove(pcm.Timestamp);
                    }
                }
            }
            catch (OperationCanceledException) when (recording.IsCancellationRequested) { }
        }
        Task ra = Task.Run(() => Receive(first, clockA, a, arrivalsA)), rb = Task.Run(() => Receive(second, clockB, b, arrivalsB));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            if (ra.IsCompleted || rb.IsCompleted) await Task.WhenAll(ra, rb).WaitAsync(ct);
            var before = await command.Call(new Request("status"), ct);
            long restartAt = AudioStream.ClockNow;
            var result = await command.Call(new Request(AudioCapture.RestartOperation), ct);
            await Task.Delay(TimeSpan.FromSeconds(7), ct);
            var after = await command.Call(new Request("status"), ct);
            recording.Cancel(); await Task.WhenAll(ra, rb);
            long[] common = a.Keys.Intersect(b.Keys).Order().Skip(8).ToArray();
            int encodedDifferences = common.Count(t => a[t].Encoded != b[t].Encoded);
            int pcmDifferences = common.Count(t => a[t].Pcm != b[t].Pcm);
            double? maxSkewMs = common.Length == 0 ? null : common.Max(t => Math.Abs(a[t].Target - b[t].Target)) / 10000.0;
            int prior = common.Count(t => Math.Max(a[t].Target, b[t].Target) < restartAt);
            int later = common.Count(t => Math.Min(a[t].Target, b[t].Target) > restartAt + TimeSpan.TicksPerSecond);
            string[] Viewers(JsonElement status) => status.GetProperty("presence").GetProperty("viewers").EnumerateArray()
                .Where(v => !v.TryGetProperty("clientKind", out var kind) || kind.GetString() != "codex")
                .Select(v => v.GetProperty("id").GetString()!).Order().ToArray();
            string[] beforeIds = Viewers(before), afterIds = Viewers(after);
            int subscribers = result.GetProperty("subscribers").GetInt32();
            long overlapStart = Math.Max(arrivalsA.Keys.DefaultIfEmpty(0).Min(), arrivalsB.Keys.DefaultIfEmpty(0).Min());
            long overlapEnd = Math.Min(arrivalsA.Keys.DefaultIfEmpty(0).Max(), arrivalsB.Keys.DefaultIfEmpty(0).Max());
            long[] Missing(ConcurrentDictionary<long, long> own, ConcurrentDictionary<long, long> other) =>
                other.Keys.Where(t => t >= overlapStart && t <= overlapEnd && !own.ContainsKey(t)).Order().ToArray();
            object[] Gaps(ConcurrentDictionary<long, long> arrivals)
            {
                long[] ordered = arrivals.Keys.Order().ToArray();
                return ordered.Zip(ordered.Skip(1), (prior, next) => new {
                    timestamp = next, sourceGapMs = (next - prior) / 10000.0,
                    arrivalGapMs = (arrivals[next] - arrivals[prior]) / 10000.0
                }).Where(g => g.sourceGapMs > 35 || g.arrivalGapMs > 100).Take(16).Cast<object>().ToArray();
            }
            long[] missingFirst = Missing(arrivalsA, arrivalsB), missingSecond = Missing(arrivalsB, arrivalsA);
            var mismatchDetails = common.Where(t => a[t].Encoded != b[t].Encoded || a[t].Pcm != b[t].Pcm).Take(16)
                .Select(t => new { timestamp = t, afterRestartMs = (a[t].Target - restartAt) / 10000.0,
                    encodedMatch = a[t].Encoded == b[t].Encoded, pcmMatch = a[t].Pcm == b[t].Pcm }).ToArray();
            bool pass = common.Length >= 300 && prior >= 100 && later >= 150 && encodedDifferences == 0 && pcmDifferences == 0 && maxSkewMs is <= 20 &&
                subscribers >= 4 && beforeIds.Length >= 2 && beforeIds.SequenceEqual(afterIds);
            var report = new { pass, utc = DateTimeOffset.UtcNow, restart = result, subscribers, beforeViewerIds = beforeIds, afterViewerIds = afterIds,
                firstPackets = a.Count, secondPackets = b.Count, comparedPackets = common.Length, beforePackets = prior, afterPackets = later,
                encodedDifferences, pcmDifferences, maxScheduledSkewMs = maxSkewMs, codec = AacAudio.Codec, sampleRate = 44100,
                missingFirstPackets = missingFirst.Length, missingSecondPackets = missingSecond.Length,
                missingFirstTimestamps = missingFirst.Take(16), missingSecondTimestamps = missingSecond.Take(16),
                firstGaps = Gaps(arrivalsA), secondGaps = Gaps(arrivalsB), mismatchDetails,
                note = "Real network subscribers and decoders stayed on the same connections. Scheduled skew is measured on these test receivers; physical TV/Workstation-2 output and A/V alignment require observation." };
            await using var output = new FileStream(options.Required("out"), FileMode.CreateNew, FileAccess.Write);
            await JsonSerializer.SerializeAsync(output, report, new JsonSerializerOptions { WriteIndented = true }, ct);
            Print(report);
            if (!pass) throw new InvalidOperationException("Live audio restart qualification did not meet every criterion; see the saved report.");
        }
        finally
        {
            recording.Cancel();
            try { await Task.WhenAll(ra, rb); } catch (Exception) when (ct.IsCancellationRequested) { }
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await command.Call(new Request(ControlLease.Release), release.Token); } catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { }
        }
    }
    private sealed record AudioCheckPacket(string Encoded, string Pcm, long Target);
}
