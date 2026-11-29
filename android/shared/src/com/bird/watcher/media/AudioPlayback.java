package com.bird.watcher.media;

import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioTimestamp;
import android.media.AudioTrack;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.media.MediaFormat;
import android.os.Build;
import android.util.Log;
import java.io.Closeable;
import java.io.DataInputStream;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.ArrayDeque;
import java.util.concurrent.LinkedBlockingDeque;
import java.util.concurrent.atomic.AtomicInteger;
import org.json.JSONObject;

/** One playback worker owns its connection, decoder and track. */
public final class AudioPlayback implements Runnable {
    public interface Connection extends Closeable {
        boolean supportsAacLc();
        JSONObject startAudio(String codec) throws Exception;
        DataInputStream audioInput();
        boolean usesRelay();
        default AudioPlayout.Clock mediaClock() throws Exception { return null; }
        default Connection openMediaClockProbe() throws Exception { return null; }
    }

    public interface Open { Connection connect() throws Exception; }
    public interface Listener {
        void playing(String output, boolean synchronizedPlayback);
        void failed(Exception failure);
    }

    private static final int PCM_MAX_PACKET = 16384, BYTES_PER_FRAME = 4, DEFAULT_BUFFER_MS = 280;
    private static final int DECODED_QUEUE_MS = 640, MAX_PENDING_AAC_PACKETS = 64;

    private enum Codec {
        OPUS("opus", "Opus", 48000, 960, 1275),
        AAC_LC("aac-lc", "AAC-LC", 48000, 1024, 2048);

        final String wireName, label;
        final int rate, frameSamples, maxPacket;

        Codec(String wireName, String label, int rate, int frameSamples, int maxPacket) {
            this.wireName = wireName;
            this.label = label;
            this.rate = rate;
            this.frameSamples = frameSamples;
            this.maxPacket = maxPacket;
        }

        boolean matches(JSONObject format) {
            int sampleRate = format.optInt("sampleRate");
            if (!wireName.equals(format.optString("codec")) || format.optInt("channels") != 2) return false;
            if (this == OPUS) return sampleRate == rate && format.optInt("frameMs") == 20;
            return (sampleRate == 48000 || sampleRate == 44100)
                && format.optInt("frameSamples") == frameSamples && format.optInt("bitrate") == 128000
                && AudioPlayout.advertisesSharedTiming(format);
        }
    }
    private final Open open;
    private final Listener listener;
    private final int minimumBufferBytes;
    private final AudioPlayout.SessionClock sessionClock;
    private volatile boolean stopped;
    private volatile Connection connection;
    private volatile MediaClockRefresh clockRefresh;
    private volatile Exception renderFailure;
    private int primedBytes;
    private boolean started, playbackAnnounced;
    private String outputName;
    private long writtenBytes;
    private ScheduledOutput scheduled;

    public AudioPlayback(Open open, Listener listener, int minimumBufferBytes, AudioPlayout.SessionClock sessionClock) {
        this.open = open;
        this.listener = listener;
        this.minimumBufferBytes = minimumBufferBytes;
        this.sessionClock = sessionClock;
    }

    public void stop() {
        stopped = true;
        stopClock();
        Connection active = connection;
        if (active != null) try { active.close(); } catch (IOException ignored) {}
    }

