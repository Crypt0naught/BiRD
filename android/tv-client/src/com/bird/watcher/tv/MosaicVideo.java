package com.bird.watcher.tv;

import android.media.MediaCodec;
import android.view.Surface;
import com.bird.watcher.media.AudioPlayout;
import com.bird.watcher.media.VideoOutputQueue;
import com.bird.watcher.media.VideoPlayout;
import com.bird.watcher.media.VideoWire;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.concurrent.atomic.AtomicInteger;
import org.json.JSONArray;
import org.json.JSONObject;

/** Decodes a single Nest GPU Media Hub composite mosaic (2x2 or 3x3) stream on one hardware decoder. */
final class MosaicVideo implements Runnable {
    interface Listener {
        void connected(String route);
        void frame(JSONObject format, int bitrate);
        void failed(Exception failure);
    }

    private final String cloudUrl;
    private final JSONArray slots;
    private final int layout, fps, bitrate, baseAudioDelayMs;
    private final Surface surface;
    private final Listener listener;
    private volatile boolean stopped;
    private volatile Protocol wire;
    private volatile VideoPlayout playout;
    private MediaCodec decoder;
    private int width, height;
    private long lastRenderNs;
    private final AtomicInteger discarded = new AtomicInteger();
    private final VideoOutputQueue outputs = new VideoOutputQueue();
    private final VideoWire.FormatReader formats = new VideoWire.FormatReader();
    private final VideoWire.PacketPool packetPool = new VideoWire.PacketPool(32);

    MosaicVideo(String cloudUrl, JSONArray slots, int layout, int fps, int bitrate, int baseAudioDelayMs, Surface surface, Listener listener) {
        this.cloudUrl = cloudUrl;
        this.slots = slots;
        this.layout = layout;
        this.fps = fps;
        this.bitrate = bitrate;
        this.baseAudioDelayMs = baseAudioDelayMs;
        this.surface = surface;
        this.listener = listener;
    }

    void stop() {
        stopped = true;
        VideoPlayout scheduled = playout;
        if (scheduled != null) scheduled.stop();
        closeWire();
    }

    private void closeWire() {
        Protocol p = wire;
        if (p != null) try { p.close(); } catch (IOException ignored) {}
    }

    @Override
    public void run() {
        boolean failed = false;
        try {
            Protocol opened = Protocol.openMediaHubMosaic(cloudUrl, slots, layout, fps, bitrate, baseAudioDelayMs);
            wire = opened;
            if (stopped) return;
            listener.connected(opened.route);

            JSONObject initialFormat = opened.hello.optJSONObject("format");
            AudioPlayout.Clock clock = opened.premeasuredClock;
            if (initialFormat != null && VideoPlayout.enabled(initialFormat, clock)) {
                playout = VideoPlayout.pipelined(clock, () -> null, this::runPipelined, this::closeWire);
            }

            opened.out.writeLong(0);
            opened.out.flush();
            long sequence = 0;
            while (!stopped) {
                JSONObject format = formats.read(opened.in, Protocol.MAX);
                int w = format.getInt("width"), h = format.getInt("height");
                if (w < 16 || h < 16 || w > 1920 || h > 1088)
                    throw new IOException("Unsupported mosaic dimensions");
                int length = opened.in.readInt(), pktBitrate = opened.in.readInt();
                if (length < 1 || length > 16 * 1024 * 1024)
                    throw new IOException("Invalid mosaic video packet");
                long timestamp = format.optBoolean("timed") ? opened.in.readLong() : 0;
                byte[] data = packetPool.rent(length);
                opened.in.readFully(data, 0, length);
                VideoPlayout.Packet packet = new VideoPlayout.Packet(format, pktBitrate, timestamp, data, length);
                int skippedFrames;
                if (playout == null) {
                    try { skippedFrames = decodeDirect(packet); }
                    finally { packetPool.recycle(data); }
                } else {
                    playout.receive(packet);
                    skippedFrames = discarded.getAndSet(0);
                }
                opened.out.writeLong(VideoOutputQueue.receipt(++sequence, skippedFrames, true));
                opened.out.flush();
            }
        } catch (Exception e) {
            if (!stopped) {
                Exception decodeFailure = playout == null ? null : playout.failure();
                if (decodeFailure != null) e = decodeFailure;
                failed = true;
                android.util.Log.w("BiRDVideo", "Mosaic stream failed (" + layout + "-up): " + e.getMessage());
                listener.failed(e);
            }
        } finally {
            if (!failed) android.util.Log.i("BiRDVideo", "Mosaic stream stopped (" + layout + "-up)");
            stop();
            if (playout != null) playout.close();
            release();
        }
    }

