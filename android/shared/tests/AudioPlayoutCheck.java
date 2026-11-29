package com.bird.watcher.media;

import org.json.JSONObject;

public final class AudioPlayoutCheck {
    private static final long MS = 1_000_000L;
    private static void expect(AudioPlayout.Plan plan, int silence, int skip, boolean wait) {
        if (plan.silence != silence || plan.skip != skip || plan.wait != wait)
            throw new AssertionError("Unexpected audio playout decision");
    }

    public static void main(String[] args) throws Exception {
        AudioPlayout.Clock one = AudioPlayout.sample(1000 * MS, 1210 * MS / 100, 1214 * MS / 100, 1024 * MS);
        AudioPlayout.Clock two = AudioPlayout.sample(2000 * MS, 1215 * MS / 100, 1223 * MS / 100, 2038 * MS);
        if (one == null || two == null || one.roundTripNs != 20 * MS || two.roundTripNs != 30 * MS)
            throw new AssertionError("Invalid calibrated media clock");
        if (one.target(15_000_000L) + one.hostMinusViewerNs != two.target(15_000_000L) + two.hostMinusViewerNs)
            throw new AssertionError("Viewer offsets changed the Host playback target");
        long target = one.target(15_000_000L);
        long now = System.nanoTime();
        if (one.observe(new AudioPlayout.Clock(one.hostMinusViewerNs + 20 * MS, 100 * MS), now) ||
            !one.observe(new AudioPlayout.Clock(one.hostMinusViewerNs + 5 * MS, 21 * MS), now) ||
            one.targetAt(15_000_000L, now + 2000 * MS) != target - 2 * MS ||
            one.targetAt(15_000_000L, now + 6000 * MS) != target - 5 * MS)
            throw new AssertionError("Clock refresh jumped the target or accepted a queued probe");
        AudioPlayout.Clock skewed = new AudioPlayout.Clock(103 * MS, 214 * MS);
        if (!skewed.observe(new AudioPlayout.Clock(0, 2 * MS), now + 30_000 * MS))
            throw new AssertionError("Tighter RTT probe failed to override 100 ms jump cap after asymmetric Wi-Fi start");
        AudioPlayout.Clock tight = new AudioPlayout.Clock(0, 3 * MS);
        if (tight.observe(new AudioPlayout.Clock(5 * MS, 28 * MS), now + 30_000 * MS)
            || !tight.observe(new AudioPlayout.Clock(5 * MS, 28 * MS), now + 95_000 * MS)
            || tight.observe(new AudioPlayout.Clock(10 * MS, 80 * MS), now + 190_000 * MS))
            throw new AssertionError("Stale Wi-Fi refresh did not relax BestTrip+20ms to 60 ms after 90 s");
        expect(AudioPlayout.plan(target, target - 10 * MS, 960, 5000, 48000), 480, 0, false);
        expect(AudioPlayout.plan(target, target - 50 * MS, 960, 5000, 48000), 2400, 0, false);
        expect(AudioPlayout.plan(target, target + 8 * MS, 960, 5000, 48000), 0, 384, false);
        expect(AudioPlayout.plan(target, target + 21 * MS, 960, 0, 48000), 0, 960, false);
        expect(AudioPlayout.plan(target, target - 90 * MS, 960, 5000, 48000), 0, 0, true);
        expect(AudioPlayout.plan(target, target - 3000 * MS, 960, 5000, 48000), 0, 960, false);
        long wrap = 1L << 32;
        if (AudioPlayout.framePosition(20, wrap + 120) != wrap + 20 ||
            AudioPlayout.framePosition(-50, wrap + 120) != wrap - 50)
            throw new AssertionError("Incorrect Android audio position wrap");
        verifyStartup(48000, 960, 960, 7680);
        verifyStartup(48000, 960, 3120, 3120);
        verifyStartup(48000, 960, 7680, 7680);
        verifyAacPlayout(one, now);
        verifyStartup(44100, 1024, 1024, 7056);
        verifySharedSessionClock(now);
        verifyCorrectionAndBluetoothHorizon(now);
        System.out.println("PASS shared Android playout clock, queue corrections and wraparound");
        System.out.println("PASS deadline-bounded silence starts and keeps Android audio running with short and large restart thresholds");
        System.out.println("PASS AAC-LC shared timing and 44.1 kHz frame deadlines after a missing packet");
        System.out.println("PASS unified Video+Audio SessionClock, 45ms smooth AudioCorrection, and Bluetooth/TV HAL horizon");
    }

