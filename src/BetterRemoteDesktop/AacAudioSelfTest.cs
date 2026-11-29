using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class AacAudioSelfTest
{
    internal static async Task Run(string? fixture)
    {
        string state = Path.Combine(Path.GetTempPath(), "bird-aac-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(state);
        Task? archive = null;
        try
        {
            using var wire = new MemoryStream();
            using var encoder = new AacAudioEncoder();
            using var decoder = new AacAudioDecoder();
            const int frameBytes = AacAudio.Frames * AacAudio.Channels * sizeof(short);
            var pcm = new byte[frameBytes];
            var expected = new Queue<long>();
            int produced = 0, decoded = 0;
            long energy = 0;
            long At(int index) => TimeSpan.TicksPerSecond + AudioPlayout.FrameTicks((long)index * AacAudio.Frames, AacAudio.Rate);

            archive = AudioComparison.UseResult(state, VerifyArchive);
            var comparison = AudioComparison.TakeRequest(state, AacAudio.Codec)
                ?? throw new InvalidOperationException("The AAC-LC comparison request was not claimed.");
            for (int frame = 0; frame < 64; frame++)
            {
                for (int sample = 0; sample < AacAudio.Frames; sample++)
                {
                    double phase = Math.Tau * (frame * AacAudio.Frames + sample) / AacAudio.Rate;
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(sample * 4), (short)(10_000 * Math.Sin(440 * phase)));
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(sample * 4 + 2), (short)(8_000 * Math.Sin(770 * phase)));
                }
                comparison.Capture(At(frame), AacAudio.Rate, (byte[])pcm.Clone(), false, 0);
                foreach (var (timestamp, packet) in encoder.Encode(At(frame), pcm, AacAudio.Rate, comparison))
                {
                    if (timestamp != At(produced) || packet.Length is 0 or > AacAudio.MaxPacket)
                        throw new InvalidOperationException("AAC-LC encoder lost the exact sample timeline.");
                    await AudioStream.Write(wire, timestamp, packet, CancellationToken.None);
                    if (produced++ == 19) continue;
                    expected.Enqueue(timestamp);
                    if (decoder.Decode(packet, timestamp) is { } output) CheckOutput(output);
                }
            }
            foreach (var output in decoder.Drain()) CheckOutput(output);
            if (produced < 56 || decoded != produced - 1 || expected.Count != 0 || energy < 1_000_000)
                throw new InvalidOperationException("AAC-LC decode did not preserve every received frame.");
            await comparison.Finish(endedEarly: false);
            await archive;
            if (fixture is not null)
            {
                wire.Position = 0;
                using var file = new FileStream(fixture, FileMode.CreateNew, FileAccess.Write);
                await wire.CopyToAsync(file);
            }
            VerifyDriftTracking();
            Console.WriteLine($"PASS {AacAudio.Rate / 1000.0:0.#} kHz AAC-LC: {produced} Host packets, decoded after a packet drop, drift tracking and diagnostic ZIP verified");

            void CheckOutput((long Timestamp, byte[] Samples) output)
            {
                if (!expected.TryDequeue(out var timestamp) || output.Timestamp != timestamp || output.Samples.Length != frameBytes)
                    throw new InvalidOperationException("AAC-LC decoder changed the Host timeline or sample format.");
                for (int offset = 0; offset < output.Samples.Length; offset += 2)
                {
                    int value = BinaryPrimitives.ReadInt16LittleEndian(output.Samples.AsSpan(offset));
                    energy += (long)value * value;
                }
                decoded++;
            }

            Task VerifyArchive(string path)
            {
                using var zip = ZipFile.OpenRead(path);
                using var timingStream = zip.GetEntry("timing.json")!.Open();
                using var timing = JsonDocument.Parse(timingStream);
                if (timing.RootElement.GetProperty("codec").GetString() != AacAudio.Codec ||
                    timing.RootElement.GetProperty("sampleRate").GetInt32() != AacAudio.Rate ||
                    timing.RootElement.GetProperty("decodeErrors").GetArrayLength() != 0 ||
                    zip.GetEntry("02-AAC-LC-input.wav")?.Length != 44L + produced * frameBytes ||
                    zip.GetEntry("03-AAC-LC-decoded.wav")?.Length != 44L + produced * frameBytes ||
                    zip.GetEntry("aac-lc-packets.bin")?.Length != wire.Length)
                    throw new InvalidOperationException("AAC-LC diagnostics did not preserve the input, wire packets, and decoded audio.");
                return Task.CompletedTask;
            }
        }
        finally
        {
            if (archive is { IsCompleted: false })
            {
                // Let the request release its owned files before cleaning this test directory.
                try { await archive; } catch (TimeoutException) { }
            }
            File.Delete(Path.Combine(state, "audio-comparison.request.lock"));
            Directory.Delete(state);
        }
    }

    // Verify gentle anchor slewing tracks sustained audio-crystal vs QPC drift
    // without accumulating ~40 ms playout-slack loss or triggering a Reset() dropout.
    private static void VerifyDriftTracking()
    {
        using var encoder = new AacAudioEncoder();
        const int chunkFrames = AacAudio.Rate / 100; // 10 ms @ 48 kHz (480 frames)
        var pcm = new byte[chunkFrames * AacAudio.Channels * sizeof(short)];
        long prevTs = 0, lastTs = 0;
        int emitted = 0;
        const int chunks = 3000; // 30 seconds at +200 ppm (+6 ms cumulative, or +1500 ppm = +45 ms > MaxCaptureGap)
        long startTicks = TimeSpan.TicksPerSecond * 10;
        long lastCapture = startTicks;
        for (int i = 0; i < chunks; i++)
        {
            // +1500 ppm clock drift: over 30 s this is +45 ms (> 40 ms MaxCaptureGap),
            // which would previously steal 40 ms of slack and then trigger a destructive Reset().
            long nominal = AudioPlayout.FrameTicks((long)i * chunkFrames, AacAudio.Rate);
            lastCapture = startTicks + nominal + nominal * 15 / 10_000;
            foreach (var (ts, _) in encoder.Encode(lastCapture, pcm, AacAudio.Rate))
            {
                if (prevTs != 0 && ts <= prevTs)
                    throw new InvalidOperationException("AAC-LC drift slewing produced non-monotonic timestamps.");
                prevTs = ts;
                lastTs = ts;
                emitted++;
            }
        }
        // Expect ~1404 frames (30s * 48000 / 1024 = 1406.25, minus 2 MFT priming frames) with zero Reset() drops.
        int minExpected = (int)(30L * AacAudio.Rate / AacAudio.Frames) - 6;
        if (emitted < minExpected)
            throw new InvalidOperationException($"AAC-LC drift slewing unexpectedly dropped frames (emitted={emitted}).");
        // Last emitted packet timestamp should stay within ~100 ms of lastCapture (2 MFT frames + chunk accumulation = ~75 ms).
        long lagMs = (lastCapture - lastTs) / TimeSpan.TicksPerMillisecond;
        if (lagMs is < 40 or > 105)
            throw new InvalidOperationException($"AAC-LC drift slewing did not stay locked to capture clock (lagMs={lagMs}).");
    }
}
