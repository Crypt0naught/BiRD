package com.bird.watcher;

// Selection gates video and UI input only; connected inactive tabs retain their
// command channel. App background/lock still follows MainActivity's policy.
final class TabMediaPolicy {
    static boolean video(boolean foreground,boolean authorized,boolean connected,boolean commandWire,boolean selected,String screen){
        return foreground&&authorized&&connected&&commandWire&&selected&&"desktop".equals(screen);
    }
    static boolean input(boolean visible,boolean controlling,int queuedEpoch,int currentEpoch){
        return visible&&controlling&&queuedEpoch==currentEpoch;
    }
    static boolean frame(boolean visible,boolean streaming,int issuedGeneration,int currentGeneration){
        return visible&&streaming&&issuedGeneration==currentGeneration;
    }
    static boolean cancelPendingClaim(boolean pending,boolean target){return pending&&target;}
    private TabMediaPolicy(){}
}