    @Override public void run() {
        if (stopped) return;
        AudioTrack output = null;
        MediaCodec decoder = null;
        Thread renderer = null;
        try (Connection active = open.connect()) {
            connection = active;
            if (stopped) return;
            boolean aac = active.supportsAacLc();
            MediaCodecList codecs = new MediaCodecList(MediaCodecList.REGULAR_CODECS);
            MediaFormat opusFormat = aac ? null : opusFormat();
            String opusDecoder = aac ? null : codecs.findDecoderForFormat(opusFormat);
            Codec codec = aac ? Codec.AAC_LC : (opusDecoder == null ? null : Codec.OPUS);
            AudioPlayout.Clock clock = codec == null ? null : active.mediaClock();
            JSONObject format = active.startAudio(codec == null ? null : codec.wireName);
            int rate = format.optInt("sampleRate");
            if (rate < 8000 || rate > 192000) throw new IOException("Invalid host audio format");
            if (aac || format.has("codec")) {
                if (codec == null || !codec.matches(format))
                    throw new IOException("Unsupported host audio codec");
                if (codec == Codec.AAC_LC) decoder = openAacDecoder(codecs, rate);
                else if (codec == Codec.OPUS) decoder = openDecoder(opusDecoder, opusFormat);
            } else {
                // Older Hosts can return PCM even if the viewer requests Opus.
                codec = null;
            }
            output = createTrack(rate, minimumBufferBytes);
            if (stopped) return;
            if (codec != null && AudioPlayout.enabled(format, clock)) {
                int negotiatedDelay = AudioPlayout.delayMs(format);
                AudioPlayout.Clock negotiatedClock = sessionClock != null
                    ? sessionClock.share(clock, negotiatedDelay)
                    : clock.withDelayMs(negotiatedDelay);
                scheduled = new ScheduledOutput(negotiatedClock, output, codec, rate);
                AudioTrack track = output;
                renderer = new Thread(() -> renderScheduled(active, track), "BiRD audio output");
                renderer.start();
                startClock(active, negotiatedClock);
            }
            Log.i("BiRDAudio", "route=" + (active.usesRelay() ? "cloud" : "direct") + " codec=" + (codec == null ? "pcm" : codec.wireName)
                + " sampleRate=" + rate + " decoder=" + (decoder == null ? "none" : decoder.getName())
                + " hardwareAccelerated=" + (decoder != null && decoder.getCodecInfo().isHardwareAccelerated())
                + " bufferMs=" + (output.getBufferSizeInFrames() * 1000L / rate)
                + " delayMs=" + (scheduled == null ? 0 : scheduled.clock.delayMs)
                + " rttMs=" + (scheduled == null ? -1 : scheduled.clock.bestTripNs() / 1_000_000L)
                + " synchronized=" + (scheduled != null));
            String name = format.optString("output", "Host audio");
            outputName = codec == null ? name : codec.label + " · " + name;
            receive(active.audioInput(), output, decoder, codec, rate);
        } catch (Exception failure) {
            if (!stopped) listener.failed(renderFailure == null ? failure : renderFailure);
        } finally {
            stopClock();
            if (renderer != null) {
                renderer.interrupt();
                boolean interrupted = false;
                while (renderer.isAlive()) {
                    try { renderer.join(); }
                    catch (InterruptedException ignored) { interrupted = true; }
                }
                if (interrupted) Thread.currentThread().interrupt();
            }
            connection = null;
            if (decoder != null) try { decoder.release(); } catch (IllegalStateException ignored) {}
            if (output != null) {
                try { output.stop(); } catch (IllegalStateException ignored) {}
                output.release();
            }
        }
    }

    private void startClock(Connection active, AudioPlayout.Clock clock) {
        clockRefresh = new MediaClockRefresh(active::openMediaClockProbe, clock);
        if (stopped) stopClock();
    }

    private void stopClock() {
        MediaClockRefresh refresh = clockRefresh;
        clockRefresh = null;
        if (refresh != null) refresh.close();
    }

