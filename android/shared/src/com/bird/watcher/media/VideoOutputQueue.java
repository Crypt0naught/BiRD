package com.bird.watcher.media;

import java.util.Arrays;
import org.json.JSONObject;

/** Pairs asynchronous decoder output with the metadata of the picture actually shown. */
public final class VideoOutputQueue {
    public static final class Frame {
        public final JSONObject format;
        public final int bitrate;
        public final long timestamp;

        Frame(JSONObject format, int bitrate, long timestamp) {
            this.format = format;
            this.bitrate = bitrate;
            this.timestamp = timestamp;
        }
    }

    public static final long SYNTHETIC_60HZ_STEP_US = 16_667L;
    private static final int CAPACITY = 32;
    private static final int MASK = CAPACITY - 1;

    private final long[] pts = new long[CAPACITY];
    private final Frame[] frames = new Frame[CAPACITY];
    private int head;
    private int count;
    private long lastTime;
    private boolean lastTargetTimed;

    public long enqueue(JSONObject format, int bitrate, long timestamp) {
        return enqueue(format, bitrate, timestamp, 0L);
    }

    public long enqueue(JSONObject format, int bitrate, long timestamp, long targetNs) {
        long requestedUs = targetNs > 0 ? targetNs / 1000L : System.nanoTime() / 1000L;
        // Keep MediaCodec input PTS on the shared playout timeline rather than packet-arrival time
        // so bursty wakeups never stamp sub-millisecond PTS deltas (>120 FPS FRMRATE_NOT_SUPPORT on MStar OMX).
        long minStepUs = targetNs > 0 && lastTargetTimed ? 8_500L : 1L;
        long time = Math.max(lastTime + minStepUs, requestedUs);
        lastTime = time;
        lastTargetTimed = targetNs > 0;
        put(time, new Frame(format, bitrate, timestamp));
        return time;
    }

    /**
     * Stamps a deterministic 60.00 Hz (16,667 us) monotonic codec PTS for MStar/MediaTek TV decoders
     * whose firmware guesses output FRC from MediaCodec PTS intervals (preventing 24p -> 25/50 Hz PAL FRC
     * judder on 60 Hz panels while preserving the exact Host timestamp on Frame for AudioPlayout sync).
     */
    public long enqueueSynthetic60Hz(JSONObject format, int bitrate, long timestamp) {
        long time = lastTime <= 0 ? SYNTHETIC_60HZ_STEP_US : lastTime + SYNTHETIC_60HZ_STEP_US;
        lastTime = time;
        lastTargetTimed = false;
        put(time, new Frame(format, bitrate, timestamp));
        return time;
    }

    private void put(long time, Frame frame) {
        if (count == CAPACITY) {
            frames[head] = null;
            head = (head + 1) & MASK;
            count--;
        }
        int slot = (head + count) & MASK;
        pts[slot] = time;
        frames[slot] = frame;
        count++;
    }

    public Frame take(long time) {
        for (int i = 0; i < count; i++) {
            int idx = (head + i) & MASK;
            long p = pts[idx];
            if (p == time) {
                Frame hit = frames[idx];
                // Zero-B-frame low-latency streams emit outputs in presentation order;
                // prune the hit and any older orphaned keys whose frames were absorbed/dropped by the decoder.
                for (int j = 0; j <= i; j++) {
                    frames[(head + j) & MASK] = null;
                }
                head = (head + i + 1) & MASK;
                count -= (i + 1);
                return hit;
            }
            if (p > time) {
                break;
            }
        }
        return null;
    }

    public int size() {
        return count;
    }

    public void clear() {
        Arrays.fill(frames, null);
        head = 0;
        count = 0;
        lastTime = 0;
        lastTargetTimed = false;
    }

    public static long receipt(long sequence, int skipped, boolean feedback) {
        return feedback ? sequence | ((long) Math.min(127, skipped) << 56) : sequence;
    }
}
