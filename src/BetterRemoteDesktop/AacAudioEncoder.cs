using System.Runtime.InteropServices;
using Concentus;
using static BetterRemoteDesktop.AacAudioNative;

namespace BetterRemoteDesktop;

internal sealed unsafe class AacAudioEncoder : IDisposable
{
    private static readonly Guid Encoder = new("93af0c51-2275-45d2-a35b-f2ba21caed00");
    private const int Flush = 0;
    private const int BeginStreaming = 0x10000000;
    private const int StartOfStream = 0x10000003;
    private const int ProvidesSamples = 0x100;
    private const int MaxPendingFrames = 8;
    private static readonly long MaxCaptureGap = TimeSpan.FromMilliseconds(40).Ticks;

    private readonly Lifetime foundation;
    private readonly short[] frame = new short[AacAudio.Frames * AacAudio.Channels];
    private readonly Queue<PendingFrame> pending = new(MaxPendingFrames);
    private nint transform, outputSample, outputBuffer;
    private IResampler? resampler;
    private short[] converted = [];
    private int captureRate, filled;
    private long anchor, capturedFrames, submittedFrames;

    private sealed record PendingFrame(long Timestamp, AudioComparison? Comparison, byte[]? Pcm);

    internal AacAudioEncoder()
    {
        foundation = new Lifetime();
        try
        {
            using var apartment = new Apartment();
            transform = OpenTransform(Encoder);
            nint input = CreateMediaType(Pcm);
            try { SetType(transform, input, output: false); }
            finally { Release(ref input); }
            nint compressed = CreateMediaType(Aac);
            try
            {
                SetUInt(compressed, AverageBytes, AacAudio.Bitrate / 8);
                SetType(transform, compressed, output: true);
            }
            finally { Release(ref compressed); }
            ValidateOutput();
            OutputInfo info;
            Check(((delegate* unmanaged[Stdcall]<nint, int, OutputInfo*, int>)Slot(transform, 7))
                (transform, 0, &info), "Get AAC encoder output buffer requirements");
            if ((info.Flags & ProvidesSamples) == 0)
                outputSample = MakeSample(Math.Max(info.Size, AacAudio.MaxPacket), out outputBuffer);
            Message(transform, BeginStreaming);
            Message(transform, StartOfStream);
        }
        catch { Dispose(); throw; }
    }

    internal void ResetCapture()
    {
        using var apartment = new Apartment();
        Reset();
    }

    private void Reset()
    {
        Message(transform, Flush);
        Message(transform, StartOfStream);
        pending.Clear();
        anchor = capturedFrames = submittedFrames = 0;
        filled = 0;
        resampler?.ResetMem();
    }

