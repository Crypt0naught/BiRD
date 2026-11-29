package com.bird.watcher.update;

import android.app.Activity;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageInfo;
import android.content.pm.PackageInstaller;
import android.content.pm.PackageManager;
import android.content.pm.Signature;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;
import android.widget.Toast;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import org.json.JSONObject;

/** Shared signed-in Nest self-updater for Android Phone and Perch TV apps. */
public final class AppUpdater<T> {
    public static final class Config {
        public final String manifestPath;
        public final String expectedPackage;
        public final String downloadPrefix;
        public final String apkName;
        public final String appName;
        public final String unavailableMessage;
        public final String updateAction;
        public final Class<?> receiverClass;

        public Config(
            String manifestPath,
            String expectedPackage,
            String downloadPrefix,
            String apkName,
            String appName,
            String unavailableMessage,
            String updateAction,
            Class<?> receiverClass
        ) {
            this.manifestPath = manifestPath;
            this.expectedPackage = expectedPackage;
            this.downloadPrefix = downloadPrefix;
            this.apkName = apkName;
            this.appName = appName;
            this.unavailableMessage = unavailableMessage;
            this.updateAction = updateAction;
            this.receiverClass = receiverClass;
        }
    }

    public interface Host<T> {
        Object authLock();
        T snapshotIdentity();
        boolean isSignedIn(T who);
        String relayOf(T who);
        boolean isSameIdentity(T who);
        void async(Runnable task);
        ScheduledFuture<?> scheduleTimeout(Runnable task, long delay, TimeUnit unit);
        void emitUpdate(String status, String message, String version);
    }

    private final Activity activity;
    private final Config config;
    private final Host<T> host;
    private final AtomicBoolean busy = new AtomicBoolean();
    private final AtomicBoolean preparing = new AtomicBoolean();
    private volatile JSONObject available;
    private volatile File verified;
    private volatile T source;

    public AppUpdater(Activity activity, Config config, Host<T> host) {
        this.activity = activity;
        this.config = config;
        this.host = host;
    }

    public void clearAvailable() {
        available = null;
    }

    public void emitState(String status, String message) {
        JSONObject current = available;
        host.emitUpdate(status, message, current == null ? "" : current.optString("version"));
    }

    private long installed() throws Exception {
        return activity.getPackageManager().getPackageInfo(activity.getPackageName(), 0).getLongVersionCode();
    }

    private static HttpURLConnection open(URI uri) throws Exception {
        HttpURLConnection c = (HttpURLConnection) uri.toURL().openConnection();
        c.setInstanceFollowRedirects(false);
        c.setConnectTimeout(8000);
        c.setReadTimeout(15000);
        c.setRequestProperty("Accept-Encoding", "identity");
        return c;
    }

    private static byte[] readBounded(InputStream in, int maxBytes) throws IOException {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        byte[] buf = new byte[4096];
        int total = 0, n;
        while ((n = in.read(buf)) != -1) {
            total += n;
            if (total > maxBytes) {
                throw new IOException("Update manifest exceeded size limit.");
            }
            out.write(buf, 0, n);
        }
        return out.toByteArray();
    }

    public void check() {
        if (!busy.compareAndSet(false, true)) {
            return;
        }
        emitState("checking", "Checking Nest for updates…");
        host.async(() -> {
            try {
                T who = host.snapshotIdentity();
                if (!host.isSignedIn(who)) {
                    throw new IOException("Sign in to Nest to check for updates.");
                }
                URI origin = SharedUpdatePolicy.origin(host.relayOf(who));
                HttpURLConnection c = open(origin.resolve(config.manifestPath));
                JSONObject manifest;
                try {
                    int code = c.getResponseCode();
                    if (code == 404) {
                        available = null;
                        emitState("unavailable", config.unavailableMessage);
                        return;
                    }
                    if (code != 200) {
                        throw new IOException("Nest update check failed (" + code + ")");
                    }
                    manifest = new JSONObject(new String(readBounded(c.getInputStream(), 32768), StandardCharsets.UTF_8));
                } finally {
                    c.disconnect();
                }
                SharedUpdatePolicy.artifact(
                    origin,
                    config.expectedPackage,
                    config.downloadPrefix,
                    config.apkName,
                    manifest.getInt("format"),
                    manifest.getString("package"),
                    manifest.getLong("versionCode"),
                    manifest.getInt("minSdk"),
                    manifest.getLong("length"),
                    manifest.getString("sha256"),
                    manifest.getString("apkUrl"),
                    Build.VERSION.SDK_INT
                );
                synchronized (host.authLock()) {
                    if (!host.isSameIdentity(who)) {
                        return;
                    }
                    source = who;
                    available = manifest;
                }
                if (manifest.getLong("versionCode") <= installed()) {
                    emitState("current", config.appName + " is up to date.");
                } else {
                    emitState("available", "Update available: " + manifest.getString("version"));
                }
            } catch (Exception e) {
                emitState("error", e.getMessage());
            } finally {
                busy.set(false);
            }
        });
    }

