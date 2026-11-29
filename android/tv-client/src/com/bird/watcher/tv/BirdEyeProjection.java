package com.bird.watcher.tv;

import java.util.HashMap;
import java.util.Map;
import java.util.Set;
import java.util.HashSet;
import java.util.Collections;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/** Public catalog observations only. Call receive methods only for real replies;
 * cached UI/video publications use project and never change a receipt timestamp. */
final class BirdEyeProjection {
    private static final class Observation {
        JSONObject presence,wirePresence;
        String version,build,checkIn;
        long revision,received,wireRevision,wireReceived;
        boolean hostObserved;
    }
    private final Map<String,Observation> observations=new HashMap<>();
    private final Map<String,Long> incarnations=new HashMap<>();
    private long revision,epoch,nextIncarnation;
    synchronized long epoch(){return epoch;}
    synchronized long incarnation(String id){Long value=incarnations.get(id);return value==null?0:value;}
    synchronized void reset(){observations.clear();incarnations.clear();epoch++;}
    private Observation row(String id){Observation value=observations.get(id);if(value==null){value=new Observation();observations.put(id,value);}return value;}
    static JSONObject profileInventory(String id,JSONObject profile){
        JSONObject item=object("id",id,"name",profile.optString("name",id));
        for(String key:new String[]{"online","allowed","reviewRequired","notForCodex","hostVersion","hostBuild","lastCheckIn","recentActivityAt","recentTriggers","recentCodexTriggers","presence","viewers","controller","activity"})if(profile.has(key))put(item,key,profile.opt(key));
        return item;
    }
    synchronized boolean receiveInventory(JSONArray inventory,long elapsedReceipt,long expectedEpoch){
        return receiveInventory(inventory,elapsedReceipt,expectedEpoch,Collections.<String>emptySet());
    }
    synchronized boolean receiveInventory(JSONArray inventory,long elapsedReceipt,long expectedEpoch,Set<String> authorizedWires){
        if(expectedEpoch!=epoch||inventory==null||elapsedReceipt<0)return false;
        Set<String> present=new HashSet<>();
        for(int i=0;i<inventory.length();i++){
            JSONObject item=inventory.optJSONObject(i);if(item==null)continue;
            String id=item.optString("id");if(id.isEmpty())continue;present.add(id);if(!incarnations.containsKey(id))incarnations.put(id,++nextIncarnation);Observation value=row(id);
            if(!authorizedWires.contains(id)){value.wirePresence=null;value.hostObserved=false;}
            else if(elapsedReceipt<value.wireReceived||elapsedReceipt-value.wireReceived>20000)value.wirePresence=null;
            value.presence=null;
            metadata(value,item,"hostVersion","hostBuild");
            String checkIn=text(item,"lastCheckIn");if(checkIn!=null)value.checkIn=checkIn;
            JSONObject nested=item.optJSONObject("presence");
            if(nested!=null)receive(value,publicPresence(nested),elapsedReceipt);
            else if(item.has("viewers")||item.has("controller")||item.has("activity"))receive(value,publicPresence(item),elapsedReceipt);
        }observations.keySet().retainAll(present);incarnations.keySet().retainAll(present);return true;
    }
    synchronized boolean receiveStatus(String id,JSONObject status,long elapsedReceipt,long expectedEpoch,long expectedIncarnation){
        return expectedIncarnation>0&&expectedIncarnation==incarnation(id)&&receiveStatus(id,status,elapsedReceipt,expectedEpoch);
    }
    synchronized boolean receiveStatus(String id,JSONObject status,long elapsedReceipt,long expectedEpoch){
        if(expectedEpoch!=epoch||id==null||id.isEmpty()||status==null||elapsedReceipt<0)return false;
        Observation value=row(id);value.hostObserved=true;metadata(value,status,"version","build");
        String checkIn=text(status,"lastCheckIn");if(checkIn!=null)value.checkIn=checkIn;
        JSONObject presence=status.optJSONObject("presence");if(presence!=null)receiveWire(value,publicPresence(presence),elapsedReceipt);return true;
    }
    synchronized boolean receivePresence(String id,JSONObject presence,long elapsedReceipt,long expectedEpoch){
        if(expectedEpoch!=epoch||id==null||id.isEmpty()||presence==null||elapsedReceipt<0)return false;
        Observation value=row(id);value.hostObserved=true;receiveWire(value,publicPresence(presence),elapsedReceipt);return true;
    }
    synchronized boolean receivePresence(String id,JSONObject presence,long elapsedReceipt,long expectedEpoch,long expectedIncarnation){
        return expectedIncarnation>0&&expectedIncarnation==incarnation(id)&&receivePresence(id,presence,elapsedReceipt,expectedEpoch);
    }
    private void receive(Observation value,JSONObject presence,long stamp){value.presence=presence;value.received=stamp;value.revision=++revision;}
    private void receiveWire(Observation value,JSONObject presence,long stamp){value.wirePresence=presence;value.wireReceived=stamp;value.wireRevision=++revision;}
    private static void metadata(Observation value,JSONObject input,String versionKey,String buildKey){
        String version=text(input,versionKey),build=text(input,buildKey);
        if(version!=null){
            if(!version.equals(value.version))value.build=null;
            value.version=version;
            if(build==null&&version.indexOf('+')>=0)build=version.substring(version.indexOf('+')+1);
        }
        if(build!=null)value.build=build;
    }
    synchronized JSONObject wireFields(String id,boolean currentWire,long elapsedNow){
        JSONObject output=object("wirePresence",JSONObject.NULL,"wirePresenceRevision",JSONObject.NULL,"wirePresenceAgeMs",JSONObject.NULL);
        Observation value=observations.get(id);
        if(currentWire&&value!=null&&value.wirePresence!=null){
            put(output,"wirePresence",value.wirePresence);put(output,"wirePresenceRevision","wire:"+value.wireRevision);
            put(output,"wirePresenceAgeMs",elapsedNow>=value.wireReceived?elapsedNow-value.wireReceived:JSONObject.NULL);
        }return output;
    }
    synchronized JSONObject project(JSONObject inventory,boolean connected,String route,String problem,long elapsedNow){
        JSONObject item=new JSONObject();String id=inventory.optString("id");Observation value=observations.get(id);
        put(item,"id",id);put(item,"name",inventory.optString("name",id));put(item,"connected",connected);put(item,"route",route);
        Object online=inventory.opt("online");put(item,"online",online instanceof Boolean?online:connected&&value!=null&&value.hostObserved?Boolean.TRUE:JSONObject.NULL);
        for(String key:new String[]{"allowed","reviewRequired","notForCodex"})if(inventory.opt(key) instanceof Boolean)put(item,key,inventory.opt(key));
        String recentAt=text(inventory,"recentActivityAt");if(recentAt!=null)put(item,"recentActivityAt",recentAt);
        JSONArray recent=recentTriggers(inventory.optJSONArray("recentTriggers"));if(recent!=null)put(item,"recentTriggers",recent);
        JSONArray codex=recentCodexTriggers(inventory.optJSONArray("recentCodexTriggers"));if(codex!=null)put(item,"recentCodexTriggers",codex);
        if(value!=null){
            if(value.version!=null)put(item,"hostVersion",value.version);
            if(value.build!=null)put(item,"hostBuild",value.build);
            if(value.checkIn!=null)put(item,"lastCheckIn",value.checkIn);
            boolean wire=connected&&value.wirePresence!=null&&(value.presence==null||value.wireRevision>value.revision);
            JSONObject presence=wire?value.wirePresence:value.presence;long receipt=wire?value.wireReceived:value.received;
            if(presence!=null){
                put(item,"presence",presence);put(item,"presenceRevision",wire?"wire:"+value.wireRevision:"catalog:"+value.revision);
                put(item,"presenceAgeMs",elapsedNow>=receipt?elapsedNow-receipt:JSONObject.NULL);
            }
        }
        if(problem!=null&&!problem.isEmpty())put(item,"notice",object("kind",connected?"failed":"reconnecting","description",connected?"The viewer reported a connection problem.":"Connection interrupted. Waiting for the host to reconnect."));
        // Direct preference, saved endpoint and a TLS connection are not proof
        // of an identity-verified same-subnet route. No LAN claim is fabricated.
        return item;
    }
    static JSONObject publicPresence(JSONObject input){
        JSONObject output=new JSONObject();
        if(input.has("viewers")){
            JSONArray source=input.optJSONArray("viewers");
            if(source==null)put(output,"viewers",JSONObject.NULL);
            else{JSONArray viewers=new JSONArray();for(int i=0;i<source.length();i++)viewers.put(viewer(source.optJSONObject(i)));put(output,"viewers",viewers);}
        }
        if(input.has("controller")){JSONObject controller=input.optJSONObject("controller");put(output,"controller",controller==null?JSONObject.NULL:viewer(controller));}
        if(input.has("activity")){
            JSONObject source=input.optJSONObject("activity");
            if(source==null)put(output,"activity",JSONObject.NULL);
            else{JSONObject activity=new JSONObject();JSONObject actor=source.optJSONObject("actor");if(actor!=null)put(activity,"actor",viewer(actor));
                for(String key:new String[]{"connected","persistent","transferring"})if(source.opt(key) instanceof Boolean)put(activity,key,source.opt(key));
                String at=text(source,"at");if(at!=null)put(activity,"at",at);put(output,"activity",activity);}
        }
        return output;
    }
    private static JSONArray recentTriggers(JSONArray source){
        return recentTriggers(source,false);
    }
    static JSONArray recentCodexTriggers(JSONArray source){
        return recentTriggers(source,true);
    }
    private static JSONArray recentTriggers(JSONArray source,boolean toolsOnly){
        if(source==null)return null;JSONArray output=new JSONArray();
        for(int i=0;i<source.length()&&output.length()<(toolsOnly?50:10);i++){JSONObject event=source.optJSONObject(i);if(event==null)continue;String kind=event.optString("kind"),at=event.optString("at");
            if(!java.util.Arrays.asList("host-online","viewer-joined","transfer-started","codex-connected","codex-activity","codex-tool","mcp-live-view","cli-live-view").contains(kind)||at.length()>80)continue;
            try{java.time.OffsetDateTime.parse(at);}catch(Exception invalid){continue;}
            boolean tool=kind.equals("codex-tool");String sourceKind=event.optString("source"),name=event.optString("tool"),id=event.optString("id");
            if(toolsOnly&&!tool)continue;
            if(tool&&(!(event.opt("source") instanceof String)||!(event.opt("tool") instanceof String)||!(event.opt("id") instanceof String)||!java.util.Arrays.asList("mcp","cli").contains(sourceKind)||!name.matches("[a-zA-Z][a-zA-Z0-9_.-]{0,79}")||!id.replace("-","").matches("[a-fA-F0-9]{32}")))continue;
            JSONObject item=object("kind",kind,"at",at);if(event.optJSONObject("actor")!=null)put(item,"actor",viewer(event.optJSONObject("actor")));
            if(tool){put(item,"source",sourceKind);put(item,"tool",name);put(item,"id",id);String machine=text(event,"machineName");if(machine!=null)put(item,"machineName",machine);}output.put(item);
        }return output;
    }
    private static JSONObject viewer(JSONObject source){
        JSONObject output=new JSONObject();if(source==null)return output;
        for(String key:new String[]{"id","name","clientKind","agentThread","version","interactionPlatform"}){String value=text(source,key);if(value!=null)put(output,key,value);}
        for(String key:new String[]{"verified","controlling"})if(source.opt(key) instanceof Boolean)put(output,key,source.opt(key));return output;
    }
    private static String text(JSONObject value,String key){Object item=value.opt(key);return item instanceof String&&!((String)item).isEmpty()?(String)item:null;}
    static void put(JSONObject value,String key,Object item){try{value.put(key,item==null?JSONObject.NULL:item);}catch(JSONException error){throw new IllegalArgumentException("Invalid public catalog observation",error);}}
    static JSONObject object(Object... values){JSONObject result=new JSONObject();for(int i=0;i<values.length;i+=2)put(result,String.valueOf(values[i]),values[i+1]);return result;}
}
