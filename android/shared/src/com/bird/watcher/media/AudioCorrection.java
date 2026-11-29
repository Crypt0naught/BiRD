package com.bird.watcher.media;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;

/** Smoothly corrects output-clock jitter and crystal drift (2..45 ms) without splicing silence or chopping PCM. */
final class AudioCorrection {
    private static final long SECOND_NS = 1_000_000_000L;
    private static final long MIN_ERROR_NS = 2_000_000L;
    private static final long FAST_ERROR_NS = 12_000_000L;
    private static final long MAX_ERROR_NS = 45_000_000L;

    private AudioCorrection() {}

    static final class Filter {
        private long smoothedNs;
        private boolean initialized;

        long smooth(long rawErrorNs) {
            if (Math.abs(rawErrorNs) > MAX_ERROR_NS) {
                reset();
                return rawErrorNs;
            }
            if (!initialized) {
                smoothedNs = rawErrorNs;
                initialized = true;
            } else {
                smoothedNs = (smoothedNs * 3 + rawErrorNs) / 4;
            }
            return smoothedNs;
        }

        void reset() {
            smoothedNs = 0;
            initialized = false;
        }
    }

    static int maxRateBound(int packetFrames) {
        return Math.max(1, packetFrames * 3 / 512);
    }

    static int frames(long errorNs, int packetFrames, int sampleRate) {
        long absError = Math.abs(errorNs);
        if (absError <= MIN_ERROR_NS || absError > MAX_ERROR_NS || packetFrames < 2 || sampleRate <= 0) return 0;
        int limit = absError > FAST_ERROR_NS
            ? maxRateBound(packetFrames)
            : Math.max(1, packetFrames / 256);
        int needed = (int)Math.max(1L, absError * sampleRate / SECOND_NS);
        int delta = Math.min(limit, needed);
        return errorNs < 0 ? -delta : delta;
    }

    static ByteBuffer resample(ByteBuffer source, int outputFrames, ByteBuffer reuse) {
        if (source.remaining() % 4 != 0 || source.remaining() < 8 || outputFrames < 2)
            throw new IllegalArgumentException("Invalid stereo PCM correction");
        int inputFrames = source.remaining() / 4;
        if (Math.abs(outputFrames - inputFrames) > maxRateBound(inputFrames))
            throw new IllegalArgumentException("Audio correction exceeds its rate bound");
        int bytes = outputFrames * 4;
        ByteBuffer output = reuse.capacity() >= bytes ? reuse : ByteBuffer.allocate(bytes);
        output.clear();
        output.order(ByteOrder.LITTLE_ENDIAN);
        ByteBuffer input = source.duplicate().order(ByteOrder.LITTLE_ENDIAN);
        int start = input.position();
        for (int i = 0; i < outputFrames; i++) {
            long position = ((long)i * (inputFrames - 1) << 16) / (outputFrames - 1);
            int frame = (int)(position >> 16), fraction = (int)(position & 65535);
            int next = Math.min(frame + 1, inputFrames - 1);
            for (int channel = 0; channel < 2; channel++) {
                int a = input.getShort(start + frame * 4 + channel * 2);
                int b = input.getShort(start + next * 4 + channel * 2);
                output.putShort((short)(a + ((long)(b - a) * fraction >> 16)));
            }
        }
        output.flip();
        return output;
    }
}
