using System.Buffers.Binary;

namespace BetterRemoteDesktop;

// Smoothly corrects small WASAPI output-clock jitter and crystal drift (2 ms..45 ms) by +/-0.4-0.6%
// linear resampling instead of splicing hard silence gaps or chopping PCM samples.
// Mirrors Android/Perch TV's AudioCorrection.java so Windows audio quality is equally click-free.
internal static class AudioCorrection
{
    private const long MinErrorTicks = 2 * TimeSpan.TicksPerMillisecond;
    private const long FastErrorTicks = 12 * TimeSpan.TicksPerMillisecond;
    private const long MaxErrorTicks = 45 * TimeSpan.TicksPerMillisecond;

    internal struct Filter
    {
        private long smoothedTicks;
        private bool initialized;

        internal long Smooth(long rawErrorTicks)
        {
            if (Math.Abs(rawErrorTicks) > MaxErrorTicks)
            {
                Reset();
                return rawErrorTicks;
            }
            if (!initialized)
            {
                smoothedTicks = rawErrorTicks;
                initialized = true;
            }
            else
            {
                smoothedTicks = (smoothedTicks * 3 + rawErrorTicks) / 4;
            }
            return smoothedTicks;
        }

        internal void Reset()
        {
            smoothedTicks = 0;
            initialized = false;
        }
    }

    internal static int Frames(long errorTicks, int packetFrames, int sampleRate)
    {
        long absError = Math.Abs(errorTicks);
        if (absError <= MinErrorTicks || absError > MaxErrorTicks || packetFrames < 2 || sampleRate <= 0)
            return 0;
        // Gentle <=0.4% (~3.9 ms/s) for normal clock jitter; up to ~0.6% (~5.9 ms/s) above 12 ms so
        // post-startup or MediaClock-slew convergence settles smoothly without ever inserting silence.
        int limit = absError > FastErrorTicks
            ? Math.Max(1, packetFrames * 3 / 512)
            : Math.Max(1, packetFrames / 256);
        int needed = (int)Math.Max(1, absError * sampleRate / TimeSpan.TicksPerSecond);
        int delta = Math.Min(limit, needed);
        return errorTicks < 0 ? -delta : delta;
    }

    internal static byte[] Resample(ReadOnlySpan<byte> source, int outputFrames, ref byte[] scratch)
    {
        int inputFrames = source.Length / 4;
        if ((source.Length & 3) != 0 || inputFrames < 2 || outputFrames < 2)
            throw new ArgumentException("Invalid stereo PCM correction input.");
        int bytes = outputFrames * 4;
        if (scratch.Length < bytes) scratch = new byte[bytes];
        Span<byte> dst = scratch.AsSpan(0, bytes);
        for (int i = 0; i < outputFrames; i++)
        {
            long pos = ((long)i * (inputFrames - 1) << 16) / (outputFrames - 1);
            int frame = (int)(pos >> 16);
            int frac = (int)(pos & 0xFFFF);
            int next = Math.Min(frame + 1, inputFrames - 1);
            int srcA = frame * 4;
            int srcB = next * 4;
            int dstOff = i * 4;
            short lA = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(srcA, 2));
            short lB = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(srcB, 2));
            short rA = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(srcA + 2, 2));
            short rB = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(srcB + 2, 2));
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(dstOff, 2), (short)(lA + (((long)(lB - lA) * frac) >> 16)));
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(dstOff + 2, 2), (short)(rA + (((long)(rB - rA) * frac) >> 16)));
        }
        return scratch;
    }
}
