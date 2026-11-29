package com.bird.watcher.media;

import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import java.io.DataInputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.ArrayDeque;
import java.util.Locale;
import org.json.JSONObject;

/** Shared zero-allocation video metadata parser, packet buffer pool, and codec capability helpers. */
public final class VideoWire {
    private VideoWire() {}

    public static String mimeFor(JSONObject format) {
        return "h265".equalsIgnoreCase(format.optString("codec")) ? "video/hevc" : "video/avc";
    }

    public static boolean hasHardwareHevcDecoder() {
        try {
            for (MediaCodecInfo info : new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
                if (info.isEncoder()) continue;
                String name = info.getName().toLowerCase(Locale.ROOT);
                if (name.startsWith("omx.google.") || name.startsWith("c2.android.") || name.contains(".sw.")) continue;
                for (String type : info.getSupportedTypes()) {
                    if ("video/hevc".equalsIgnoreCase(type)) return true;
                }
            }
        } catch (Exception ignored) {}
        return false;
    }

    /** Reuses the parsed VideoFormat JSONObject across frames when only the numeric frameId increments. */
    public static final class FormatReader {
        private static final byte[] FRAME_ID_TOKEN = "\"frameId\":".getBytes(StandardCharsets.UTF_8);
        private byte[] metaScratch = new byte[4096], cachedMetaBytes = new byte[0];
        private int cachedMetaLen, cachedFrameIdStart = -1, cachedFrameIdEnd = -1;
        private JSONObject cachedFormat;

        public JSONObject read(DataInputStream in, int maxBytes) throws Exception {
            int n = in.readInt();
            if (n <= 0 || n > maxBytes) throw new IOException("Invalid protocol message length");
            if (metaScratch.length < n) metaScratch = new byte[Math.max(n, metaScratch.length * 2)];
            in.readFully(metaScratch, 0, n);
            if (cachedFormat != null && !cachedFormat.optBoolean("regionBatch") && sameExceptFrameId(metaScratch, n)) {
                return cachedFormat;
            }
            JSONObject parsed = new JSONObject(new String(metaScratch, 0, n, StandardCharsets.UTF_8));
            if (n <= 16384) {
                if (cachedMetaBytes.length < n) cachedMetaBytes = new byte[Math.max(n, 4096)];
                System.arraycopy(metaScratch, 0, cachedMetaBytes, 0, n);
                cachedMetaLen = n;
                locateFrameIdRange();
                cachedFormat = parsed;
            } else {
                cachedFormat = null;
            }
            return parsed;
        }

        private void locateFrameIdRange() {
            cachedFrameIdStart = -1;
            cachedFrameIdEnd = -1;
            int limit = cachedMetaLen - FRAME_ID_TOKEN.length;
            outer:
            for (int i = 0; i <= limit; i++) {
                for (int j = 0; j < FRAME_ID_TOKEN.length; j++) {
                    if (cachedMetaBytes[i + j] != FRAME_ID_TOKEN[j]) continue outer;
                }
                int s = i + FRAME_ID_TOKEN.length;
                while (s < cachedMetaLen && cachedMetaBytes[s] == ' ') s++;
                int e = s;
                while (e < cachedMetaLen && cachedMetaBytes[e] >= '0' && cachedMetaBytes[e] <= '9') e++;
                if (e > s) {
                    cachedFrameIdStart = s;
                    cachedFrameIdEnd = e;
                }
                return;
            }
        }

        private boolean sameExceptFrameId(byte[] buf, int len) {
            if (cachedFrameIdStart < 0 || cachedFrameIdEnd < 0) {
                return len == cachedMetaLen && bytesEqual(buf, 0, cachedMetaBytes, 0, len);
            }
            int prefix = cachedFrameIdStart;
            if (len < prefix || !bytesEqual(buf, 0, cachedMetaBytes, 0, prefix)) return false;
            int e = prefix;
            while (e < len && buf[e] >= '0' && buf[e] <= '9') e++;
            if (e == prefix) return false;
            int suffix = cachedMetaLen - cachedFrameIdEnd;
            return len - e == suffix && bytesEqual(buf, e, cachedMetaBytes, cachedFrameIdEnd, suffix);
        }

        private static boolean bytesEqual(byte[] a, int aOff, byte[] b, int bOff, int count) {
            for (int i = 0; i < count; i++) if (a[aOff + i] != b[bOff + i]) return false;
            return true;
        }
    }

    /** Pools 64 KB..512 KB compressed frame buffers so keyframe bursts do not churn ART Large Object Space. */
    public static final class PacketPool {
        private static final int MIN_POOLED = 65536, MAX_POOLED = 512 * 1024;
        private final int maxEntries;
        private final ArrayDeque<byte[]> pool = new ArrayDeque<>();

        public PacketPool(int maxEntries) {
            this.maxEntries = maxEntries;
        }

        public byte[] rent(int minSize) {
            if (minSize <= MAX_POOLED) {
                synchronized (pool) {
                    byte[] best = null;
                    for (byte[] candidate : pool) {
                        if (candidate.length >= minSize && (best == null || candidate.length < best.length)) best = candidate;
                    }
                    if (best != null) {
                        pool.remove(best);
                        return best;
                    }
                }
                int cap = Math.max(MIN_POOLED, (minSize + 65535) & ~65535);
                return new byte[Math.min(cap, MAX_POOLED)];
            }
            return new byte[minSize];
        }

        public void recycle(byte[] buf) {
            if (buf == null || buf.length < MIN_POOLED || buf.length > MAX_POOLED) return;
            synchronized (pool) {
                if (pool.size() < maxEntries) {
                    pool.addLast(buf);
                    return;
                }
                byte[] smallest = null;
                for (byte[] candidate : pool) if (smallest == null || candidate.length < smallest.length) smallest = candidate;
                if (smallest != null && smallest.length < buf.length) {
                    pool.remove(smallest);
                    pool.addLast(buf);
                }
            }
        }
    }
}
