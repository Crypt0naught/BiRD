package com.bird.watcher;

/** Deterministic execution of the production command/frame custody policy; no Android or network. */
public final class SharedTypingFocusCheck {
    static int checks;
    static void check(boolean ok,String name){if(!ok)throw new AssertionError(name);checks++;System.out.println("PASS "+name);}
    static boolean live(SharedTypingFocus policy,SharedTypingFocus.Ticket ticket){return policy.allows(ticket,true,true,true,true,true,4,9);}
    public static void main(String[] args){
        SharedTypingFocus policy=new SharedTypingFocus();ManualPreview.Box first=new ManualPreview.Box(-100,300,400,64);
        SharedTypingFocus.Ticket open=policy.commit(4,9,first);
        check(open.scope.matches("[0-9a-f-]{36}")&&live(policy,open),"Opening creates one scoped command eligible for the controlling keyboard");
        check(!policy.allows(open,true,true,false,true,true,4,9),"An observer cannot send the focus command");
        check(!policy.allows(open,true,true,true,false,true,4,9),"Navigation invalidates a queued focus command");
        check(!policy.allows(open,true,true,true,true,false,4,9),"Keyboard dismissal suppresses a queued focus command");
        check(!policy.allows(open,false,true,true,true,true,4,9),"A removed session cannot focus another connection");
        check(!policy.allows(open,true,false,true,true,true,4,9),"A disconnected viewer cannot send focus");
        check(!policy.allows(open,true,true,true,true,true,5,9),"A changed input epoch discards old focus work");
        check(!policy.allows(open,true,true,true,true,true,4,10),"A reconnected primary wire invalidates the old command");
        check(policy.acceptsFrame(open.scope,-100,300,400,64),"The exact shared region is accepted without a second video subscriber");
        check(policy.acceptsFrame(open.scope,-112,288,432,80),"Encoder alignment padding is accepted around the selected source rectangle");
        check(!policy.acceptsFrame("another-scope",-112,288,432,80),"A different controller or keyboard scope cannot become this preview");
        check(!policy.acceptsFrame(open.scope,-100,301,400,64),"A cropped frame missing the top source row is rejected");
        check(!policy.acceptsFrame(open.scope,-100,300,399,64),"A cropped frame missing the right source column is rejected");
        check(!policy.acceptsFrame(open.scope,-100,300,0,64),"Invalid shared frame dimensions are rejected");
        ManualPreview.Box second=new ManualPreview.Box(500,300,400,64);SharedTypingFocus.Ticket pan=policy.commit(4,9,second);
        check(pan.scope.equals(open.scope)&&live(policy,pan)&&!live(policy,open),"A committed pan retains the keyboard scope and supersedes queued older regions");
        check(!policy.acceptsFrame(pan.scope,-100,300,400,64)&&policy.acceptsFrame(pan.scope,496,288,416,80),"Old-region video cannot replace the newly committed preview");
        SharedTypingFocus.Ticket close=policy.close(4,9);
        check(close.scope.equals(open.scope)&&!close.enabled&&!policy.hasScope(),"Dismissal clears local ownership and targets exactly the closing scope");
        check(policy.allows(close,true,true,true,false,false,4,9),"Cleanup can run after navigation without requiring the keyboard to stay open");
        check(policy.close(4,9)==null&&policy.allows(close,true,true,true,false,false,4,9),"Repeated dismissal preserves the already queued cleanup instead of invalidating it");
        check(!policy.acceptsFrame(open.scope,496,288,416,80)&&!live(policy,pan),"Frames and delayed commits from a closed keyboard are refused");
        SharedTypingFocus.Ticket reopened=policy.commit(4,9,first);
        check(!reopened.scope.equals(open.scope)&&live(policy,reopened)&&!live(policy,close),"Reopening creates a new scope and suppresses stale close work");
        check(SharedTypingFocus.sameConnection(close,true,true,true,9),"A failure from cleanup of the current primary wire can disconnect that failed wire");
        check(!SharedTypingFocus.sameConnection(close,true,false,true,9),"An obsolete in-flight cleanup failure cannot disconnect a replacement wire");
        check(!SharedTypingFocus.sameConnection(close,true,true,true,10),"A reconnect epoch also refuses obsolete cleanup failure");
        check(!SharedTypingFocus.sameConnection(close,false,true,true,9)&&!SharedTypingFocus.sameConnection(close,true,true,false,9),"Removed or reauthenticated sessions cannot be dropped by old cleanup callbacks");
        SharedTypingFocus.Ticket lost=policy.close(5,9);
        check(!policy.allows(lost,true,true,false,false,false,5,9),"After control loss cleanup does not send an unauthorized operation");
        check(policy.close(5,9)==null,"Repeated dismissal creates no duplicate host command");
        reopened=policy.commit(5,10,first);policy.forget();check(!policy.hasScope()&&!policy.allows(reopened,true,true,true,true,true,5,10),"Explicit invalidation discards all pending focus ownership");
        System.out.println("{\"checks\":"+checks+",\"passed\":true,\"productionPolicyExercised\":true,\"deviceContacted\":false}");
    }
}
