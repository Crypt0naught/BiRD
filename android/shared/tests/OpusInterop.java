package com.bird.watcher.media;

import android.media.AudioFormat;
import android.media.MediaCodec;
import android.media.MediaFormat;
import java.io.DataInputStream;
import java.io.EOFException;
import java.io.FileInputStream;
import java.lang.reflect.Method;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;

/** Bounded .NET encoder/platform decoder check. No audio is played and no input lease is used. */
public final class OpusInterop {
    private static int frames;
    private static long energy;

    public static void main(String[] args) throws Exception {
        Method formatMethod = AudioPlayback.class.getDeclaredMethod("opusFormat");
        formatMethod.setAccessible(true);
        MediaFormat format = (MediaFormat)formatMethod.invoke(null);
        MediaCodec decoder = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_AUDIO_OPUS);
        int packets = 0;
        try (DataInputStream input = new DataInputStream(new FileInputStream(args[0]))) {
            decoder.configure(format, null, null, 0);
            decoder.start();
            MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
            long time = 0;
            while (true) {
                long stamp;
                try { stamp = input.readLong(); } catch (EOFException end) { break; }
                int length = input.readInt();
                if (length < 1 || length > 1275) throw new Exception("Invalid fixture packet");
                byte[] packet = new byte[length];
                input.readFully(packet);
                int index = -1;
                for (int attempt = 0; attempt < 100 && index < 0; attempt++) {
                    index = decoder.dequeueInputBuffer(10000);
                    drain(decoder, info, false);
                }
                if (index < 0) throw new Exception("Decoder input timed out");
                decoder.getInputBuffer(index).put(packet);
                time = stamp / 10;
                decoder.queueInputBuffer(index, 0, length, time, 0);
                drain(decoder, info, false);
                packets++;
            }
            int index = decoder.dequeueInputBuffer(1_000_000);
            if (index < 0) throw new Exception("Decoder end-of-stream timed out");
            decoder.queueInputBuffer(index, 0, 0, time + 20000, MediaCodec.BUFFER_FLAG_END_OF_STREAM);
            boolean finished = false;
            for (int attempt = 0; attempt < 100 && !finished; attempt++) finished = drain(decoder, info, true);
            if (!finished || packets != 100 || frames != 96000 || energy < 1_000_000)
                throw new Exception("Unexpected decode totals: packets=" + packets + ", frames=" + frames + ", energy=" + energy);
            System.out.println("PASS .NET Opus to Android platform decoder: " + packets + " packets, " + frames + " stereo frames, no playback");
        } finally { decoder.release(); }
    }

    private static boolean drain(MediaCodec decoder, MediaCodec.BufferInfo info, boolean wait) throws Exception {
        while (true) {
            int index = decoder.dequeueOutputBuffer(info, wait ? 10000 : 0);
            if (index == MediaCodec.INFO_TRY_AGAIN_LATER) return false;
            if (index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                MediaFormat format = decoder.getOutputFormat();
                if (format.getInteger(MediaFormat.KEY_SAMPLE_RATE) != 48000 || format.getInteger(MediaFormat.KEY_CHANNEL_COUNT) != 2
                    || format.getInteger(MediaFormat.KEY_PCM_ENCODING, AudioFormat.ENCODING_PCM_16BIT) != AudioFormat.ENCODING_PCM_16BIT)
                    throw new Exception("Unexpected output format");
            }
            if (index < 0) continue;
            try {
                ByteBuffer pcm = decoder.getOutputBuffer(index).order(ByteOrder.LITTLE_ENDIAN);
                pcm.position(info.offset).limit(info.offset + info.size);
                frames += info.size / 4;
                while (pcm.remaining() >= 2) { short sample = pcm.getShort(); energy += (long)sample * sample; }
                if ((info.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) return true;
            } finally { decoder.releaseOutputBuffer(index, false); }
        }
    }
}
