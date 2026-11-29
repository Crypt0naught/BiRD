using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BetterRemoteDesktop;

// A local administrator requests one short recording of the real shared audio path.
// The capture thread retains bounded samples in memory. Decoding and ZIP writing run afterward.
internal sealed class AudioComparison(string directory, Guid id, string codec = OpusAudio.Codec)
{
    private const string RequestName = "audio-comparison.request";
    private const int MaxCaptureBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(12);
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
    private readonly List<Captured> captured = [];
    private readonly List<Encoded> encoded = [];
    private int captureBytes;
    private bool limitReached;

    private sealed record Captured(long Timestamp, int Rate, byte[] Pcm, bool Discontinuity, int Source);
    private sealed record Encoded(long Timestamp, byte[] Pcm, byte[] Packet);

    internal bool Expired => Stopwatch.GetElapsedTime(started) >= Duration;

    internal void Capture(long timestamp, int rate, byte[] pcm, bool discontinuity, int source)
    {
        if (captured.Count >= 6000 || pcm.Length > MaxCaptureBytes - captureBytes) { limitReached = true; return; }
        captured.Add(new(timestamp, rate, pcm, discontinuity, source));
        captureBytes += pcm.Length;
    }

    internal void Encode(long timestamp, ReadOnlySpan<byte> pcm, byte[] packet)
    {
        if (encoded.Count >= 650) { limitReached = true; return; }
        encoded.Add(new(timestamp, pcm.ToArray(), packet));
    }

