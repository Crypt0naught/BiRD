package com.bird.watcher.net;

import android.util.Base64;
import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.Closeable;
import java.io.DataInputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.Locale;
import javax.net.ssl.SSLParameters;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.SSLSocketFactory;
import org.json.JSONObject;

/** RFC 6455 binary WebSocket over HTTPS (WebPKI) used to tunnel Nest relay and Media Hub traffic. */
public final class RelayWebSocket implements Closeable {
    public interface Policy {
        Policy DEFAULT = new Policy() {};

        default void onUpgradeStatus(String statusLine) throws IOException {}

        default IOException onCloseFrame(byte[] payload, int length) {
            return new EOFException("Relay disconnected");
        }

        default IOException onUnexpectedEof(EOFException error) {
            return error;
        }
    }

    private final Socket socket;
    private final DataInputStream raw;
    private final OutputStream wire;
    private final SecureRandom random = new SecureRandom();
    private final Policy policy;
    private byte[] current = new byte[65536];
    private int currentLen, offset;
    private final byte[] writeScratch = new byte[4096];
    private final byte[] maskScratch = new byte[4];

    public final InputStream input = new InputStream() {
        @Override
        public int read() throws IOException {
            byte[] b = new byte[1];
            return read(b, 0, 1) < 0 ? -1 : b[0] & 255;
        }

        @Override
        public int read(byte[] b, int o, int n) throws IOException {
            if (n == 0) {
                return 0;
            }
            while (offset == currentLen) {
                readFrame();
                offset = 0;
            }
            int count = Math.min(n, currentLen - offset);
            System.arraycopy(current, offset, b, o, count);
            offset += count;
            return count;
        }
    };

    public final OutputStream output = new OutputStream() {
        @Override
        public void write(int b) throws IOException {
            write(new byte[] { (byte) b });
        }

        @Override
        public void write(byte[] b, int o, int n) throws IOException {
            frame(2, b, o, n);
        }
    };

    public RelayWebSocket(String address, JSONObject hello) throws Exception {
        this(address, hello, Policy.DEFAULT);
    }

