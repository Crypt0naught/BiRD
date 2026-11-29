package com.bird.watcher;
public final class WorkspaceFeedPolicyCheck {
    static int count;static void check(boolean value,String name){if(!value)throw new AssertionError(name);count++;}
    static void invalid(Runnable fn,String name){try{fn.run();throw new AssertionError(name);}catch(IllegalArgumentException expected){count++;}}
    public static void main(String[] args){
        check(WorkspaceFeedPolicy.readOperation("birdbox").equals("message-feed"),"BirdBox is a read-only feed");
        check(WorkspaceFeedPolicy.readOperation("codex-activity").equals("activity-feed"),"Activity is a read-only feed");
        for(String kind:new String[]{"inbox","ack","message-reply",""})invalid(()->WorkspaceFeedPolicy.readOperation(kind),"No arbitrary operation");
        for(String role:new String[]{"User","Admin"})check(WorkspaceFeedPolicy.human(role),"Human account accepted");
        for(String role:new String[]{"Codex","codex","Agent","admin","",null})check(!WorkspaceFeedPolicy.human(role),"Nonhuman role rejected");
        for(int status:new int[]{400,401,403,404})check(WorkspaceFeedPolicy.rejected("message-reply",status),"Explicit rejection");
        for(int status:new int[]{200,408,409,429,500,503})check(!WorkspaceFeedPolicy.rejected("message-reply",status),"Uncertain sends remain frozen");
        for(int status:new int[]{400,401,403,404,409})check(!WorkspaceFeedPolicy.rejected("message-reply-receipt",status),"Lookup cannot unlock pending send");
        check(WorkspaceFeedPolicy.uuid("A0000000-0000-4000-8000-000000000001").equals("a0000000-0000-4000-8000-000000000001"),"Canonical UUID");
        for(String raw:new String[]{null,"","1-1-1-1-1","00000000-0000-0000-0000-000000000000","00000000000040008000000000000001"})invalid(()->WorkspaceFeedPolicy.uuid(raw),"Strict nonempty UUID");
        WorkspaceFeedPolicy.text("Exact original\n\tand reply\rtext");WorkspaceFeedPolicy.text(new String(new char[4096]).replace('\0','x'));
        for(String text:new String[]{null,"  \n",new String(new char[4097]).replace('\0','x'),"bad\0text","bad\u0085text"})invalid(()->WorkspaceFeedPolicy.text(text),"Bounded safe human text");
        System.out.println("PASS "+count+" workspace native policy assertions");
    }
}
