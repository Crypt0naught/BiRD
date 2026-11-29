package com.bird.watcher.media;

import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.nio.ByteBuffer;
import java.security.SecureRandom;
import java.util.Locale;
import org.json.JSONObject;

/** Read-only NTP diagnostic, independent of the device clock and playback settings. */
public final class PublicTimeCheck {
    public static final String OPERATION = "time-check-v1";
    public static final String MEDIA_OPERATION = "media-clock-v1";
    private static final String PRIMARY = "time1.google.com", FALLBACK = "time2.google.com";
    private static final String UNAVAILABLE = "Public time unavailable";
    private static final double UNITS_PER_MS = 4294967.296;
    private static final SecureRandom random = new SecureRandom();
    private static long checkedAt;
    private static String lastResult;

    private PublicTimeCheck() {}

    public interface HostQuery {
        JSONObject call(String operation) throws Exception;
    }

    public static synchronized String local() {
        if (lastResult != null && System.nanoTime() - checkedAt < 300_000_000_000L) return lastResult;
        lastResult = probe(PRIMARY);
        if (lastResult == null) lastResult = probe(FALLBACK);
        if (lastResult == null) lastResult = UNAVAILABLE;
        checkedAt = System.nanoTime();
        return lastResult;
    }

    public static String host(JSONObject capabilities, HostQuery query) throws Exception {
        if (!capabilities.optBoolean("publicTimeCheck")) return "Host update required";
        JSONObject result = query.call(OPERATION);
        String publicTime = describe(result.optString("server"), result.optDouble("offsetMs"), result.optDouble("roundTripMs"));
        if (!capabilities.optBoolean("mediaClock")) return publicTime;
        long best = Long.MAX_VALUE;
        for (int i = 0; i < 4; i++) {
            long sent = System.nanoTime();
            JSONObject reply = query.call(MEDIA_OPERATION);
            long duration = System.nanoTime() - sent;
            long atHost = reply.optLong("receivedTicks"), fromHost = reply.optLong("sentTicks");
            if (atHost > 0 && fromHost >= atHost && duration <= 2_000_000_000L && fromHost - atHost <= duration / 100)
                best = Math.min(best, duration - (fromHost - atHost) * 100);
        }
        return publicTime + (best == Long.MAX_VALUE ? " · Media clock unavailable"
            : " · Media clock " + Math.round(best / 1_000_000.0) + " ms round trip");
    }

    private static String probe(String server) {
        try (DatagramSocket socket = new DatagramSocket()) {
            InetAddress[] addresses = InetAddress.getAllByName(server);
            if (addresses.length == 0) return null;
            InetAddress address = addresses[0];
            for (InetAddress candidate : addresses) if (candidate instanceof Inet4Address) { address = candidate; break; }
            socket.connect(address, 123);
            socket.setSoTimeout(1200);
            ByteBuffer request = ByteBuffer.allocate(48);
            request.put(0, (byte)0x23);
            long started = System.nanoTime(), now = System.currentTimeMillis();
            long seconds = Math.floorDiv(now, 1000) + 2208988800L;
            long fraction = (Math.floorMod(now, 1000) << 32) / 1000;
            long sent = (seconds << 32) | (fraction & ~0xffffL) | random.nextInt(0x10000);
            request.putLong(40, sent);
            socket.send(new DatagramPacket(request.array(), request.capacity()));
            byte[] bytes = new byte[512];
            DatagramPacket response = new DatagramPacket(bytes, bytes.length);
            socket.receive(response);
            long received = sent + (long)((System.nanoTime() - started) / 1_000_000.0 * UNITS_PER_MS);
            return sample(server, bytes, response.getLength(), sent, received);
        } catch (IOException | SecurityException unavailable) {
            return null;
        }
    }

    static String sample(String server, byte[] bytes, int length, long sent, long received) {
        if (length < 48) return null;
        int header = bytes[0] & 255, version = (header >> 3) & 7, stratum = bytes[1] & 255;
        if ((header >> 6) == 3 || (version != 3 && version != 4) || (header & 7) != 4 || stratum < 1 || stratum > 15)
            return null;
        ByteBuffer response = ByteBuffer.wrap(bytes);
        if (response.getLong(24) != sent) return null;
        long atServer = response.getLong(32), fromServer = response.getLong(40);
        long processing = fromServer - atServer, duration = received - sent;
        if (atServer == 0 || fromServer == 0 || processing < 0 || duration < processing) return null;
        return describe(server, ((atServer - sent) / UNITS_PER_MS + (fromServer - received) / UNITS_PER_MS) / 2,
            (duration - processing) / UNITS_PER_MS);
    }

    private static String describe(String server, double offset, double roundTrip) {
        if ((!PRIMARY.equals(server) && !FALLBACK.equals(server)) || !Double.isFinite(offset) ||
            !Double.isFinite(roundTrip) || roundTrip < 0) return UNAVAILABLE;
        return String.format(Locale.ROOT, "%+.1f ms offset · %.0f ms round trip · %s", offset, roundTrip, server);
    }
}
