package com.bird.watcher.auth;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import com.bird.watcher.net.WireFraming;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;
import org.json.JSONObject;

/** Stores a Nest session token encrypted with this installation's Android Keystore AES-256-GCM key. */
public class EncryptedAuthStore {
    private final String alias;
    private final String defaultRelay;
    protected final SharedPreferences preferences;

    public EncryptedAuthStore(Context context, String file, String alias, String defaultRelay) {
        this.alias = alias;
        this.defaultRelay = defaultRelay;
        this.preferences = context.getSharedPreferences(file, Context.MODE_PRIVATE);
    }

    public String preferredRelay() {
        return preferences.getString("last-relay", preferences.getString("setup-relay", defaultRelay));
    }

    public boolean canUseSetupRelay() {
        return !preferences.contains("last-relay") && !preferences.contains("encrypted");
    }

    public synchronized boolean saveSetupRelay(String relay) {
        return canUseSetupRelay() && preferences.edit().putString("setup-relay", relay).commit();
    }

    private SecretKey key() throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (store.containsAlias(alias)) {
            return (SecretKey) store.getKey(alias, null);
        }
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        generator.init(new KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .build());
        return generator.generateKey();
    }

    public synchronized void save(String relay, String username, String role, String token, String expires) throws Exception {
        saveProtected(WireFraming.json("relay", relay, "username", username, "role", role, "token", token, "sessionExpires", expires), relay);
    }

    public synchronized void saveProtected(JSONObject session) throws Exception {
        saveProtected(session, null);
    }

    protected void saveProtected(JSONObject session, String relay) throws Exception {
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.ENCRYPT_MODE, key());
        String payload = Base64.encodeToString(cipher.getIV(), Base64.NO_WRAP) + ":"
            + Base64.encodeToString(cipher.doFinal(session.toString().getBytes(StandardCharsets.UTF_8)), Base64.NO_WRAP);
        SharedPreferences.Editor editor = preferences.edit().putString("encrypted", payload);
        if (relay != null) {
            editor.putString("last-relay", relay);
        }
        if (!editor.commit()) {
            throw new IOException("Could not save protected settings");
        }
    }

    public synchronized JSONObject load() throws Exception {
        String payload = preferences.getString("encrypted", "");
        if (payload.isEmpty()) {
            return null;
        }
        String[] parts = payload.split(":", -1);
        if (parts.length != 2) {
            throw new IOException("Invalid saved sign-in");
        }
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.DECRYPT_MODE, key(), new GCMParameterSpec(128, Base64.decode(parts[0], Base64.NO_WRAP)));
        JSONObject session = new JSONObject(new String(cipher.doFinal(Base64.decode(parts[1], Base64.NO_WRAP)), StandardCharsets.UTF_8));
        String relay = session.optString("relay");
        if (!relay.isEmpty() && !preferences.contains("last-relay")) {
            preferences.edit().putString("last-relay", relay).apply();
        }
        return session;
    }

    public synchronized void clear() throws IOException {
        if (!preferences.edit().remove("encrypted").commit()) {
            throw new IOException("Could not remove saved Nest sign-in");
        }
    }
}