    private static AudioTrack createTrack(int rate, int bufferBytes) throws IOException {
        AudioFormat pcm = new AudioFormat.Builder().setSampleRate(rate)
            .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).setEncoding(AudioFormat.ENCODING_PCM_16BIT).build();
        int minimum = AudioTrack.getMinBufferSize(rate, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT);
        if (minimum <= 0) throw new IOException("This device does not support the host audio format");
        return new AudioTrack.Builder().setAudioAttributes(new AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MOVIE).build())
            .setAudioFormat(pcm).setBufferSizeInBytes(Math.max(minimum,
                bufferBytes > 0 ? bufferBytes : rate * DEFAULT_BUFFER_MS / 1000 * BYTES_PER_FRAME))
            .setTransferMode(AudioTrack.MODE_STREAM).build();
    }

    private static MediaFormat opusFormat() {
        MediaFormat format = MediaFormat.createAudioFormat(MediaFormat.MIMETYPE_AUDIO_OPUS, Codec.OPUS.rate, 2);
        // RFC 7845 OpusHead: stereo, no channel mapping, gain or pre-skip.
        ByteBuffer header = ByteBuffer.allocate(19).order(ByteOrder.LITTLE_ENDIAN);
        header.put(new byte[]{'O','p','u','s','H','e','a','d',1,2})
            .putShort((short)0).putInt(Codec.OPUS.rate).putShort((short)0).put((byte)0).flip();
        format.setByteBuffer("csd-0", header);
        format.setByteBuffer("csd-1", codecTime(0));
        format.setByteBuffer("csd-2", codecTime(80_000_000));
        return format;
    }

    private static MediaCodec openAacDecoder(MediaCodecList codecs, int sampleRate) throws IOException {
        String mime = MediaFormat.MIMETYPE_AUDIO_AAC;
        MediaFormat format = MediaFormat.createAudioFormat(mime, sampleRate, 2);
        format.setInteger(MediaFormat.KEY_AAC_PROFILE, MediaCodecInfo.CodecProfileLevel.AACObjectLC);
        // AudioSpecificConfig for raw AAC-LC stereo, 1024 samples per frame: 48 kHz = {0x11, 0x90}, legacy 44.1 kHz = {0x12, 0x10}.
        byte[] asc = sampleRate == 48000 ? new byte[]{0x11, (byte)0x90} : new byte[]{0x12, 0x10};
        format.setByteBuffer("csd-0", ByteBuffer.wrap(asc));
        MediaCodecInfo[] candidates = codecs.getCodecInfos();
        IOException unavailable = new IOException("This device cannot initialize an AAC-LC decoder");
        for (boolean hardware : new boolean[]{true, false}) {
            for (MediaCodecInfo candidate : candidates) {
                if (candidate.isEncoder() || candidate.isHardwareAccelerated() != hardware) continue;
                try {
                    if (!candidate.getCapabilitiesForType(mime).isFormatSupported(format)) continue;
                } catch (IllegalArgumentException unsupportedType) { continue; }
                try { return openDecoder(candidate.getName(), format); }
                catch (IOException | IllegalArgumentException | IllegalStateException failure) { unavailable.addSuppressed(failure); }
            }
        }
        throw unavailable;
    }

    private static MediaCodec openDecoder(String name, MediaFormat format) throws IOException {
        MediaCodec decoder = MediaCodec.createByCodecName(name);
        try {
            decoder.configure(format, null, null, 0);
            decoder.start();
            return decoder;
        } catch (RuntimeException failure) {
            try { decoder.release(); } catch (IllegalStateException ignored) {}
            throw failure;
        }
    }

    private static ByteBuffer codecTime(long nanoseconds) {
        ByteBuffer value = ByteBuffer.allocate(8).order(ByteOrder.nativeOrder());
        value.putLong(nanoseconds).flip();
        return value;
    }

    private void receive(DataInputStream input, AudioTrack output, MediaCodec decoder, Codec codec, int sampleRate) throws Exception {
        byte[] packet = new byte[codec == null ? PCM_MAX_PACKET : codec.maxPacket];
        DecodedAudio decoded = decoder == null ? null : new DecodedAudio(decoder, codec, sampleRate);
        long presentation = 0;
        while (!stopped) {
            long timestamp = input.readLong();
            int length = input.readInt();
            if (timestamp <= 0 || timestamp > Long.MAX_VALUE / 100 || length < 0 || length > packet.length
                || (decoded == null && length % BYTES_PER_FRAME != 0))
                throw new IOException("Invalid audio packet");
            input.readFully(packet, 0, length);
            if (decoded == null) {
                writeContent(output, ByteBuffer.wrap(packet, 0, length));
            } else {
                if (length > 0) {
                    presentation = Math.max(presentation + 1, timestamp / 10);
                    decoded.queue(output, packet, length, presentation, timestamp);
                }
                decoded.drain(output);
            }
        }
    }

    private final class DecodedAudio {
        private final MediaCodec decoder;
        private final Codec codec;
        private final int sampleRate;
        private final MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
        private final ArrayDeque<Long> aacTimestamps = new ArrayDeque<>();

        DecodedAudio(MediaCodec decoder, Codec codec, int sampleRate) {
            this.decoder = decoder;
            this.codec = codec;
            this.sampleRate = sampleRate;
        }

        void queue(AudioTrack output, byte[] packet, int length, long presentation, long timestamp) throws Exception {
            for (int attempt = 0; !stopped && attempt < 50; attempt++) {
                int index = decoder.dequeueInputBuffer(10_000);
                if (index >= 0) {
                    ByteBuffer target = decoder.getInputBuffer(index);
                    if (target == null) throw new IOException(codec.label + " decoder input unavailable");
                    target.clear();
                    if (target.remaining() < length) throw new IOException(codec.label + " decoder input unavailable");
                    if (codec == Codec.AAC_LC && aacTimestamps.size() >= MAX_PENDING_AAC_PACKETS)
                        throw new IOException("AAC-LC decoder is not producing audio");
                    target.put(packet, 0, length);
                    decoder.queueInputBuffer(index, 0, length, presentation, 0);
                    if (codec == Codec.AAC_LC) aacTimestamps.addLast(timestamp);
                    return;
                }
                drain(output);
            }
            if (!stopped) throw new IOException(codec.label + " decoder stalled");
        }

        void drain(AudioTrack output) throws Exception {
            long waitMicros = 5_000;
            while (!stopped) {
                int index = decoder.dequeueOutputBuffer(info, waitMicros);
                waitMicros = 0;
                if (index == MediaCodec.INFO_TRY_AGAIN_LATER) return;
                if (index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                    MediaFormat format = decoder.getOutputFormat();
                    if (format.getInteger(MediaFormat.KEY_SAMPLE_RATE) != sampleRate
                        || format.getInteger(MediaFormat.KEY_CHANNEL_COUNT) != 2
                        || format.getInteger(MediaFormat.KEY_PCM_ENCODING, AudioFormat.ENCODING_PCM_16BIT) != AudioFormat.ENCODING_PCM_16BIT)
                        throw new IOException("Unexpected " + codec.label + " decoder output format");
                }
                if (index < 0) continue;
                try {
                    if (info.size <= 0 || (info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0) continue;
                    ByteBuffer samples = decoder.getOutputBuffer(index);
                    if (samples == null || info.size % BYTES_PER_FRAME != 0)
                        throw new IOException("Invalid decoded audio packet");
                    samples.position(info.offset).limit(info.offset + info.size);
                    int frameBytes = codec.frameSamples * BYTES_PER_FRAME;
                    if (codec == Codec.AAC_LC) {
                        int packets = info.size / frameBytes;
                        if (info.size % frameBytes != 0 || packets > aacTimestamps.size())
                            throw new IOException("Invalid AAC-LC decoder output frame count");
                        // A decoder can rewrite presentation times or return several frames in one buffer.
                        // Each frame keeps its original Host timestamp, including gaps from missing packets.
                        for (int i = 0; !stopped && i < packets; i++) {
                            samples.limit(samples.position() + frameBytes);
                            writeFrame(output, samples, aacTimestamps.removeFirst());
                        }
                    } else {
                        if (info.size > frameBytes) throw new IOException("Invalid decoded audio packet");
                        writeFrame(output, samples, info.presentationTimeUs * 10);
                    }
                } finally { decoder.releaseOutputBuffer(index, false); }
            }
        }

        private void writeFrame(AudioTrack output, ByteBuffer samples, long hostTicks) throws Exception {
            if (scheduled == null) writeContent(output, samples);
            else scheduled.enqueue(samples, hostTicks);
        }
    }

    private void writeContent(AudioTrack output, ByteBuffer samples) throws IOException, InterruptedException {
        if (!samples.hasRemaining()) return;
        write(output, samples);
        if (started && !stopped && !playbackAnnounced) {
            playbackAnnounced = true;
            listener.playing(outputName, scheduled != null);
        }
    }

    private void write(AudioTrack output, ByteBuffer samples) throws IOException, InterruptedException {
        long stalledSince = 0;
        while (!stopped && samples.hasRemaining()) {
            int requested = samples.remaining();
            int written = output.write(samples, requested, AudioTrack.WRITE_NON_BLOCKING);
            if (written < 0) throw new IOException("Audio output interrupted");
            if (written > 0) {
                stalledSince = 0;
                writtenBytes += written;
                if (!started) {
                    primedBytes += written;
                    // Wait for a full write buffer before starting the device clock.
                    // AudioTrack refills to its start threshold after later underruns.
                    if (written < requested || primedBytes >= output.getBufferSizeInFrames() * BYTES_PER_FRAME) {
                        output.play();
                        started = true;
                    }
                }
            } else {
                long now = System.nanoTime();
                if (stalledSince == 0) stalledSince = now;
                else if (now - stalledSince >= 2_500_000_000L) {
                    Log.w("BiRDAudio", "AudioTrack write stalled for 2.5s; restarting audio");
                    throw new IOException("Audio output stalled");
                }
                Thread.sleep(5);
            }
        }
    }

    private void renderScheduled(Connection active, AudioTrack output) {
        try {
            try { android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_AUDIO); }
            catch (SecurityException ignored) {}
            while (!stopped && !Thread.currentThread().isInterrupted()) {
                ScheduledOutput.DecodedPacket packet = scheduled.decoded.pollFirst(15, java.util.concurrent.TimeUnit.MILLISECONDS);
                if (packet == null) {
                    keepWarm(output);
                    continue;
                }
                try { writeScheduled(output, packet.samples, packet.hostTicks); }
                finally { scheduled.recycle(packet); }
            }
        } catch (InterruptedException ignored) {
            Thread.currentThread().interrupt();
        } catch (Exception failure) {
            renderFailure = failure;
            try { active.close(); } catch (IOException ignored) {}
        }
    }

    // Feed light silent keepalive while the Host desktop is quiet so AudioTrack never underruns,
    // wipes its AudioTimestamp anchor, trips API 29-30 180 ms restart thresholds, or drops into HAL Standby.
    private void keepWarm(AudioTrack output) throws IOException, InterruptedException {
        if (!started || !playbackAnnounced) return;
        int rate = scheduled.rate;
        long writtenFrames = writtenBytes / BYTES_PER_FRAME;
        long head = AudioPlayout.framePosition(Integer.toUnsignedLong(output.getPlaybackHeadPosition()), writtenFrames);
        int capacity = output.getBufferSizeInFrames();
        if (head < 0) return;
        long queued = writtenFrames - head;
        if (queued < 0 || queued > capacity + rate / 4) return;
        int minQueued = Math.min(capacity / 2, rate / 40); // 25 ms floor
        if (queued >= minQueued) return;
        long now = System.nanoTime();
        long tail = scheduled.tail(output, writtenFrames, queued, capacity, head);
        long maxIdleLeadNs = (scheduled.clock.delayMs - 35L) * 1_000_000L;
        if (tail - now >= maxIdleLeadNs) return;
        int targetQueued = Math.min(capacity, rate / 25); // 40 ms target cushion
        int roomByLead = (int)((maxIdleLeadNs - (tail - now)) * rate / 1_000_000_000L);
        int fill = Math.min(Math.min(targetQueued - (int)queued, capacity - (int)queued), roomByLead);
        if (fill > 0) write(output, scheduled.silence(fill));
    }

    private void writeScheduled(AudioTrack output, ByteBuffer samples, long hostTicks) throws Exception {
        if (!started) {
            output.play();
            started = true;
        }
        int frames = samples.remaining() / BYTES_PER_FRAME;
        long target = scheduled.clock.targetTicks(hostTicks, System.nanoTime());
        int rate = scheduled.rate;
        while (!stopped && !Thread.currentThread().isInterrupted()) {
            long writtenFrames = writtenBytes / BYTES_PER_FRAME;
            long head = AudioPlayout.framePosition(Integer.toUnsignedLong(output.getPlaybackHeadPosition()), writtenFrames);
            int capacity = output.getBufferSizeInFrames();
            long nowNs = System.nanoTime();
            if (head >= 0) {
                if (scheduled.lastHead < 0 || head != scheduled.lastHead) {
                    scheduled.lastHead = head;
                    scheduled.lastHeadChangeNs = nowNs;
                } else if (writtenFrames >= capacity && nowNs - scheduled.lastHeadChangeNs >= 2_500_000_000L) {
                    Log.w("BiRDAudio", "AudioTrack head stalled at " + head + " written=" + writtenFrames + "; restarting audio");
                    throw new IOException("Audio output stalled");
                }
            }
            long queued = writtenFrames - head;
            if (head < 0 || queued > capacity + rate / 4) {
                // A rerouted or audioserver-restored AudioTrack can temporarily report a reset cursor.
                // Its nonblocking writer still enforces the actual buffer size.
                scheduled.invalidate();
                queued = 0;
            }
            int room = (int)Math.max(0, capacity - queued);
            long tail = scheduled.tail(output, writtenFrames, queued, capacity, head);
            scheduled.recordTelemetry(target, tail, queued, head, writtenFrames);
            long rawDelta = target - tail;
            int correction = playbackAnnounced ? AudioCorrection.frames(scheduled.errorFilter.smooth(rawDelta), frames, rate) : 0;
            if (correction != 0) {
                if (frames + correction > room) { Thread.sleep(5); continue; }
                scheduled.consecutiveSkippedFrames = 0;
                scheduled.reportTiming(0, correction);
                scheduled.corrected = AudioCorrection.resample(samples, frames + correction, scheduled.corrected);
                writeContent(output, scheduled.corrected);
                return;
            }
            int threshold = scheduled.startThreshold(output, capacity);
            int waitCushion = Math.max(threshold, Math.min(capacity, rate / 25));
            boolean priming = Build.VERSION.SDK_INT < 31 && head >= 0 && head <= scheduled.primingHead && queued < threshold;
            AudioPlayout.Plan plan = AudioPlayout.plan(target, tail, frames, room, rate);
            if (plan.wait) {
                int fill = AudioPlayout.silenceWhileWaiting(target, tail, queued, room, waitCushion, rate);
                if (fill > 0) write(output, scheduled.silence(fill));
                else if (priming && room > 0 && target - tail <= AudioPlayout.MAX_QUEUE_LEAD_MS * 1_000_000L) {
                    // API 29-30 AudioTrack cannot start draining until written >= startThreshold (e.g. 8640 frames).
                    // If room < frames (e.g. 8192/8640 leaves 448 < 1024), stream the packet in non-blocking chunks
                    // so the first chunk trips startThreshold and starts playback instead of deadlocking.
                    scheduled.consecutiveSkippedFrames = 0;
                    writeContent(output, samples);
                    return;
                } else Thread.sleep(5);
                continue;
            }
            // On API 29-30 where startThreshold == capacity (180 ms), an unstarted or post-underrun
            // AudioTrack holds head frozen until queued >= threshold. Don't discard packets while priming.
            if (plan.skip == frames && priming) {
                if (room <= 0) { Thread.sleep(5); continue; }
                scheduled.consecutiveSkippedFrames = 0;
                writeContent(output, samples);
                return;
            }
            if (plan.silence != 0 || plan.skip != 0) scheduled.errorFilter.reset();
            scheduled.reportTiming(plan.skip, 0);
            if (plan.skip == frames) {
                scheduled.consecutiveSkippedFrames += frames;
                if (scheduled.consecutiveSkippedFrames >= rate * 2) {
                    Log.w("BiRDAudio", "Audio playout trimmed " + scheduled.consecutiveSkippedFrames + " consecutive frames; restarting audio");
                    throw new IOException("Audio playout stalled");
                }
                return;
            }
            scheduled.consecutiveSkippedFrames = 0;
            if (plan.silence != 0) write(output, scheduled.silence(plan.silence));
            samples.position(samples.position() + plan.skip * BYTES_PER_FRAME);
            writeContent(output, samples);
            return;
        }
    }

    static boolean usableTail(long now, long anchorNs, long queuedNs, long candidateTail) {
        return ScheduledOutput.usableTail(now, anchorNs, queuedNs, candidateTail);
    }

    private static final class ScheduledOutput {
        private static final class DecodedPacket {
            final byte[] raw;
            final ByteBuffer samples;
            final long hostTicks;
            DecodedPacket(byte[] raw, int length, long hostTicks) {
                this.raw = raw;
                this.samples = ByteBuffer.wrap(raw, 0, length);
                this.hostTicks = hostTicks;
            }
        }

        final AudioPlayout.Clock clock;
        final int rate;
        final LinkedBlockingDeque<DecodedPacket> decoded;
        private final ArrayDeque<byte[]> pcmPool = new ArrayDeque<>();
        final AtomicInteger droppedPackets = new AtomicInteger();
        final AudioTimestamp stamp = new AudioTimestamp();
        final AudioCorrection.Filter errorFilter = new AudioCorrection.Filter();
        private static final long INITIAL_HAL_ESTIMATE_NS = 35_000_000L;
        private static final long MAX_DOWNSTREAM_HAL_NS = 380_000_000L;
        private static final long MAX_ANCHOR_AGE_NS = 1_500_000_000L;
        private static final long STALLED_STAMP_NS = 500_000_000L;
        long nextProbe = Long.MIN_VALUE, anchorFrame, anchorNs;
        long steadyHalNs = -1, lastUnderrunNs;
        long lastReportNs, lastSyncLogNs, trimmedFrames, correctedFrames;
        long lastHead = -1, lastHeadChangeNs, lastTimestampFrame = -1, primingHead = 0;
        long lastStampFrame = -1, lastStampAgeMs = -1;
        boolean lastStampOk;
        int underruns, reportedUnderruns, consecutiveSkippedFrames;
        ByteBuffer silent = ByteBuffer.allocate(0);
        ByteBuffer corrected = ByteBuffer.allocate(0);

        ScheduledOutput(AudioPlayout.Clock clock, AudioTrack output, Codec codec, int sampleRate) {
            this.clock = clock;
            rate = sampleRate;
            decoded = new LinkedBlockingDeque<>(rate * DECODED_QUEUE_MS / 1000 / codec.frameSamples);
            int capacity = output.getBufferSizeInFrames();
            if (Build.VERSION.SDK_INT >= 31) output.setStartThresholdInFrames(Math.min(capacity, codec.frameSamples));
            // On Android 10/11 (API 29-30), setBufferSizeInFrames also sets the start threshold;
            // 180 ms stays well under the 400 ms playout delay while absorbing ~280 ms TV HAL latency spikes.
            else output.setBufferSizeInFrames(Math.min(capacity, rate * 180 / 1000));
        }

        void enqueue(ByteBuffer samples, long hostTicks) {
            // Release the codec buffer promptly, even if playback is waiting for its deadline.
            int len = samples.remaining();
            byte[] pcm = rentPcm(len);
            samples.get(pcm, 0, len);
            DecodedPacket packet = new DecodedPacket(pcm, len, hostTicks);
            if (!decoded.offerLast(packet)) {
                DecodedPacket dropped = decoded.pollFirst();
                if (dropped != null) {
                    recycle(dropped);
                    droppedPackets.incrementAndGet();
                }
                decoded.offerLast(packet);
            }
        }

        private byte[] rentPcm(int length) {
            synchronized (pcmPool) {
                for (java.util.Iterator<byte[]> it = pcmPool.iterator(); it.hasNext();) {
                    byte[] buf = it.next();
                    if (buf.length >= length) { it.remove(); return buf; }
                }
            }
            return new byte[Math.max(4096, length)];
        }

        void recycle(DecodedPacket packet) {
            if (packet == null || packet.raw == null || packet.raw.length > 32768) return;
            synchronized (pcmPool) {
                if (pcmPool.size() < 32) pcmPool.addLast(packet.raw);
            }
        }

        void recordTelemetry(long target, long tail, long queued, long head, long written) {
            long now = System.nanoTime();
            if (lastSyncLogNs != 0 && now - lastSyncLogNs < 10_000_000_000L) return;
            lastSyncLogNs = now;
            long queuedMs = queued * 1000L / rate;
            long tailLeadMs = (tail - now) / 1_000_000L;
            long targetLeadMs = (target - now) / 1_000_000L;
            long deltaMs = (target - tail) / 1_000_000L;
            Log.i("BiRDAudio", "sync delayMs=" + clock.delayMs + " anchor=" + (anchorNs != 0)
                + " stampOk=" + lastStampOk + " stampFrame=" + lastStampFrame + " stampAgeMs=" + lastStampAgeMs
                + " written=" + written + " head=" + head + " queuedMs=" + queuedMs
                + " halMs=" + (tailLeadMs - queuedMs) + " tailLeadMs=" + tailLeadMs
                + " targetLeadMs=" + targetLeadMs + " deltaMs=" + deltaMs + " decodedQ=" + decoded.size());
        }

        void reportTiming(int skippedFrames, int correction) {
            trimmedFrames += skippedFrames;
            correctedFrames += Math.abs(correction);
            long now = System.nanoTime();
            if (lastReportNs != 0 && now - lastReportNs < 5_000_000_000L) return;
            int dropped = droppedPackets.getAndSet(0);
            if (trimmedFrames == 0 && correctedFrames == 0 && dropped == 0 && underruns == reportedUnderruns) return;
            Log.i("BiRDAudio", "underruns=" + (underruns - reportedUnderruns)
                + " trimmedFrames=" + trimmedFrames + " correctedFrames=" + correctedFrames + " decodedPacketsDropped=" + dropped);
            lastReportNs = now;
            trimmedFrames = 0;
            correctedFrames = 0;
            reportedUnderruns = underruns;
        }

        int startThreshold(AudioTrack output, int capacity) {
            return Build.VERSION.SDK_INT >= 31 ? Math.min(capacity, output.getStartThresholdInFrames()) : capacity;
        }

        ByteBuffer silence(int frames) {
            int bytes = frames * BYTES_PER_FRAME;
            if (silent.capacity() < bytes) silent = ByteBuffer.allocate(bytes);
            silent.clear();
            silent.limit(bytes);
            return silent;
        }

        void invalidate() { anchorNs = 0; nextProbe = Long.MIN_VALUE; lastTimestampFrame = -1; }

        static boolean usableTail(long now, long anchorNs, long queuedNs, long candidateTail) {
            if (anchorNs == 0 || now - anchorNs > MAX_ANCHOR_AGE_NS || Math.abs(now - anchorNs) > 1_000_000_000L) return false;
            long upper = Math.max(now + 500_000_000L, now + queuedNs + MAX_DOWNSTREAM_HAL_NS);
            return candidateTail >= now - 20_000_000L && candidateTail <= upper;
        }

        long tail(AudioTrack output, long written, long queued, int capacity, long head) {
            long now = System.nanoTime();
            int count = output.getUnderrunCount();
            if (count != underruns) {
                underruns = count;
                lastUnderrunNs = now;
                if (head >= 0) primingHead = head;
                invalidate();
            }
            long queuedNs = AudioPlayout.frameNanos(queued, rate);
            boolean settlingAfterUnderrun = lastUnderrunNs != 0 && now - lastUnderrunNs < 3_000_000_000L;
            if (now >= nextProbe) {
                boolean ok = output.getTimestamp(stamp);
                long frame = ok ? AudioPlayout.framePosition(stamp.framePosition, written) : -1;
                lastStampOk = ok;
                lastStampFrame = frame;
                lastStampAgeMs = ok ? (now - stamp.nanoTime) / 1_000_000L : -1;
                long backlog = written - frame;
                long maxBacklog = capacity + rate / 2;
                // AudioFlinger publishes AudioTimestamp snapshots periodically (~50-250 ms). An unchanged
                // (frame, nanoTime) pair within 500 ms is a valid cached snapshot, not a stalled HAL.
                boolean unchangedSnapshot = anchorNs != 0 && frame == anchorFrame && stamp.nanoTime == anchorNs
                    && now - anchorNs < STALLED_STAMP_NS;
                boolean stalledStamp = !unchangedSnapshot && lastTimestampFrame >= 0 && frame == lastTimestampFrame && backlog > 0;
                if (unchangedSnapshot) {
                    // Retain current valid anchor until AudioFlinger publishes the next snapshot.
                } else if (frame > 0 && !stalledStamp && backlog >= 0 && backlog <= maxBacklog
                    && Math.abs(now - stamp.nanoTime) <= 1_000_000_000L) {
                    long candidateTail = stamp.nanoTime + AudioPlayout.frameNanos(backlog, rate);
                    long measuredHalNs = candidateTail - (now + queuedNs);
                    // On Android TV / Hisense AudioFlinger, getTimestamp() transiently reports collapsed
                    // halMs (~0-27 ms instead of ~150 ms) right after an underrun. Reject that transient
                    // plunge during the 3 s settling window instead of locking onto a false ~125 ms shift.
                    boolean collapsedAfterUnderrun = settlingAfterUnderrun && steadyHalNs > 50_000_000L
                        && measuredHalNs < steadyHalNs - 45_000_000L;
                    if (!collapsedAfterUnderrun) {
                        anchorFrame = frame;
                        anchorNs = stamp.nanoTime;
                        lastTimestampFrame = frame;
                        if (!settlingAfterUnderrun && measuredHalNs >= 0 && measuredHalNs <= MAX_DOWNSTREAM_HAL_NS) {
                            steadyHalNs = steadyHalNs < 0 ? measuredHalNs : (steadyHalNs * 7 + measuredHalNs) / 8;
                        }
                    } else {
                        anchorNs = 0;
                        lastTimestampFrame = frame;
                    }
                } else if (stalledStamp || backlog > maxBacklog) {
                    anchorNs = 0;
                    lastTimestampFrame = frame;
                }
                nextProbe = now + (anchorNs == 0 ? 40_000_000L : 100_000_000L);
            }
            if (anchorNs != 0) {
                long time = anchorNs + AudioPlayout.frameNanos(written - anchorFrame, rate);
                if (usableTail(now, anchorNs, queuedNs, time)) return time;
                invalidate();
            }
            long fallbackHal = steadyHalNs >= 0 ? steadyHalNs : INITIAL_HAL_ESTIMATE_NS;
            return now + queuedNs + fallbackHal;
        }
    }
}
