package com.bird.watcher;

import java.io.IOException;
import java.time.OffsetDateTime;
import org.json.*;

/** Admin metadata only. Never opens a Host connection, acquires control or retries a mutation. */
final class MachineManagement {
    interface Guard { boolean current(); boolean visible(); }
    interface Wire { JSONObject call(JSONObject command)throws Exception; }
    interface Events { void emit(String type,JSONObject data); }
    static final class HttpFailure extends IOException {
        final int status;HttpFailure(int status){super("Nest rejected the management request");this.status=status;}
    }
    static String operation(String action){
        switch(action){
            case "management-read":return "read";
            case "management-card":return "card";
            case "management-approve":return "approve";
            case "management-deny":return "deny";
            case "management-user-add":return "user-add";
            case "management-user-remove":return "user-remove";
            default:throw new IllegalArgumentException("Unknown machine management action");
        }
    }
    static boolean mutation(String action){return action!=null&&!action.equals("management-read")&&!action.equals("management-card");}
    static boolean rejected(int status){return status==400||status==401||status==403||status==404||status==409;}
    static String text(Object value,int max){
        if(!(value instanceof String))throw new IllegalArgumentException("Invalid management metadata");
        String text=(String)value;if(text.isEmpty()||text.length()>max)throw new IllegalArgumentException("Invalid management metadata");
        for(int i=0;i<text.length();i++)if(Character.isISOControl(text.charAt(i)))throw new IllegalArgumentException("Invalid management metadata");
        return text;
    }
    static String host(Object value){return text(value,128);}
    static String username(Object value){String name=text(value,32);if(!name.matches("[A-Za-z0-9][A-Za-z0-9._-]{2,31}"))throw new IllegalArgumentException("Choose an existing Nest account");return name;}
    static String revision(Object value){String revision=text(value,64);if(!revision.matches("[A-F0-9]{64}"))throw new IllegalArgumentException("Refresh and review the current target");return revision;}
    static String pendingId(Object value){
        String id=text(value,36);if(id.matches("(?i)[0-9a-f]{32}"))id=id.substring(0,8)+"-"+id.substring(8,12)+"-"+id.substring(12,16)+"-"+id.substring(16,20)+"-"+id.substring(20);
        return WorkspaceFeedPolicy.uuid(id).replace("-","");
    }
    static JSONObject command(String action,JSONObject query)throws Exception{
        String op=operation(action);JSONObject body=new JSONObject().put("op",op);
        if(op.equals("card")||op.equals("user-add")||op.equals("user-remove"))body.put("hostId",host(query.opt("hostId")));
        if(op.equals("approve")||op.equals("deny"))body.put("requestId",pendingId(query.opt("requestId")));
        if(mutation(action))body.put("expectedRevision",revision(query.opt("expectedRevision")));
        if(op.equals("user-add")||op.equals("user-remove"))body.put("username",username(query.opt("username")));
        return new JSONObject().put("op","machine-management").put("machineManagement",body);
    }
    static void run(String action,JSONObject query,String role,Guard guard,Wire wire,Events events){
        String request="";boolean attempted=false,mutating=mutation(action);
        try{
            if(!guard.current())return;
            request=WorkspaceFeedPolicy.uuid(query.optString("request"));
            if(!"Admin".equals(role))throw new IllegalArgumentException("Machine management requires an administrator account");
            JSONObject command=command(action,query);
            if(!guard.current()||!mutating&&!guard.visible())return;
            attempted=true;
            JSONObject reply=wire.call(command);
            if(!guard.current()||!mutating&&!guard.visible())return;
            JSONObject data=project(reply.optJSONObject("machineManagement"));
            if(action.equals("management-card")||action.equals("management-user-add")||action.equals("management-user-remove")){
                JSONObject selected=data.optJSONObject("card");
                if(selected==null||!query.optString("hostId").equals(selected.optString("id")))throw new IOException("Unexpected management card");
            }
            String kind=action.equals("management-read")?"list":action.equals("management-card")?"card":"mutation";
            events.emit("management-result",new JSONObject().put("request",request).put("action",action).put("kind",kind).put("data",data));
        }catch(Exception failure){
            if(!guard.current())return;
            int status=failure instanceof HttpFailure?((HttpFailure)failure).status:0;
            boolean definite=!attempted||rejected(status),uncertain=mutating&&!definite;
            String message;
            if(uncertain)message="Nest did not confirm this change. Refresh and inspect the exact machine or request before another action. No automatic retry was made.";
            else if(status==401)message="Sign in to Nest again to manage machines.";
            else if(!"Admin".equals(role))message="Machine management requires an administrator account.";
            else if(status==403)message="Nest rejected this action under the current machine or account permissions. Refresh and review the selected account and machine.";
            else if(status==404)message="This machine, account or pending request is unavailable. Refresh before acting.";
            else if(status==409)message="This machine or request changed. Refresh and review it again.";
            else if(definite)message="The management request was rejected. Refresh and choose the exact current target.";
            else message="Could not refresh machine management. Try again when connected.";
            try{events.emit("management-error",new JSONObject().put("request",request).put("action",action).put("rejected",definite).put("uncertain",uncertain).put("message",message));}catch(Exception ignored){}
        }
    }
    static JSONObject project(JSONObject raw)throws Exception{
        if(raw==null)throw new IOException("Missing management response");
        JSONObject clean=new JSONObject().put("machines",cards(raw.optJSONArray("machines"))).put("requests",pending(raw.optJSONArray("requests"))).put("users",users(raw.optJSONArray("users"),false));
        JSONObject card=raw.optJSONObject("card");if(card!=null)clean.put("card",card(card));
        return clean;
    }
    private static JSONArray cards(JSONArray raw)throws Exception{
        requireArray(raw,1024);JSONArray clean=new JSONArray();for(int i=0;i<raw.length();i++)clean.put(card(raw.optJSONObject(i)));return clean;
    }
    private static JSONObject card(JSONObject raw)throws Exception{
        if(raw==null)throw new IOException("Invalid machine card");
        JSONObject clean=new JSONObject().put("id",host(raw.opt("id"))).put("name",text(raw.opt("name"),80)).put("kind",raw.isNull("kind")?JSONObject.NULL:text(raw.opt("kind"),32)).put("revision",revision(raw.opt("revision")))
            .put("users",users(raw.optJSONArray("users"),true));
        for(String key:new String[]{"online","registered","reviewRequired","notForCodex","allowed","canGrant"})clean.put(key,bool(raw,key));
        date(raw,clean,"enrolledAt",true);date(raw,clean,"lastCheckIn",true);
        optionalText(raw,clean,"hostVersion",128);optionalText(raw,clean,"hostBuild",160);
        return clean;
    }
    private static JSONArray pending(JSONArray raw)throws Exception{
        requireArray(raw,1024);JSONArray clean=new JSONArray();
        for(int i=0;i<raw.length();i++){
            JSONObject item=raw.optJSONObject(i);if(item==null)throw new IOException("Invalid pending request");
            JSONObject row=new JSONObject().put("id",pendingId(item.opt("id"))).put("name",text(item.opt("name"),80)).put("kind",text(item.opt("kind"),32)).put("revision",revision(item.opt("revision")));
            date(item,row,"expires",false);clean.put(row);
        }return clean;
    }
    private static JSONArray users(JSONArray raw,boolean assigned)throws Exception{
        requireArray(raw,2048);JSONArray clean=new JSONArray();
        for(int i=0;i<raw.length();i++){
            JSONObject item=raw.optJSONObject(i);if(item==null)throw new IOException("Invalid account metadata");
            String role=text(item.opt("role"),16);if(!role.equals("Admin")&&!role.equals("User")&&!role.equals("Codex"))throw new IOException("Invalid account role");
            JSONObject row=new JSONObject().put("username",username(item.opt("username"))).put("role",role);
            if(assigned){
                for(String key:new String[]{"inherited","removable","effective"})row.put(key,bool(item,key));
                String access=text(item.opt("accessKind"),16);
                if(!access.equals("admin")&&!access.equals("managed")&&!access.equals("legacy"))throw new IOException("Invalid access metadata");
                row.put("accessKind",access);
            }
            clean.put(row);
        }return clean;
    }
    private static boolean bool(JSONObject raw,String key)throws Exception{Object value=raw.opt(key);if(!(value instanceof Boolean))throw new IOException("Invalid management flag");return (Boolean)value;}
    private static void requireArray(JSONArray raw,int limit)throws Exception{if(raw==null||raw.length()>limit)throw new IOException("Missing or oversized management data");}
    private static void optionalText(JSONObject raw,JSONObject clean,String key,int limit)throws Exception{if(!raw.isNull(key))clean.put(key,text(raw.opt(key),limit));}
    private static void date(JSONObject raw,JSONObject clean,String key,boolean nullable)throws Exception{
        if(raw.isNull(key)){if(!nullable)throw new IOException("Missing management timestamp");clean.put(key,JSONObject.NULL);return;}
        String value=text(raw.opt(key),80);OffsetDateTime.parse(value);clean.put(key,value);
    }
    private MachineManagement(){}
}
