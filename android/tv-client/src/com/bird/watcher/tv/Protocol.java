package com.bird.watcher.tv;

import com.bird.watcher.link.LocalHostRoute;
import com.bird.watcher.media.AudioPlayout;
import com.bird.watcher.media.MediaHubClient;
import com.bird.watcher.net.EngineTls;
import com.bird.watcher.net.RelayWebSocket;
import com.bird.watcher.net.WireFraming;
import org.json.*;
import java.io.*;
import java.net.*;
import java.util.*;
import javax.net.ssl.*;

/** BiRD's length-prefixed JSON and certificate-pinned TLS, including TLS within a Nest WebSocket. */
final class Protocol implements com.bird.watcher.media.AudioPlayback.Connection {
    static final int MAX = WireFraming.MAX;
    static final class RemoteFailure extends IOException { RemoteFailure(String message) { super(message); } }

    private static final RelayWebSocket.Policy WS_POLICY = new RelayWebSocket.Policy() {
        @Override
        public IOException onCloseFrame(byte[] payload, int length) {
            int code = VideoDiagnostics.closeCode(length == payload.length ? payload : Arrays.copyOf(payload, length));
            return new VideoDiagnostics.Closed(VideoDiagnostics.Kind.RELAY_CLOSED, code);
        }

        @Override
        public IOException onUnexpectedEof(EOFException failure) {
            if (failure instanceof VideoDiagnostics.Closed) return failure;
            return new VideoDiagnostics.Closed(VideoDiagnostics.Kind.TRANSPORT_EOF, 0);
        }
    };

    private static final EngineTls.CloseFactory TLS_CLOSE = new EngineTls.CloseFactory() {
        @Override
        public IOException onTransportEof() {
            return new VideoDiagnostics.Closed(VideoDiagnostics.Kind.TRANSPORT_EOF, 0);
        }

        @Override
        public IOException onTlsClosed() {
            return new VideoDiagnostics.Closed(VideoDiagnostics.Kind.TLS_CLOSED, 0);
        }
    };

    final DataInputStream in;
    final DataOutputStream out;
    final Closeable transport;
    final JSONObject hello;
    final String route;
    final AudioPlayout.Clock premeasuredClock;
    private final JSONObject endpoint, relay;

    private static int preferredPlayoutDelayMs(boolean relay) {
        // Android 10/11 TVs (API 29-30) use a 180 ms AudioTrack cushion; 280 ms preserves 100 ms of HAL
        // headroom (0 underruns) while cutting 120 ms vs the 400 ms legacy fallback.
        if (android.os.Build.VERSION.SDK_INT < 31) return 280;
        return relay ? AudioPlayout.TARGET_DELAY_MS : 180;
    }

    private Protocol(InputStream i, OutputStream o, Closeable c, String route, JSONObject auth, JSONObject endpoint, JSONObject relay) throws Exception {
        in = new DataInputStream(new BufferedInputStream(i, 65536));
        out = new DataOutputStream(new BufferedOutputStream(o, 4096));
        transport = c;
        this.route = route;
        this.endpoint = endpoint;
        this.relay = relay;
        this.premeasuredClock = null;
        write(auth);
        hello = result();
    }

    private Protocol(InputStream i, OutputStream o, Closeable c, String route, JSONObject hello, JSONObject endpoint, JSONObject relay, AudioPlayout.Clock premeasuredClock) {
        in = new DataInputStream(new BufferedInputStream(i, 65536));
        out = new DataOutputStream(new BufferedOutputStream(o, 4096));
        transport = c;
        this.route = route;
        this.hello = hello;
        this.endpoint = endpoint;
        this.relay = relay;
        this.premeasuredClock = premeasuredClock;
    }

    boolean usesMediaHub() { return route.equals("media-hub") || route.equals("media-hub-mosaic"); }

