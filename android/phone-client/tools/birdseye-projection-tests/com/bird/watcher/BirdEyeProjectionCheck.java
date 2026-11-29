package com.bird.watcher;
import org.json.JSONArray;
import org.json.JSONObject;
public final class BirdEyeProjectionCheck {
 static int checks;static long now=1000;
 static void check(boolean ok,String name){if(!ok)throw new AssertionError(name);checks++;System.out.println("PASS "+name);}
 static JSONObject row(BirdEyeProjection p,String id){JSONObject output=new JSONObject();p.writeFields(id,output);return output;}
 static JSONObject item(String id){return new JSONObject().put("id",id).put("name","Fixture "+id);}
 static JSONArray list(JSONObject...items){JSONArray a=new JSONArray();for(JSONObject item:items)a.put(item);return a;}
 static void status(BirdEyeProjection p,String id,JSONObject result){p.receiveStatus(id,result,p.epoch(id));}
 static JSONObject actor(){return new JSONObject().put("id","viewer").put("name","Fixture user").put("version","0.1.10").put("clientKind","codex").put("agentThread","00000000-0000-4000-8000-000000000001").put("interactionPlatform","android").put("secret","DO_NOT_FORWARD");}
 static JSONObject presence(int count){JSONArray viewers=new JSONArray();for(int i=0;i<count;i++)viewers.put(actor());return new JSONObject().put("viewers",viewers).put("controller",JSONObject.NULL).put("activity",JSONObject.NULL);}
 public static void main(String[] args){
  BirdEyeProjection p=new BirdEyeProjection(()->now);
  JSONObject profile=new JSONObject().put("name","Fixture").put("endpoint",new JSONObject().put("token","DO_NOT_FORWARD"));
  JSONObject unknown=BirdEyeProjection.profileInventory("a",profile);p.receiveInventory(list(unknown));
  check(!unknown.has("online")&&!unknown.has("endpoint")&&row(p,"a").isNull("presenceRevision"),"A profile alone proves neither online nor presence and excludes endpoint credentials");
  JSONObject activity=new JSONObject().put("actor",actor()).put("connected",true).put("persistent",true).put("transferring",true).put("at","2026-11-08T00:00:00Z").put("secret","DO_NOT_FORWARD");
  JSONObject a=item("a").put("online",true).put("hostVersion","1.0.27+fixture").put("hostBuild","actual-build").put("lastCheckIn","reported-check-in").put("viewers",new JSONArray().put(actor())).put("controller",actor()).put("activity",activity);
  p.receiveInventory(list(a,item("b").put("online",false)));JSONObject fresh=row(p,"a");String revision=fresh.optString("presenceRevision");
  check(fresh.number("presenceAgeMs")==0&&fresh.optString("hostVersion").equals("1.0.27+fixture")&&fresh.optString("hostBuild").equals("actual-build")&&fresh.optString("lastCheckIn").equals("reported-check-in"),"Actual inventory receipt preserves reported version/build/check-in and monotonic age");
  check(!fresh.toString().contains("DO_NOT_FORWARD")&&fresh.optJSONObject("presence").optJSONArray("viewers").length()==1,"Projection forwards public participants without private extra fields");
  now+=21001;JSONObject stale=row(p,"a");check(stale.optString("presenceRevision").equals(revision)&&stale.number("presenceAgeMs")==21001,"Cached/video publication cannot renew receipt or hide stale age");
  status(p,"a",new JSONObject().put("version","1.0.28+actual").put("presence",presence(0)));JSONObject live=row(p,"a");
  check(!live.optString("presenceRevision").equals(revision)&&live.number("presenceAgeMs")==0&&live.optString("hostVersion").equals("1.0.28+actual"),"Authenticated status replaces only its real observation and receipt");
  check(live.optString("hostBuild").equals("actual"),"Fresh reported version replaces an unrelated old inventory build with its actual suffix");
  check(Boolean.FALSE.equals(row(p,"b").opt("online"))&&Boolean.TRUE.equals(live.opt("online")),"One connected host never implies unrelated hosts are online or offline");
  check(live.optJSONObject("presence").optJSONArray("viewers").length()==0&&live.optJSONObject("presence").isNull("controller"),"Explicit empty viewers and null controller remain known empty");
  String last=live.optString("presenceRevision");now+=700;status(p,"a",new JSONObject().put("version","legacy-host"));check(row(p,"a").number("presenceAgeMs")==700&&row(p,"a").optString("presenceRevision").equals(last),"Status lacking presence does not renew the previous wire observation");
  check(row(p,"a").isNull("hostBuild"),"Fresh version without a suffix cannot retain an unrelated old build");
  p.receiveInventory(list(item("a").put("online",false),item("b").put("online",false)));status(p,"a",new JSONObject().put("version","direct-host").put("presence",presence(1)));
  check(Boolean.FALSE.equals(row(p,"a").opt("online")),"Explicit Nest offline wins even over newer successful direct status");
  p.wireUnavailable("a");check(Boolean.FALSE.equals(row(p,"a").opt("online")),"Wire failure cannot overwrite explicit catalog offline");
  check(!row(p,"a").has("local")&&!row(p,"a").has("verifiedLAN"),"Route or account proof never fabricates verified LAN");
  profile.put("online",true).put("presence",presence(0));JSONObject authorized=BirdEyeProjection.profileInventory("c",profile);p.receiveInventory(list(authorized,item("d"),item("many")));
  check(row(p,"c").has("presenceRevision")&&Boolean.TRUE.equals(row(p,"c").opt("online")),"Non-admin returned observations are used without additional host probes");
  BirdEyeProjection assigned=new BirdEyeProjection(()->now);
  JSONObject enrichedProfile=new JSONObject().put("name","Assigned workstation").put("endpoint",new JSONObject().put("token","DO_NOT_FORWARD")).put("online",true).put("hostVersion","1.0.27+assigned").put("hostBuild","reported-build").put("lastCheckIn","2026-11-09T12:00:00Z").put("allowed",true).put("notForCodex",false).put("reviewRequired",false).put("viewers",new JSONArray().put(actor())).put("controller",actor()).put("activity",activity);
  JSONObject assignedInventory=BirdEyeProjection.profileInventory("enrolled-host",enrichedProfile);assigned.receiveInventory(list(assignedInventory));JSONObject assignedRow=row(assigned,"enrolled-host");
  check(assignedInventory.optString("id").equals("enrolled-host")&&!assignedInventory.has("endpoint")&&assignedRow.optString("hostVersion").equals("1.0.27+assigned")&&assignedRow.optString("hostBuild").equals("reported-build"),"Assigned-profile catalog metadata reaches the host row without opening a desktop or forwarding endpoint credentials");
  check(assignedRow.optString("lastCheckIn").equals("2026-11-09T12:00:00Z")&&Boolean.TRUE.equals(assignedRow.opt("online"))&&Boolean.TRUE.equals(assignedRow.opt("allowed")),"Assigned-profile catalog retains actual check-in and explicit authorized availability/access");
  JSONObject assignedPresence=assignedRow.optJSONObject("presence");
  check(assignedPresence.optJSONArray("viewers").length()==1&&assignedPresence.optJSONObject("controller").optString("id").equals("viewer")&&assignedPresence.optJSONObject("activity").optJSONObject("actor").optString("version").equals("0.1.10")&&!assignedRow.toString().contains("DO_NOT_FORWARD"),"Flat assigned-profile viewers/controller/activity retain public version details and scrub private fields");
  String assignedReceipt=assignedRow.optString("presenceRevision");now+=700;check(row(assigned,"enrolled-host").optString("presenceRevision").equals(assignedReceipt)&&row(assigned,"enrolled-host").number("presenceAgeMs")==700,"Cached assigned-profile catalog publication cannot renew the real receipt");
  enrichedProfile.put("online",false).put("viewers",JSONObject.NULL).put("controller",JSONObject.NULL).put("activity",JSONObject.NULL);assigned.receiveInventory(list(BirdEyeProjection.profileInventory("enrolled-host",enrichedProfile)));assignedRow=row(assigned,"enrolled-host");
  check(Boolean.FALSE.equals(assignedRow.opt("online"))&&assignedRow.optString("hostBuild").equals("reported-build")&&assignedRow.optString("lastCheckIn").equals("2026-11-09T12:00:00Z")&&assignedRow.optJSONObject("presence").optJSONArray("viewers")==null&&assignedRow.optJSONObject("presence").isNull("controller")&&assignedRow.optJSONObject("presence").isNull("activity"),"Offline assigned host keeps last reported metadata while stale participant details remain unavailable rather than zero");
  JSONObject unmanaged=new JSONObject().put("name","Saved profile").put("online",JSONObject.NULL).put("viewers",JSONObject.NULL).put("controller",JSONObject.NULL).put("activity",JSONObject.NULL);assigned.receiveInventory(list(BirdEyeProjection.profileInventory("unmanaged",unmanaged)));
  check(row(assigned,"unmanaged").isNull("online")&&!row(assigned,"unmanaged").has("hostVersion")&&row(assigned,"unmanaged").optJSONObject("presence").optJSONArray("viewers")==null,"Unmanaged or legacy nullable profile fields stay unknown and never fabricate host metadata or a zero viewer count");
  status(p,"d",new JSONObject().put("version","1.0.27+actual").put("presence",presence(1)));now+=400;p.wireUnavailable("d");
  check(row(p,"d").isNull("online")&&row(p,"d").isNull("presence")&&row(p,"d").isNull("presenceAgeMs"),"Regular-profile wire drop becomes unknown and clears its disconnected wire presence");
  JSONArray many=new JSONArray();for(int i=0;i<70;i++)many.put(i==69?"invalid viewer entry":actor());status(p,"many",new JSONObject().put("presence",new JSONObject().put("viewers",many)));
  check(row(p,"many").optJSONObject("presence").optJSONArray("viewers").length()==70,"Malformed viewer scrubbing retains the actual reported count above 64");
  now-=10;check(row(p,"many").isNull("presenceAgeMs"),"Future monotonic receipt stays unknown instead of becoming fresh zero");now+=10;
  // Every receiveInventory below is a complete actual authorized snapshot.
  BirdEyeProjection catalog=new BirdEyeProjection(()->now);
  catalog.receiveInventory(list(item("catalog").put("online",true).put("hostVersion","1+known").put("allowed",false).put("presence",presence(2))));
  catalog.receiveInventory(list(item("catalog")));
  check(row(catalog,"catalog").isNull("online")&&row(catalog,"catalog").isNull("presence")&&row(catalog,"catalog").isNull("presenceRevision"),"Known catalog true to profile-only snapshot replaces availability with unknown and clears catalog-only presence");
  check(!row(catalog,"catalog").has("allowed")&&row(catalog,"catalog").optString("hostVersion").equals("1+known"),"Visibility downgrade clears omitted access observations while retaining the authorized last version");
  catalog.receiveInventory(list(item("catalog").put("online",false)));catalog.receiveInventory(list(item("catalog").put("online",JSONObject.NULL)));
  check(row(catalog,"catalog").isNull("online"),"Explicit false to explicit null snapshot becomes unknown");
  status(catalog,"catalog",new JSONObject().put("version","wire+actual").put("presence",presence(1)));String wireRevision=row(catalog,"catalog").optString("presenceRevision");now+=300;
  catalog.receiveInventory(list(item("catalog")));
  check(Boolean.TRUE.equals(row(catalog,"catalog").opt("online"))&&row(catalog,"catalog").optString("presenceRevision").equals(wireRevision)&&row(catalog,"catalog").number("presenceAgeMs")==300,"Omitted catalog online permits real still-authorized wire availability and preserves its original receipt");
  catalog.receiveInventory(list(item("catalog").put("online",false)));catalog.receiveInventory(list(item("catalog")));
  check(Boolean.TRUE.equals(row(catalog,"catalog").opt("online")),"False to omitted catalog observation reveals actual current wire proof rather than retaining false");
  long oldAuthorization=catalog.epoch("catalog");catalog.receiveInventory(new JSONArray());
  check(!row(catalog,"catalog").has("hostVersion")&&!row(catalog,"catalog").has("presence"),"Removal prunes every catalog and wire observation including last metadata");
  catalog.receiveStatus("catalog",new JSONObject().put("version","old-inflight").put("presence",presence(2)),oldAuthorization);
  check(!row(catalog,"catalog").has("hostVersion"),"An old wire response cannot resurrect a removed ID");
  catalog.receiveInventory(list(item("catalog")));catalog.receiveStatus("catalog",new JSONObject().put("version","old-inflight").put("presence",presence(2)),oldAuthorization);
  check(row(catalog,"catalog").isNull("online")&&row(catalog,"catalog").isNull("presence")&&!row(catalog,"catalog").has("hostVersion"),"Profile-only reappearance starts unknown with no old metadata or presence, even after an old response");
  status(catalog,"catalog",new JSONObject().put("version","new+actual").put("presence",presence(1)));
  check(Boolean.TRUE.equals(row(catalog,"catalog").opt("online"))&&row(catalog,"catalog").optString("hostVersion").equals("new+actual"),"Only a subsequent newly authorized wire reply can repopulate reappeared metadata");
  long retained=catalog.epoch("catalog");catalog.receiveInventory(list(item("catalog"),item("other")));catalog.receiveInventory(list(item("catalog")));
  check(catalog.epoch("catalog")==retained&&!row(catalog,"catalog").isNull("presence"),"Unrelated removal preserves still-authorized wire ownership and real presence");
  BirdEyeProjection fallback=new BirdEyeProjection(()->now);fallback.receiveInventory(list(item("fallback")));status(fallback,"fallback",new JSONObject().put("presence",presence(1)));String originalWire=row(fallback,"fallback").optString("presenceRevision");now+=100;
  fallback.receiveInventory(list(item("fallback").put("online",true).put("presence",presence(2))));check(row(fallback,"fallback").optString("presenceRevision").startsWith("catalog:"),"Actual newer catalog presence has a source-tagged receipt distinct from wire");now+=100;
  fallback.receiveInventory(list(item("fallback").put("online",true)));check(row(fallback,"fallback").optString("presenceRevision").equals(originalWire)&&row(fallback,"fallback").number("presenceAgeMs")==200&&row(fallback,"fallback").optJSONObject("presence").optJSONArray("viewers").length()==1,"Catalog omission falls back to original authorized wire receipt without renewing its age");
  fallback.wireUnavailable("fallback");check(Boolean.TRUE.equals(row(fallback,"fallback").opt("online"))&&row(fallback,"fallback").isNull("presence"),"Catalog online cannot revive a disconnected wire-only presence");
  fallback.receiveInventory(list(item("fallback").put("online",true).put("presence",presence(3))));status(fallback,"fallback",new JSONObject().put("presence",presence(1)));fallback.wireUnavailable("fallback");check(row(fallback,"fallback").optString("presenceRevision").startsWith("catalog:")&&row(fallback,"fallback").optJSONObject("presence").optJSONArray("viewers").length()==3,"Wire disconnect preserves an independently observed actual catalog presence");
  long oldEpoch=catalog.epoch("catalog");catalog.reset();catalog.receiveInventory(list(item("catalog")));catalog.receiveStatus("catalog",new JSONObject().put("version","DO_NOT_FORWARD"),oldEpoch);
  check(!row(catalog,"catalog").has("hostVersion"),"Sign-out reset and fresh authorization reject prior-account replies");
  catalog.receiveInventory(null);check(!row(catalog,"catalog").has("online"),"Unavailable catalog snapshot cannot leave an old authorization cache behind");
  BirdEyeProjection history=new BirdEyeProjection(()->now);String at="2026-11-09T10:30:00Z";
  JSONArray triggers=new JSONArray().put(new JSONObject().put("kind","unknown").put("at",at)).put(new JSONObject().put("kind","codex-connected").put("at",at).put("actor",actor()).put("command","DO_NOT_FORWARD")).put(new JSONObject().put("kind","viewer-joined").put("at","2026-11-09T10:20:00Z")).put(new JSONObject().put("kind","host-online").put("at","2026-11-09T10:10:00Z"));
  for(int i=0;i<12;i++)triggers.put(new JSONObject().put("kind","host-online").put("at","2026-11-09T10:00:00Z"));
  JSONObject historyProfile=new JSONObject().put("name","History fixture").put("online",false).put("recentActivityAt",at).put("recentTriggers",triggers);history.receiveInventory(list(BirdEyeProjection.profileInventory("history",historyProfile)));JSONObject historyRow=row(history,"history");
  check(historyRow.optString("recentActivityAt").equals(at)&&historyRow.optJSONArray("recentTriggers").length()==10,"Authorized profile history reaches an offline row with its persisted server timestamp and the last ten typed triggers");
  check(historyRow.optJSONArray("recentTriggers").optJSONObject(0).optString("kind").equals("codex-connected")&&!historyRow.toString().contains("DO_NOT_FORWARD"),"Unknown trigger kinds and private actor/command fields cannot reach recent activity details");
  now+=3600000;check(row(history,"history").optString("recentActivityAt").equals(at)&&row(history,"history").optJSONArray("recentTriggers").length()==10,"Recorded history remains available an hour later without making old presence fresh");
  status(history,"history",new JSONObject().put("recentActivityAt","2099-01-01T00:00:00Z").put("recentTriggers",new JSONArray()).put("presence",presence(0)));
  check(row(history,"history").optString("recentActivityAt").equals(at)&&row(history,"history").optJSONArray("recentTriggers").length()==10,"A direct status or routine presence update cannot bump Nest ordering or overwrite authoritative history");
  history.receiveInventory(list(item("history").put("recentTriggers",new JSONArray().put(new JSONObject().put("kind","host-online").put("at","invalid time")))));
  check(!row(history,"history").has("recentActivityAt")&&row(history,"history").optJSONArray("recentTriggers").length()==0,"Missing recent timestamp and invalid event times stay unknown instead of fabricating recorded activity");
  history.receiveInventory(list(item("history")));check(!row(history,"history").has("recentTriggers"),"Legacy catalog snapshots omit unsupported history rather than reviving an old cached event list");
  JSONObject toolEvent=new JSONObject().put("kind","codex-tool").put("at","2026-11-09T10:30:00Z").put("source","mcp").put("tool","bird_snapshot").put("id","00000000-0000-4000-8000-000000000001").put("machineName","Build runner").put("token","DO_NOT_FORWARD");
  JSONArray toolHistory=BirdEyeProjection.recentCodexTriggers(new JSONArray().put(toolEvent).put(new JSONObject().put("kind","viewer-joined").put("at","2026-11-09T10:30:00Z")));
  check(toolHistory.length()==1&&toolHistory.optJSONObject(0).optString("tool").equals("bird_snapshot")&&toolHistory.optJSONObject(0).optString("machineName").equals("Build runner")&&!toolHistory.toString().contains("DO_NOT_FORWARD"),"Codex history forwards explicit tool and machine labels while excluding human events and private fields");
  toolEvent.put("tool","bird_snapshot --token DO_NOT_FORWARD");
  check(BirdEyeProjection.recentCodexTriggers(new JSONArray().put(toolEvent)).length()==0,"Codex history rejects raw command arguments as a tool identity");
  System.out.println("{\"checks\":"+checks+",\"passed\":true,\"deviceContacted\":false,\"fixtureClock\":true,\"productionProjectionExercised\":true}");
 }
}