    private static void verifySharedSessionClock(long now) {
        AudioPlayout.SessionClock session = new AudioPlayout.SessionClock();
        AudioPlayout.Clock videoSample = new AudioPlayout.Clock(50 * MS, 4 * MS);
        AudioPlayout.Clock videoClock = session.share(videoSample, 400);
        // Noisy IDR-burst audio probe (90 ms RTT, +40 ms asymmetric skew) must NOT split Audio from Video.
        AudioPlayout.Clock noisyAudioSample = new AudioPlayout.Clock(90 * MS, 90 * MS);
        AudioPlayout.Clock audioClock = session.share(noisyAudioSample, 300);
        long checkAt = now + 10_000 * MS;
        if (videoClock.targetTicks(100_000_000L, checkAt) - audioClock.targetTicks(100_000_000L, checkAt) != 100 * MS
            || audioClock.bestTripNs() != 4 * MS)
            throw new AssertionError("Noisy initial audio probe split Android Audio from shared Video clock");
        // Tighter subsequent probe observed via audioClock updates videoClock identically.
        if (!audioClock.observe(new AudioPlayout.Clock(60 * MS, 2 * MS), now + 30_000 * MS)
            || videoClock.bestTripNs() != 2 * MS
            || videoClock.targetTicks(100_000_000L, now + 45_000 * MS) - audioClock.targetTicks(100_000_000L, now + 45_000 * MS) != 100 * MS)
            throw new AssertionError("withDelayMs() failed to share live OffsetState updates between Video and Audio");
        // Dual MediaClockRefresh workers share one 25 s claim window, with automatic rollback on failed probe.
        long claimAt = now + 60_000 * MS;
        if (!videoClock.tryBeginRefresh(claimAt) || audioClock.tryBeginRefresh(claimAt + 100 * MS))
            throw new AssertionError("Dual MediaClockRefresh workers did not deduplicate probes on shared OffsetState");
        videoClock.cancelRefreshClaim(claimAt);
        if (!audioClock.tryBeginRefresh(claimAt + 200 * MS))
            throw new AssertionError("Failed refresh claim did not release slot for sibling stream failover");
    }

    private static void verifyCorrectionAndBluetoothHorizon(long now) {
        // 25 ms and 40 ms errors now smoothly resample at ~0.59% (6 frames/1024) instead of hard-splicing.
        if (AudioCorrection.frames(0, 1024, 48000) != 0
            || AudioCorrection.frames(2 * MS, 1024, 48000) != 0
            || AudioCorrection.frames(8 * MS, 1024, 48000) != 4
            || AudioCorrection.frames(-25 * MS, 1024, 48000) != -6
            || AudioCorrection.frames(45 * MS, 1024, 48000) != 6
            || AudioCorrection.frames(46 * MS, 1024, 48000) != 0)
            throw new AssertionError("AudioCorrection 45ms fast-tier parity check failed");
        java.nio.ByteBuffer src = java.nio.ByteBuffer.allocate(1024 * 4);
        java.nio.ByteBuffer dst = AudioCorrection.resample(src, 1030, java.nio.ByteBuffer.allocate(0));
        if (dst.remaining() != 1030 * 4)
            throw new AssertionError("AudioCorrection.resample rejected 6-frame fast-tier adjustment");
        AudioCorrection.Filter filter = new AudioCorrection.Filter();
        long s1 = filter.smooth(4 * MS), s2 = filter.smooth(0);
        if (s1 != 4 * MS || s2 != 3 * MS)
            throw new AssertionError("AudioCorrection.Filter EWMA smoothing check failed");
        filter.smooth(60 * MS); // >45 ms resets filter
        if (filter.smooth(4 * MS) != 4 * MS)
            throw new AssertionError("AudioCorrection.Filter did not reset on >45 ms discontinuity");
        // Cold-start Phone queue (341 ms) + Bluetooth A2DP HAL (220 ms) = 561 ms (> 500 ms) must be accepted!
        if (!AudioPlayback.usableTail(now, now - 10 * MS, 341 * MS, now + 561 * MS)
            || AudioPlayback.usableTail(now, now - 10 * MS, 100 * MS, now + 520 * MS) // 420 ms HAL > 380 ms rejected
            || AudioPlayback.usableTail(now, now - 1600 * MS, 100 * MS, now + 150 * MS)) // >1.5s stale anchor rejected
            throw new AssertionError("AudioPlayback.usableTail Bluetooth/TV horizon check failed");
    }