    static Protocol openMediaHubMosaic(String cloudUrl, JSONArray slots, int layout, int fps, int bitrate, int baseAudioDelayMs) throws Exception {
        if (cloudUrl == null || cloudUrl.isEmpty() || slots == null || slots.length() < 2) throw new IOException("Invalid mosaic configuration");
        String url = MediaHubClient.mosaicUrl(cloudUrl);
        if (url == null) throw new IOException("Invalid Media Hub mosaic URL");
        JSONObject first = slots.getJSONObject(0);
        JSONObject auth = json("role", "viewer", "hostId", first.getString("hostId"), "key", first.getString("key"), "traffic", MediaHubClient.MOSAIC_TRAFFIC);
        RelayWebSocket ws = new RelayWebSocket(url, auth, WS_POLICY);
        try {
            DataOutputStream wo = new DataOutputStream(ws.output);
            JSONObject req = json("layout", layout, "width", 1920, "height", 1080, "fps", fps, "bitrate", bitrate, "slots", slots);
            long sentNs = System.nanoTime();
            writeJson(wo, req);
            JSONObject reply = readJson(new DataInputStream(ws.input));
            long receivedNs = System.nanoTime();
            if (!reply.optBoolean("ok")) throw new IOException(reply.optString("error", "Nest refused the mosaic stream"));
            int pipelineMs = Math.max(0, Math.min(80, reply.optInt("pipelineLatencyMs", 20)));
            int targetAudioDelay = baseAudioDelayMs >= 120 && baseAudioDelayMs <= 400 ? baseAudioDelayMs : 400;
            int mosaicDelayMs = Math.max(120, targetAudioDelay - pipelineMs);
            AudioPlayout.Clock clock = AudioPlayout.fromSample(sentNs, reply.optLong("receivedTicks"), reply.optLong("sentTicks"), receivedNs, mosaicDelayMs);
            JSONObject initialFormat = reply.optJSONObject("format");
            JSONObject syntheticHello = json("focusVideo", true, "sharedVideo", true, "audioPlayout", clock != null, "mediaClock", clock != null,
                "videoPlayoutMs", mosaicDelayMs, "audioPlayoutDelayMs", mosaicDelayMs, "mosaic", true,
                "format", initialFormat != null ? initialFormat : new JSONObject());
            return new Protocol(ws.input, ws.output, ws, "media-hub-mosaic", syntheticHello, null, null, clock);
        } catch (Exception failed) {
            try { ws.close(); } catch (Exception ignored) {}
            throw failed;
        }
    }

    static Protocol tryOpenMediaHubVideo(JSONObject endpoint, Protocol inputSession) {
        if (endpoint == null || inputSession == null || !inputSession.usesRelay()) return null;
        JSONArray clouds = endpoint.optJSONArray("cloud");
        if (clouds == null || clouds.length() == 0) return null;
        for (int n = 0; n < clouds.length(); n++) {
            RelayWebSocket ws = null;
            try {
                JSONObject cloud = clouds.getJSONObject(n);
                String cloudUrl = cloud.getString("url");
                JSONObject info = MediaHubClient.fetchInfo(cloudUrl, false);
                if (info == null || !info.optBoolean("enabled")) continue;
                inputSession.call(json("op", MediaHubClient.INGEST_OP, "text", cloudUrl));
                AudioPlayout.Clock clock = null;
                try { clock = inputSession.mediaClock(); } catch (Exception ignored) {}
                String viewerUrl = MediaHubClient.viewerUrl(cloudUrl);
                if (viewerUrl == null) continue;
                JSONObject auth = json("role", "viewer", "hostId", cloud.getString("hostId"), "key", cloud.getString("key"), "traffic", MediaHubClient.VIEWER_TRAFFIC);
                ws = new RelayWebSocket(viewerUrl, auth, WS_POLICY);
                DataOutputStream wo = new DataOutputStream(ws.output);
                writeJson(wo, auth);
                JSONObject ready = readJson(new DataInputStream(ws.input));
                if (!ready.optBoolean("ok")) { try { ws.close(); } catch (Exception ignored) {} continue; }
                int playoutDelay = inputSession.hello.optInt("videoPlayoutMs", inputSession.hello.optInt("audioPlayoutDelayMs", preferredPlayoutDelayMs(true)));
                JSONObject syntheticHello = json("focusVideo", true, "sharedVideo", true, "audioPlayout", clock != null, "mediaClock", clock != null,
                    "videoPlayoutMs", playoutDelay, "audioPlayoutDelayMs", playoutDelay);
                return new Protocol(ws.input, ws.output, ws, "media-hub", syntheticHello, endpoint, cloud, clock);
            } catch (Exception failed) {
                android.util.Log.w("BiRDVideo", "Media Hub connect skipped: " + failed.getMessage());
                if (ws != null) try { ws.close(); } catch (Exception ignored2) {}
            }
        }
        return null;
    }