    internal static AudioComparison? TakeRequest(string directory, string codec = OpusAudio.Codec)
    {
        string request = Path.Combine(directory, RequestName);
        try
        {
            var file = new FileInfo(request);
            if (!file.Exists) return null;
            Guid id = Guid.Empty;
            bool valid = file.Length == 32 && DateTime.UtcNow - file.LastWriteTimeUtc <= TimeSpan.FromSeconds(30) &&
                Guid.TryParseExact(File.ReadAllText(request), "N", out id);
            File.Delete(request);
            return valid ? new(directory, id, codec) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal Task Finish(bool endedEarly) => Task.Run(() =>
    {
        string result = ResultPath(directory, id), temporary = result + ".tmp";
        string active = ActivePath(directory, id);
        try
        {
            if (!File.Exists(active)) return;
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create)) Write(zip, endedEarly);
            File.Move(temporary, result);
            if (!File.Exists(active)) File.Delete(result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { WindowsHostService.Log("Could not save the audio comparison: " + ex.GetType().Name); }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    });

    private void Write(ZipArchive zip, bool endedEarly)
    {
        int sourceIndex = 0;
        foreach (var group in captured.GroupBy(chunk => (chunk.Source, chunk.Rate)))
        {
            string suffix = ++sourceIndex == 1 ? "" : $"-{sourceIndex}";
            using var raw = Open(zip, $"01-Windows-capture{suffix}.wav");
            WriteWaveHeader(raw, group.Key.Rate, group.Sum(chunk => chunk.Pcm.Length));
            foreach (var chunk in group) raw.Write(chunk.Pcm);
        }
        bool aac = codec == AacAudio.Codec;
        int sampleRate = aac ? AacAudio.Rate : OpusAudio.Rate;
        string codecName = aac ? "AAC-LC" : "Opus";
        int encodedBytes = encoded.Sum(frame => frame.Pcm.Length);
        using (var input = Open(zip, $"02-{codecName}-input.wav"))
        {
            WriteWaveHeader(input, sampleRate, encodedBytes);
            foreach (var frame in encoded) input.Write(frame.Pcm);
        }
        var decodeErrors = new List<long>();
        using (var output = Open(zip, $"03-{codecName}-decoded.wav"))
        {
            WriteWaveHeader(output, sampleRate, encodedBytes);
            if (aac) WriteDecodedAac(output, decodeErrors);
            else
            {
                using var decoder = new OpusAudio.Decoder();
                foreach (var frame in encoded)
                {
                    try { output.Write(decoder.Decode(frame.Packet)); }
                    catch (InvalidDataException)
                    {
                        decodeErrors.Add(frame.Timestamp);
                        output.Write(new byte[frame.Pcm.Length]);
                    }
                }
            }
        }
        using (var packets = Open(zip, $"{codec}-packets.bin"))
            foreach (var frame in encoded) AudioStream.Write(packets, frame.Timestamp, frame.Packet, CancellationToken.None).GetAwaiter().GetResult();
        using var timing = Open(zip, "timing.json");
        JsonSerializer.Serialize(timing, new
        {
            startedUtc, requestedSeconds = Duration.TotalSeconds, codec, sampleRate, endedEarly, limitReached, decodeErrors,
            timestampUnit = "100 ns on the Host monotonic clock",
            captured = captured.Select(chunk => new { chunk.Timestamp, chunk.Rate, Frames = chunk.Pcm.Length / 4, chunk.Discontinuity, chunk.Source }),
            encoded = encoded.Select(frame => new { frame.Timestamp, Bytes = frame.Packet.Length })
        }, Wire.Json);
    }

    private void WriteDecodedAac(Stream output, List<long> decodeErrors)
    {
        var decoded = new Dictionary<long, byte[]>();
        try
        {
            using var decoder = new AacAudioDecoder();
            foreach (var frame in encoded)
                if (decoder.Decode(frame.Packet, frame.Timestamp) is { } pcm)
                    decoded[pcm.Timestamp] = pcm.Samples;
            foreach (var pcm in decoder.Drain()) decoded[pcm.Timestamp] = pcm.Samples;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ExternalException)
        { WindowsHostService.Log("Could not decode all AAC-LC diagnostic packets: " + ex.GetType().Name); }

        foreach (var frame in encoded)
        {
            if (decoded.TryGetValue(frame.Timestamp, out var samples) && samples.Length == frame.Pcm.Length)
                output.Write(samples);
            else
            {
                decodeErrors.Add(frame.Timestamp);
                output.Write(new byte[frame.Pcm.Length]);
            }
        }
    }

    private static Stream Open(ZipArchive zip, string name) => zip.CreateEntry(name, CompressionLevel.NoCompression).Open();

    private static void WriteWaveHeader(Stream stream, int rate, int bytes)
    {
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8); writer.Write(bytes + 36); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)2); writer.Write(rate);
        writer.Write(rate * 4); writer.Write((short)4); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(bytes);
    }

    private static string ResultPath(string directory, Guid id) => Path.Combine(directory, $"audio-comparison-{id:N}.zip");
    private static string ActivePath(string directory, Guid id) => Path.Combine(directory, $"audio-comparison-{id:N}.active");

    internal static async Task Request(string directory, string output)
    {
        output = Path.GetFullPath(output);
        if (File.Exists(output) || !Directory.Exists(Path.GetDirectoryName(output)))
            throw new ArgumentException("Choose an unused ZIP filename in an existing folder.");
        await UseResult(directory, result =>
        {
            File.Copy(result, output, overwrite: false);
            return Task.CompletedTask;
        });
    }

    internal static async Task UseResult(string directory, Func<string, Task> consume)
    {
        string request = Path.Combine(directory, RequestName);
        using var lease = File.Open(request + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Guid id = Guid.NewGuid();
        string temporary = request + "." + id.ToString("N"), result = ResultPath(directory, id), active = ActivePath(directory, id);
        try
        {
            File.Delete(request);
            File.WriteAllText(active, "");
            File.WriteAllText(temporary, id.ToString("N"));
            File.Move(temporary, request);
            long started = Stopwatch.GetTimestamp();
            while (!File.Exists(result) && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30))
                await Task.Delay(200);
            if (!File.Exists(result)) throw new TimeoutException("No comparison arrived. Keep BiRD audio playing during the capture.");
            await consume(result);
        }
        finally
        {
            File.Delete(active);
            File.Delete(temporary);
            File.Delete(request);
            File.Delete(result);
        }
    }
}
