package com.bird.watcher;

public final class ModeCaptureCheck {
    static void check(boolean ok,String name){if(!ok)throw new AssertionError(name);System.out.println("PASS "+name);}
    static final class Fake {
        final ModeCaptureIntent intent=new ModeCaptureIntent();int input=1,connection=1,captures,publishes;boolean enabled=true;
        ModeCaptureIntent.Ticket action(boolean before,boolean after,boolean focused){return intent.change(intent.begin(),before,after,input,connection,focused);}
        boolean current(ModeCaptureIntent.Ticket t){return enabled&&t!=null&&intent.current(t,input,connection);}
        void start(ModeCaptureIntent.Ticket t){if(current(t))captures++;}
        void publish(ModeCaptureIntent.Ticket t){if(current(t))publishes++;}
        void run(ModeCaptureIntent.Ticket t){start(t);publish(t);}
    }
    public static void main(String[] args){
        Fake a=new Fake();a.run(a.action(false,true,false));check(a.captures==1&&a.publishes==1,"OFF to ON once");
        a.run(a.action(true,true,false));a.run(a.action(true,false,false));check(a.captures==1,"ON to ON and OFF never capture");
        a.run(a.action(false,true,false));check(a.captures==2,"second activation once");
        Fake b=new Fake();b.run(b.action(false,true,true));check(b.captures==1&&a.captures==2,"independent sessions; focused capture");
        ModeCaptureIntent.Ticket pending=a.action(false,true,true);a.intent.begin();a.run(pending);check(a.captures==2,"new queued UI mode request invalidates old capture immediately");
        long old=a.intent.begin();a.intent.begin();check(a.intent.change(old,false,true,1,1,true)==null,"stale queued activation cannot replace a newer intent");
        pending=a.action(false,true,true);a.start(pending);a.connection++;a.publish(pending);check(a.publishes==2,"reconnect discards in-flight result");
        pending=a.action(false,true,true);a.start(pending);a.input++;a.publish(pending);check(a.publishes==2,"control epoch discards in-flight result");
        pending=a.action(false,true,true);a.start(pending);a.intent.cancel();a.publish(pending);check(a.publishes==2,"cancellation discards captured bytes");
        a.enabled=false;int before=a.captures;a.run(a.action(false,true,false));check(a.captures==before,"disabled clipboard sync never captures");
        System.out.println("PASS fake-only mode capture checks; no Android device, host, clipboard or input.");
    }
}
