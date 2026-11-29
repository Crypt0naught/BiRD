package com.bird.watcher;

import java.io.IOException;
import java.util.*;
import org.json.*;

/** Typed JSON shim, real production request/projection/dispatch flow; no phone or Nest is contacted. */
public final class MachineManagementCheck {
    static int checks;
    static final String REQUEST="00000000-0000-4000-8000-000000000001",PENDING="00000000000040008000000000000002",REV=String.join("",Collections.nCopies(64,"A"));
    static JSONObject j(Object... fields){JSONObject value=new JSONObject();for(int i=0;i<fields.length;i+=2)value.put((String)fields[i],fields[i+1]);return value;}
    static void check(boolean value,String name){if(!value)throw new AssertionError(name);checks++;System.out.println("PASS "+name);}
    interface Try {void run()throws Exception;}
    static void invalid(Try work,String name)throws Exception{try{work.run();throw new AssertionError(name);}catch(IllegalArgumentException|IOException expected){check(true,name);}}
    static JSONObject query(){return j("request",REQUEST,"hostId","exact-host","requestId",PENDING,"username","Alice.user","expectedRevision",REV,"op","delete-all","role","Admin","target","private-key");}
    static JSONObject user(){return j("username","Alice.user","role","User","inherited",false,"removable",true,"effective",true,"accessKind","managed","password","PRIVATE-CREDENTIAL");}
    static JSONObject card(){return j("id","exact-host","name","Machine fixture","kind","physical","online",true,"registered",true,"allowed",true,"canGrant",true,"reviewRequired",false,"notForCodex",false,"enrolledAt",JSONObject.NULL,"lastCheckIn","2026-11-13T10:00:00.1234567+00:00","revision",REV,"users",new JSONArray().put(user()),"hostVersion","1.0.70","hostBuild","fixture-build","token","PRIVATE-CREDENTIAL","endpoint",j("key","PRIVATE-CREDENTIAL"));}
    static JSONObject data(){return j("machines",new JSONArray().put(card()),"card",card(),"requests",new JSONArray().put(j("id",PENDING,"name","Pending fixture","kind","vm","expires","2026-11-13T10:00:00Z","revision",REV,"secret","PRIVATE-CREDENTIAL")),"users",new JSONArray().put(user()),"accounts",new JSONArray().put(j("token","PRIVATE-CREDENTIAL")));}
    static final class Guard implements MachineManagement.Guard {
        boolean current=true,visible=true;int calls;Runnable onCheck=()->{};
        public boolean current(){calls++;onCheck.run();return current;}
        public boolean visible(){return visible;}
    }
    static final class Wire implements MachineManagement.Wire {
        final List<JSONObject> calls=new ArrayList<>();JSONObject response=j("machineManagement",data());Exception failure;Runnable during=()->{};
        public JSONObject call(JSONObject command)throws Exception{calls.add(command);during.run();if(failure!=null)throw failure;return response;}
    }
    static final class Events implements MachineManagement.Events {
        final List<String> types=new ArrayList<>();final List<JSONObject> values=new ArrayList<>();
        public void emit(String type,JSONObject value){types.add(type);values.add(value);}
        JSONObject last(){return values.get(values.size()-1);}
    }
    static Events run(String action,JSONObject query,String role,Guard guard,Wire wire){Events events=new Events();MachineManagement.run(action,query,role,guard,wire,events);return events;}
    public static void main(String[] args)throws Exception{
        for(String action:new String[]{"management-read","management-card","management-approve","management-deny","management-user-add","management-user-remove"}){
            JSONObject command=MachineManagement.command(action,query()),body=command.optJSONObject("machineManagement");
            check(command.optString("op").equals("machine-management")&&body.optString("op").equals(action.substring(11)),"only the exact management operation is sent: "+action);
            check(!body.has("role")&&!body.has("target")&&!body.has("token")&&!body.has("sender"),"caller authority and private fields are not forwarded");
            if(action.equals("management-approve")||action.equals("management-deny"))check(body.optString("requestId").equals(PENDING)&&body.optString("expectedRevision").equals(REV)&&!body.has("hostId")&&!body.has("username"),"pending actions bind only exact pending ID plus revision");
            if(action.startsWith("management-user-"))check(body.optString("hostId").equals("exact-host")&&body.optString("username").equals("Alice.user")&&body.optString("expectedRevision").equals(REV)&&!body.has("requestId"),"grant action binds exact machine/account/revision");
        }
        check(MachineManagement.pendingId("00000000-0000-4000-8000-000000000002").equals(PENDING),"dashed pending IDs canonicalize to the server N-form");
        invalid(()->MachineManagement.command("management-erase",query()),"unknown operations are rejected locally");
        invalid(()->MachineManagement.command("management-approve",query().put("expectedRevision",REV.toLowerCase())),"opaque selected revision cannot be normalized or weakened");
        invalid(()->MachineManagement.command("management-deny",query().put("requestId","00000000000000000000000000000000")),"empty pending UUID cannot select a request");
        invalid(()->MachineManagement.command("management-card",query().put("hostId","host\nsecret")),"control characters cannot enter machine identity");
        invalid(()->MachineManagement.command("management-user-add",query().put("username","Alice user")),"only existing account syntax is accepted");
        for(String role:new String[]{"User","Codex","admin","",null}){Wire wire=new Wire();Events event=run("management-user-add",query(),role,new Guard(),wire);check(wire.calls.isEmpty()&&event.last().optBoolean("rejected")&&!event.last().optBoolean("uncertain"),"non-Admin cannot make a management request");}
        JSONObject safe=MachineManagement.project(data());
        check(!safe.toString().contains("PRIVATE-CREDENTIAL")&&!safe.has("accounts")&&!safe.optJSONObject("card").has("endpoint"),"safe projections exclude private accounts, credentials and connection endpoints at every level");
        check(safe.optJSONObject("card").optBoolean("canGrant")&&safe.optJSONObject("card").optBoolean("allowed")&&safe.optJSONObject("card").isNull("enrolledAt"),"safe card retains eligibility, inherited access and nullable metadata");
        check(MachineManagement.project(data().put("card",card().put("kind",JSONObject.NULL))).optJSONObject("card").isNull("kind"),"existing machines with an unreported kind retain nullable protocol metadata");
        for(String access:new String[]{"admin","managed","legacy"}){
            JSONObject row=MachineManagement.project(data().put("card",card().put("users",new JSONArray().put(user().put("accessKind",access))))).optJSONObject("card").optJSONArray("users").optJSONObject(0);
            check(row.optString("accessKind").equals(access),"exact server access kind survives safe projection: "+access);
        }
        check(!safe.optJSONArray("users").optJSONObject(0).has("accessKind"),"account chooser does not invent machine-specific access for unassigned accounts");
        invalid(()->MachineManagement.project(data().put("card",card().put("users",new JSONArray().put(user().put("accessKind","automatic-migration"))))),"unrecognized access metadata cannot imply migration or rotation semantics");
        JSONArray huge=new JSONArray();for(int i=0;i<1025;i++)huge.put(card());
        invalid(()->MachineManagement.project(data().put("machines",huge)),"catalog projection rejects oversized lists");
        invalid(()->MachineManagement.project(data().put("card",card().put("online","true"))),"projection rejects type-confused flags");
        Guard old=new Guard();old.current=false;Wire wire=new Wire();Events event=run("management-approve",query(),"Admin",old,wire);
        check(wire.calls.isEmpty()&&event.types.isEmpty(),"stale queued work after logout never reaches Nest or UI");
        Guard changed=new Guard();changed.onCheck=()->{if(changed.calls==2)changed.current=false;};wire=new Wire();event=run("management-approve",query(),"Admin",changed,wire);
        check(wire.calls.isEmpty()&&event.types.isEmpty(),"account replacement before dispatch discards a validated pending mutation");
        Guard switched=new Guard();wire=new Wire();wire.during=()->switched.current=false;event=run("management-user-add",query(),"Admin",switched,wire);
        check(wire.calls.size()==1&&event.types.isEmpty(),"an old account response cannot appear after sign-in or another Nest selection");
        Guard hidden=new Guard();hidden.visible=false;wire=new Wire();event=run("management-read",query(),"Admin",hidden,wire);
        check(wire.calls.isEmpty()&&event.types.isEmpty(),"hidden management screen cannot initiate a data read");
        Guard leaving=new Guard();wire=new Wire();wire.during=()->leaving.visible=false;event=run("management-read",query(),"Admin",leaving,wire);
        check(wire.calls.size()==1&&event.types.isEmpty(),"a read returning after navigation cannot publish stale cards");
        for(int status:new int[]{400,401,403,404,409}){wire=new Wire();wire.failure=new MachineManagement.HttpFailure(status);event=run("management-approve",query(),"Admin",new Guard(),wire);check(wire.calls.size()==1&&event.last().optBoolean("rejected")&&!event.last().optBoolean("uncertain"),"definitive HTTP rejection does not retry: "+status);}
        wire=new Wire();wire.failure=new MachineManagement.HttpFailure(403);event=run("management-user-add",query(),"Admin",new Guard(),wire);
        check(event.last().optString("message").contains("permissions")&&!event.last().optString("message").contains("requires an administrator"),"a valid Admin receives a permission rejection rather than an incorrect role requirement");
        wire=new Wire();event=run("management-user-add",query(),"User",new Guard(),wire);
        check(wire.calls.isEmpty()&&event.last().optString("message").contains("requires an administrator"),"local non-Admin role rejection retains the explicit administrator requirement");
        for(int status:new int[]{408,429,500,502,503}){wire=new Wire();wire.failure=new MachineManagement.HttpFailure(status);event=run("management-user-remove",query(),"Admin",new Guard(),wire);check(wire.calls.size()==1&&!event.last().optBoolean("rejected")&&event.last().optBoolean("uncertain"),"uncertain mutation remains inspection-only without automatic replay: "+status);}
        wire=new Wire();wire.failure=new IOException("PRIVATE-CREDENTIAL");event=run("management-deny",query(),"Admin",new Guard(),wire);
        check(wire.calls.size()==1&&event.last().optBoolean("uncertain")&&!event.last().toString().contains("PRIVATE-CREDENTIAL"),"transport failures cannot leak error text and never replay the change");
        wire=new Wire();wire.response=j("machineManagement",data().put("card",card().put("id","other-host")));event=run("management-user-add",query(),"Admin",new Guard(),wire);
        check(event.types.equals(Collections.singletonList("management-error"))&&event.last().optBoolean("uncertain"),"a different machine response cannot falsely confirm the selected grant");
        wire=new Wire();event=run("management-read",query(),"Admin",new Guard(),wire);
        check(event.last().optString("request").equals(REQUEST)&&event.last().optString("kind").equals("list")&&event.last().optString("action").equals("management-read"),"success keeps exact request correlation and safe list kind");
        check(!TabMediaPolicy.video(true,true,true,true,true,"machine-management"),"management navigation suspends hidden desktop video through existing media policy");
        System.out.println("Machine management checks passed: "+checks+"; typed JSON shim, no phone, Nest, credentials or live mutations.");
    }
}
