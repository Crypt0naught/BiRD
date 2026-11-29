package com.bird.watcher.tv;

import android.content.Context;
import com.bird.watcher.auth.EncryptedAuthStore;

/** Stores a Nest session token encrypted with this TV installation's Android Keystore key. */
final class AuthStore extends EncryptedAuthStore {
    AuthStore(Context context) {
        super(context, "nest-session", "com.bird.watcher.tv.nest-session.v1", BuildConfig.DEFAULT_RELAY);
    }

    @Override
    public synchronized void clear() {
        preferences.edit().remove("encrypted").commit();
    }
}
