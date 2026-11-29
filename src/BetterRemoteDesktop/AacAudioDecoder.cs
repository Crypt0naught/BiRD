using static BetterRemoteDesktop.AacAudioNative;

namespace BetterRemoteDesktop;

internal sealed unsafe class AacAudioDecoder : IDisposable
{
    private static readonly Guid Decoder = new("32d186a7-218f-4c75-8876-dd77273a8999");
    private static readonly Guid BlockAlignment = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private const int FrameBytes = AacAudio.Frames * AacAudio.Channels * sizeof(short);
    private const int MaxPendingFrames = 8;
    private const int ProvidesSamples = 0x100;
    private readonly int sampleRate;
    private readonly long frameTicks;
    private readonly Queue<long> pending = new();
    private readonly Lifetime lifetime = new();
    private nint transform;
    private bool draining;

    internal AacAudioDecoder(int sampleRate = AacAudio.Rate)
    {
        if (!AacAudio.IsSupportedRate(sampleRate))
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Unsupported AAC-LC sample rate.");
        this.sampleRate = sampleRate;
        frameTicks = AudioPlayout.FrameTicks(AacAudio.Frames, sampleRate);
        var (asc0, asc1) = AacAudio.AudioSpecificConfig(sampleRate);
        try
        {
            using var apartment = new Apartment();
            transform = OpenTransform(Decoder);
            nint inputType = CreateMediaType(Aac, sampleRate);
            try
            {
                // HEAACWAVEINFO extension, then AudioSpecificConfig for 48 kHz (0x11,0x90) or legacy 44.1 kHz (0x12,0x10) stereo AAC-LC.
                SetBlob(inputType, UserData, [0, 0, 0x29, 0, 0, 0, 0, 0, 0, 0, 0, 0, asc0, asc1]);
                SetUInt(inputType, AverageBytes, AacAudio.Bitrate / 8);
                SetType(transform, inputType, output: false);
            }
            finally { Release(ref inputType); }
            ConfigureOutput();
            Message(transform, 0x10000000); // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING
            Message(transform, 0x10000003); // MFT_MESSAGE_NOTIFY_START_OF_STREAM
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void ConfigureOutput()
    {
        nint outputType = CreateMediaType(Pcm, sampleRate);
        try
        {
            int blockAlignment = AacAudio.Channels * sizeof(short);
            SetUInt(outputType, BlockAlignment, blockAlignment);
            SetUInt(outputType, AverageBytes, sampleRate * blockAlignment);
            SetType(transform, outputType, output: true);
        }
        finally { Release(ref outputType); }
    }

    internal (long Timestamp, byte[] Samples)? Decode(byte[] packet, long timestamp)
    {
        ObjectDisposedException.ThrowIf(transform == 0, this);
        if (draining) throw new InvalidOperationException("The AAC decoder has already been drained.");
        if (packet.Length is 0 or > AacAudio.MaxPacket || timestamp <= 0 || pending.Count >= MaxPendingFrames)
            throw new InvalidDataException("Invalid AAC-LC decoder input.");
        using var apartment = new Apartment();
        nint sample = MakeSample(packet.Length, out var buffer);
        try
        {
            WriteBuffer(buffer, packet);
            SetSampleTime(sample, timestamp, frameTicks);
            Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)Slot(transform, 24))
                (transform, 0, sample, 0), "Submit AAC-LC packet");
            pending.Enqueue(timestamp);
        }
        finally
        {
            Release(ref buffer);
            Release(ref sample);
        }
        return ReadOutput();
    }

    internal IReadOnlyList<(long Timestamp, byte[] Samples)> Drain()
    {
        ObjectDisposedException.ThrowIf(transform == 0, this);
        if (draining) return [];
        draining = true;
        using var apartment = new Apartment();
        Message(transform, 0x10000002); // MFT_MESSAGE_NOTIFY_END_OF_STREAM
        Message(transform, 0x1); // MFT_MESSAGE_COMMAND_DRAIN
        var frames = new List<(long Timestamp, byte[] Samples)>();
        while (pending.Count > 0 && ReadOutput() is { } decoded) frames.Add(decoded);
        return frames;
    }

    private (long Timestamp, byte[] Samples)? ReadOutput()
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            OutputInfo info;
            Check(((delegate* unmanaged[Stdcall]<nint, int, OutputInfo*, int>)Slot(transform, 7))
                (transform, 0, &info), "Read AAC-LC output requirements");
            nint buffer = 0, sample = 0;
            if ((info.Flags & ProvidesSamples) == 0)
                sample = MakeSample(Math.Max(FrameBytes, info.Size), out buffer);
            var output = new Output { Sample = sample };
            int status;
            try
            {
                int result = ((delegate* unmanaged[Stdcall]<nint, int, int, Output*, int*, int>)Slot(transform, 25))
                    (transform, 0, 1, &output, &status);
                if (result == NeedInput) return null;
                if (result == StreamChange)
                {
                    ConfigureOutput();
                    continue;
                }
                Check(result, "Decode AAC-LC packet");
                if (output.Sample == 0) throw new InvalidDataException("The AAC-LC decoder returned no sample.");
                byte[] samples = ReadSample(output.Sample, FrameBytes);
                if (samples.Length != FrameBytes) throw new InvalidDataException("The AAC-LC decoder returned an unexpected frame size.");
                return (pending.Dequeue(), samples);
            }
            finally
            {
                Release(ref output.Events);
                if (output.Sample != sample) Release(ref output.Sample);
                Release(ref buffer);
                Release(ref sample);
            }
        }
        throw new InvalidDataException("The AAC-LC decoder could not keep the required stereo output format.");
    }

    public void Dispose()
    {
        try
        {
            if (transform != 0)
            {
                using var apartment = new Apartment();
                Release(ref transform);
            }
        }
        finally { lifetime.Dispose(); }
    }
}
