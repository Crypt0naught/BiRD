package com.bird.watcher.media;

import java.io.IOException;
import java.util.ArrayDeque;
import org.json.JSONObject;

/** Keeps received codec dependencies while scheduling pictures on the shared Host timeline. */
public final class VideoPlayout implements AutoCloseable {
    private static final long MS = 1_000_000L;
    private static final long DECODE_LEAD = 220 * MS, MAX_LATE = 75 * MS, MAX_FUTURE = 2000 * MS;
    private static final int MAX_PACKETS = 48, MAX_BYTES = 24 * 1024 * 1024;

    public static final class Packet {
        public final JSONObject format;
        public final int bitrate;
        public final long timestamp;
        public final byte[] data;
        public final int length;

        public Packet(JSONObject format, int bitrate, long timestamp, byte[] data) {
            this(format, bitrate, timestamp, data, data.length);
        }

        public Packet(JSONObject format, int bitrate, long timestamp, byte[] data, int length) {
            this.format = format;
            this.bitrate = bitrate;
            this.timestamp = timestamp;
            this.data = data;
            this.length = length;
        }
    }

    public interface Decoder { void decode(Packet packet) throws Exception; }
    public interface Runner { void run(VideoPlayout playout) throws Exception; }

    private final AudioPlayout.Clock clock;
    private final ArrayDeque<Packet> queue = new ArrayDeque<>();
    private final Thread worker;
    private final MediaClockRefresh refresh;
    private volatile Exception failure;
    private boolean closed;
    private int bytes;

    public static boolean offered(JSONObject hello) { return AudioPlayout.isSupportedDelay(hello.optInt("videoPlayoutMs")); }

    public static int offeredDelayMs(JSONObject hello) {
        int offered = hello.optInt("videoPlayoutMs", AudioPlayout.DELAY_MS);
        return AudioPlayout.isSupportedDelay(offered) ? offered : AudioPlayout.DELAY_MS;
    }

    public static boolean enabled(JSONObject format, AudioPlayout.Clock clock) {
        return format.optBoolean("timed") && clock != null && clock.roundTripNs <= 250 * MS;
    }

    public VideoPlayout(AudioPlayout.Clock clock, AudioPlayback.Open probe, Decoder decoder, Runnable disconnected) {
        this.clock = clock;
        refresh = new MediaClockRefresh(probe, clock);
        worker = new Thread(() -> decode(decoder, disconnected), "BiRD video playout");
        worker.setDaemon(true);
        worker.start();
    }

    public static VideoPlayout pipelined(AudioPlayout.Clock clock, AudioPlayback.Open probe, Runner runner, Runnable disconnected) {
        return new VideoPlayout(clock, probe, runner, disconnected, true);
    }

    private VideoPlayout(AudioPlayout.Clock clock, AudioPlayback.Open probe, Runner runner, Runnable disconnected, boolean pipelined) {
        this.clock = clock;
        refresh = new MediaClockRefresh(probe, clock);
        worker = new Thread(() -> runLoop(runner, disconnected), "BiRD video playout");
        worker.setDaemon(true);
        worker.start();
    }

    public synchronized void receive(Packet packet) throws IOException {
        if (closed) throw new IOException("Video playout is closed");
        if (queue.size() >= MAX_PACKETS || bytes + packet.length > MAX_BYTES)
            throw new IOException("Video decoder fell behind the playout buffer");
        queue.addLast(packet);
        bytes += packet.length;
        notifyAll();
    }

    private void decode(Decoder decoder, Runnable disconnected) {
        try {
            Packet packet;
            while ((packet = take()) != null) decoder.decode(packet);
        } catch (Exception error) {
            synchronized (this) {
                if (closed) return;
                failure = error;
            }
            disconnected.run();
        }
    }

    private void runLoop(Runner runner, Runnable disconnected) {
        try {
            runner.run(this);
        } catch (Exception error) {
            synchronized (this) {
                if (closed) return;
                failure = error;
            }
            disconnected.run();
        }
    }

