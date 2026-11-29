package com.bird.watcher.tv;
public final class ViewPolicyCheck {
    public static void main(String[] args){
        String[] forbidden={"move","click","scroll","key","text","drag-start","drag-end","control-claim","control-request","control-release","clipboard-get","clipboard-set","screenshot","screenshot-focused","focused-window-zoom","agent-read","agent-prompt","secure-attention","", "STATUS"};
        for(String op:forbidden){boolean rejected=false;try{ViewPolicy.requireHostRead(op);}catch(SecurityException expected){rejected=true;}
            if(!rejected)throw new AssertionError("Unsafe operation accepted: "+op);}
        for(String op:new String[]{"viewer-register","status","control-state","h264-stream-v1","audio-v1","media-hub-ingest"})ViewPolicy.requireHostRead(op);
        ViewPolicy.requireHostRead("time-check-v1");
        if(!ViewPolicy.bridgeAction("time-check"))throw new AssertionError("Clock check must be reachable from the TV UI");
        if(!ViewPolicy.bridgeAction("media-hub")||!ViewPolicy.bridgeAction("media-hub-info"))throw new AssertionError("Media Hub opt-in must be reachable from the TV UI");
        for(String action:new String[]{"control","request","clipboard","screenshot","snapshot","chat","prompt","key","text","move"})
            if(ViewPolicy.bridgeAction(action))throw new AssertionError("Unsafe bridge action: "+action);
        for(int failures=-2;failures<30;failures++)if(ViewPolicy.retryDelay(failures)<1000||ViewPolicy.retryDelay(failures)>15000)throw new AssertionError("Retry bounds");
        java.util.List<String> tabs=new java.util.ArrayList<>();for(int i=0;i<25;i++)tabs.add("m"+i);
        for(int count:new int[]{1,4,9})for(String selected:tabs){java.util.List<String> visible=GridPolicy.visible(tabs,selected,count);
            if(!visible.contains(selected)||visible.size()>count||visible.isEmpty())throw new AssertionError("Selected machine must remain visible");
            if(!visible.equals(tabs.subList(tabs.indexOf(selected)/count*count,Math.min(tabs.size(),tabs.indexOf(selected)/count*count+count))))throw new AssertionError("Page order");}
        if(!GridPolicy.visible(tabs,"missing",9).isEmpty())throw new AssertionError("Missing selection");
        boolean rejected=false;try{GridPolicy.visible(tabs,"m0",3);}catch(IllegalArgumentException expected){rejected=true;}if(!rejected)throw new AssertionError("Unsupported grid");
        System.out.println("PASS grid selection and page boundaries for 1, 4, and 9 desktops");
        System.out.println("PASS native view-only operation allowlist, bridge exclusions, and bounded retry delays");
    }
}