    private void runPipelined(VideoPlayout p) throws Exception {
        try { android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_DISPLAY); }
        catch (SecurityException ignored) {}
        final int maxReadyOutputs = 2;
        final long ms = 1_000_000L;
        ArrayList<Video.DecodedOutput> ready = new ArrayList<>(4);
        MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
        long stallSince = 0;
        try {
            while (!stopped && !p.isClosed()) {
                if (decoder != null && ready.size() < maxReadyOutputs) {
                    for (int n = 0; n < 16 && !stopped && ready.size() < maxReadyOutputs; n++) {
                        int output = decoder.dequeueOutputBuffer(info, 0);
                        if (output == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) continue;
                        if (output < 0) break;
                        VideoOutputQueue.Frame meta = outputs.take(info.presentationTimeUs);
                        if (meta == null || stopped) {
                            decoder.releaseOutputBuffer(output, false);
                            continue;
                        }
                        ready.add(new Video.DecodedOutput(output, meta));
                    }
                }

                long now = System.nanoTime();
                final long presentLeadNs = 22 * ms;
                boolean releasedOutput = false;
                while (!ready.isEmpty()) {
                    Video.DecodedOutput head = ready.get(0);
                    long rem = p.remainingNs(head.frame.timestamp, now);
                    long newerRem = ready.size() >= 2 ? p.remainingNs(ready.get(1).frame.timestamp, now) : Long.MAX_VALUE;
                    long candidateNs = Math.max(now, now + rem);
                    boolean catchupCrowded = rem < -8 * ms && lastRenderNs != 0 && candidateNs - lastRenderNs < 12 * ms;
                    if (VideoPlayout.discard(rem, newerRem) || catchupCrowded) {
                        ready.remove(0);
                        decoder.releaseOutputBuffer(head.index, false);
                        discarded.incrementAndGet();
                        releasedOutput = true;
                        continue;
                    }
                    if (rem <= presentLeadNs) {
                        ready.remove(0);
                        if (!stopped) {
                            long renderNs = Math.max(candidateNs, lastRenderNs + 8_500_000L);
                            decoder.releaseOutputBuffer(head.index, renderNs);
                            lastRenderNs = renderNs;
                            listener.frame(head.frame.format, head.frame.bitrate);
                        } else {
                            decoder.releaseOutputBuffer(head.index, false);
                        }
                        releasedOutput = true;
                        continue;
                    }
                    break;
                }
                if (releasedOutput && decoder != null && ready.size() < maxReadyOutputs && outputs.size() > 0) continue;

                VideoPlayout.Packet peek = p.peekForDecode();
                if (peek != null) {
                    int w = peek.format.getInt("width"), h = peek.format.getInt("height");
                    if (decoder == null || w != width || h != height) {
                        Video.releaseReady(decoder, ready);
                        ensureDecoder(w, h);
                        stallSince = 0;
                        continue;
                    }
                    if (ready.size() < maxReadyOutputs) {
                        int input = decoder.dequeueInputBuffer(0);
                        if (input >= 0) {
                            stallSince = 0;
                            VideoPlayout.Packet packet = p.pollForDecode();
                            if (packet != null) {
                                try {
                                    ByteBuffer buffer = decoder.getInputBuffer(input);
                                    if (buffer == null || buffer.capacity() < packet.length)
                                        throw new IOException("Mosaic packet exceeds decoder capacity");
                                    buffer.clear();
                                    buffer.put(packet.data, 0, packet.length);
                                    decoder.queueInputBuffer(input, 0, packet.length,
                                        outputs.enqueueSynthetic60Hz(packet.format, packet.bitrate, packet.timestamp), 0);
                                } finally {
                                    packetPool.recycle(packet.data);
                                }
                            }
                            continue;
                        } else if (ready.isEmpty()) {
                            if (stallSince == 0) stallSince = now;
                            else if (now - stallSince > 1500 * ms)
                                throw new IOException("Mosaic video decoder stalled");
                        }
                    }
                }

                long waitNs = Long.MAX_VALUE;
                long waitNow = System.nanoTime();
                if (!ready.isEmpty()) {
                    long nextShow = p.remainingNs(ready.get(0).frame.timestamp, waitNow);
                    waitNs = Math.min(waitNs, Math.max(0L, nextShow - 20 * ms));
                }
                if (decoder != null && ready.size() < maxReadyOutputs && (outputs.size() > 0 || peek != null)) {
                    waitNs = Math.min(waitNs, (ready.isEmpty() ? 3 : 6) * ms);
                }
                if (waitNs > 0) p.awaitPipelinedActivity(waitNs, peek == null && ready.size() < maxReadyOutputs);
            }
        } finally {
            Video.releaseReady(decoder, ready);
        }
    }

    private int decodeDirect(VideoPlayout.Packet packet) throws Exception {
        int w = packet.format.getInt("width"), h = packet.format.getInt("height");
        ensureDecoder(w, h);
        int input = -1, skipped = 0;
        for (int attempt = 0; attempt < 50 && !stopped && input < 0; attempt++) {
            input = decoder.dequeueInputBuffer(10000);
            if (input < 0) skipped += drainDirect();
        }
        if (stopped) return skipped;
        if (input < 0) throw new IOException("Mosaic decoder stalled");
        ByteBuffer buffer = decoder.getInputBuffer(input);
        if (buffer == null || buffer.capacity() < packet.length)
            throw new IOException("Mosaic packet exceeds decoder capacity");
        buffer.clear();
        buffer.put(packet.data, 0, packet.length);
        decoder.queueInputBuffer(input, 0, packet.length,
            outputs.enqueueSynthetic60Hz(packet.format, packet.bitrate, packet.timestamp), 0);
        return skipped + drainDirect();
    }

    private int drainDirect() {
        MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
        int latest = -1, skipped = 0;
        VideoOutputQueue.Frame frame = null;
        for (int n = 0; n < 16 && !stopped; n++) {
            int output = decoder.dequeueOutputBuffer(info, n == 0 ? 10000 : 0);
            if (output == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) continue;
            if (output < 0) break;
            VideoOutputQueue.Frame next = outputs.take(info.presentationTimeUs);
            if (next == null) { decoder.releaseOutputBuffer(output, false); continue; }
            if (latest >= 0) { decoder.releaseOutputBuffer(latest, false); skipped++; }
            latest = output;
            frame = next;
        }
        if (latest < 0) return 0;
        boolean render = !stopped;
        decoder.releaseOutputBuffer(latest, render);
        if (render && frame != null) listener.frame(frame.format, frame.bitrate);
        return render ? skipped : 0;
    }

    private void ensureDecoder(int w, int h) throws Exception {
        if (decoder != null && w == width && h == height) return;
        release();
        width = w;
        height = h;
        decoder = Video.openSurfaceDecoder("video/avc", w, h, surface);
        lastRenderNs = 0;
        android.util.Log.i("BiRDVideo", "Mosaic HW decoder opened " + w + "x" + h + " (" + layout + "-up)");
    }

    private void release() {
        outputs.clear();
        lastRenderNs = 0;
        Video.releaseCodec(decoder);
        decoder = null;
    }
}
