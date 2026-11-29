package com.bird.watcher.media;

import org.json.JSONObject;

/** Maps Host packet timestamps onto a viewer's monotonic clock and audio output. */
public final class AudioPlayout {
    private static final long SECOND = 1_000_000_000L, MS = 1_000_000L;
    private static final long MAX_FUTURE = 2 * SECOND, TOLERANCE = 3 * MS;
    static final int DELAY_MS = 400;
    public static final int TARGET_DELAY_MS = 200;
    static final int MIN_DELAY_MS = 120;
    static final int MAX_DELAY_MS = 400;
    static final int MAX_QUEUE_LEAD_MS = 65;

    static boolean isSupportedDelay(int delayMs) { return delayMs >= MIN_DELAY_MS && delayMs <= MAX_DELAY_MS; }

    static int delayMs(JSONObject format) {
        int offered = format.optInt("playoutDelayMs", DELAY_MS);
        return isSupportedDelay(offered) ? offered : DELAY_MS;
    }

    private AudioPlayout() {}

    public static final class SessionClock {
        private Clock shared;

        public synchronized Clock share(Clock sample, int delayMs) {
            if (sample == null) return null;
            if (shared == null) {
                shared = sample.withDelayMs(delayMs);
                return shared;
            }
            shared.observe(sample, System.nanoTime());
            return shared.withDelayMs(delayMs);
        }

        public synchronized void reset() { shared = null; }
    }

    public static final class Clock {
        final long hostMinusViewerNs, roundTripNs;
        final int delayMs;
        private final OffsetState state;

        Clock(long hostMinusViewerNs, long roundTripNs) {
            this(hostMinusViewerNs, roundTripNs, DELAY_MS);
        }

        Clock(long hostMinusViewerNs, long roundTripNs, int delayMs) {
            this(new OffsetState(hostMinusViewerNs, roundTripNs, System.nanoTime()), hostMinusViewerNs, roundTripNs, delayMs);
        }

        private Clock(OffsetState state, long hostMinusViewerNs, long roundTripNs, int delayMs) {
            this.state = state;
            this.hostMinusViewerNs = hostMinusViewerNs;
            this.roundTripNs = roundTripNs;
            this.delayMs = isSupportedDelay(delayMs) ? delayMs : DELAY_MS;
        }

        public Clock withDelayMs(int delayMs) {
            int normalized = isSupportedDelay(delayMs) ? delayMs : DELAY_MS;
            return normalized == this.delayMs ? this : new Clock(state, hostMinusViewerNs, state.current.bestTrip, normalized);
        }

        public long bestTripNs() { return state.current.bestTrip; }
        long target(long hostMicros) { return targetAt(hostMicros, System.nanoTime()); }
        long targetAt(long hostMicros, long now) { return hostMicros * 1000 - state.current.estimate(now) + delayMs * MS; }
        long targetTicks(long hostTicks, long now) { return hostTicks * 100 - state.current.estimate(now) + delayMs * MS; }

        private static final long REFRESH_DEBOUNCE_NS = 25 * SECOND;
        private static final long STALE_REFRESH_NS = 90 * SECOND;
        private static final long RELAXED_TRIP_CEILING_NS = 60 * MS;
        private static final long MAX_OBSERVATION_JUMP_NS = 250 * MS;

        boolean tryBeginRefresh(long now) {
            synchronized (state.gate) {
                if (now - state.lastRefreshClaimNs < REFRESH_DEBOUNCE_NS) return false;
                state.previousRefreshClaimNs = state.lastRefreshClaimNs;
                state.lastRefreshClaimNs = now;
                return true;
            }
        }

        void cancelRefreshClaim(long claimedAt) {
            synchronized (state.gate) {
                if (state.lastRefreshClaimNs == claimedAt) state.lastRefreshClaimNs = state.previousRefreshClaimNs;
            }
        }

        boolean observe(Clock sample, long now) {
            if (sample == null) return false;
            synchronized (state.gate) {
                Offset current = state.current;
                long atNow = current.estimate(now);
                if (now < current.at || sample.roundTripNs > 250 * MS) return false;
                long maxTrip = now - current.at >= STALE_REFRESH_NS
                    ? Math.min(250 * MS, Math.max(current.bestTrip + 20 * MS, RELAXED_TRIP_CEILING_NS))
                    : current.bestTrip + 20 * MS;
                if (sample.roundTripNs > maxTrip) return false;
                boolean tighter = sample.roundTripNs <= current.bestTrip;
                long diff = Math.abs(sample.hostMinusViewerNs - atNow);
                long maxDiff = tighter
                    ? MAX_OBSERVATION_JUMP_NS
                    : Math.max(100 * MS, (current.bestTrip + sample.roundTripNs) / 2 + 15 * MS);
                if (diff > maxDiff) return false;
                state.current = new Offset(atNow, sample.hostMinusViewerNs, now, Math.min(sample.roundTripNs, current.bestTrip));
                return true;
            }
        }
    }

