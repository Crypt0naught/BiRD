package com.bird.watcher.tv;

final class CastPointerCheck {
    public static void main(String[] args) {
        if (!CastPointer.inside(-1500, 100, -1920, 0, 1920, 1080) ||
            CastPointer.inside(0, 100, -1920, 0, 1920, 1080) ||
            CastPointer.inside(Integer.MIN_VALUE, 0, -1920, 0, 1920, 1080) ||
            CastPointer.project(-960, -1920, 1920, 1280) != 640f)
            throw new AssertionError("Cast pointer crop and scaling");
        ViewPolicy.requireHostRead("presentation-pointer-v1");
        try { ViewPolicy.requireHostRead("move"); throw new AssertionError("Perch can send input"); }
        catch (SecurityException expected) { }
        System.out.println("PASS cast pointer geometry and view-only transport");
    }
}
