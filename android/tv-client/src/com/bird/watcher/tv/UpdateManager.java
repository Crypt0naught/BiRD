package com.bird.watcher.tv;

import android.content.SharedPreferences;
import android.content.pm.PackageInstaller;
import com.bird.watcher.update.AppUpdater;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;

final class UpdateManager {
    private static final AppUpdater.Config CONFIG = new AppUpdater.Config(
        "/download/android-tv/manifest.json",
        "com.bird.watcher.tv",
        "/download/android-tv/",
        "BiRD-Watcher-TV.apk",
        "Perch",
        "This Nest has no Android TV update published yet.",
        "com.bird.watcher.tv.UPDATE_RESULT",
        UpdateReceiver.class
    );

    private final AppUpdater<Engine.Identity> updater;
    private final SharedPreferences results;
    private final SharedPreferences.OnSharedPreferenceChangeListener resultListener;

    UpdateManager(MainActivity activity, Engine engine) {
        this.updater = new AppUpdater<>(activity, CONFIG, new AppUpdater.Host<Engine.Identity>() {
            @Override public Object authLock() { return engine.authLock; }
            @Override public Engine.Identity snapshotIdentity() { return engine.identity(); }
            @Override public boolean isSignedIn(Engine.Identity who) { return !who.token.isEmpty(); }
            @Override public String relayOf(Engine.Identity who) { return who.relay; }
            @Override public boolean isSameIdentity(Engine.Identity who) { return engine.same(who); }
            @Override public void async(Runnable task) { engine.async(task); }
            @Override public ScheduledFuture<?> scheduleTimeout(Runnable task, long delay, TimeUnit unit) { return engine.deadlines.schedule(task, delay, unit); }
            @Override public void emitUpdate(String status, String message, String version) {
                engine.events.event("update", Protocol.json("state", status, "message", message, "version", version));
            }
        });
        this.results = activity.getSharedPreferences("update", 0);
        this.resultListener = (prefs, key) -> {
            if ("result".equals(key)) activity.runOnUiThread(this::resume);
        };
        this.results.registerOnSharedPreferenceChangeListener(this.resultListener);
    }

    void close() {
        results.unregisterOnSharedPreferenceChangeListener(resultListener);
    }

    void resume() {
        int result = results.getInt("result", Integer.MIN_VALUE);
        if (result == Integer.MIN_VALUE) return;
        results.edit().remove("result").apply();
        if (result == PackageInstaller.STATUS_SUCCESS) {
            updater.clearAvailable();
            updater.emitState("current", "Perch was updated.");
        } else {
            updater.emitState("error", "Android did not install the update. Check for updates to try again.");
        }
    }

    void check() { updater.check(); }
    void install() { updater.install(); }
}
