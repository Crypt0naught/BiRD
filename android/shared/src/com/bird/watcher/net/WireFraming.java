package com.bird.watcher.net;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.util.Locale;
import javax.net.ssl.SSLContext;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;
import org.json.JSONException;
import org.json.JSONObject;

/** Shared BiRD length-prefixed JSON wire framing and SHA-256 certificate pinning. */
public final class WireFraming {
    public static final int MAX = 24 * 1024 * 1024;
    private static final char[] HEX = "0123456789ABCDEF".toCharArray();

    private WireFraming() {}

    public static JSONObject json(Object... pairs) {
        JSONObject o = new JSONObject();
        try {
            for (int n = 0; n < pairs.length; n += 2) {
                o.put((String) pairs[n], pairs[n + 1]);
            }
        } catch (JSONException e) {
            throw new IllegalArgumentException(e);
        }
        return o;
    }

    public static String hex(byte[] bytes) {
        char[] out = new char[bytes.length * 2];
        for (int i = 0; i < bytes.length; i++) {
            int v = bytes[i] & 0xFF;
            out[i * 2] = HEX[v >>> 4];
            out[i * 2 + 1] = HEX[v & 0x0F];
        }
        return new String(out);
    }

    public static SSLContext pinned(String expected) throws Exception {
        if (expected == null || !expected.matches("(?i)[0-9a-f]{64}")) {
            throw new IOException("Invalid host identity pin");
        }
        final byte[] expectedBytes = expected.toUpperCase(Locale.ROOT).getBytes(StandardCharsets.US_ASCII);
        SSLContext context = SSLContext.getInstance("TLS");
        context.init(null, new TrustManager[] {
            new X509TrustManager() {
                @Override
                public X509Certificate[] getAcceptedIssuers() {
                    return new X509Certificate[0];
                }

                @Override
                public void checkClientTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                    throw new CertificateException("Client certificate not supported");
                }

                @Override
                public void checkServerTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                    try {
                        if (chain.length == 0) {
                            throw new CertificateException("The host identity changed. Reapprove it in Nest.");
                        }
                        byte[] actual = hex(MessageDigest.getInstance("SHA-256").digest(chain[0].getEncoded()))
                            .getBytes(StandardCharsets.US_ASCII);
                        if (!MessageDigest.isEqual(expectedBytes, actual)) {
                            throw new CertificateException("The host identity changed. Reapprove it in Nest.");
                        }
                    } catch (GeneralSecurityException e) {
                        throw new CertificateException(e);
                    }
                }
            }
        }, new SecureRandom());
        return context;
    }

    public static void writeJson(DataOutputStream o, JSONObject data) throws Exception {
        byte[] b = data.toString().getBytes(StandardCharsets.UTF_8);
        if (b.length > MAX) {
            throw new IOException("Message too large");
        }
        byte[] frame = new byte[4 + b.length];
        frame[0] = (byte) (b.length >>> 24);
        frame[1] = (byte) (b.length >>> 16);
        frame[2] = (byte) (b.length >>> 8);
        frame[3] = (byte) b.length;
        System.arraycopy(b, 0, frame, 4, b.length);
        o.write(frame);
        o.flush();
    }

    public static JSONObject readJson(DataInputStream i) throws Exception {
        return readJson(i, null);
    }

    public static JSONObject readJson(DataInputStream i, byte[][] scratch) throws Exception {
        int n = i.readInt();
        if (n <= 0 || n > MAX) {
            throw new IOException("Invalid protocol message length");
        }
        byte[] b;
        if (scratch != null && n <= 65536) {
            b = scratch[0];
            if (b == null || b.length < n) {
                b = new byte[Math.max(4096, n)];
                scratch[0] = b;
            }
        } else {
            b = new byte[n];
        }
        i.readFully(b, 0, n);
        return new JSONObject(new String(b, 0, n, StandardCharsets.UTF_8));
    }
}
