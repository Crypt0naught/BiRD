using System.Runtime.InteropServices;
using Concentus;
using Concentus.Enums;

namespace BetterRemoteDesktop;

internal static class OpusAudio
{
    internal const string Codec = "opus";
    internal const int Rate = 48_000;
    internal const int Channels = 2;
    internal const int Frames = Rate / 50;
    internal const int MaxPacket = 1275;
    internal const int Bitrate = 96_000;

    internal sealed class Encoder : IDisposable
    {
        private readonly IOpusEncoder encoder = OpusCodecFactory.CreateEncoder(Rate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        private readonly short[] frame = new short[Frames * Channels];
        private readonly byte[] packet = new byte[MaxPacket];
        private IResampler? resampler;
        private short[] converted = [];
        private int captureRate;
        private int filled;
        private long nextFrameTime, nextCaptureTime;

        internal Encoder()
        {
            encoder.Bitrate = Bitrate;
            encoder.UseVBR = false;
        }

        internal void ResetCapture()
        {
            filled = 0;
            nextFrameTime = 0;
            nextCaptureTime = 0;
            resampler?.ResetMem();
        }

        internal List<(long Timestamp, byte[] Packet)> Encode(long timestamp, byte[] pcm, int rate, AudioComparison? comparison = null)
        {
            if (captureRate != rate)
            {
                captureRate = rate;
                resampler = rate == Rate ? null : ResamplerFactory.CreateResampler(Channels, rate, Rate, quality: 3);
                converted = resampler is null ? [] : new short[(AudioStream.MaxFrames * Rate / rate + 2) * Channels];
                ResetCapture();
            }
            if (nextCaptureTime > 0 && Math.Abs(timestamp - nextCaptureTime) > TimeSpan.TicksPerMillisecond * 40)
                ResetCapture();

            Span<short> samples = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
            int inputFrames = samples.Length / Channels;
            if (nextCaptureTime == 0) nextCaptureTime = nextFrameTime = timestamp;
            nextCaptureTime += inputFrames * TimeSpan.TicksPerSecond / rate;
            if (resampler is not null)
            {
                int consumed = inputFrames, produced = converted.Length / Channels;
                resampler.ProcessInterleaved(samples, ref consumed, converted, ref produced);
                if (consumed != inputFrames) throw new InvalidOperationException("Incomplete audio resampling.");
                samples = converted.AsSpan(0, produced * Channels);
            }

            List<(long, byte[])> packets = [];
            int offset = 0;
            while (offset < samples.Length)
            {
                int count = Math.Min(frame.Length - filled, samples.Length - offset);
                samples.Slice(offset, count).CopyTo(frame.AsSpan(filled));
                offset += count;
                filled += count;
                if (filled != frame.Length) continue;
                int size = encoder.Encode(frame, Frames, packet, packet.Length);
                byte[] payload = packet.AsSpan(0, size).ToArray();
                comparison?.Encode(nextFrameTime, MemoryMarshal.AsBytes(frame.AsSpan()), payload);
                packets.Add((nextFrameTime, payload));
                nextFrameTime += Frames * TimeSpan.TicksPerSecond / Rate;
                filled = 0;
            }
            return packets;
        }

        public void Dispose() => encoder.Dispose();
    }

    internal sealed class Decoder : IDisposable
    {
        private readonly IOpusDecoder decoder = OpusCodecFactory.CreateDecoder(Rate, Channels);
        private readonly short[] frame = new short[Frames * Channels];

        internal byte[] Decode(byte[] packet)
        {
            try
            {
                if (decoder.Decode(packet, frame, Frames) != Frames)
                    throw new InvalidDataException("Unexpected Opus audio duration.");
            }
            catch (OpusException ex) { throw new InvalidDataException("Invalid Opus audio packet.", ex); }
            return MemoryMarshal.AsBytes(frame.AsSpan()).ToArray();
        }

        public void Dispose() => decoder.Dispose();
    }
}