    static JSONObject json(Object... pairs) { return WireFraming.json(pairs); }
    static String hex(byte[] bytes) { return WireFraming.hex(bytes); }
    static SSLContext pinned(String expected) throws Exception { return WireFraming.pinned(expected); }

    static Protocol open(JSONObject endpoint) throws Exception {
        return open(endpoint, false);
    }

    static Protocol open(JSONObject endpoint, boolean audio) throws Exception {
        String route = endpoint.optString("route", "local-first");
        Exception directError = null;
        JSONArray clouds = endpoint.optJSONArray("cloud");
        if (!route.equals("cloud")) {
            JSONArray hints = endpoint.optJSONArray("localNetworks");
            int port = endpoint.getInt("port");
            if (route.equals("local-first") && hints != null && hints.length() > 0 && clouds != null && clouds.length() > 0) {
                for (InetAddress address : LocalHostRoute.candidates(hints)) {
                    try { return openDirect(endpoint, new InetSocketAddress(address, port), 1500); }
                    catch (IOException unavailable) { directError = unavailable; }
                }
            } else {
                try { return openDirect(endpoint, new InetSocketAddress(endpoint.getString("host"), port), 3000); }
                catch (IOException unavailable) { directError = unavailable; if (route.equals("direct")) throw unavailable; }
            }
        }
        if (clouds == null || clouds.length() == 0) throw new IOException(directError == null ? "No route is configured" : directError.getMessage());
        Exception failure = directError;
        for (int n = 0; n < clouds.length(); n++) {
            RelayWebSocket ws = null;
            try {
                JSONObject cloud = clouds.getJSONObject(n);
                JSONObject auth = json("role", "viewer", "hostId", cloud.getString("hostId"), "key", cloud.getString("key"));
                if (audio) auth.put("traffic", "audio");
                ws = new RelayWebSocket(cloud.getString("url"), auth, WS_POLICY);
                DataOutputStream wo = new DataOutputStream(ws.output);
                writeJson(wo, auth);
                JSONObject ready = readJson(new DataInputStream(ws.input));
                if (!ready.optBoolean("ok")) throw new IOException("Nest refused the host channel");
                EngineTls tls = new EngineTls(ws.input, ws.output, pinned(endpoint.getString("fingerprint")), TLS_CLOSE);
                tls.handshake();
                return new Protocol(tls.input, tls.output, ws, "cloud",
                    json("op", "auth", "token", endpoint.getString("token"), "minPlayoutDelayMs", preferredPlayoutDelayMs(true)), endpoint, cloud);
            } catch (Exception e) {
                failure = e;
                if (ws != null) try { ws.close(); } catch (Exception ignored) {}
            }
        }
        throw new IOException("Unable to connect through Nest: " + (failure == null ? "no route" : failure.getMessage()), failure);
    }

    static Protocol openDirectOnly(JSONObject endpoint, int timeoutMs) throws Exception {
        int port = endpoint.getInt("port");
        JSONArray hints = endpoint.optJSONArray("localNetworks");
        Exception directError = null;
        if (hints != null && hints.length() > 0) {
            List<InetAddress> targets = LocalHostRoute.candidates(hints);
            for (InetAddress address : targets) {
                try { return openDirect(endpoint, new InetSocketAddress(address, port), timeoutMs); }
                catch (Exception unavailable) { directError = unavailable; }
            }
            if (!targets.isEmpty()) throw directError != null ? directError : new IOException("Direct LAN probe failed");
        }
        return openDirect(endpoint, new InetSocketAddress(endpoint.getString("host"), port), timeoutMs);
    }