    internal List<(long Timestamp, byte[] Packet)> Encode(long timestamp, byte[] pcm, int rate, AudioComparison? comparison = null)
    {
        using var apartment = new Apartment();
        if (captureRate != rate)
        {
            captureRate = rate;
            resampler = rate == AacAudio.Rate ? null : ResamplerFactory.CreateResampler(AacAudio.Channels, rate, AacAudio.Rate, quality: 3);
            converted = resampler is null ? [] : new short[(AudioStream.MaxFrames * AacAudio.Rate / rate + 2) * AacAudio.Channels];
            if (anchor != 0) Reset();
        }
        Span<short> samples = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
        int inputFrames = samples.Length / AacAudio.Channels;
        if (anchor != 0)
        {
            long drift = timestamp - (anchor + AudioPlayout.FrameTicks(capturedFrames, rate));
            if (Math.Abs(drift) > MaxCaptureGap)
                Reset();
            else if (drift != 0 && inputFrames > 0)
            {
                // Track small audio-crystal vs QPC clock drift gently (at most 0.2% = 2 ms/s)
                // so anchor never accumulates ~40 ms of playout-slack loss or triggers a Reset() drop.
                long maxSlew = Math.Max(1, AudioPlayout.FrameTicks(inputFrames, rate) / 500);
                anchor += Math.Clamp(drift, -maxSlew, maxSlew);
            }
        }
        if (anchor == 0) anchor = timestamp;

        capturedFrames += inputFrames;
        if (resampler is not null)
        {
            int consumed = inputFrames, produced = converted.Length / AacAudio.Channels;
            resampler.ProcessInterleaved(samples, ref consumed, converted, ref produced);
            if (consumed != inputFrames) throw new InvalidOperationException("Incomplete AAC audio resampling.");
            samples = converted.AsSpan(0, produced * AacAudio.Channels);
        }

        var packets = new List<(long Timestamp, byte[] Packet)>();
        while (!samples.IsEmpty)
        {
            int count = Math.Min(frame.Length - filled, samples.Length);
            samples[..count].CopyTo(frame.AsSpan(filled));
            samples = samples[count..];
            filled += count;
            if (filled != frame.Length) continue;

            long start = AudioPlayout.FrameTicks(submittedFrames, AacAudio.Rate);
            long duration = AudioPlayout.FrameTicks(submittedFrames + AacAudio.Frames, AacAudio.Rate) - start;
            if (pending.Count == MaxPendingFrames)
                throw new InvalidDataException("The AAC encoder buffered too many frames.");
            ReadOnlySpan<byte> frameBytes = MemoryMarshal.AsBytes(frame.AsSpan());
            Submit(frameBytes, start, duration);
            pending.Enqueue(new(anchor + start, comparison, comparison is null ? null : frameBytes.ToArray()));
            submittedFrames += AacAudio.Frames;
            filled = 0;

            while (ReadPacket() is { } packet)
            {
                if (!pending.TryDequeue(out var source)) throw new InvalidDataException("Unexpected AAC encoder output.");
                if (comparison is not null && ReferenceEquals(comparison, source.Comparison))
                    comparison.Encode(source.Timestamp, source.Pcm, packet);
                packets.Add((source.Timestamp, packet));
            }
        }
        return packets;
    }

    private void Submit(ReadOnlySpan<byte> bytes, long start, long duration)
    {
        nint sample = MakeSample(bytes.Length, out nint buffer);
        try
        {
            WriteBuffer(buffer, bytes);
            SetSampleTime(sample, start, duration);
            Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)Slot(transform, 24))
                (transform, 0, sample, 0), "Submit AAC PCM");
        }
        finally
        {
            Release(ref buffer);
            Release(ref sample);
        }
    }

    private byte[]? ReadPacket()
    {
        if (outputBuffer != 0) SetBufferLength(outputBuffer, 0);
        var packet = new Output { Sample = outputSample };
        int status;
        int result = ((delegate* unmanaged[Stdcall]<nint, int, int, Output*, int*, int>)Slot(transform, 25))
            (transform, 0, 1, &packet, &status);
        try
        {
            if (result == NeedInput) return null;
            Check(result, "Read AAC encoder output");
            if (packet.Sample == 0) throw new InvalidDataException("The AAC encoder returned no packet.");
            return packet.Sample == outputSample
                ? ReadBuffer(outputBuffer, AacAudio.MaxPacket)
                : ReadSample(packet.Sample, AacAudio.MaxPacket);
        }
        finally
        {
            Release(ref packet.Events);
            if (packet.Sample != outputSample) Release(ref packet.Sample);
        }
    }

    private void ValidateOutput()
    {
        nint media;
        Check(((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)Slot(transform, 18))
            (transform, 0, &media), "Verify AAC output format");
        try
        {
            // HEAACWAVEINFO fields after WAVEFORMATEX precede the AudioSpecificConfig.
            byte[] config = GetBlob(media, UserData);
            var (asc0, asc1) = AacAudio.AudioSpecificConfig(AacAudio.Rate);
            if (config.Length < 14 || config[0] != 0 || config[1] != 0 || config[12] != asc0 || config[13] != asc1 ||
                GetUInt(media, SamplesPerSecond) != AacAudio.Rate || GetUInt(media, ChannelCount) != AacAudio.Channels ||
                GetUInt(media, AverageBytes) != AacAudio.Bitrate / 8)
                throw new InvalidDataException($"Windows did not configure raw {AacAudio.Rate / 1000.0:0.#} kHz stereo AAC-LC.");
        }
        finally { Release(ref media); }
    }

    public void Dispose()
    {
        using var apartment = new Apartment();
        Release(ref outputBuffer);
        Release(ref outputSample);
        Release(ref transform);
        foundation.Dispose();
    }
}
