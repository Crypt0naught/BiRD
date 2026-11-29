package com.bird.watcher.tv;

import com.bird.watcher.update.SharedUpdatePolicy;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.URI;

/** TV-specific wrapper over SharedUpdatePolicy. */
final class UpdatePolicy {
    static final long LIMIT = SharedUpdatePolicy.LIMIT;

    static URI origin(String relay) throws Exception {
        return SharedUpdatePolicy.origin(relay);
    }

    static URI artifact(URI origin, int format, String pkg, long version, int minSdk, long length, String sha, String path, int sdk) throws Exception {
        return SharedUpdatePolicy.artifact(origin, "com.bird.watcher.tv", "/download/android-tv/", "BiRD-Watcher-TV.apk", format, pkg, version, minSdk, length, sha, path, sdk);
    }

    static String copy(InputStream in, OutputStream out, long length) throws Exception {
        return SharedUpdatePolicy.copy(in, out, length);
    }
}
