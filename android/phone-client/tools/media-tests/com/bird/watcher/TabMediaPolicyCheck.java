package com.bird.watcher;

public final class TabMediaPolicyCheck {
    static int checks;
    static void check(boolean value,String label){if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);}
    public static void main(String[] args){
        check(TabMediaPolicy.video(true,true,true,true,true,"desktop"),"the visible selected authenticated desktop can subscribe video");
        for(int flag=0;flag<5;flag++){
            boolean[] state={true,true,true,true,true};state[flag]=false;
            check(!TabMediaPolicy.video(state[0],state[1],state[2],state[3],state[4],"desktop"),new String[]{"app background","expired account","disconnected wire","missing command channel","inactive connection tab"}[flag]+" cannot subscribe video");
        }
        for(String screen:new String[]{"chat","machines","settings","login","birdbox","codex-activity",""})
            check(!TabMediaPolicy.video(true,true,true,true,true,screen),screen+" does not stream a hidden desktop");
        check(!TabMediaPolicy.input(false,true,7,7),"an inactive tab cannot send queued input even while its lease stays held");
        check(!TabMediaPolicy.input(true,true,7,8),"reactivation never replays an input from before navigation");
        check(!TabMediaPolicy.input(true,false,8,8),"visibility never grants control");
        check(TabMediaPolicy.input(true,true,8,8),"new input can use an existing enabled lease after activation");
        check(!TabMediaPolicy.frame(false,true,4,4),"a hidden frame callback is discarded");
        check(!TabMediaPolicy.frame(true,true,4,6),"a delayed frame from an earlier tab opening stays invalid after reactivation");
        check(!TabMediaPolicy.frame(true,false,6,6),"a stopped stream cannot publish a frame");
        check(TabMediaPolicy.frame(true,true,6,6),"the current visible video generation can publish");
        check(TabMediaPolicy.cancelPendingClaim(true,true),"navigation cancels an unsent control claim");
        check(!TabMediaPolicy.cancelPendingClaim(true,false),"navigation preserves a queued explicit control release");
        check(!TabMediaPolicy.cancelPendingClaim(false,true),"an already enabled control lease is preserved");
        System.out.println("Phone tab media policy checks passed: "+checks+"; production selection/input/frame policy, no phone or native APIs.");
    }
}
