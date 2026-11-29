package com.bird.watcher.net;

import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLEngine;
import javax.net.ssl.SSLEngineResult;

/** Certificate-pinned inner TLSv1.2 stream layered over an arbitrary transport (e.g., RelayWebSocket). */
public final class EngineTls {
    public interface CloseFactory {
        CloseFactory DEFAULT = new CloseFactory() {};

        default IOException onTransportEof() {
            return new EOFException("Host disconnected");
        }

        default IOException onTlsClosed() {
            return new EOFException();
        }
    }

    private static final ByteBuffer EMPTY = ByteBuffer.allocate(0);

    private final InputStream source;
    private final OutputStream sink;
    private final SSLEngine engine;
    private final CloseFactory closeFactory;
    private final ByteBuffer net = ByteBuffer.allocate(128 * 1024);
    private final ByteBuffer plain = ByteBuffer.allocate(128 * 1024);
    private final ByteBuffer wrapBuf = ByteBuffer.allocate(128 * 1024);

    public final InputStream input = new InputStream() {
        @Override
        public int read() throws IOException {
            byte[] b = new byte[1];
            return read(b, 0, 1) < 0 ? -1 : b[0] & 255;
        }

        @Override
        public int read(byte[] b, int o, int n) throws IOException {
            try {
                while (!plain.hasRemaining()) {
                    unwrap();
                }
                int count = Math.min(n, plain.remaining());
                plain.get(b, o, count);
                return count;
            } catch (Exception e) {
                throw e instanceof IOException ? (IOException) e : new IOException(e);
            }
        }
    };

    public final OutputStream output = new OutputStream() {
        @Override
        public void write(int b) throws IOException {
            write(new byte[] { (byte) b });
        }

        @Override
        public void write(byte[] b, int o, int n) throws IOException {
            try {
                wrap(ByteBuffer.wrap(b, o, n));
            } catch (Exception e) {
                throw e instanceof IOException ? (IOException) e : new IOException(e);
            }
        }
    };

    public EngineTls(InputStream source, OutputStream sink, SSLContext context) {
        this(source, sink, context, CloseFactory.DEFAULT);
    }

    public EngineTls(InputStream source, OutputStream sink, SSLContext context, CloseFactory closeFactory) {
        this.source = source;
        this.sink = sink;
        this.closeFactory = closeFactory != null ? closeFactory : CloseFactory.DEFAULT;
        this.engine = context.createSSLEngine("BetterRemoteDesktop", 47990);
        this.engine.setUseClientMode(true);
        this.engine.setEnabledProtocols(new String[] { "TLSv1.2" });
        this.net.limit(0);
        this.plain.limit(0);
    }

    private void tasks() {
        Runnable r;
        while ((r = engine.getDelegatedTask()) != null) {
            r.run();
        }
    }

    private void receive() throws Exception {
        net.compact();
        if (!net.hasRemaining()) {
            throw new IOException("TLS record exceeded limit");
        }
        int n = source.read(net.array(), net.position(), net.remaining());
        if (n < 0) {
            throw closeFactory.onTransportEof();
        }
        net.position(net.position() + n);
        net.flip();
    }

    private synchronized void wrap(ByteBuffer data) throws Exception {
        do {
            wrapBuf.clear();
            SSLEngineResult r = engine.wrap(data, wrapBuf);
            tasks();
            if (r.getStatus() == SSLEngineResult.Status.CLOSED) {
                throw closeFactory.onTlsClosed();
            }
            wrapBuf.flip();
            sink.write(wrapBuf.array(), 0, wrapBuf.remaining());
            sink.flush();
            if (r.bytesConsumed() == 0 && r.bytesProduced() == 0 && data.hasRemaining()) {
                throw new IOException("TLS write stalled");
            }
        } while (data.hasRemaining());
    }

    private void unwrap() throws Exception {
        for (;;) {
            if (!net.hasRemaining()) {
                receive();
            }
            plain.clear();
            SSLEngineResult r = engine.unwrap(net, plain);
            plain.flip();
            tasks();
            if (r.getStatus() == SSLEngineResult.Status.CLOSED) {
                throw closeFactory.onTlsClosed();
            }
            if (r.getStatus() == SSLEngineResult.Status.BUFFER_UNDERFLOW) {
                receive();
                continue;
            }
            if (r.getHandshakeStatus() == SSLEngineResult.HandshakeStatus.NEED_WRAP) {
                wrap(EMPTY);
            }
            if (plain.hasRemaining() || r.bytesConsumed() > 0) {
                return;
            }
        }
    }

    public void handshake() throws Exception {
        engine.beginHandshake();
        for (int n = 0; n < 10000; n++) {
            tasks();
            SSLEngineResult.HandshakeStatus s = engine.getHandshakeStatus();
            if (s == SSLEngineResult.HandshakeStatus.FINISHED
                || s == SSLEngineResult.HandshakeStatus.NOT_HANDSHAKING) {
                return;
            }
            if (s == SSLEngineResult.HandshakeStatus.NEED_WRAP) {
                wrap(EMPTY);
            } else if (s == SSLEngineResult.HandshakeStatus.NEED_UNWRAP) {
                unwrap();
            }
        }
        throw new IOException("TLS handshake stalled");
    }
}
