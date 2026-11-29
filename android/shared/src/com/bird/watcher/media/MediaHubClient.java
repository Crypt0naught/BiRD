package com.bird.watcher.media;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URI;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.ConcurrentHashMap;
import org.json.JSONObject;

/** Shared client helper for opt-in Nest GPU Media Hub discovery and routing. */
public final class MediaHubClient {
    public static final String INFO_ROUTE = "/relay/media-hub-info";
    public static final String VIEWER_ROUTE = "/media-hub/video";
    public static final String MOSAIC_ROUTE = "/media-hub/mosaic";
    public static final String INGEST_OP = "media-hub-ingest";
    public static final String VIEWER_TRAFFIC = "media-hub";
    public static final String MOSAIC_TRAFFIC = "media-hub-mosaic";

    private static final class CachedInfo {
        final JSONObject info;
        final long fetchedAtMs;
        CachedInfo(JSONObject info, long fetchedAtMs) {
            this.info = info;
            this.fetchedAtMs = fetchedAtMs;
        }
    }

    private static final ConcurrentHashMap<String, CachedInfo> CACHE = new ConcurrentHashMap<>();

    private MediaHubClient() {}

    public static void clearCache() {
        CACHE.clear();
    }

    public static String infoUrl(String wsRelayUrl) {
        return deriveUrl(wsRelayUrl, "https", INFO_ROUTE);
    }

    public static String viewerUrl(String wsRelayUrl) {
        return deriveUrl(wsRelayUrl, "wss", VIEWER_ROUTE);
    }

    public static String mosaicUrl(String wsRelayUrl) {
        return deriveUrl(wsRelayUrl, "wss", MOSAIC_ROUTE);
    }

    private static String deriveUrl(String wsRelayUrl, String scheme, String path) {
        if (wsRelayUrl == null || wsRelayUrl.isEmpty()) return null;
        try {
            URI u = new URI(wsRelayUrl.trim());
            if (!"wss".equalsIgnoreCase(u.getScheme()) && !"https".equalsIgnoreCase(u.getScheme())) return null;
            String host = u.getHost();
            if (host == null || host.isEmpty()) return null;
            int port = u.getPort();
            return new URI(scheme, null, host, port, path, null, null).toString();
        } catch (Exception ignored) {
            return null;
        }
    }

    public static JSONObject fetchInfo(String wsRelayUrl, boolean bypassCache) {
        String url = infoUrl(wsRelayUrl);
        if (url == null) return null;
        long now = System.currentTimeMillis();
        if (!bypassCache) {
            CachedInfo cached = CACHE.get(url);
            if (cached != null && now - cached.fetchedAtMs < 30_000L) {
                return cached.info;
            }
        }
        HttpURLConnection connection = null;
        try {
            connection = (HttpURLConnection) new URL(url).openConnection();
            connection.setRequestMethod("GET");
            connection.setConnectTimeout(2500);
            connection.setReadTimeout(2500);
            connection.setInstanceFollowRedirects(false);
            connection.setUseCaches(false);
            if (connection.getResponseCode() != 200) {
                CACHE.put(url, new CachedInfo(null, now));
                return null;
            }
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buf = new byte[1024];
            try (InputStream in = connection.getInputStream()) {
                int n;
                while ((n = in.read(buf)) > 0) {
                    out.write(buf, 0, n);
                    if (out.size() > 16384) throw new IllegalStateException("Response too large");
                }
            }
            JSONObject info = new JSONObject(new String(out.toByteArray(), StandardCharsets.UTF_8));
            CACHE.put(url, new CachedInfo(info, now));
            return info;
        } catch (Exception ignored) {
            CACHE.put(url, new CachedInfo(null, now));
            return null;
        } finally {
            if (connection != null) connection.disconnect();
        }
    }
}