    private static void verifyAacPlayout(AudioPlayout.Clock clock, long now) throws Exception {
        JSONObject aac = new JSONObject().put("codec", "aac-lc").put("playoutDelayMs", 400);
        if (AudioPlayout.enabled(aac.put("sharedOpus", true), clock)
            || !AudioPlayout.enabled(aac.put("sharedAudio", true), clock)
            || !AudioPlayout.enabled(aac.put("playoutDelayMs", 200), clock)
            || AudioPlayout.enabled(aac.put("playoutDelayMs", 119), clock)
            || AudioPlayout.enabled(aac.put("playoutDelayMs", 401), clock))
            throw new AssertionError("Incorrect AAC-LC shared timing negotiation");
        AudioPlayout.Clock fast = clock.withDelayMs(200);
        if (clock.targetTicks(150_000_003L, now) - fast.targetTicks(150_000_003L, now) != 200 * MS)
            throw new AssertionError("Negotiated 200 ms playout delay did not shift deadline by 200 ms");
        int rate = 44100, packetFrames = 1024;
        long duration = AudioPlayout.frameNanos(packetFrames, rate);
        if (duration != 23_219_954L) throw new AssertionError("AAC-LC cadence rounded to milliseconds");
        long ticks = 150_000_003L;
        long target = clock.targetTicks(ticks, now);
        long afterMissing = clock.targetTicks(ticks + (2 * duration + 50) / 100, now);
        expect(AudioPlayout.plan(afterMissing, target + duration, packetFrames, 5000, rate), 1023, 0, false);
        expect(AudioPlayout.plan(target, target + 21 * MS, packetFrames, 5000, rate), 0, 926, false);
    }

    private static void verifyStartup(int rate, int packetFrames, int threshold, int capacity) {
        int queued = 0;
        long target = AudioPlayout.DELAY_MS * MS;
        boolean running = false;
        for (long now = 0; now <= target; now += 5 * MS) {
            long tail = now + AudioPlayout.frameNanos(queued, rate);
            int room = capacity - queued;
            AudioPlayout.Plan plan = AudioPlayout.plan(target, tail, packetFrames, room, rate);
            if (!plan.wait) {
                if (!running || plan.skip != 0 || Math.abs(tail + AudioPlayout.frameNanos(plan.silence, rate) - target) > 3 * MS)
                    throw new AssertionError("Audio lost its first scheduled frame at a " + threshold + " frame restart threshold");
                return;
            }
            int silence = AudioPlayout.silenceWhileWaiting(target, tail, queued, room, threshold, rate);
            if (tail + AudioPlayout.frameNanos(silence, rate) > target)
                throw new AssertionError("Silence used time reserved for the first audio packet");
            queued += silence;
            running |= queued >= threshold;
            if (running) {
                int step = (int)(((now + 5 * MS) * rate / (1000 * MS)) - now * rate / (1000 * MS));
                if (queued < step) throw new AssertionError("Audio underrun while waiting for the first packet");
                queued -= step;
            }
        }
        throw new AssertionError("Audio never reached the shared deadline");
    }
}
