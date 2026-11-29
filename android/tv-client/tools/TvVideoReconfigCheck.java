package com.bird.watcher.tv;

import java.util.Arrays;

public final class TvVideoReconfigCheck {
    public static void main(String[] args) {
        if (!Video.sameFrameRate(30, 30) || !Video.sameFrameRate(0, 30) || !Video.sameFrameRate(60, 0))
            throw new AssertionError("sameFrameRate rejected compatible frame rates");
        if (Video.sameFrameRate(60, 30) || Video.sameFrameRate(30, 60) || Video.sameFrameRate(30, 15))
            throw new AssertionError("sameFrameRate failed to flag 60<->30<->15 FPS encoder transitions");

        byte[] pkt4 = new byte[]{0, 0, 0, 1, 0x67, 0x64, 0x00, 0x2a, 0x11, 0x22, 0x00, 0, 0, 0, 1, 0x68, 0x01, 0x02, 0, 0, 0, 1, 0x65, 0x55};
        byte[] pkt3 = new byte[]{0, 0, 1,    0x67, 0x64, 0x00, 0x2a, 0x11, 0x22,       0, 0, 1,    0x68, 0x01, 0x02, 0, 0, 1,    0x65, 0x77};
        byte[] pktNewFps = new byte[]{0, 0, 0, 1, 0x67, 0x64, 0x00, 0x28, 0x11, 0x33, 0, 0, 0, 1, 0x68, 0x01, 0x02, 0, 0, 0, 1, 0x65, 0x55};

        byte[] sps4 = Video.extractAvcSps(pkt4, pkt4.length);
        byte[] sps3 = Video.extractAvcSps(pkt3, pkt3.length);
        byte[] spsNew = Video.extractAvcSps(pktNewFps, pktNewFps.length);
        if (sps4 == null || !Arrays.equals(sps4, sps3))
            throw new AssertionError("extractAvcSps did not normalize 3-byte/4-byte Annex-B start codes and trailing zeros");
        if (Arrays.equals(sps4, spsNew))
            throw new AssertionError("extractAvcSps failed to detect changed SPS VUI/level bytes");

        byte[] spsBaseline = new byte[]{0x67, 0x42, (byte)0xc0, 0x28, 0x11, 0x22};
        if (Video.canContinueAvcInBand(60, 30, sps4, spsNew) || Video.canContinueAvcInBand(30, 60, spsNew, sps4))
            throw new AssertionError("canContinueAvcInBand failed to reconfigure on 60<->30 FPS transition");
        if (!Video.canContinueAvcInBand(30, 30, sps4, spsNew))
            throw new AssertionError("canContinueAvcInBand unnecessarily tore down decoder on minor HRD VUI change at same FPS/profile");
        if (Video.canContinueAvcInBand(30, 30, sps4, spsBaseline))
            throw new AssertionError("canContinueAvcInBand failed to reconfigure on AVC profile change (High -> Baseline)");
        if (Video.canContinueAvcInBand(0, 0, sps4, spsNew))
            throw new AssertionError("canContinueAvcInBand failed to check full SPS when JSON frameRate is absent");

        System.out.println("PASS TV same-resolution 60<->30 FPS reconfigure guard and Annex-B SPS comparison");
    }
}
