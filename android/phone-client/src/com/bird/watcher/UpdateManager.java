package com.bird.watcher;

import com.bird.watcher.update.AppUpdater;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;

final class UpdateManager {
    private static final AppUpdater.Config CONFIG = new AppUpdater.Config(
        "/download/android/manifest.json",
        "com.bird.watcher",
        "/download/android/",
        "BiRD-Watcher.apk",
        "BiRD Watcher",
        "This Nest has no Android update published yet.",
        "com.bird.watcher.UPDATE_RESULT",
        UpdateReceiver.class
    );

    private final AppUpdater<Engine.Identity> updater;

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
    }

    void check() { updater.check(); }
    void install() { updater.install(); }
}
