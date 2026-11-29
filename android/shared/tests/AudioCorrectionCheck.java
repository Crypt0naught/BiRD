package com.bird.watcher.media;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;

public final class AudioCorrectionCheck {
    public static void main(String[] args) {
        int frames = 1024, rate = 44100;
        ByteBuffer source = ByteBuffer.allocate(frames * 4 + 8).order(ByteOrder.LITTLE_ENDIAN);
        source.position(4);
        for (int i = 0; i < frames; i++) {
            source.putShort((short)(30000 * Math.sin(i * 2 * Math.PI * 440 / rate)));
            source.putShort((short)-30000);
        }
        source.limit(source.position()).position(4);
        int originalPosition = source.position();
        for (int delta : new int[] {-4, 4}) {
            ByteBuffer output = AudioCorrection.resample(source, frames + delta, ByteBuffer.allocate(0));
            if (output.remaining() != (frames + delta) * 4 || source.position() != originalPosition)
                throw new AssertionError("PCM correction changed source ownership or output length");
            if (output.getShort(0) != source.getShort(4) || output.getShort(output.limit() - 4) != source.getShort(source.limit() - 4))
                throw new AssertionError("Clock correction cut the start or end of the waveform");
            for (int i = 0; i < frames + delta; i++) {
                if (output.getShort(i * 4 + 2) != -30000)
                    throw new AssertionError("Correction changed stereo channels or PCM byte order");
                if (i > 0 && Math.abs(output.getShort(i * 4) - output.getShort((i - 1) * 4)) > 2200)
                    throw new AssertionError("Small clock correction introduced a waveform discontinuity");
            }
        }
        long error = -6_000_000L;
        int count = 0;
        while (AudioCorrection.frames(error, frames, rate) != 0 && count++ < 100) {
            int adjust = AudioCorrection.frames(error, frames, rate);
            if (Math.abs(adjust) > 4) throw new AssertionError("Clock correction exceeded its normal rate bound");
            error -= (long)adjust * 1_000_000_000L / rate;
        }
        if (count >= 100 || Math.abs(error) > 2_000_000L)
            throw new AssertionError("Small clock error did not converge to the synchronization tolerance");
        if (AudioCorrection.frames(-18_000_000L, frames, rate) != -6)
            throw new AssertionError("Fast-tier clock correction (12..45 ms) did not use bounded 6/1024 step");
        if (AudioCorrection.frames(50_000_000L, frames, rate) != 0 || AudioCorrection.frames(2_000_000L, frames, rate) != 0)
            throw new AssertionError("Discontinuity (>45 ms) or in-tolerance (<=2 ms) audio was retimed");
        AudioCorrection.Filter filter = new AudioCorrection.Filter();
        if (filter.smooth(8_000_000L) != 8_000_000L || filter.smooth(4_000_000L) != 7_000_000L)
            throw new AssertionError("EWMA filter did not smooth jitter 3:1");
        if (filter.smooth(60_000_000L) != 60_000_000L || filter.smooth(4_000_000L) != 4_000_000L)
            throw new AssertionError("EWMA filter did not reset on >45 ms discontinuity");
        System.out.println("PASS bounded gradual correction preserves stereo PCM, waveform endpoints and continuity");
        System.out.println("PASS 6 ms clock error converges without hard sample skips or silence insertion");
    }
}