    public void download() {
        if (available == null || !busy.compareAndSet(false, true)) {
            return;
        }
        emitState("downloading", "Downloading update…");
        host.async(() -> {
            File file = new File(activity.getCacheDir(), "watcher-update.apk");
            try {
                JSONObject m = available;
                T who = source;
                synchronized (host.authLock()) {
                    if (who == null || !host.isSameIdentity(who)) {
                        throw new IOException("Sign in again and check for updates.");
                    }
                }
                if (m.getLong("versionCode") <= installed()) {
                    throw new IOException("This update is already installed.");
                }
                URI uri = SharedUpdatePolicy.artifact(
                    SharedUpdatePolicy.origin(host.relayOf(who)),
                    config.expectedPackage,
                    config.downloadPrefix,
                    config.apkName,
                    m.getInt("format"),
                    m.getString("package"),
                    m.getLong("versionCode"),
                    m.getInt("minSdk"),
                    m.getLong("length"),
                    m.getString("sha256"),
                    m.getString("apkUrl"),
                    Build.VERSION.SDK_INT
                );
                HttpURLConnection c = open(uri);
                ScheduledFuture<?> timeout = host.scheduleTimeout(c::disconnect, 120, TimeUnit.SECONDS);
                String hash;
                try {
                    if (c.getResponseCode() != 200) {
                        throw new IOException("Nest could not download this update.");
                    }
                    long advertised = c.getContentLengthLong();
                    if (advertised != -1 && advertised != m.getLong("length")) {
                        throw new IOException("Update size differs from the manifest.");
                    }
                    try (InputStream in = c.getInputStream(); FileOutputStream out = new FileOutputStream(file)) {
                        hash = SharedUpdatePolicy.copy(in, out, m.getLong("length"));
                        out.getFD().sync();
                    }
                } finally {
                    timeout.cancel(false);
                    c.disconnect();
                }
                if (!hash.equalsIgnoreCase(m.getString("sha256"))) {
                    throw new IOException("Update verification failed. Download discarded.");
                }
                verifyArchive(file, m.getLong("versionCode"));
                synchronized (host.authLock()) {
                    if (!host.isSameIdentity(who)) {
                        throw new IOException("Nest sign-in changed. Check for updates again.");
                    }
                    verified = file;
                }
                activity.runOnUiThread(this::install);
            } catch (Exception e) {
                file.delete();
                verified = null;
                emitState("error", e.getMessage());
            } finally {
                busy.set(false);
            }
        });
    }

    private void verifyArchive(File file, long version) throws Exception {
        PackageManager pm = activity.getPackageManager();
        PackageInfo candidate = pm.getPackageArchiveInfo(file.getAbsolutePath(), PackageManager.GET_SIGNING_CERTIFICATES);
        PackageInfo current = pm.getPackageInfo(activity.getPackageName(), PackageManager.GET_SIGNING_CERTIFICATES);
        if (candidate == null
            || !activity.getPackageName().equals(candidate.packageName)
            || candidate.getLongVersionCode() != version
            || candidate.signingInfo == null
            || current.signingInfo == null) {
            throw new IOException("Downloaded APK does not match this update.");
        }
        Signature[] a = candidate.signingInfo.getApkContentsSigners();
        Signature[] b = current.signingInfo.getApkContentsSigners();
        if (a.length != b.length) {
            throw new IOException("Update signing key differs from this installation.");
        }
        for (Signature key : a) {
            boolean found = false;
            for (Signature old : b) {
                if (MessageDigest.isEqual(key.toByteArray(), old.toByteArray())) {
                    found = true;
                }
            }
            if (!found) {
                throw new IOException("Update signing key differs from this installation.");
            }
        }
    }