    JSONObject directMediaEndpoint() throws JSONException {
        return new JSONObject(endpoint.toString()).put("route", "direct");
    }

    String directHost() {
        return endpoint == null ? "" : endpoint.optString("host", "");
    }

    private static Protocol openDirect(JSONObject endpoint, InetSocketAddress address, int timeout) throws Exception {
        Socket tcp = new Socket();
        SSLSocket ssl = null;
        boolean opened = false;
        try {
            tcp.connect(address, timeout);
            // Keep TCP connect fast on unreachable LAN IPs, but allow enough read time for
            // TLS + host StartSeedWatch validation against Nest once TCP connects.
            tcp.setSoTimeout(Math.max(timeout, 5000));
            tcp.setTcpNoDelay(true);
            ssl = (SSLSocket) pinned(endpoint.getString("fingerprint")).getSocketFactory()
                .createSocket(tcp, "BetterRemoteDesktop", address.getPort(), true);
            ssl.setEnabledProtocols(new String[] { "TLSv1.2" });
            ssl.startHandshake();
            JSONObject pinnedEndpoint = new JSONObject(endpoint.toString()).put("host", tcp.getInetAddress().getHostAddress());
            Protocol protocol = new Protocol(ssl.getInputStream(), ssl.getOutputStream(), ssl, "direct",
                json("op", "auth", "token", endpoint.getString("token"), "minPlayoutDelayMs", preferredPlayoutDelayMs(false)), pinnedEndpoint, null);
            ssl.setSoTimeout(10000);
            opened = true;
            return protocol;
        } finally {
            if (!opened) try { (ssl != null ? ssl : tcp).close(); } catch (IOException ignored) {}
        }
    }

    private byte[] jsonScratch;
    static void writeJson(DataOutputStream o, JSONObject data) throws Exception { WireFraming.writeJson(o, data); }
    static JSONObject readJson(DataInputStream i) throws Exception { return WireFraming.readJson(i); }
    static JSONObject readJson(DataInputStream i, byte[][] scratch) throws Exception { return WireFraming.readJson(i, scratch); }
    synchronized void write(JSONObject o) throws Exception { writeJson(out, o); }
    synchronized JSONObject result() throws Exception {
        byte[][] holder = { jsonScratch };
        JSONObject r = readJson(in, holder);
        jsonScratch = holder[0];
        if (!r.optBoolean("ok")) throw new RemoteFailure(r.optString("error", "Request failed"));
        Object data = r.opt("data");
        return data instanceof JSONObject ? (JSONObject) data : json("value", data);
    }
    synchronized JSONObject call(JSONObject o) throws Exception { ViewPolicy.requireHostRead(o.optString("op")); write(o); return result(); }
    public boolean supportsAacLc() { return hello.optBoolean("aacLcAudio"); }
    public JSONObject startAudio(String codec) throws Exception { return call(codec == null ? json("op", "audio-v1") : json("op", "audio-v1", "audioCodec", codec)); }
    public AudioPlayout.Clock mediaClock() throws Exception {
        if (!hello.optBoolean("audioPlayout") || !hello.optBoolean("mediaClock")) return null;
        try { return AudioPlayout.measure(operation -> call(json("op", operation))); }
        catch (RemoteFailure | JSONException invalidClock) { return null; }
    }
    public Protocol openMediaClockProbe() throws Exception {
        return openMediaClockProbe(true);
    }
    Protocol openMediaClockProbe(boolean audio) throws Exception {
        String probeRoute = "media-hub".equals(route) ? "cloud" : route;
        JSONObject pinned = new JSONObject(endpoint.toString()).put("route", probeRoute);
        if (relay != null) pinned.put("cloud", new JSONArray().put(relay));
        return open(pinned, audio);
    }
    public DataInputStream audioInput() { return in; }
    public boolean usesRelay() { return route.equals("cloud"); }
    public void close() throws IOException { transport.close(); }
}
