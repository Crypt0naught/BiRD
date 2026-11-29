package com.bird.watcher;

import android.content.Context;
import com.bird.watcher.auth.EncryptedAuthStore;
import java.io.IOException;
import java.util.UUID;

/** Stores a Nest session token and phone-specific preferences encrypted with Android Keystore. */
final class AuthStore extends EncryptedAuthStore {
    AuthStore(Context context) {
        this(context, "nest-session", "com.bird.watcher.nest-session.v1");
    }

    AuthStore(Context context, String file, String alias) {
        super(context, file, alias, BuildConfig.DEFAULT_RELAY);
    }

    boolean mediaHubEnabled() {
        return preferences.getBoolean("media-hub", false);
    }

    synchronized void setMediaHubEnabled(boolean enabled) {
        preferences.edit().putBoolean("media-hub", enabled).apply();
    }

    synchronized String castSenderKey() throws IOException {
        String key = preferences.getString("cast-sender-key", "");
        if (!key.isEmpty()) return key;
        key = UUID.randomUUID().toString();
        if (!preferences.edit().putString("cast-sender-key", key).commit()) {
            throw new IOException("Could not save this phone's casting identity");
        }
        return key;
    }
}
