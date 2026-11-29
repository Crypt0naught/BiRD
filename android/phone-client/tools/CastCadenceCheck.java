package com.bird.watcher;

final class CastCadenceCheck {
    public static void main(String[] args) {
        CastPreviewCadence preview = new CastPreviewCadence();
        long now = 1_000_000_000L;
        if (!preview.due(true, 1, now)) throw new AssertionError("First preview frame");
        preview.displayed(true, 1, now);
        if (preview.due(true, 1, now + 199_999_999L) ||
            !preview.due(true, 1, now + 200_000_000L) ||
            !preview.due(true, 2, now + 1) ||
            !preview.due(false, 1, now + 1))
            throw new AssertionError("5 FPS preview and video epoch transitions");
        System.out.println("PASS 5 FPS cast preview allows video epoch changes and uncapped playback");
    }
}
