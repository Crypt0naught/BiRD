package com.bird.watcher.media;

import java.io.IOException;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicReference;

public final class VideoPlayoutCheck {
    private static final long MS = 1_000_000L;

    public static void main(String[] args) throws Exception {
        long now = System.nanoTime();
        long offset = 10_000 * MS - now;
        AudioPlayout.Clock clock = new AudioPlayout.Clock(offset, 20 * MS);
        long firstTarget = now + 250 * MS, secondTarget = firstTarget + 45 * MS;
        long firstStamp = timestamp(firstTarget, offset), secondStamp = timestamp(secondTarget, offset);
        if (VideoPlayout.timeUntil(clock, firstStamp, now) != 250 * MS ||
            clock.target(firstStamp / 10) != firstTarget || VideoPlayout.discard(0, Long.MAX_VALUE) ||
            !VideoPlayout.discard(-76 * MS, Long.MAX_VALUE) || !VideoPlayout.discard(2100 * MS, Long.MAX_VALUE))
            throw new AssertionError("Audio and video targets or late-frame limits differ");

        AtomicReference<VideoPlayout> active = new AtomicReference<>();
        CountDownLatch drained = new CountDownLatch(3);
        List<Byte> decoded = new ArrayList<>(), shown = new ArrayList<>();
        List<Long> presentedAt = new ArrayList<>();
        try (VideoPlayout video = new VideoPlayout(clock, () -> null, packet -> {
            decoded.add(packet.data[0]);
            if (active.get().present(packet.timestamp)) {
                shown.add(packet.data[0]);
                presentedAt.add(System.nanoTime());
            }
            drained.countDown();
        }, () -> {})) {
            active.set(video);
            video.receive(packet(1, firstStamp));
            video.receive(packet(2, firstStamp));
            video.receive(packet(3, secondStamp));
            if (!drained.await(4, TimeUnit.SECONDS) || video.failure() != null)
                throw new AssertionError("Video playout did not finish its queued work", video.failure());
            if (!decoded.equals(Arrays.asList((byte)1, (byte)2, (byte)3)) ||
                !shown.equals(Arrays.asList((byte)2, (byte)3)) ||
                presentedAt.get(0) < firstTarget || presentedAt.get(1) < secondTarget)
                throw new AssertionError("Video playout did not preserve decode order and coalesce due pictures");
        }

        CountDownLatch began = new CountDownLatch(1);
        try (VideoPlayout video = new VideoPlayout(clock, () -> null, packet -> began.countDown(), () -> {})) {
            long future = timestamp(System.nanoTime() + 1000 * MS, offset);
            for (int i = 0; i < 48; i++) video.receive(packet(i, future));
            boolean refused = false;
            try { video.receive(packet(49, future)); }
            catch (IOException full) { refused = true; }
            if (!refused) throw new AssertionError("Video packet queue exceeded its bound");
        }
        if (began.getCount() != 1) throw new AssertionError("Closing video did not discard queued future pictures");

        // Verify VideoOutputQueue stamps MediaCodec input PTS on the playout timeline rather than burst arrival time.
        VideoOutputQueue queue = new VideoOutputQueue();
        long baseTargetNs = 610_000_000_000_000L;
        long pts1 = queue.enqueue(null, 6_000_000, firstStamp, baseTargetNs);
        long pts2 = queue.enqueue(null, 6_000_000, secondStamp, baseTargetNs + 41_667_000L);
        long pts3 = queue.enqueue(null, 6_000_000, secondStamp + 416_670L, baseTargetNs + 83_334_000L);
        if (pts2 - pts1 != 41_667L || pts3 - pts2 != 41_667L)
            throw new AssertionError("VideoOutputQueue did not preserve capture cadence PTS across bursty enqueue");
        // Backward clock adjustment must still step forward by >= 8.5 ms (<= ~117.6 FPS) to avoid >120 FPS OMX errors.
        long ptsStep = queue.enqueue(null, 6_000_000, secondStamp + 500_000L, baseTargetNs + 80_000_000L);
        if (ptsStep - pts3 != 8_500L)
            throw new AssertionError("VideoOutputQueue did not bound minimum PTS step on backward clock slew");
        if (queue.take(pts2) == null || queue.size() != 2)
            throw new AssertionError("VideoOutputQueue did not prune earlier absorbed frames in presentation order");
        queue.clear();
        if (queue.size() != 0 || queue.enqueue(null, 6_000_000, firstStamp, baseTargetNs) != baseTargetNs / 1000L)
            throw new AssertionError("VideoOutputQueue.clear() did not reset PTS state for reconfigured decoder");

        queue.clear();
        long syn1 = queue.enqueueSynthetic60Hz(null, 6_000_000, firstStamp);
        long syn2 = queue.enqueueSynthetic60Hz(null, 6_000_000, secondStamp);
        if (syn1 != VideoOutputQueue.SYNTHETIC_60HZ_STEP_US || syn2 - syn1 != VideoOutputQueue.SYNTHETIC_60HZ_STEP_US)
            throw new AssertionError("enqueueSynthetic60Hz did not stamp deterministic 60 Hz PTS intervals");
        VideoOutputQueue.Frame synFrame = queue.take(syn2);
        if (synFrame == null || synFrame.timestamp != secondStamp || queue.size() != 0)
            throw new AssertionError("enqueueSynthetic60Hz did not preserve Host timestamp or prune earlier keys");

        VideoWire.PacketPool pool = new VideoWire.PacketPool(2);
        byte[] small = pool.rent(10_000);
        byte[] medium = pool.rent(100_000);
        byte[] large = pool.rent(200_000);
        if (small.length != 65536 || medium.length < 100_000 || large.length < 200_000)
            throw new AssertionError("VideoWire.PacketPool did not round pooled packet sizes cleanly");
        pool.recycle(small);
        pool.recycle(medium);
        pool.recycle(large);
        if (pool.rent(180_000) != large || pool.rent(90_000) != medium)
            throw new AssertionError("VideoWire.PacketPool did not retain larger buffers when evicting at capacity");

        System.out.println("PASS shared Android audio/video targets, ordered decode, late-frame coalescing, PTS pacing and bounded shutdown");
    }

    private static long timestamp(long viewerTarget, long offset) {
        return (viewerTarget + offset - AudioPlayout.DELAY_MS * MS) / 100;
    }

    private static VideoPlayout.Packet packet(int sequence, long timestamp) {
        return new VideoPlayout.Packet(null, 100_000, timestamp, new byte[]{(byte)sequence});
    }
}
