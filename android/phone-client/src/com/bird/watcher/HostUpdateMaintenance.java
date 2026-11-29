package com.bird.watcher;

import org.json.*;
import java.io.IOException;

/** One explicit maintenance request. It never opens video or claims another controller's lease. */
final class HostUpdateMaintenance {
    interface Wire { JSONObject call(JSONObject request)throws Exception; void close()throws Exception; }
    interface Guard { void check()throws Exception; }
    interface Progress { void report(JSONObject about,String message); }
    interface Wait { long now(); void pause()throws Exception; }
    private volatile boolean cancelled;
    private volatile Wire wire;
    void cancel(){cancelled=true;Wire current=wire;if(current!=null)try{current.close();}catch(Exception ignored){}}
    private void check(Guard guard)throws Exception{if(cancelled)throw new IOException("Update cancelled");guard.check();}
    static boolean offered(JSONObject about){JSONObject updates=about.optJSONObject("updates");return HostUpdatePolicy.unknownVersion(about.optString("version"))||updates==null||HostUpdatePolicy.notChecked(updates.opt("state"))||about.optBoolean("canRequestUpdate")&&HostUpdatePolicy.available(updates.opt("state"));}
    private JSONObject about(Wire current)throws Exception{
        try{return current.call(Protocol.json("op","about"));}
        catch(Protocol.RemoteFailure older){if(!"Unknown operation.".equals(older.getMessage()))throw older;return Protocol.json("version","Unknown");}
    }
    void run(Wire connection,JSONObject registration,JSONObject proof,Guard guard,Progress progress,Wait clock)throws Exception{
        wire=connection;boolean granted=false;
        try{
            check(guard);connection.call(registration);check(guard);
            JSONObject info=about(connection);check(guard);
            if(!offered(info)){progress.report(info,"");return;}
            progress.report(info,"Requesting control for this update…");
            JSONObject request=Protocol.json("op","control-request");if(proof!=null)request.put("controlProof",proof);
            check(guard);JSONObject control=connection.call(request);check(guard);
            long until=clock.now()+45000;
            while(!(granted=control.optBoolean("granted"))){
                if(!control.optBoolean("waiting")||clock.now()>=until)throw new IOException("Control was not granted");
                progress.report(info,"Waiting for the current controller to approve this update…");
                clock.pause();check(guard);control=connection.call(Protocol.json("op","control-state"));check(guard);
            }
            info=about(connection);check(guard);
            if(!offered(info)){progress.report(info,"");return;}
            progress.report(info,"Requesting the signed host update…");
            check(guard);connection.call(Protocol.json("op","update-host"));
            progress.report(Protocol.json("queued",true,"version",info.optString("version")),"");
        }finally{
            if(granted)try{connection.call(Protocol.json("op","control-release"));}catch(Exception ignored){}
            try{connection.close();}catch(Exception ignored){}wire=null;
        }
    }
}