    public synchronized boolean isClosed() { return closed; }

    public synchronized Packet peekForDecode() {
        if (closed) return null;
        Packet packet = queue.peekFirst();
        if (packet == null) return null;
        long remaining = timeUntil(clock, packet.timestamp, System.nanoTime());
        if (remaining > DECODE_LEAD && remaining <= MAX_FUTURE) return null;
        return packet;
    }

    public synchronized Packet pollForDecode() {
        if (closed) return null;
        Packet packet = queue.pollFirst();
        if (packet != null) bytes -= packet.length;
        return packet;
    }

    public long remainingNs(long timestamp, long now) { return timeUntil(clock, timestamp, now); }

    public long targetNs(long timestamp, long now) {
        if (clock == null || timestamp <= 0 || timestamp > Long.MAX_VALUE / 100) return 0L;
        return clock.targetTicks(timestamp, now);
    }

    /** Atomically checks the decode queue (when requested) and waits under the same monitor so receive() cannot miss wakeup. */
    public synchronized void awaitPipelinedActivity(long maxWaitNs, boolean checkDecodeQueue) throws InterruptedException {
        if (closed) return;
        long waitNs = maxWaitNs;
        if (checkDecodeQueue) {
            Packet packet = queue.peekFirst();
            if (packet != null) {
                long remaining = timeUntil(clock, packet.timestamp, System.nanoTime());
                long decodeWait = (remaining <= DECODE_LEAD || remaining > MAX_FUTURE) ? 0L : remaining - DECODE_LEAD;
                waitNs = Math.min(waitNs, decodeWait);
            }
        }
        if (waitNs <= 0) return;
        if (waitNs == Long.MAX_VALUE) wait();
        else waitFor(waitNs);
    }

    private synchronized Packet take() throws InterruptedException {
        while (!closed) {
            Packet packet = queue.peekFirst();
            if (packet == null) { wait(); continue; }
            long remaining = timeUntil(clock, packet.timestamp, System.nanoTime());
            if (remaining > DECODE_LEAD && remaining <= MAX_FUTURE) { waitFor(remaining - DECODE_LEAD); continue; }
            bytes -= packet.length;
            return queue.removeFirst();
        }
        return null;
    }

    public synchronized boolean present(long timestamp) throws InterruptedException {
        while (!closed) {
            long now = System.nanoTime();
            long remaining = timeUntil(clock, timestamp, now);
            if (discard(remaining, nextTime(now))) return false;
            if (remaining <= 0) return true;
            waitFor(remaining);
        }
        return false;
    }

    public synchronized boolean isCandidate(long timestamp) {
        long now = System.nanoTime();
        return !closed && !discard(timeUntil(clock, timestamp, now), nextTime(now));
    }

    private long nextTime(long now) {
        Packet newer = queue.peekFirst();
        return newer == null ? Long.MAX_VALUE : timeUntil(clock, newer.timestamp, now);
    }

    static long timeUntil(AudioPlayout.Clock clock, long timestamp, long now) {
        if (timestamp == 0) return 0;
        if (timestamp < 0 || timestamp > Long.MAX_VALUE / 100) return Long.MAX_VALUE;
        return clock.targetTicks(timestamp, now) - now;
    }

    public static boolean discard(long remaining, long newerRemaining) {
        return remaining < -MAX_LATE || remaining > MAX_FUTURE || newerRemaining <= 0;
    }

    private void waitFor(long nanos) throws InterruptedException { wait(nanos / MS, (int)(nanos % MS)); }

    public Exception failure() { return failure; }

    public void stop() {
        synchronized (this) {
            if (closed) return;
            closed = true;
            queue.clear();
            bytes = 0;
            notifyAll();
        }
        refresh.close();
    }

    @Override public void close() {
        stop();
        boolean interrupted = false;
        while (worker.isAlive()) {
            try { worker.join(); }
            catch (InterruptedException stop) { interrupted = true; }
        }
        if (interrupted) Thread.currentThread().interrupt();
    }
}
