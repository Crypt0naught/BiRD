package com.bird.watcher.tv;

import java.util.Arrays;
import java.util.HashSet;
import java.util.Set;

/** Enforced at the transport boundary, independently of the visible UI. */
final class ViewPolicy {
    private static final Set<String> HOST_READS = new HashSet<>(Arrays.asList(
        "viewer-register", "status", "control-state", "h264-stream-v1", "audio-v1", "time-check-v1", "media-clock-v1", "presentation-pointer-v1", "media-hub-ingest"));
    static void requireHostRead(String operation) {
        if (!HOST_READS.contains(operation)) throw new SecurityException("This TV app supports viewing and audio only.");
    }
    static boolean bridgeAction(String action) {
        return Arrays.asList("ready", "login", "restore-login", "logout", "refresh", "connect", "disconnect",
            "audio", "time-check", "theme", "layout", "editing", "update-check", "update-install",
            "media-hub", "media-hub-info",
            "tv-link-offer", "tv-link-close", "tv-link-forget", "tv-cast-reply", "exit").contains(action);
    }
    static int retryDelay(int failures) {return Math.min(15000, 1000 << Math.min(4, Math.max(0, failures)));}
}
