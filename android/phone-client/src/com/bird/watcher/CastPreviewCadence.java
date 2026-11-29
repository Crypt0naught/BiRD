package com.bird.watcher;

/** The cast's phone preview converts at most five regular desktop frames per second. */
final class CastPreviewCadence {
    private static final long FRAME_INTERVAL_NS=200_000_000L;
    private long lastFrame, lastEpoch;
    private boolean displayed;

    boolean due(boolean limited,long epoch,long now){
        return !limited||!displayed||lastEpoch!=epoch||now-lastFrame>=FRAME_INTERVAL_NS;
    }
    void displayed(boolean limited,long epoch,long now){
        displayed=limited;
        lastEpoch=epoch;
        lastFrame=now;
    }
}
