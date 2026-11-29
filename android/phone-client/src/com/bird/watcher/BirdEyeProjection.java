package com.bird.watcher;

import java.util.HashMap;
import java.util.HashSet;
import java.util.Map;
import java.util.Set;
import java.util.function.LongSupplier;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/** Authorized public observations only. Publishing a cached row never renews receipt. */
final class BirdEyeProjection {
    private static final class Observation {
        final JSONObject fields=new JSONObject();Presence catalogPresence,wirePresence;
        long authorization;Boolean inventoryOnline;boolean wireOnline;
    }
    private static final class Presence {final JSONObject data;final long receipt,revision;final String source;Presence(JSONObject data,long receipt,long revision,String source){this.data=data;this.receipt=receipt;this.revision=revision;this.source=source;}}
    private final Map<String,Observation> observations=new HashMap<>();
    private final LongSupplier clock;private long sequence,authorizationSequence;
    BirdEyeProjection(LongSupplier clock){this.clock=clock;}
    synchronized void reset(){observations.clear();}
    synchronized long epoch(String id){Observation row=observations.get(id);return row==null?-1:row.authorization;}
    private Observation obtain(String id){Observation row=observations.get(id);if(row==null){row=new Observation();row.authorization=++authorizationSequence;observations.put(id,row);}return row;}
    private static void put(JSONObject target,String key,Object value){try{target.put(key,value);}catch(JSONException e){throw new IllegalArgumentException(e);}}
    private static void copy(JSONObject source,JSONObject target,String...keys){for(String key:keys)if(source.has(key)){Object value=source.opt(key);if(value instanceof String||value instanceof Boolean||value instanceof Number||value==JSONObject.NULL)put(target,key,value);}}
    private static JSONObject viewer(JSONObject source){
        if(source==null)return null;JSONObject result=new JSONObject();
        copy(source,result,"id","name","verified","controlling","clientKind","agentThread","version","interactionPlatform");return result;
    }
    private static JSONObject presence(JSONObject source){
        JSONObject result=new JSONObject();
        if(source.has("viewers")){JSONArray input=source.optJSONArray("viewers");if(input!=null){JSONArray output=new JSONArray();for(int i=0;i<input.length();i++){JSONObject item=viewer(input.optJSONObject(i));output.put(item==null?new JSONObject():item);}put(result,"viewers",output);}}
        if(source.has("controller"))put(result,"controller",source.isNull("controller")?JSONObject.NULL:viewer(source.optJSONObject("controller")));
        if(source.has("activity")){JSONObject input=source.optJSONObject("activity"),activity=null;if(input!=null){activity=new JSONObject();copy(input,activity,"at","connected","persistent","transferring");put(activity,"actor",viewer(input.optJSONObject("actor")));}put(result,"activity",activity==null?JSONObject.NULL:activity);}
        return result;
    }
    private static JSONArray recentTriggers(JSONArray source){
        return recentTriggers(source,false);
    }
    static JSONArray recentCodexTriggers(JSONArray source){
        return recentTriggers(source,true);
    }
    private static JSONArray recentTriggers(JSONArray source,boolean toolsOnly){
        if(source==null)return null;JSONArray result=new JSONArray();
        for(int i=0;i<source.length()&&result.length()<(toolsOnly?50:10);i++){JSONObject event=source.optJSONObject(i);if(event==null)continue;String kind=event.optString("kind"),at=event.optString("at");
            if(!java.util.Arrays.asList("host-online","viewer-joined","transfer-started","codex-connected","codex-activity","codex-tool","mcp-live-view","cli-live-view").contains(kind)||at.length()>80)continue;
            try{java.time.OffsetDateTime.parse(at);}catch(Exception invalid){continue;}
            boolean tool=kind.equals("codex-tool");String sourceKind=event.optString("source"),name=event.optString("tool"),id=event.optString("id");
            if(toolsOnly&&!tool)continue;
            if(tool&&(!(event.opt("source") instanceof String)||!(event.opt("tool") instanceof String)||!(event.opt("id") instanceof String)||!java.util.Arrays.asList("mcp","cli").contains(sourceKind)||!name.matches("[a-zA-Z][a-zA-Z0-9_.-]{0,79}")||!id.replace("-","").matches("[a-fA-F0-9]{32}")))continue;
            JSONObject item=new JSONObject();put(item,"kind",kind);put(item,"at",at);JSONObject actor=viewer(event.optJSONObject("actor"));if(actor!=null)put(item,"actor",actor);
            if(tool){put(item,"source",sourceKind);put(item,"tool",name);put(item,"id",id);if(event.opt("machineName") instanceof String)put(item,"machineName",event.opt("machineName"));}result.put(item);
        }return result;
    }
    private void observe(Observation row,JSONObject item,boolean connected){
        String previous=row.fields.optString("hostVersion");
        copy(item,row.fields,"hostVersion","hostBuild","lastCheckIn","allowed","reviewRequired","notForCodex");
        if(!connected){row.inventoryOnline=item.opt("online") instanceof Boolean?(Boolean)item.opt("online"):null;for(String key:new String[]{"allowed","reviewRequired","notForCodex"})if(!item.has(key))row.fields.remove(key);
            row.fields.remove("recentActivityAt");row.fields.remove("recentTriggers");copy(item,row.fields,"recentActivityAt");JSONArray recent=recentTriggers(item.optJSONArray("recentTriggers"));if(recent!=null)put(row.fields,"recentTriggers",recent);
            row.fields.remove("recentCodexTriggers");JSONArray codex=recentCodexTriggers(item.optJSONArray("recentCodexTriggers"));if(codex!=null)put(row.fields,"recentCodexTriggers",codex);
        }
        if(connected){row.wireOnline=true;if(item.opt("version") instanceof String)put(row.fields,"hostVersion",item.opt("version"));}
        String version=row.fields.optString("hostVersion");
        if(!item.has("hostBuild")&&!version.equals(previous)){int plus=version.indexOf('+');put(row.fields,"hostBuild",plus>=0&&plus<version.length()-1?version.substring(plus+1):JSONObject.NULL);}
        JSONObject raw=item.optJSONObject("presence");
        if(raw==null&&(item.has("viewers")||item.has("controller")||item.has("activity")))raw=item;
        Presence received=raw!=null&&(raw.has("viewers")||raw.has("controller")||raw.has("activity"))?new Presence(presence(raw),clock.getAsLong(),++sequence,connected?"wire":"catalog"):null;
        if(connected){if(received!=null)row.wirePresence=received;}else row.catalogPresence=received;
        // A pinned direct connection alone does not prove the same subnet. No LAN inference.
    }
    synchronized void receiveInventory(JSONArray items){
        Set<String> authorized=new HashSet<>();
        if(items!=null)for(int i=0;i<items.length();i++){JSONObject item=items.optJSONObject(i);if(item==null||item.optString("id").isEmpty())continue;String id=item.optString("id");authorized.add(id);observe(obtain(id),item,false);}
        observations.keySet().retainAll(authorized);
    }
    synchronized void receiveStatus(String id,JSONObject result,long expectedEpoch){Observation row=observations.get(id);if(row!=null&&row.authorization==expectedEpoch&&result!=null)observe(row,result,true);}
    synchronized void wireUnavailable(String id){Observation row=observations.get(id);if(row!=null){row.wireOnline=false;row.wirePresence=null;}}
    synchronized void writeFields(String id,JSONObject output){
        Observation row=observations.get(id);if(row==null)return;
        copy(row.fields,output,"hostVersion","hostBuild","lastCheckIn","recentActivityAt","allowed","reviewRequired","notForCodex");if(row.fields.has("recentTriggers"))put(output,"recentTriggers",row.fields.opt("recentTriggers"));
        if(row.fields.has("recentCodexTriggers"))put(output,"recentCodexTriggers",row.fields.opt("recentCodexTriggers"));
        put(output,"online",row.inventoryOnline!=null?row.inventoryOnline:row.wireOnline?Boolean.TRUE:JSONObject.NULL);
        Presence latest=row.catalogPresence;if(row.wirePresence!=null&&(latest==null||row.wirePresence.revision>latest.revision))latest=row.wirePresence;
        if(latest!=null){put(output,"presence",presence(latest.data));put(output,"presenceRevision",latest.source+":"+latest.revision);long now=clock.getAsLong();put(output,"presenceAgeMs",now>=latest.receipt?now-latest.receipt:JSONObject.NULL);}
        else{put(output,"presence",JSONObject.NULL);put(output,"presenceRevision",JSONObject.NULL);put(output,"presenceAgeMs",JSONObject.NULL);}
    }
    static JSONObject profileInventory(String id,JSONObject profile){
        JSONObject item=new JSONObject();put(item,"id",id);put(item,"name",profile.optString("name"));
        // list profiles may carry authorized observations; endpoint availability is not online proof.
        copy(profile,item,"online","hostVersion","hostBuild","lastCheckIn","recentActivityAt","allowed","reviewRequired","notForCodex");
        for(String key:new String[]{"presence","viewers","controller","activity","recentTriggers","recentCodexTriggers"})if(profile.has(key))put(item,key,profile.opt(key));return item;
    }
}
