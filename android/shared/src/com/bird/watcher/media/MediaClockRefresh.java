package com.bird.watcher.media;

import java.io.IOException;

/** Refreshes one media stream's clock on its authenticated, pinned route. */
final class MediaClockRefresh implements AutoCloseable {
    private final Thread worker;
    private volatile boolean stopped;
    private volatile AudioPlayback.Connection probe;

    MediaClockRefresh(AudioPlayback.Open open, AudioPlayout.Clock clock) {
        worker = new Thread(() -> refresh(open, clock), "BiRD media clock");
        worker.setDaemon(true);
        worker.start();
    }

    private void refresh(AudioPlayback.Open open, AudioPlayout.Clock clock) {
        while (!stopped) {
            try { Thread.sleep(30_000); }
            catch (InterruptedException stopped) { return; }
            if (stopped) return;
            long claimAt = System.nanoTime();
            if (!clock.tryBeginRefresh(claimAt)) continue;
            boolean probed = false;
            try (AudioPlayback.Connection active = open.connect()) {
                probe = active;
                if (active == null || stopped) return;
                AudioPlayout.Clock sample = active.mediaClock();
                if (sample != null && !stopped) {
                    probed = true;
                    clock.observe(sample, System.nanoTime());
                }
            } catch (Exception unavailable) {
                // Keep the previous calibration if the pinned route is unavailable.
            } finally {
                probe = null;
                if (!probed) clock.cancelRefreshClaim(claimAt);
            }
        }
    }

    @Override public void close() {
        stopped = true;
        worker.interrupt();
        AudioPlayback.Connection active = probe;
        if (active != null) try { active.close(); } catch (IOException ignored) {}
    }
}