    public void install() {
        if (verified == null) {
            download();
            return;
        }
        try {
            synchronized (host.authLock()) {
                if (source == null || !host.isSameIdentity(source)) {
                    throw new IOException("Nest sign-in changed. Check for updates again.");
                }
            }
            if (!activity.getPackageManager().canRequestPackageInstalls()) {
                emitState("permission", "Allow " + config.appName + " to install its Nest update, then tap Install again.");
                activity.startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + activity.getPackageName())));
                return;
            }
            if (!preparing.compareAndSet(false, true)) {
                return;
            }
            emitState("installing", "Preparing the Android update…");
            host.async(this::prepareInstall);
        } catch (Exception e) {
            emitState("error", e.getMessage());
        }
    }

    private void prepareInstall() {
        PackageInstaller installer = activity.getPackageManager().getPackageInstaller();
        int id = -1;
        boolean committed = false;
        try {
            synchronized (host.authLock()) {
                if (source == null || !host.isSameIdentity(source)) {
                    throw new IOException("Nest sign-in changed. Check for updates again.");
                }
            }
            File file = verified;
            verifyArchive(file, available.getLong("versionCode"));
            PackageInstaller.SessionParams params = new PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL);
            params.setAppPackageName(activity.getPackageName());
            params.setSize(file.length());
            if (Build.VERSION.SDK_INT >= 31) {
                params.setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_REQUIRED);
            }
            id = installer.createSession(params);
            activity.getSharedPreferences("update", 0).edit().putInt("session", id).apply();
            try (
                PackageInstaller.Session session = installer.openSession(id);
                InputStream in = new FileInputStream(file);
                OutputStream out = session.openWrite(config.apkName, 0, file.length())
            ) {
                byte[] b = new byte[32768];
                int n;
                while ((n = in.read(b)) != -1) {
                    out.write(b, 0, n);
                }
                session.fsync(out);
                out.close();
                synchronized (host.authLock()) {
                    if (source == null || !host.isSameIdentity(source)) {
                        throw new IOException("Nest sign-in changed. Check for updates again.");
                    }
                }
                Intent result = new Intent(activity, config.receiverClass).setAction(config.updateAction);
                PendingIntent pending = PendingIntent.getBroadcast(
                    activity,
                    id,
                    result,
                    PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_MUTABLE
                );
                session.commit(pending.getIntentSender());
                committed = true;
            }
            verified = null;
            file.delete();
            emitState("installing", "Confirm the update in Android.");
        } catch (Exception e) {
            emitState("error", e.getMessage());
        } finally {
            if (!committed && id >= 0) {
                try {
                    installer.abandonSession(id);
                } catch (Exception ignored) {}
                activity.getSharedPreferences("update", 0).edit().remove("session").apply();
            }
            preparing.set(false);
        }
    }

    public static void handleInstallBroadcast(Context context, Intent intent, String successToast, boolean saveResult) {
        int expected = context.getSharedPreferences("update", 0).getInt("session", -1);
        if (expected < 0 || intent.getIntExtra(PackageInstaller.EXTRA_SESSION_ID, -2) != expected) {
            return;
        }
        int status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE);
        if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            Intent confirm = intent.getParcelableExtra(Intent.EXTRA_INTENT);
            if (confirm != null) {
                context.startActivity(confirm.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK));
            }
        } else {
            android.content.SharedPreferences.Editor editor = context.getSharedPreferences("update", 0).edit().remove("session");
            if (saveResult) {
                editor.putInt("result", status);
            }
            editor.apply();
            Toast.makeText(context, status == PackageInstaller.STATUS_SUCCESS ? successToast : "Android update was not installed.", Toast.LENGTH_LONG).show();
        }
    }
}