    private static final class OffsetState {
        final Object gate = new Object();
        volatile Offset current;
        long lastRefreshClaimNs, previousRefreshClaimNs;

        OffsetState(long hostMinusViewerNs, long roundTripNs, long now) {
            current = new Offset(hostMinusViewerNs, hostMinusViewerNs, now, roundTripNs);
            lastRefreshClaimNs = previousRefreshClaimNs = now;
        }
    }

    private static final class Offset {
        final long start, end, at, bestTrip;
        Offset(long start, long end, long at, long bestTrip) {
            this.start = start; this.end = end; this.at = at; this.bestTrip = bestTrip;
        }
        long estimate(long now) {
            long limit = Math.max(0, now - at) / 1000; // Slew at no more than one millisecond per second.
            return start + Math.max(-limit, Math.min(limit, end - start));
        }
    }

    public static Clock measure(PublicTimeCheck.HostQuery query) throws Exception {
        Clock best = null;
        for (int i = 0; i < 4; i++) {
            long sent = System.nanoTime();
            JSONObject reply = query.call(PublicTimeCheck.MEDIA_OPERATION);
            long received = System.nanoTime();
            Clock sample = sample(sent, reply.optLong("receivedTicks"), reply.optLong("sentTicks"), received);
            if (sample != null && (best == null || sample.roundTripNs < best.roundTripNs)) best = sample;
        }
        return best;
    }

    public static Clock fromSample(long sentNs, long hostReceiveTicks, long hostSendTicks, long receivedNs, int delayMs) {
        Clock c = sample(sentNs, hostReceiveTicks, hostSendTicks, receivedNs);
        return c == null ? null : c.withDelayMs(delayMs);
    }

    static Clock sample(long sent, long hostReceive, long hostSend, long received) {
        long elapsed = received - sent;
        if (hostReceive <= 0 || hostSend < hostReceive || hostSend > Long.MAX_VALUE / 100 ||
            elapsed < 0 || elapsed > 2 * SECOND || hostSend - hostReceive > elapsed / 100) return null;
        long processing = (hostSend - hostReceive) * 100;
        return new Clock(hostReceive * 100 + processing / 2 - (sent + elapsed / 2), elapsed - processing);
    }

    static boolean enabled(JSONObject format, Clock clock) {
        return clock != null && clock.roundTripNs <= 250 * MS && advertisesSharedTiming(format);
    }

    static boolean advertisesSharedTiming(JSONObject format) {
        String shared = "aac-lc".equals(format.optString("codec")) ? "sharedAudio" : "sharedOpus";
        return format.optBoolean(shared) && isSupportedDelay(format.optInt("playoutDelayMs"));
    }

    static final class Plan {
        final int silence, skip;
        final boolean wait;
        Plan(int silence, int skip, boolean wait) { this.silence = silence; this.skip = skip; this.wait = wait; }
    }

    static Plan plan(long target, long tail, int frames, int capacity, int rate) {
        long delta = target - tail;
        if (delta > MAX_FUTURE || delta <= -frameNanos(frames, rate)) return new Plan(0, frames, false);
        if (delta > MAX_QUEUE_LEAD_MS * MS) return new Plan(0, 0, true);
        int offset = Math.abs(delta) <= TOLERANCE ? 0 : (int)(delta * rate / SECOND);
        int silence = Math.max(0, offset), skip = Math.min(frames, Math.max(0, -offset));
        return silence + frames - skip > capacity ? new Plan(0, 0, true) : new Plan(silence, skip, false);
    }

    // Keep the AudioTrack running while we wait for a known future packet.
    // Reserve its deadline even if the device needs a large restart fill.
    static int silenceWhileWaiting(long target, long tail, long queued, int room, int threshold, int rate) {
        long delta = target - tail;
        if (delta <= TOLERANCE || delta > MAX_FUTURE || queued >= threshold) return 0;
        int beforePacket = (int)((delta - TOLERANCE) * rate / SECOND);
        return Math.min(Math.min(room, beforePacket), threshold - (int)queued);
    }

    static long frameNanos(long frames, int rate) { return frames * SECOND / rate; }

    // Android exposes unsigned 32-bit positions on some versions and devices.
    // A consumed frame always belongs to this write epoch or the one before it.
    static long framePosition(long reported, long written) {
        long unwrapped = (written & ~0xffffffffL) | (reported & 0xffffffffL);
        return unwrapped > written ? unwrapped - (1L << 32) : unwrapped;
    }
}
