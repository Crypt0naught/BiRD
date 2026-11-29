package com.bird.watcher.update;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.URI;
import java.security.MessageDigest;
import java.util.Locale;

/** Pure update manifest and download validation shared by Android Phone and Perch TV clients. */
public final class SharedUpdatePolicy {
    public static final long LIMIT = 300L * 1024 * 1024;

    private SharedUpdatePolicy() {}

    public static URI origin(String relay) throws Exception {
        URI u = new URI(relay);
        if (!"wss".equalsIgnoreCase(u.getScheme())
            || u.getHost() == null
            || u.getUserInfo() != null
            || u.getQuery() != null
            || u.getFragment() != null) {
            throw new IOException("Updates require your signed-in HTTPS Nest.");
        }
        return new URI("https", null, u.getHost(), u.getPort(), "/", null, null);
    }

    public static URI artifact(
        URI origin,
        String expectedPackage,
        String downloadPrefix,
        String apkName,
        int format,
        String pkg,
        long version,
        int minSdk,
        long length,
        String sha,
        String path,
        int sdk
    ) throws Exception {
        if (format != 1
            || !expectedPackage.equals(pkg)
            || version < 1
            || minSdk < 29
            || minSdk > sdk
            || length < 1
            || length > LIMIT
            || sha == null
            || !sha.matches("[A-Fa-f0-9]{64}")) {
            throw new IOException("Nest returned an incompatible Android update.");
        }
        String expected = downloadPrefix + sha.toUpperCase(Locale.ROOT) + "/" + apkName;
        if (!expected.equals(path)) {
            throw new IOException("Nest returned an invalid update address.");
        }
        URI result = origin.resolve(path);
        if (!"https".equals(result.getScheme())
            || !origin.getHost().equals(result.getHost())
            || origin.getPort() != result.getPort()) {
            throw new IOException("Update must come from your Nest.");
        }
        return result;
    }

    public static String copy(InputStream in, OutputStream out, long length) throws Exception {
        if (length < 1 || length > LIMIT) {
            throw new IOException("Invalid APK size");
        }
        MessageDigest hash = MessageDigest.getInstance("SHA-256");
        byte[] b = new byte[32768];
        long count = 0;
        int n;
        while ((n = in.read(b)) != -1) {
            count += n;
            if (count > length) {
                throw new IOException("Update is larger than advertised.");
            }
            hash.update(b, 0, n);
            out.write(b, 0, n);
        }
        if (count != length) {
            throw new IOException("Update download was incomplete.");
        }
        StringBuilder h = new StringBuilder(64);
        for (byte value : hash.digest()) {
            h.append(String.format(Locale.ROOT, "%02X", value & 255));
        }
        return h.toString();
    }
}
