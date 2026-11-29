package com.bird.watcher.link;

import java.io.IOException;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.TimeUnit;
import org.json.JSONObject;

/** Carries desktop selection through Nest. It has no access to video or input. */
public final class TvPresentationLink {
    public interface Nest { JSONObject call(JSONObject command) throws Exception; }
    public interface Listener { void state(JSONObject state); }

    private final ScheduledExecutorService worker = Executors.newSingleThreadScheduledExecutor();
    private Binding binding;

    public void watchCast(Runnable poll) {
        worker.scheduleWithFixedDelay(poll, 0, 2, TimeUnit.SECONDS);
    }

    public synchronized void castAction(Runnable action) {
        if (!worker.isShutdown()) worker.execute(action);
    }

    public static JSONObject castRequest(Nest nest, String operation, JSONObject payload) throws Exception {
        JSONObject state = nest.call(new JSONObject().put("op", operation).put("tvLink", payload)).optJSONObject("tvLink");
        if (state == null || state.optJSONObject("cast") == null) throw new IOException("Update Nest to cast to Android TV.");
        return state;
    }

    private static final class Binding {
        final Nest nest;
        final Listener listener;
        final boolean tv;
        final String code;
        final java.util.function.Supplier<JSONObject> selection;
        volatile String id = "";
        volatile long lastReply = System.nanoTime();

        Binding(Nest nest, Listener listener, boolean tv, String code, java.util.function.Supplier<JSONObject> selection) {
            this.nest = nest;
            this.listener = listener;
            this.tv = tv;
            this.code = code;
            this.selection = selection;
        }
    }

    public void offer(Nest nest, Listener listener) {
        begin(new Binding(nest, listener, true, "", null));
    }

    public void join(Nest nest, String code, java.util.function.Supplier<JSONObject> selection, Listener listener) {
        begin(new Binding(nest, listener, false, code, selection));
    }

    private synchronized void begin(Binding next) {
        if (binding != null || worker.isShutdown()) return;
        binding = next;
        worker.execute(() -> open(next));
    }

    private void open(Binding pending) {
        try {
            JSONObject payload = pending.tv ? new JSONObject() : new JSONObject().put("code", pending.code);
            JSONObject state = request(pending, pending.tv ? "tv-link-offer" : "tv-link-join", payload);
            pending.id = state.getString("id");
            if (!current(pending)) { close(pending); return; }
            pending.listener.state(state);
            schedule(pending, pending.tv ? 2000 : 0);
        } catch (Exception error) {
            finish(pending, error.getMessage());
        }
    }

    private void schedule(Binding active, long delay) {
        synchronized (this) {
            if (!current(active)) return;
            worker.schedule(() -> poll(active), delay, TimeUnit.MILLISECONDS);
        }
    }

    private void poll(Binding active) {
        if (!current(active)) return;
        try {
            JSONObject payload = active.tv ? new JSONObject() : active.selection.get();
            payload.put("id", active.id);
            JSONObject state = request(active, active.tv ? "tv-link-state" : "tv-link-update", payload);
            if (!current(active)) return;
            if ("closed".equals(state.optString("state"))) {
                finish(active, "The phone or TV ended the link.");
                return;
            }
            active.lastReply = System.nanoTime();
            active.listener.state(state);
        } catch (Exception error) {
            if (System.nanoTime() - active.lastReply >= TimeUnit.SECONDS.toNanos(12)) {
                finish(active, "Lost the TV link to Nest.");
                close(active);
                return;
            }
        }
        schedule(active, 2000);
    }

    public void stop() {
        Binding previous;
        synchronized (this) {
            previous = binding;
            binding = null;
            if (previous != null) worker.execute(() -> close(previous));
        }
        if (previous != null) previous.listener.state(closed(""));
    }

    /** Drop callbacks from a previous account or Activity. Nest times out the old link. */
    public synchronized void reset() { binding = null; }

    public synchronized void shutdown() {
        reset();
        worker.shutdownNow();
    }

    private synchronized boolean current(Binding active) { return binding == active; }

    private void finish(Binding active, String message) {
        synchronized (this) {
            if (!current(active)) return;
            binding = null;
        }
        active.listener.state(closed(message));
    }

    private static JSONObject request(Binding active, String operation, JSONObject payload) throws Exception {
        JSONObject reply = active.nest.call(new JSONObject().put("op", operation).put("tvLink", payload));
        JSONObject state = reply.optJSONObject("tvLink");
        if (state == null) throw new IOException("Update Nest to link a phone and TV.");
        return state;
    }

    private static JSONObject closed(String message) {
        JSONObject state = new JSONObject();
        try { state.put("state", "closed").put("message", message == null ? "The TV link is unavailable." : message); }
        catch (org.json.JSONException impossible) { throw new IllegalStateException(impossible); }
        return state;
    }

    private static void close(Binding active) {
        if (active.id.isEmpty()) return;
        try { request(active, "tv-link-close", new JSONObject().put("id", active.id)); }
        catch (Exception ignored) { /* The inactive link expires on Nest. */ }
    }
}