    public RelayWebSocket(String address, JSONObject hello, Policy policy) throws Exception {
        this.policy = policy != null ? policy : Policy.DEFAULT;
        URI u = new URI(address);
        if (!"wss".equals(u.getScheme())) {
            throw new IOException("Nest relay requires wss://");
        }
        int port = u.getPort() > 0 ? u.getPort() : 443;
        Socket tcp = new Socket();
        SSLSocket ssl = null;
        try {
            tcp.connect(new InetSocketAddress(u.getHost(), port), 8000);
            tcp.setSoTimeout(12000);
            tcp.setTcpNoDelay(true);
            ssl = (SSLSocket) ((SSLSocketFactory) SSLSocketFactory.getDefault()).createSocket(tcp, u.getHost(), port, true);
            SSLParameters params = ssl.getSSLParameters();
            params.setEndpointIdentificationAlgorithm("HTTPS");
            ssl.setSSLParameters(params);
            ssl.startHandshake();
            socket = ssl;
            raw = new DataInputStream(new BufferedInputStream(ssl.getInputStream(), 65536));
            wire = ssl.getOutputStream();

            byte[] nonce = new byte[16];
            random.nextBytes(nonce);
            String key = Base64.encodeToString(nonce, Base64.NO_WRAP);
            String path = u.getRawPath();
            if (path == null || path.isEmpty()) {
                path = "/relay";
            }
            String request = "GET " + path + " HTTP/1.1\r\n"
                + "Host: " + u.getHost() + (port == 443 ? "" : ":" + port) + "\r\n"
                + "Upgrade: websocket\r\n"
                + "Connection: Upgrade\r\n"
                + "Sec-WebSocket-Version: 13\r\n"
                + "Sec-WebSocket-Key: " + key + "\r\n"
                + "Authorization: BRD " + Base64.encodeToString(hello.toString().getBytes(StandardCharsets.UTF_8), Base64.NO_WRAP) + "\r\n\r\n";
            wire.write(request.getBytes(StandardCharsets.US_ASCII));
            wire.flush();

            ByteArrayOutputStream h = new ByteArrayOutputStream();
            int end = 0;
            while (end != 0x0d0a0d0a) {
                int b = raw.read();
                if (b < 0 || h.size() > 16384) {
                    throw new IOException("Invalid relay upgrade");
                }
                h.write(b);
                end = (end << 8) | b;
            }
            String headers = h.toString("US-ASCII");
            String accept = Base64.encodeToString(
                MessageDigest.getInstance("SHA-1").digest((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").getBytes(StandardCharsets.US_ASCII)),
                Base64.NO_WRAP);
            int cr = headers.indexOf('\r');
            String statusLine = cr >= 0 ? headers.substring(0, cr) : headers;
            this.policy.onUpgradeStatus(statusLine);
            if (!headers.startsWith("HTTP/1.1 101")
                || !headers.toLowerCase(Locale.ROOT).contains("sec-websocket-accept: " + accept.toLowerCase(Locale.ROOT))) {
                throw new IOException("Nest relay upgrade rejected");
            }
        } catch (Exception error) {
            try {
                (ssl != null ? ssl : tcp).close();
            } catch (Exception ignored) {}
            throw error;
        }
    }

    private synchronized void frame(int op, byte[] b, int o, int n) throws IOException {
        int hdr = 2 + (n < 126 ? 0 : (n <= 65535 ? 2 : 8)) + 4;
        int total = hdr + n;
        byte[] out = total <= writeScratch.length ? writeScratch : new byte[total];
        int p = 0;
        out[p++] = (byte) (0x80 | op);
        if (n < 126) {
            out[p++] = (byte) (0x80 | n);
        } else if (n <= 65535) {
            out[p++] = (byte) 0xfe;
            out[p++] = (byte) (n >>> 8);
            out[p++] = (byte) n;
        } else {
            out[p++] = (byte) 0xff;
            for (int k = 7; k >= 0; k--) {
                out[p++] = (byte) ((int) (((long) n) >>> (8 * k)) & 255);
            }
        }
        int m0 = random.nextInt();
        byte k0 = (byte) (m0 >>> 24), k1 = (byte) (m0 >>> 16), k2 = (byte) (m0 >>> 8), k3 = (byte) m0;
        out[p++] = k0;
        out[p++] = k1;
        out[p++] = k2;
        out[p++] = k3;
        for (int k = 0; k < n; k++) {
            byte mk = (k & 3) == 0 ? k0 : ((k & 3) == 1 ? k1 : ((k & 3) == 2 ? k2 : k3));
            out[p + k] = (byte) (b[o + k] ^ mk);
        }
        wire.write(out, 0, total);
        wire.flush();
    }

    private void readFrame() throws IOException {
        try {
            for (;;) {
                int a = raw.readUnsignedByte(), b = raw.readUnsignedByte(), op = a & 15;
                long n = b & 127;
                if (n == 126) {
                    n = raw.readUnsignedShort();
                } else if (n == 127) {
                    n = raw.readLong();
                }
                if (n < 0 || n > WireFraming.MAX) {
                    throw new IOException("Invalid relay frame");
                }
                int len = (int) n;
                boolean masked = (b & 128) != 0;
                if (masked) {
                    raw.readFully(maskScratch, 0, 4);
                }
                byte[] buf;
                if (len <= 524288) {
                    if (current.length < len) {
                        current = new byte[Math.min(524288, (len + 65535) & ~65535)];
                    }
                    buf = current;
                } else {
                    buf = new byte[len];
                }
                raw.readFully(buf, 0, len);
                if (masked) {
                    for (int k = 0; k < len; k++) {
                        buf[k] ^= maskScratch[k & 3];
                    }
                }
                if (op == 8) {
                    throw policy.onCloseFrame(buf, len);
                }
                if (op == 9) {
                    frame(10, buf, 0, len);
                    continue;
                }
                if (op == 10) {
                    continue;
                }
                if (op != 2 && op != 0) {
                    throw new IOException("Unexpected relay frame");
                }
                if (buf != current) {
                    current = buf;
                }
                currentLen = len;
                return;
            }
        } catch (EOFException failure) {
            throw policy.onUnexpectedEof(failure);
        }
    }

    @Override
    public void close() throws IOException {
        socket.close();
    }
}
