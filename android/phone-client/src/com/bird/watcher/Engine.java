package com.bird.watcher;

import android.graphics.*;
import com.bird.watcher.media.AudioPlayback;
import com.bird.watcher.media.AudioPlayout;
import com.bird.watcher.media.MediaHubClient;
import com.bird.watcher.media.PublicTimeCheck;
import com.bird.watcher.link.LocalHostRoute;
import com.bird.watcher.link.TvPresentationLink;
import com.bird.watcher.link.NearbyTv;
import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.*;
import org.json.*;

final class Engine {
    interface Events {void event(String type,JSONObject data);void repaint();default void captureMode(Session session,ModeCaptureIntent.Ticket ticket){}default android.view.Surface videoSurface(){return null;}default boolean audioService(boolean active,String label,boolean force){return true;}}
    final Events events;final AuthStore auth;final ExecutorService work=Executors.newCachedThreadPool();
    final PhoneTvInstaller tvInstaller=new PhoneTvInstaller(this);
    final Map<String,JSONObject> profiles=new ConcurrentHashMap<>();
    final Map<String,Session> sessions=new ConcurrentHashMap<>();
    private final TvPresentationLink tvLink=new TvPresentationLink();
    private final Set<String> presentationOrder=new LinkedHashSet<>();
    private volatile boolean tvLinked;
    private volatile String castId="",castMachine="";
    private volatile boolean castLinked;
    private volatile boolean castPauseReady;
    private long castSeen;
    private JSONArray castTargets=new JSONArray();
    private NearbyTv.Discovery nearbyTvs;
    private volatile NearbyTv.Target nearbyCastTarget;
    volatile String relay="",token="",username="",role="",active="",screen="login",sessionExpires="";
    final Object authLock=new Object();long authEpoch;final ScheduledExecutorService deadlines=Executors.newSingleThreadScheduledExecutor();
    JSONArray inventory=new JSONArray();volatile JSONArray recentCodexTriggers=new JSONArray();final AtomicBoolean refreshQueued=new AtomicBoolean();
    volatile boolean keyboardVisible,visible=true;volatile double typingAspect=16,typingLeft,typingWidth=1;
    final ManualPreviewPreferences manualPreferences;
    final ForegroundSelection foreground=new ForegroundSelection();String latestUiToken="";
    final BirdEyeProjection birdEye=new BirdEyeProjection(android.os.SystemClock::elapsedRealtime);
    private long lastMachinesPublishMs;
    private final AtomicBoolean machinesFlushScheduled=new AtomicBoolean();
    private HostUpdateMaintenance hostMaintenance;private String hostMaintenanceId="";
    Engine(Events e,AuthStore auth){this(e,auth,null);}
    Engine(Events e,AuthStore auth,ManualPreviewPreferences preferences){events=e;this.auth=auth;manualPreferences=preferences;tvLink.watchCast(this::pollCast);}
    void discoverTvs(android.content.Context context){nearbyTvs=new NearbyTv.Discovery(context,()->tvLink.castAction(this::pollCast));}
    static final class NestFailure extends IOException {final int status;NestFailure(int status,String message){super(message);this.status=status;}}
    static final class Frame {final Bitmap bitmap;final int x,y,w,h;Frame(Bitmap b,int x,int y,int w,int h){bitmap=b;this.x=x;this.y=y;this.w=w;this.h=h;}}
    static final class Session {
        final String id;final long ownerEpoch;String name,route="",mediaRoute="",monitor="",problem="",agentId="";JSONObject endpoint,status=new JSONObject(),format=new JSONObject(),chat=new JSONObject(),proof;
        Protocol input;Video video;AudioPlayback audioWorker;int audioEpoch,audioFailures;long nextAudio;
        final AudioPlayout.SessionClock playoutClock=new AudioPlayout.SessionClock();
        volatile boolean connected,control,waiting,audio,audioPlaying,full,snapshot,streaming,manualZoom,controlPending,controlTarget;
        boolean presented;
        volatile boolean privateTyping;
        final AtomicBoolean activityReported=new AtomicBoolean();
        final AtomicBoolean checkingClocks=new AtomicBoolean();
        final ConnectionRecovery recovery=new ConnectionRecovery();
        final ModeCaptureIntent modeCapture=new ModeCaptureIntent();
        final AtomicInteger controlRevision=new AtomicInteger();final AtomicBoolean pollQueued=new AtomicBoolean(),directProbing=new AtomicBoolean();
        long nextDirectProbe;
        volatile long lastInputAt,lastRouteRefreshAt;
        volatile boolean dragging;
        volatile String lastDirectDiag="";
        double viewScale=1,viewX,viewY;
        volatile Frame frame,desktop,retained,window;
        volatile Boolean requestedFocus;volatile long focusedFrames;
        volatile Frame typingFrame;volatile int typingGeneration;volatile boolean typingStreaming;
        final ManualPreview manual=new ManualPreview();final SharedTypingFocus sharedTyping=new SharedTypingFocus();volatile Frame manualReference;
        final AutomaticTextFocus automaticFocus=new AutomaticTextFocus();long focusViewEpoch,focusTimer;
        volatile ManualPreview.Box manualCommitted;volatile int manualStarts;
        volatile JSONObject manualDiagnostic;
        double cursorX=200,cursorY=150,panX,panY;int failures,generation,inputEpoch,connectionEpoch;long frames,frameStart=System.currentTimeMillis(),lastFrame,latency;float fps;
        final ExecutorService commands=Executors.newSingleThreadExecutor();
        Session(String id,String name,JSONObject endpoint){this(id,name,endpoint,-1);}
        Session(String id,String name,JSONObject endpoint,long ownerEpoch){this.id=id;this.name=name;this.endpoint=endpoint;this.ownerEpoch=ownerEpoch;}
    }
    Session current(){return sessions.get(active);}
    void async(Runnable r){work.execute(r);}
    static final class Identity {final long epoch;final String relay,token;Identity(long e,String r,String t){epoch=e;relay=r;token=t;}}
    boolean sessionLive(){if(token.isEmpty()||sessionExpires.isEmpty())return false;try{return java.time.OffsetDateTime.parse(sessionExpires).toInstant().isAfter(java.time.Instant.now());}catch(Exception e){return false;}}
    Identity identity(){synchronized(authLock){return new Identity(authEpoch,relay,token);}}
    boolean same(Identity i){return authEpoch==i.epoch&&relay.equals(i.relay)&&token.equals(i.token);}
    void connectTv(String code){
        Identity who=identity();
        if(who.token.isEmpty()){events.event("tv-link",Protocol.json("state","closed","message","Sign in to Nest first."));return;}
        String normalized=code.trim().toUpperCase(Locale.ROOT);
        if(!normalized.matches("[A-HJ-NP-Z2-9]{8}")){events.event("tv-link",Protocol.json("state","closed","message","Enter the eight characters shown on the TV."));return;}
        tvLink.join(command->nest(who,command,5000),normalized,this::tvSelection,data->{synchronized(authLock){
            if(!same(who))return;
            boolean linked="linked".equals(data.optString("state"));
            if(linked!=tvLinked||!linked)events.event("tv-link",Protocol.json("state",linked?"linked":"closed","message",data.optString("message")));
            if(linked&&!tvLinked&&keyboardVisible&&current()!=null){
                Session s=current();closeSharedTyping(s);s.privateTyping=true;
            }
            tvLinked=linked;
            if(linked&&keyboardVisible&&current()!=null&&!current().typingStreaming)startTyping(current());
        }});
    }
    void disconnectTv(){tvLink.stop();}
    private void pollCast(){
        Identity who=identity();
        if(!visible||who.token.isEmpty())return;
        String id=castId,machine=castMachine;
        if(id.isEmpty()){publishNearbyTargets(who);return;}
        JSONObject payload=Protocol.json("id",id,"cast",Protocol.json("machine",machine,
            "paused",keyboardVisible&&active.equals(machine)));
        try{receiveCast(who,castRequest(who,"tv-nearby-cast-state",payload));}
        catch(Exception unavailable){
            synchronized(authLock){
                if(same(who)&&System.nanoTime()-castSeen>=TimeUnit.SECONDS.toNanos(12)){
                    clearCast();castTargets=nearbyTargets();
                    events.event("tv-cast",Protocol.json("state","closed","targets",castTargets));
                }
            }
        }
    }
    private JSONArray nearbyTargets(){return nearbyTvs==null?new JSONArray():nearbyTvs.targets();}
    private void publishNearbyTargets(Identity who){
        synchronized(authLock){
            if(!same(who)||!castId.isEmpty())return;
            JSONArray discovered=nearbyTargets();
            if(discovered.toString().equals(castTargets.toString()))return;
            castTargets=discovered;
            events.event("tv-cast",Protocol.json("state","closed","targets",castTargets));
        }
    }
    void castDesktop(String machine,String receiver){
        final Identity who;
        final Session requested;
        synchronized(authLock){
            who=identity();requested=sessions.get(machine);
            if(who.token.isEmpty()||!visible||requested==null||!requested.presented||requested.ownerEpoch!=who.epoch)return;
        }
        tvLink.castAction(()->{
            synchronized(authLock){if(!same(who)||!visible||sessions.get(machine)!=requested||!requested.presented)return;}
            try{
                UUID target=UUID.fromString(receiver);
                NearbyTv.Target local=nearbyCastTarget!=null&&nearbyCastTarget.id.equals(receiver)?nearbyCastTarget:
                    nearbyTvs==null?null:nearbyTvs.get(receiver);
                JSONObject data=Protocol.json("receiver",target.toString(),"machine",machine,"paused",keyboardVisible&&active.equals(machine));
                if(local==null)throw new IOException("That TV is no longer available on this network.");
                boolean first=nearbyCastTarget==null;
                data.put("receiverKey",local.key);
                if(first)data.put("senderKey",auth.castSenderKey());
                JSONObject payload=first?Protocol.json("cast",data):Protocol.json("id",castId,"cast",data);
                JSONObject response=castRequest(who,"tv-nearby-cast-start",payload);
                String id=response.optString("id");
                if(first){
                    try{deliverCast(who,local,id,response.getJSONObject("cast").getString("name"));}
                    catch(Exception failure){try{castRequest(who,"tv-nearby-cast-close",Protocol.json("id",id));}catch(Exception ignored){}throw failure;}
                }
                synchronized(authLock){if(!same(who))return;nearbyCastTarget=local;receiveCast(who,response);}
            }catch(Exception failure){synchronized(authLock){if(same(who))error("casting",failure);}}
        });
    }
    private void deliverCast(Identity who,NearbyTv.Target tv,String id,String desktop)throws Exception{
        try{tv.invite(id,who.relay,desktop);}
        catch(NearbyTv.InvitationUnavailable unavailable){
            JSONObject invitation=castRequest(who,"tv-nearby-cast-deliver",Protocol.json("id",id));
            if(!id.equals(invitation.optString("id")))throw unavailable;
        }
    }
    void stopCast(String id){
        if(id.isEmpty()||!id.equals(castId))return;
        Identity who=identity();
        tvLink.castAction(()->{
            try{receiveCast(who,castRequest(who,"tv-nearby-cast-close",Protocol.json("id",id)));pollCast();}
            catch(Exception failure){synchronized(authLock){if(same(who))error("disconnecting TV",failure);}}
        });
    }
    private JSONObject castRequest(Identity who,String op,JSONObject payload)throws Exception{
        return TvPresentationLink.castRequest(command->{
            if(op.equals("tv-nearby-cast-start"))command.put("relayUrl",who.relay);
            try{return nest(who,command,3500);}
            catch(NestFailure failure){
                if(failure.status==400&&"Unknown Nest operation.".equals(failure.getMessage()))
                    throw new IOException("Update Nest to link to a nearby TV.",failure);
                throw failure;
            }
        },op,payload);
    }
    private void receiveCast(Identity who,JSONObject response){
        synchronized(authLock){
            if(!same(who))return;
            castSeen=System.nanoTime();
            JSONObject cast=response.optJSONObject("cast");String status=response.optString("state");
            if("closed".equals(status))nearbyCastTarget=null;
            NearbyTv.Target selected=nearbyCastTarget;
            if(selected!=null)castTargets=new JSONArray().put(Protocol.json("id",selected.id,"name",selected.name));
            else castTargets=nearbyTargets();
            String machine="closed".equals(status)?"":cast.optString("machine");
            boolean newlySelected=!castMachine.equals(machine);
            boolean ready="linked".equals(status)&&cast.optBoolean("pauseReady");
            boolean newlyReady=ready&&!castPauseReady;
            castId=machine.isEmpty()?"":response.optString("id");
            castMachine=machine;
            castLinked="linked".equals(status)&&!machine.isEmpty();
            castPauseReady=ready;
            Session s=sessions.get(machine);
            if(!machine.isEmpty()&&(s==null||!s.presented)){stopCast(castId);return;}
            if(s!=null&&current()==s&&keyboardVisible){
                if(newlySelected&&!ready){closeSharedTyping(s);s.privateTyping=true;updatePrivateTyping(s);}
                if(newlyReady&&!tvLinked){s.privateTyping=false;startTyping(s);}
            }
            events.event("tv-cast",Protocol.json("id",castId,"state",status,"machine",castMachine,"targets",castTargets));
        }
    }
    private void clearCast(){castId="";castMachine="";castLinked=false;castPauseReady=false;nearbyCastTarget=null;castTargets=new JSONArray();}
    private JSONObject tvSelection(){synchronized(authLock){
        List<String> ids=new ArrayList<>();
        for(String id:presentationOrder){
            Session s=sessions.get(id);if(s!=null&&s.presented&&s.ownerEpoch==authEpoch&&ids.size()<32)ids.add(id);
        }
        if(!ids.contains(active)&&sessions.containsKey(active)&&sessions.get(active).presented&&ids.size()==32)ids.set(31,active);
        return Protocol.json("machines",new JSONArray(ids),"active",ids.contains(active)?active:"");
    }}
    JSONObject nest(Identity who,JSONObject command,int timeout)throws Exception{
        URI u=new URI(who.relay);String scheme=u.getScheme();if(!"wss".equals(scheme)&&!"ws".equals(scheme))throw new IOException("Enter a wss:// Nest address");if(scheme.equals("ws")&&!"127.0.0.1".equals(u.getHost())&&!"localhost".equals(u.getHost()))throw new IOException("Nest sign-in requires HTTPS");
        if(u.getUserInfo()!=null||u.getFragment()!=null||u.getQuery()!=null)throw new IOException("Invalid Nest address");
        URL url=new URI(scheme.equals("wss")?"https":"http",null,u.getHost(),u.getPort(),u.getPath(),null,null).toURL();HttpURLConnection c=(HttpURLConnection)url.openConnection();c.setInstanceFollowRedirects(false);c.setConnectTimeout(Math.min(8000,timeout));c.setReadTimeout(timeout);c.setRequestMethod("POST");c.setDoOutput(true);c.setRequestProperty("Content-Type","application/json");if(!who.token.isEmpty())c.setRequestProperty("Authorization","Bearer "+who.token);byte[] body=command.toString().getBytes(StandardCharsets.UTF_8);c.setFixedLengthStreamingMode(body.length);
        ScheduledFuture<?> deadline=deadlines.schedule(c::disconnect,timeout,TimeUnit.MILLISECONDS);
        try{c.getOutputStream().write(body);int code=c.getResponseCode();InputStream input=code<400?c.getInputStream():c.getErrorStream();JSONObject reply=new JSONObject(new String(read(input,4*1024*1024),StandardCharsets.UTF_8));if(code<200||code>=300)throw new NestFailure(code,reply.optString("error","Nest request failed ("+code+")"));return reply;}finally{deadline.cancel(false);c.disconnect();}
    }
    static byte[] read(InputStream in,int maximum)throws Exception{if(in==null)throw new IOException("Empty response");ByteArrayOutputStream out=new ByteArrayOutputStream();byte[] b=new byte[16384];int n;while((n=in.read(b))!=-1){if(out.size()+n>maximum)throw new IOException("Response too large");out.write(b,0,n);}return out.toByteArray();}
    void workspace(String action,JSONObject query){
        final Identity who=identity();final String request=query.optString("request"),kind=query.optString("kind"),op=action.equals("workspace-read")?WorkspaceFeedPolicy.readOperation(kind):action.equals("workspace-reply")?"message-reply":"message-reply-receipt";
        async(()->{try{
            synchronized(authLock){if(!same(who)||who.token.isEmpty())throw new IOException("Sign in to Nest first");if(op.endsWith("-feed")&&(!visible||!screen.equals(kind)))return;}
            WorkspaceFeedPolicy.uuid(request);
            JSONObject command=Protocol.json("op",op);
            if(op.equals("message-reply")){
                if(!WorkspaceFeedPolicy.human(role))throw new IllegalArgumentException("Sign in with your human Nest User or Admin account to reply");
                WorkspaceFeedPolicy.text(query.optString("text"));
                command.put("humanReply",Protocol.json("originalMessage",WorkspaceFeedPolicy.uuid(query.optString("originalMessage")),"recipient",WorkspaceFeedPolicy.uuid(query.optString("recipient")),"requestId",WorkspaceFeedPolicy.uuid(query.optString("requestId")),"text",query.getString("text")));
            }else if(op.equals("message-reply-receipt"))command.put("id",WorkspaceFeedPolicy.uuid(query.optString("requestId")));
            // Discard queued work after sign-out/account replacement. Nest remains
            // authoritative for identity, original-message visibility and job scope.
            synchronized(authLock){if(!same(who))return;}
            JSONObject response=nest(who,command,10000);
            synchronized(authLock){if(!same(who))return;JSONObject collaboration=response.optJSONObject("collaboration");
                if(op.endsWith("-feed")){
                    if(!visible||!screen.equals(kind))return;
                    JSONArray items=op.equals("message-feed")?(collaboration==null?null:collaboration.optJSONArray("messageFeed")):response.optJSONArray("recentCodexTriggers");
                    if(items==null)throw new IOException("Update Nest to use this workspace feed");
                    events.event("workspace-feed",Protocol.json("kind",kind,"request",request,"items",items));
                }else{
                    JSONObject receipt=collaboration==null?null:collaboration.optJSONObject("messageReceipt");
                    if(receipt==null||!query.optString("requestId").equalsIgnoreCase(receipt.optString("messageId")))throw new IOException("Nest did not confirm this send UUID. Check its receipt without resending");
                    events.event("workspace-receipt",Protocol.json("kind","birdbox","request",request,"receipt",receipt));
                }
            }
        }catch(Exception failure){synchronized(authLock){if(!same(who))return;
            boolean rejected=op.equals("message-reply")&&(failure instanceof IllegalArgumentException||failure instanceof NestFailure&&WorkspaceFeedPolicy.rejected(op,((NestFailure)failure).status));
            String message=failure instanceof NestFailure||failure instanceof IllegalArgumentException?failure.getMessage():op.endsWith("-feed")?"Could not refresh Nest. Try again when connected.":"Delivery is unconfirmed. Check the same send UUID without resending.";
            events.event("workspace-error",Protocol.json("kind",kind,"request",request,"message",message,"rejected",rejected));
        }}});
    }
    void management(String action,JSONObject query){
        final Identity who;final String managementRole;
        synchronized(authLock){who=identity();managementRole=role;}
        async(()->MachineManagement.run(action,query,managementRole,new MachineManagement.Guard(){
            public boolean current(){synchronized(authLock){return same(who);}}
            public boolean visible(){synchronized(authLock){return visible&&screen.equals("machine-management");}}
        },command->{
            synchronized(authLock){if(!same(who)||who.token.isEmpty())throw new IOException("Management session changed");}
            try{return nest(who,command,10000);}catch(NestFailure failure){throw new MachineManagement.HttpFailure(failure.status);}
        },(type,data)->{synchronized(authLock){if(same(who))events.event(type,data);}}));
    }
    void saveIdentity(){try{auth.save(relay,username,role,token,sessionExpires);}catch(Exception e){events.event("notice",Protocol.json("message","Signed in, but this phone could not save the session."));}}
    void login(String url,String user,String password){final long epoch;synchronized(authLock){tvLink.reset();tvLinked=false;clearCast();epoch=++authEpoch;foreground.cancel();}async(()->{try{
        String normalized=url.trim();if(!normalized.contains("://"))normalized="wss://"+normalized;URI u=new URI(normalized);if(u.getPath().isEmpty()||u.getPath().equals("/"))normalized=normalized.replaceAll("/+$","")+"/relay";
        JSONObject r=nest(new Identity(epoch,normalized,""),Protocol.json("op","login","username",user,"password",password),10000),login=r.getJSONObject("login");if(login.optBoolean("mustChange"))throw new IOException("Set a new password in your Windows Nest viewer before signing in here.");
        Identity who;
        synchronized(authLock){if(authEpoch!=epoch)return;for(String id:new ArrayList<>(sessions.keySet()))disconnect(id);profiles.clear();birdEye.reset();relay=normalized;token=login.getString("token");username=login.getString("username");role=login.optString("role","User");sessionExpires=login.optString("expires",r.optString("sessionExpires",""));saveIdentity();who=identity();}
        finishSignIn(who);
    }catch(Exception e){synchronized(authLock){if(authEpoch==epoch)error("login",e);}}});}
    void restoreLogin(){
        final long epoch;
        synchronized(authLock){tvLink.reset();tvLinked=false;clearCast();epoch=++authEpoch;foreground.cancel();}
        async(()->{
            Identity who;
            try{
                JSONObject saved=auth.load();if(saved==null)return;
                synchronized(authLock){
                    if(authEpoch!=epoch)return;
                    relay=saved.getString("relay");username=saved.getString("username");role=saved.optString("role","User");
                    token=saved.getString("token");sessionExpires=saved.optString("sessionExpires","");who=identity();
                    events.event("restoring",Protocol.json("url",relay,"username",username));
                }
            }catch(Exception e){
                synchronized(authLock){if(authEpoch==epoch)events.event("restoreFailed",Protocol.json("retry",true,"message","Could not read the saved Nest sign-in. Try again."));}
                return;
            }
            finishSignIn(who);
        });
    }
    private void finishSignIn(Identity who){
        Exception failure=null;
        try{refresh(who);}catch(Exception e){failure=e;}
        synchronized(authLock){
            if(!same(who))return;
            if(sessionRejected(failure)){reauthenticate();return;}
            events.event("signedIn",Protocol.json("username",username,"role",role));
            if(failure!=null)events.event("inventoryError",Protocol.json());
        }
    }
    private static boolean sessionRejected(Exception error){return error instanceof NestFailure&&((NestFailure)error).status==401;}
    // A server rejection ends live access. Only explicit sign-out clears the saved account.
    private void reauthenticate(){
        cancelHostUpdate();clearLiveSession();
        events.event("reauthRequired",Protocol.json("url",relay,"username",username,"message","Nest requires you to sign in again. Your account details are saved."));
    }
    private void clearLiveSession(){
        tvLink.reset();tvLinked=false;clearCast();authEpoch++;foreground.cancel();token="";sessionExpires="";profiles.clear();birdEye.reset();inventory=new JSONArray();recentCodexTriggers=new JSONArray();
        for(String id:new ArrayList<>(sessions.keySet()))disconnect(id);
    }
    void logout(){
        cancelHostUpdate();Identity old;
        synchronized(authLock){
            old=identity();
            try{auth.clear();}catch(IOException e){error("logout",e);return;}
            clearLiveSession();username="";role="";relay="";events.event("signedOut",Protocol.json("relay",auth.preferredRelay()));
        }
        async(()->{try{if(!old.token.isEmpty())nest(old,Protocol.json("op","logout"),3000);}catch(Exception ignored){}});
    }
    void refresh(Identity who)throws Exception{
        JSONObject r=nest(who,Protocol.json("op","list"),10000);String newRole=r.optString("role",role);Map<String,JSONObject> nextProfiles=new LinkedHashMap<>();JSONArray items=r.optJSONArray("profiles");if(items!=null)for(int i=0;i<items.length();i++){JSONObject p=items.getJSONObject(i),ep=p.getJSONObject("endpoint");JSONArray cloud=ep.optJSONArray("cloud");String id=cloud!=null&&cloud.length()>0?cloud.getJSONObject(0).getString("hostId"):p.getString("id");nextProfiles.put(id,p);}
        JSONObject catalog=newRole.equals("Admin")?nest(who,Protocol.json("op","admin-machines"),10000):r;JSONArray nextInventory;if(newRole.equals("Admin"))nextInventory=catalog.optJSONArray("inventory");else{nextInventory=new JSONArray();for(Map.Entry<String,JSONObject> p:nextProfiles.entrySet())nextInventory.put(BirdEyeProjection.profileInventory(p.getKey(),p.getValue()));}
        synchronized(authLock){if(!same(who))return;role=newRole;profiles.clear();profiles.putAll(nextProfiles);inventory=nextInventory;recentCodexTriggers=BirdEyeProjection.recentCodexTriggers(catalog.optJSONArray("recentCodexTriggers"));birdEye.receiveInventory(nextInventory);if(r.has("sessionExpires")&&!r.optString("sessionExpires").equals(sessionExpires)){sessionExpires=r.optString("sessionExpires",sessionExpires);saveIdentity();}publishMachines();}
    }
    String enrollmentHost(Session s,Identity who)throws Exception{return enrollmentHost(s.input,who);}
    String enrollmentHost(Protocol wire,Identity who)throws Exception{JSONObject challenge=wire==null?null:wire.hello.optJSONObject("controlChallenge");if(challenge==null)return null;URI signed=new URI(who.relay);if(signed.getHost()==null)return null;JSONArray enrollments=challenge.optJSONArray("enrollments");if(enrollments!=null)for(int i=0;i<enrollments.length();i++){JSONObject enrollment=enrollments.getJSONObject(i);URI candidate=new URI(enrollment.getString("url"));int signedPort=signed.getPort()>0?signed.getPort():(signed.getScheme().equals("wss")?443:80),candidatePort=candidate.getPort()>0?candidate.getPort():(candidate.getScheme().equals("wss")?443:80);if(signed.getHost().equalsIgnoreCase(candidate.getHost())&&signedPort==candidatePort)return enrollment.getString("hostId");}return null;}
    void sessionActivity(Session s){Identity who=identity();if(who.token.isEmpty()||!s.activityReported.compareAndSet(false,true))return;JSONObject profile=profiles.get(s.id);if(profile==null)return;final String profileId=profile.optString("id");async(()->{try{String host=enrollmentHost(s,who);if(host==null)return;JSONObject reply=nest(who,Protocol.json("op","session-activity","id",profileId,"hostId",host),3000);synchronized(authLock){if(same(who)&&reply.has("sessionExpires")){sessionExpires=reply.getString("sessionExpires");saveIdentity();}}}catch(Exception e){synchronized(authLock){if(same(who))events.event("notice",Protocol.json("message","Connected. Nest could not extend saved sign-in; its current expiry is unchanged."));}}});}
    void refreshVisible(boolean quiet){if(!refreshQueued.compareAndSet(false,true))return;Identity who=identity();async(()->{try{if(!who.token.isEmpty())refresh(who);}catch(Exception e){synchronized(authLock){if(!same(who))return;if(sessionRejected(e)){reauthenticate();return;}events.event("inventoryError",Protocol.json());if(!quiet)error("refresh",e);}}finally{refreshQueued.set(false);}});}
    void publishMachines(){synchronized(authLock){lastMachinesPublishMs=android.os.SystemClock.elapsedRealtime();JSONArray list=new JSONArray();JSONArray snapshot=inventory;if(snapshot!=null)for(int i=0;i<snapshot.length();i++){JSONObject m=snapshot.optJSONObject(i);if(m==null)continue;Session s=sessions.get(m.optString("id"));JSONObject item=Protocol.json("id",m.optString("id"),"name",m.optString("name"),"connected",s!=null&&s.connected,"route",s==null?"local-first":s.endpoint.optString("route","local-first"));birdEye.writeFields(m.optString("id"),item);for(String key:new String[]{"allowed","reviewRequired","notForCodex"})if(m.has(key))try{item.put(key,m.get(key));}catch(JSONException ignored){}list.put(item);}events.event("machines",Protocol.json("items",list,"recentCodexTriggers",recentCodexTriggers));}}
    private void publishMachinesThrottled(){
        long delayMs;
        synchronized(authLock){
            long minIntervalMs=("birds-eye".equals(screen)||"connections".equals(screen))?250L:1000L;
            long elapsed=android.os.SystemClock.elapsedRealtime()-lastMachinesPublishMs;
            if(elapsed>=minIntervalMs){publishMachines();return;}
            delayMs=Math.max(50L,minIntervalMs-elapsed);
        }
        if(!deadlines.isShutdown()&&machinesFlushScheduled.compareAndSet(false,true)){
            deadlines.schedule(()->{machinesFlushScheduled.set(false);publishMachines();},delayMs,TimeUnit.MILLISECONDS);
        }
    }
    Session obtain(String id,Identity who)throws Exception{
        JSONObject profile;boolean admin;
        synchronized(authLock){if(!same(who))throw new IOException("Sign-in changed");Session exists=sessions.get(id);if(exists!=null){if(exists.ownerEpoch!=who.epoch)throw new IOException("Session belongs to an earlier sign-in");return exists;}profile=profiles.get(id);admin=role.equals("Admin");}
        if(profile==null&&admin){JSONArray a=nest(who,Protocol.json("op","admin-connect","hostId",id),10000).getJSONArray("profiles");profile=a.getJSONObject(0);}
        synchronized(authLock){
            if(!same(who))throw new IOException("Sign-in changed");Session exists=sessions.get(id);if(exists!=null){if(exists.ownerEpoch!=who.epoch)throw new IOException("Session belongs to an earlier sign-in");return exists;}
            if(profile==null)throw new IOException("Nest has not granted access to this machine");profiles.put(id,profile);
            Session s=new Session(id,profile.optString("name",id),new JSONObject(profile.getJSONObject("endpoint").toString()),who.epoch);if(manualPreferences!=null)s.manual.restore(manualPreferences.load(relay,username,id));sessions.put(id,s);presentationOrder.add(id);return s;
        }
    }
    boolean openedEventCurrent(JSONObject data){synchronized(authLock){return latestUiToken.equals(data.optString("uiToken"))&&foreground.acknowledge(data.optString("id"),data.optString("screen"),data.optLong("selectionGeneration",-1),data.optString("uiToken"));}}
    boolean foregroundScreen(String id,String name,String uiToken,long acknowledgement){synchronized(authLock){
        if(acknowledgement>=0){if(!latestUiToken.equals(uiToken)||!foreground.acknowledge(id,name,acknowledgement,uiToken))return false;}
        else{latestUiToken=uiToken;foreground.foreground(id,name);}
        Session shown=sessions.get(id);boolean desktop=name.equals("desktop")||name.equals("chat");
        if(desktop&&(shown==null||shown.ownerEpoch!=authEpoch))return false;
        Session old=current();if(old!=null&&(old!=shown||!name.equals("desktop")))suspendTab(old);
        if(desktop)active=id;screen=name;return true;
    }}
    boolean displayedScreen(String id,String name,String uiToken){synchronized(authLock){if(!latestUiToken.equals(uiToken)||!screen.equals(name))return false;Session shown=sessions.get(id);return !(name.equals("desktop")||name.equals("chat"))||active.equals(id)&&shown!=null&&shown.ownerEpoch==authEpoch;}}
    void reconcileScreen(String id,String name,String uiToken){synchronized(authLock){if(!displayedScreen(id,name,uiToken))return;keyboardVisible=false;Session shown=sessions.get(id);if(shown!=null&&shown.ownerEpoch==authEpoch){stopTyping(shown);if(name.equals("desktop"))startVideo(shown);else stopVideo(shown);}}}
    void select(String id,String newScreen){select(id,newScreen,"");}
    void select(String id,String newScreen,String uiToken){
        final Identity selected;final ForegroundSelection.Ticket ticket;
        synchronized(authLock){selected=identity();latestUiToken=uiToken;ticket=foreground.begin(id,newScreen,uiToken);Session old=current();if(old!=null&&(!old.id.equals(id)||!newScreen.equals("desktop")))suspendTab(old);}
        async(()->{try{
            synchronized(authLock){if(!same(selected)||!foreground.owns(ticket))return;}
            Session s=obtain(id,selected);connect(s,ticket);
            synchronized(authLock){
                if(!same(selected)||!foreground.owns(ticket,id,newScreen)||sessions.get(s.id)!=s||!s.connected||s.input==null)return;
                foreground.commit(ticket,()->{active=id;screen=newScreen;publishMachines();events.event("opened",Protocol.json("id",id,"name",s.name,"screen",newScreen,"selectionGeneration",ticket.generation,"uiToken",ticket.uiToken));if(newScreen.equals("desktop"))startVideo(s);else readChat(s,ticket);state(s);});
            }
        }catch(Exception e){synchronized(authLock){if(same(selected)&&foreground.owns(ticket))error("connect",e);}}});
    }
    void connect(Session s)throws Exception{connect(s,null);}
    void connect(Session s,ForegroundSelection.Ticket ticket)throws Exception{s.recovery.cancel();connect(s,ticket,null);}
    synchronized void connect(Session s,ForegroundSelection.Ticket ticket,ConnectionRecovery.Context recovery)throws Exception{
        final Identity connecting;
        synchronized(authLock){connecting=identity();if(s.ownerEpoch!=connecting.epoch||sessions.get(s.id)!=s||ticket!=null&&!foreground.owns(ticket)||recovery!=null&&!recovery.current())throw new IOException("Connection changed");}
        if(s.connected&&s.input!=null){try{call(s,Protocol.json("op","control-state"));return;}catch(Protocol.RemoteFailure e){throw e;}catch(Exception e){dropWire(s,e);}}
        Protocol wire=Protocol.open(endpointWithHints(s,s.endpoint));
        try{
            synchronized(authLock){if(!same(connecting)||s.ownerEpoch!=connecting.epoch||sessions.get(s.id)!=s||ticket!=null&&!foreground.owns(ticket)||recovery!=null&&!recovery.current())throw new IOException("Connection changed");s.input=wire;s.route=wire.route;s.proof=null;}
            android.util.Log.i("BiRDRoute","["+s.name+"] connected route="+wire.route+" target="+wire.directHost());
            try{refreshProof(s);}catch(Protocol.RemoteFailure ignored){}call(s,Protocol.json("op","viewer-register","text",username+" · BiRD Watcher","clientVersion",BuildConfig.VERSION_NAME));JSONObject status=call(s,Protocol.json("op","status"));
            synchronized(authLock){
                if(!same(connecting)||s.ownerEpoch!=connecting.epoch||sessions.get(s.id)!=s||s.input!=wire||ticket!=null&&!foreground.owns(ticket)||recovery!=null&&!recovery.current())throw new IOException("Connection changed before activation");
                s.status=status;JSONObject bounds=status.optJSONObject("display");if(bounds!=null){s.cursorX=bounds.optInt("x")+bounds.optInt("width")/2.0;s.cursorY=bounds.optInt("y")+bounds.optInt("height")/2.0;}
                s.connected=true;s.presented=true;s.problem="";s.connectionEpoch++;s.playoutClock.reset();s.automaticFocus.connect(s.connectionEpoch);clearTextFocus(s);sessionActivity(s);poll(s);startAudio(s);
            }
        }catch(Exception e){try{wire.close();}catch(Exception ignored){}synchronized(authLock){if(s.input==wire){s.input=null;s.connected=false;if(sessions.get(s.id)==s)birdEye.wireUnavailable(s.id);}}throw e;}
    }
    void refreshProof(Session s)throws Protocol.RemoteFailure{
        final Identity who;final Protocol wire;final int connection;final long authorization;final JSONObject challenge;final String hostId,nonce;
        try{
            synchronized(authLock){
                who=identity();
                if(s.ownerEpoch!=who.epoch||sessions.get(s.id)!=s||s.input==null)throw new IOException("Connection changed before account verification");
                wire=s.input;connection=s.connectionEpoch;authorization=birdEye.epoch(s.id);
                if(authorization<0)throw new IOException("Machine is no longer in the authorized catalog");
                challenge=wire.hello.optJSONObject("controlChallenge");if(challenge==null||who.relay.isEmpty()||who.token.isEmpty())return;
                URI signedNest=new URI(who.relay);String enrolledHost=null;JSONArray enrollments=challenge.optJSONArray("enrollments");
                if(enrollments!=null)for(int i=0;i<enrollments.length();i++){JSONObject enrollment=enrollments.getJSONObject(i);URI candidate=new URI(enrollment.getString("url"));
                    int signedPort=signedNest.getPort()>0?signedNest.getPort():(signedNest.getScheme().equals("wss")?443:80),candidatePort=candidate.getPort()>0?candidate.getPort():(candidate.getScheme().equals("wss")?443:80);
                    if(signedNest.getHost().equalsIgnoreCase(candidate.getHost())&&signedPort==candidatePort){enrolledHost=enrollment.getString("hostId");break;}}
                if(enrolledHost==null)throw new IOException("This host is not enrolled in the signed-in Nest");
                hostId=enrolledHost;nonce=challenge.getString("nonce");s.proof=null;
            }
            JSONObject proof=nest(who,Protocol.json("op","control-proof","hostId",hostId,"challenge",nonce),10000).optJSONObject("controlProof");
            if(proof==null)throw new IOException("Nest returned no account proof");
            synchronized(authLock){
                if(!same(who)||s.ownerEpoch!=who.epoch||sessions.get(s.id)!=s||s.input!=wire||s.connectionEpoch!=connection||birdEye.epoch(s.id)!=authorization||wire.hello.optJSONObject("controlChallenge")!=challenge||!nonce.equals(challenge.optString("nonce")))throw new IOException("Connection changed before account proof arrived");
                s.proof=proof;
            }
        }catch(Exception e){throw new Protocol.RemoteFailure("Nest could not verify your account for control. Sign in again: "+e.getMessage());}
    }
    void dropWire(Session s,Exception failure){dropWire(s,failure,s.connectionEpoch);}
    void dropWire(Session s,Exception failure,int expected){synchronized(authLock){
        if(sessions.get(s.id)!=s||s.connectionEpoch!=expected||!s.connected&&s.input==null)return;
        birdEye.wireUnavailable(s.id);s.controlRevision.incrementAndGet();s.controlPending=false;s.controlTarget=false;s.connected=false;s.control=false;s.waiting=false;s.dragging=false;s.inputEpoch++;s.connectionEpoch++;s.playoutClock.reset();s.requestedFocus=null;
        stopVideo(s);stopTyping(s);stopAudio(s);try{if(s.input!=null)s.input.close();}catch(Exception ignored){}s.input=null;
        s.problem="Connection interrupted. "+ConnectionRecovery.message(failure);state(s);publishMachines();recover(s,failure);
    }}
    boolean recoveryAllowed(String id){for(int i=0;i<inventory.length();i++){JSONObject machine=inventory.optJSONObject(i);if(machine!=null&&id.equals(machine.optString("id"))&&!Boolean.FALSE.equals(machine.opt("allowed")))return true;}return false;}
    static boolean retryConnection(Exception error){return !(error instanceof NestFailure&&((NestFailure)error).status>=400&&((NestFailure)error).status<500)&&ConnectionRecovery.retryable(error);}
    void recover(Session s,Exception reason){
        final Identity who;final String ui,shown;final ConnectionRecovery.Ticket ticket;final boolean backgroundAudio;
        synchronized(authLock){
            boolean fgEligible=visible&&active.equals(s.id)&&(screen.equals("desktop")||screen.equals("chat"));
            backgroundAudio=!visible&&s.audio;
            if(!retryConnection(reason)||!(fgEligible||backgroundAudio)||sessions.get(s.id)!=s||s.ownerEpoch!=authEpoch||!recoveryAllowed(s.id))return;
            who=identity();ui=latestUiToken;shown=screen;ticket=s.recovery.begin();if(ticket==null)return;
        }
        ConnectionRecovery.Context context=()->{synchronized(authLock){
            if(!s.recovery.owns(ticket)||!same(who)||sessions.get(s.id)!=s||s.ownerEpoch!=who.epoch||!recoveryAllowed(s.id))return false;
            if(visible)return active.equals(s.id)&&screen.equals(shown)&&latestUiToken.equals(ui)||s.audio;
            return s.audio;
        }};
        async(()->s.recovery.run(ticket,context,()->{
            refresh(who);if(!context.current())throw new IOException("Connection recovery cancelled");
            JSONObject profile=profiles.get(s.id);
            if(profile==null&&role.equals("Admin")){JSONArray reply=nest(who,Protocol.json("op","admin-connect","hostId",s.id),10000).optJSONArray("profiles");if(reply!=null&&reply.length()==1)profile=reply.getJSONObject(0);}
            synchronized(authLock){if(!context.current()||profile==null)throw new IOException("Machine access changed");JSONObject endpoint=new JSONObject(profile.getJSONObject("endpoint").toString());endpoint.put("route",s.endpoint.optString("route","local-first"));s.endpoint=endpoint;s.activityReported.set(false);}
            connect(s,null,context);
        },Engine::retryConnection,new ConnectionRecovery.Events(){
            public void trying(int attempt){synchronized(authLock){if(context.current()){s.problem="Reconnecting to the host… attempt "+attempt+" of "+ConnectionRecovery.ATTEMPTS+". Input remains released.";state(s);}}}
            public void connected(){synchronized(authLock){if(context.current()){if(!s.connected){recover(s,new EOFException());return;}s.problem="";if(visible&&active.equals(s.id)&&screen.equals("desktop"))startVideo(s);else if(visible&&active.equals(s.id)&&screen.equals("chat"))readChat(s);state(s);}}}
            public void failed(Exception error){synchronized(authLock){if(context.current()){s.problem="Connection interrupted. Reconnect to try again. "+ConnectionRecovery.message(error);state(s);}}}
            public void stopped(){synchronized(authLock){if(s.recovery.owns(ticket)&&same(who)&&sessions.get(s.id)==s&&!s.connected){s.problem="Connection recovery stopped. Open the desktop again when it is available.";state(s);}}}
        },new ConnectionRecovery.Clock(){public long now(){return android.os.SystemClock.elapsedRealtime();}public void waitFor(long milliseconds)throws Exception{Thread.sleep(milliseconds);}}));
    }
    boolean tabVideoVisible(Session s){return TabMediaPolicy.video(visible,sessions.get(s.id)==s&&s.ownerEpoch==authEpoch,s.connected,s.input!=null,active.equals(s.id),screen);}
    void suspendTab(Session s){
        // Navigation stops video and discards unsent input, while the command
        // wire keeps its existing lease heartbeat, clipboard and audio intent.
        // MainActivity.onStop retains its separate app-background release policy.
        s.inputEpoch++;s.dragging=false;clearTextFocus(s);
        if(TabMediaPolicy.cancelPendingClaim(s.controlPending,s.controlTarget)){s.controlRevision.incrementAndGet();s.controlPending=false;s.controlTarget=s.control;}
        stopVideo(s);stopTyping(s);
    }
    void setForeground(boolean value){
        synchronized(authLock){visible=value;for(Session s:sessions.values()){
            if(value){startAudio(s);continue;}
            // Always kill video and typing in the background, but keep remote audio playing
            // smoothly (backed by AudioPlaybackService) when the user left audio enabled.
            if(!s.audio)s.recovery.cancel();
            s.inputEpoch++;stopVideo(s);stopTyping(s);
            if(!s.audio)stopAudio(s);
            if(!s.connected&&!s.audio){s.problem="Connection interrupted. Open the desktop to reconnect.";state(s);}
        }}
        syncAudioService();
        if(nearbyTvs!=null){if(value)nearbyTvs.start();else nearbyTvs.stop();}
        tvInstaller.setForeground(value);
    }
    JSONObject call(Session s,JSONObject request)throws Exception{
        final Protocol wire;final Identity who;final int connection;final long receiptEpoch;
        synchronized(authLock){
            who=identity();
            if(s.ownerEpoch!=who.epoch||sessions.get(s.id)!=s||s.input==null)throw new IOException("Disconnected or sign-in changed");
            wire=s.input;connection=s.connectionEpoch;receiptEpoch=birdEye.epoch(s.id);
            if(receiptEpoch<0)throw new IOException("Machine is no longer in the authorized catalog");
            if(s.proof!=null)request.put("controlProof",s.proof);
        }
        JSONObject result=wire.call(request);
        synchronized(authLock){
            if(!same(who)||s.ownerEpoch!=who.epoch||sessions.get(s.id)!=s||s.input!=wire||s.connectionEpoch!=connection||birdEye.epoch(s.id)!=receiptEpoch)throw new IOException("Connection changed before the reply arrived");
            String op=request.optString("op");if(op.equals("status")||op.equals("control-state")){birdEye.receiveStatus(s.id,result,receiptEpoch);if(op.equals("status"))publishMachines();else publishMachinesThrottled();}
        }return result;
    }
    void poll(Session s){final int connection=s.connectionEpoch;async(()->{long lastPoll=0;while(s.connected&&connection==s.connectionEpoch){try{Thread.sleep(200);if(!s.connected||connection!=s.connectionEpoch)break;long now=android.os.SystemClock.elapsedRealtime();if(now-lastPoll<(textFocusLive(s)?200:2000))continue;if(!s.pollQueued.compareAndSet(false,true))continue;lastPoll=now;s.commands.submit(()->{try{if(!s.connected||connection!=s.connectionEpoch)return;
        final boolean focusRequested;final long focusEpoch; synchronized(authLock){focusRequested=textFocusLive(s);focusEpoch=s.focusViewEpoch;}
        long started=android.os.SystemClock.elapsedRealtime(),t=System.nanoTime();JSONObject r=call(s,Protocol.json("op","control-state","textFocus",focusRequested));s.latency=(System.nanoTime()-t)/1000000;
        boolean granted=r.optBoolean("granted")&&!(s.controlPending&&!s.controlTarget),wasControlling=s.control;if(wasControlling&&!granted)s.inputEpoch++;s.control=granted;if(wasControlling&&!granted)stopTyping(s);else if(!wasControlling&&granted&&keyboardVisible&&current()==s)startTyping(s);s.waiting=r.optBoolean("waiting");JSONObject presence=r.optJSONObject("presence");
        if(presence!=null){s.status.put("presence",presence);JSONObject actor=presence.optJSONObject("badgeActor");if(actor!=null)s.agentId=actor.optString("id");}
        if(!r.isNull("notice")&&!r.optString("notice").isEmpty())s.problem=r.optString("notice");if(focusRequested)acceptTextFocus(s,connection,focusEpoch,started,r.optJSONObject("textFocus"));startAudio(s);maybeProbeDirect(s);state(s);
    }catch(Exception e){dropWire(s,e,connection);}finally{s.pollQueued.set(false);}});}catch(Exception ignored){s.pollQueued.set(false);break;}}});}
    private JSONObject endpointWithHints(Session s,JSONObject ep){
        if(ep==null)return null;
        JSONArray hints=ep.optJSONArray("localNetworks");
        if(hints==null||hints.length()==0){
            JSONArray snapshot=inventory;
            if(snapshot!=null)for(int i=0;i<snapshot.length();i++){
                JSONObject item=snapshot.optJSONObject(i);
                if(item==null||!s.id.equals(item.optString("id")))continue;
                JSONObject localTarget=item.optJSONObject("localTarget");
                JSONArray invNets=localTarget==null?null:localTarget.optJSONArray("networks");
                String expectedFp=ep.optString("fingerprint","");
                if(invNets!=null&&invNets.length()>0&&!expectedFp.isEmpty()&&expectedFp.equalsIgnoreCase(localTarget.optString("fingerprint",""))){
                    try{return new JSONObject(ep.toString()).put("localNetworks",invNets);}catch(JSONException ignored){}
                }
                break;
            }
        }
        return ep;
    }
    private JSONObject mediaEndpoint(Session s){
        Protocol wire=s.input;
        if(wire!=null&&!wire.usesRelay()&&"direct".equals(wire.route)){
            try{return wire.directMediaEndpoint();}catch(JSONException ignored){}
        }
        return endpointWithHints(s,s.endpoint);
    }
    private void logRouteDiag(Session s,String message){
        if(!message.equals(s.lastDirectDiag)){
            s.lastDirectDiag=message;
            android.util.Log.i("BiRDRoute","["+s.name+"] "+message);
        }
    }
    private void maybeProbeDirect(Session s){
        final Identity who;final int connEpoch;final JSONObject currentEp;final long refreshedAt;
        long now=System.currentTimeMillis();
        synchronized(authLock){
            who=identity();
            boolean onCloud=s.input!=null&&s.input.usesRelay()||"cloud".equals(s.route)||"cloud".equals(s.mediaRoute)||"media-hub".equals(s.mediaRoute);
            if(!visible||!s.connected||s.input==null||!onCloud||s.controlPending||keyboardVisible||s.typingStreaming||s.dragging)return;
            if(s.control&&now-s.lastInputAt<3000L)return;
            String policy=s.endpoint.optString("route","local-first");
            if(!"local-first".equals(policy)){
                logRouteDiag(s,"direct handover skipped: saved route="+policy+" (active="+s.route+" media="+s.mediaRoute+")");
                return;
            }
            if(now<s.nextDirectProbe||!s.directProbing.compareAndSet(false,true))return;
            s.nextDirectProbe=now+20000L;
            connEpoch=s.connectionEpoch;
            currentEp=endpointWithHints(s,s.endpoint);
            refreshedAt=s.lastRouteRefreshAt;
        }
        async(()->{
            Protocol direct=null;
            try{
                JSONObject targetEp=currentEp;
                JSONArray hints=targetEp.optJSONArray("localNetworks");
                if(hints==null||hints.length()==0||now-refreshedAt>=60000L){
                    try{refresh(who);s.lastRouteRefreshAt=System.currentTimeMillis();}catch(Exception ignored){}
                    synchronized(authLock){
                        if(!same(who)||sessions.get(s.id)!=s||!s.connected||connEpoch!=s.connectionEpoch||s.input==null)return;
                        JSONObject p=profiles.get(s.id);
                        if(p!=null){
                            JSONObject freshEp=new JSONObject(p.getJSONObject("endpoint").toString());
                            freshEp.put("route",s.endpoint.optString("route","local-first"));
                            targetEp=endpointWithHints(s,freshEp);
                        }else{
                            targetEp=endpointWithHints(s,s.endpoint);
                        }
                    }
                    hints=targetEp.optJSONArray("localNetworks");
                }
                int hintCount=hints==null?0:hints.length();
                List<InetAddress> candidates=LocalHostRoute.candidates(hints);
                android.util.Log.i("BiRDRoute","["+s.name+"] probing direct LAN: route="+s.route+" media="+s.mediaRoute+
                    " host="+targetEp.optString("host","")+" port="+targetEp.optInt("port",0)+
                    " hints="+hintCount+" candidates="+candidates+" local="+LocalHostRoute.describeLocalSubnets());
                direct=Protocol.openDirectOnly(targetEp,1500);
                JSONObject reg=Protocol.json("op","viewer-register","text",username+" · Android","clientVersion",BuildConfig.VERSION_NAME,"interactionPlatform","android");
                JSONObject challenge=direct.hello.optJSONObject("controlChallenge");
                if(challenge!=null&&!who.relay.isEmpty()&&!who.token.isEmpty()){
                    try{
                        String enrolledHost=enrollmentHost(direct,who);
                        if(enrolledHost!=null){
                            JSONObject proof=nest(who,Protocol.json("op","control-proof","hostId",enrolledHost,"challenge",challenge.getString("nonce")),5000).optJSONObject("controlProof");
                            if(proof!=null)reg.put("controlProof",proof);
                        }
                    }catch(Exception ignored){}
                }
                direct.call(reg);
                JSONObject status=direct.call(Protocol.json("op","status"));
                Protocol replaced=null;
                Protocol installed=null;
                boolean restoreControl=false;
                String directHost=direct.directHost();
                synchronized(authLock){
                    if(!same(who)||sessions.get(s.id)!=s||!s.connected||connEpoch!=s.connectionEpoch||s.input==null||
                        s.controlPending||keyboardVisible||s.typingStreaming||s.dragging||
                        (s.control&&System.currentTimeMillis()-s.lastInputAt<3000L)){
                        direct.close();direct=null;return;
                    }
                    restoreControl=s.control;
                    replaced=s.input;
                    installed=direct;
                    s.input=direct;direct=null;
                    s.route="direct";
                    s.proof=null;
                    s.endpoint=targetEp;
                    s.connectionEpoch++;
                    s.playoutClock.reset();
                    s.status=status;
                    s.problem="";
                    s.lastDirectDiag="";
                    s.failures=0;s.audioFailures=0;s.nextAudio=0;
                    if(restoreControl){s.control=false;s.inputEpoch++;}
                    stopVideo(s);stopAudio(s);
                }
                if(replaced!=null)try{replaced.close();}catch(Exception ignored){}
                boolean claimNow=false;
                synchronized(authLock){
                    if(same(who)&&sessions.get(s.id)==s&&s.connected&&s.input==installed){
                        poll(s);
                        if(tabVideoVisible(s))startVideo(s);
                        startAudio(s);
                        state(s);publishMachines();
                        claimNow=restoreControl;
                    }
                }
                if(claimNow)changeControl(s,true,false);
                android.util.Log.i("BiRDRoute","["+s.name+"] Cloud -> Direct LAN handover succeeded via "+directHost);
            }catch(Exception unavailable){
                s.lastRouteRefreshAt=0;
                logRouteDiag(s,"direct LAN probe failed: "+unavailable.getClass().getSimpleName()+": "+ConnectionRecovery.message(unavailable));
                if(direct!=null)try{direct.close();}catch(Exception ignored){}
            }finally{
                s.directProbing.set(false);
            }
        });
    }
    void changeControl(Session s,boolean enabled,boolean request){
        final int revision,connection=s.connectionEpoch;
        synchronized(s){revision=s.controlRevision.incrementAndGet();s.controlPending=true;s.controlTarget=enabled;s.inputEpoch++;if(!enabled)s.control=false;}
        if(!enabled)stopTyping(s);state(s);
        s.commands.execute(()->{if(revision!=s.controlRevision.get()||connection!=s.connectionEpoch)return;try{
            if(enabled)refreshProof(s);if(revision!=s.controlRevision.get())return;
            String op=enabled?(request?"control-request":"control-claim"):"control-release";
            JSONObject result=call(s,Protocol.json("op",op));
            if(revision!=s.controlRevision.get())return;
            s.control=enabled&&(!request||result.optBoolean("granted"));s.waiting=request&&result.optBoolean("waiting");s.controlPending=false;s.controlTarget=s.control;s.problem="";
            JSONObject presence=result.optJSONObject("presence");if(presence!=null)s.status.put("presence",presence);
            if(s.control&&keyboardVisible&&current()==s)startTyping(s);state(s);
        }catch(Exception e){if(e instanceof IOException&&!(e instanceof Protocol.RemoteFailure)){dropWire(s,e,connection);return;}
            if(revision!=s.controlRevision.get())return;s.controlPending=false;s.controlTarget=false;s.control=false;if(enabled)s.problem=e.getMessage();state(s);
        }});
    }
    void hostUpdate(String id,String request,boolean install){
        final Identity who=identity();final Session selected=sessions.get(id);
        if(install){
            if(selected==null||!selected.connected||!selected.control){maintenanceUpdate(id,request,who);return;}
            final int connection=selected.connectionEpoch,input=selected.inputEpoch;
            selected.commands.execute(()->{try{
                if(!same(who)||sessions.get(id)!=selected||!selected.connected||!selected.control||selected.controlPending||connection!=selected.connectionEpoch||input!=selected.inputEpoch)
                    throw new IOException("Control or connection changed");
                JSONObject about;
                try{about=call(selected,Protocol.json("op","about"));}
                catch(Protocol.RemoteFailure older){if(!"Unknown operation.".equals(older.getMessage()))throw older;about=Protocol.json("version","Unknown");}
                JSONObject updates=about.optJSONObject("updates");
                boolean unknown=HostUpdatePolicy.unknownVersion(about.optString("version"))||updates==null||HostUpdatePolicy.notChecked(updates.opt("state"));
                if(!unknown&&(!about.optBoolean("canRequestUpdate")||!HostUpdatePolicy.available(updates.opt("state"))))
                    throw new IOException("No available signed host update");
                if(!selected.control||selected.controlPending||connection!=selected.connectionEpoch||input!=selected.inputEpoch)throw new IOException("Control changed");
                call(selected,Protocol.json("op","update-host"));
                hostUpdateResult(who,id,request,Protocol.json("queued",true,"version",about.optString("version")),null);
            }catch(Exception failure){hostUpdateResult(who,id,request,null,"Host update was not requested. Check control and the connection, then check again.");}});
            return;
        }
        async(()->{try{
            JSONObject profile;boolean admin;
            synchronized(authLock){if(!same(who))return;profile=profiles.get(id);admin=role.equals("Admin");
                boolean allowed=false;for(int i=0;i<inventory.length();i++){JSONObject machine=inventory.optJSONObject(i);if(machine!=null&&id.equals(machine.optString("id"))&&!Boolean.FALSE.equals(machine.opt("allowed")))allowed=true;}
                if(!allowed)throw new IOException("Machine unavailable");}
            if(profile==null&&admin){JSONArray replies=nest(who,Protocol.json("op","admin-connect","hostId",id),10000).optJSONArray("profiles");if(replies!=null&&replies.length()==1)profile=replies.getJSONObject(0);}
            if(profile==null)throw new IOException("Machine unavailable");
            JSONObject about;try(Protocol remote=Protocol.open(profile.getJSONObject("endpoint"))){
                try{about=remote.call(Protocol.json("op","about"));}
                catch(Protocol.RemoteFailure older){if(!"Unknown operation.".equals(older.getMessage()))throw older;about=Protocol.json("version","Unknown");}
            }
            hostUpdateResult(who,id,request,about,null);
        }catch(Exception failure){hostUpdateResult(who,id,request,null,"Could not check host updates. Check the connection and try again.");}});
    }
    void cancelHostUpdate(){cancelHostUpdate(null);}
    void cancelHostUpdate(String id){HostUpdateMaintenance previous;synchronized(authLock){if(id!=null&&!hostMaintenanceId.equals(id))return;previous=hostMaintenance;hostMaintenance=null;hostMaintenanceId="";}if(previous!=null)previous.cancel();}
    private void maintenanceUpdate(String id,String request,Identity who){
        final HostUpdateMaintenance flow=new HostUpdateMaintenance();HostUpdateMaintenance previous;
        synchronized(authLock){previous=hostMaintenance;hostMaintenance=flow;hostMaintenanceId=id;}
        if(previous!=null)previous.cancel();
        async(()->{Protocol remote=null;try{
            HostUpdateMaintenance.Guard guard=()->{synchronized(authLock){
                if(!same(who)||hostMaintenance!=flow||!hostMaintenanceId.equals(id)||!screen.equals("settings"))throw new IOException("Update context changed");
                boolean allowed=false;for(int i=0;i<inventory.length();i++){JSONObject machine=inventory.optJSONObject(i);if(machine!=null&&id.equals(machine.optString("id"))&&!Boolean.FALSE.equals(machine.opt("allowed")))allowed=true;}
                if(!allowed)throw new IOException("Machine access changed");
            }};
            guard.check();JSONObject profile=profiles.get(id);
            if(profile==null&&role.equals("Admin")){JSONArray replies=nest(who,Protocol.json("op","admin-connect","hostId",id),10000).optJSONArray("profiles");if(replies!=null&&replies.length()==1)profile=replies.getJSONObject(0);}
            guard.check();if(profile==null)throw new IOException("Machine unavailable");
            remote=Protocol.open(profile.getJSONObject("endpoint"));guard.check();
            JSONObject challenge=remote.hello.optJSONObject("controlChallenge"),proof=null;
            if(challenge==null)throw new IOException("This host does not support verified update control");
            URI signed=new URI(who.relay);boolean matches=false;JSONArray enrolled=challenge.optJSONArray("enrollments");
            if(enrolled!=null)for(int i=0;i<enrolled.length();i++){JSONObject host=enrolled.getJSONObject(i);URI candidate=new URI(host.getString("url"));int left=signed.getPort()>0?signed.getPort():(signed.getScheme().equals("wss")?443:80),right=candidate.getPort()>0?candidate.getPort():(candidate.getScheme().equals("wss")?443:80);
                if(id.equals(host.optString("hostId"))&&signed.getScheme().equalsIgnoreCase(candidate.getScheme())&&signed.getHost().equalsIgnoreCase(candidate.getHost())&&left==right&&signed.getPath().equals(candidate.getPath()))matches=true;}
            if(!matches)throw new IOException("The update connection belongs to another machine or Nest");
            proof=nest(who,Protocol.json("op","control-proof","hostId",id,"challenge",challenge.getString("nonce")),10000).optJSONObject("controlProof");
            guard.check();if(proof==null)throw new IOException("Nest did not verify update control");
            JSONObject registration=Protocol.json("op","viewer-register","text",username+" · Host update","clientVersion",BuildConfig.VERSION_NAME,"controlProof",proof);
            final Protocol wire=remote;
            flow.run(new HostUpdateMaintenance.Wire(){public JSONObject call(JSONObject command)throws Exception{return wire.call(command);}public void close()throws Exception{wire.close();}},registration,proof,guard,
                (about,message)->hostUpdateResult(who,id,request,about,message,!about.optBoolean("queued")&&!message.isEmpty()),new HostUpdateMaintenance.Wait(){public long now(){return android.os.SystemClock.elapsedRealtime();}public void pause()throws Exception{Thread.sleep(500);}});
        }catch(Exception failure){synchronized(authLock){if(hostMaintenance==flow)hostUpdateResult(who,id,request,null,"Could not confirm the host update. Check the host again after reconnecting; an older host may need the Host Only installer.");}}
        finally{if(remote!=null)try{remote.close();}catch(Exception ignored){}synchronized(authLock){if(hostMaintenance==flow){hostMaintenance=null;hostMaintenanceId="";}}}});
    }
    void hostUpdateResult(Identity who,String id,String request,JSONObject about,String message){hostUpdateResult(who,id,request,about,message,false);}
    void hostUpdateResult(Identity who,String id,String request,JSONObject about,String message,boolean pending){synchronized(authLock){
        if(!same(who))return;boolean allowed=false;for(int i=0;i<inventory.length();i++){JSONObject machine=inventory.optJSONObject(i);if(machine!=null&&id.equals(machine.optString("id"))&&!Boolean.FALSE.equals(machine.opt("allowed")))allowed=true;}
        if(allowed)events.event("host-update",Protocol.json("id",id,"request",request,"about",about==null?JSONObject.NULL:about,"message",message==null?"":message,"pending",pending));
    }}
    void command(Session s,String op,JSONObject data){
        boolean input=Arrays.asList("move","click","scroll","key","text","drag-start","drag-move","drag-end").contains(op);int epoch=s.inputEpoch,connection=s.connectionEpoch;
        if(input){
            s.lastInputAt=System.currentTimeMillis();
            if("drag-start".equals(op))s.dragging=true;
            else if("drag-end".equals(op))s.dragging=false;
        }
        s.commands.execute(()->{if(connection!=s.connectionEpoch||input&&!TabMediaPolicy.input(tabVideoVisible(s),s.control,epoch,s.inputEpoch))return;try{
            if(op.equals("control-claim")||op.equals("control-request"))refreshProof(s);data.put("op",op);JSONObject result=call(s,data);
            // This path runs only after the Host acknowledged this phone's click.
            if(op.equals("click")){manualBounds(s);s.manual.acceptedClick(data.getInt("x"),data.getInt("y"));manualState(s);}
            if(op.equals("control-claim")){s.inputEpoch++;s.control=true;s.problem="";}
            if(op.equals("control-release")){s.inputEpoch++;s.control=false;stopTyping(s);}
            if(op.equals("control-request")){s.control=result.optBoolean("granted");s.waiting=result.optBoolean("waiting");s.problem="";}
            if(!input)state(s);
        }catch(Exception e){if(e instanceof IOException&&!(e instanceof Protocol.RemoteFailure)){dropWire(s,e,connection);return;}if(input){s.inputEpoch++;s.control=false;stopTyping(s);}s.problem=ConnectionRecovery.message(e);state(s);}});
    }
    void acceptVideoFrame(Session s,Bitmap bitmap,JSONObject format)throws Exception{
        Frame next=new Frame(bitmap,format.optInt("originX"),format.optInt("originY"),format.getInt("sourceWidth"),format.getInt("sourceHeight"));
        boolean focused=format.optBoolean("focused"),changed=focused!=s.format.optBoolean("focused");
        if(focused){if(s.window!=null&&(s.window.x!=next.x||s.window.y!=next.y||s.window.w!=next.w||s.window.h!=next.h))s.manualZoom=false;if(s.retained==null)s.retained=s.desktop;s.window=next;s.focusedFrames++;
            if(Boolean.TRUE.equals(s.requestedFocus)){s.requestedFocus=null;s.snapshot=true;s.full=false;}
            else if(s.requestedFocus==null){s.snapshot=true;s.full=false;}
        }else{s.desktop=next;if(!Boolean.TRUE.equals(s.requestedFocus)){s.snapshot=false;s.window=null;s.retained=null;s.requestedFocus=null;}}
        s.frame=next;s.format=format;s.failures=0;if(s.problem.startsWith("Video interrupted:"))s.problem="";s.lastFrame=System.currentTimeMillis();s.frames++;
        if(s.privateTyping){
            if(keyboardVisible&&current()==s&&s.control&&!focused)updatePrivateTyping(s);
        }else if(keyboardVisible&&current()==s&&s.control&&format.optBoolean("typingPreview")&&s.sharedTyping.acceptsFrame(format.optString("typingFocusId"),next.x,next.y,next.w,next.h)){
            Frame prevTyping=s.typingFrame;
            boolean typingChanged=!s.typingStreaming||prevTyping==null||prevTyping.x!=next.x||prevTyping.y!=next.y||prevTyping.w!=next.w||prevTyping.h!=next.h;
            s.typingFrame=next;s.typingStreaming=true;if(typingChanged)typingState(s,true,"");
        }else if(s.typingStreaming){s.typingStreaming=false;s.typingFrame=null;typingState(s,false,"Waiting for the shared text region…");}
        long span=s.lastFrame-s.frameStart;if(span>1000){s.fps=s.frames*1000f/span;s.frames=0;s.frameStart=s.lastFrame;state(s);}else if(changed)state(s);
        events.repaint();
    }
    boolean typingSupported(Session s){return s!=null&&s.input!=null&&s.input.hello.optInt("typingSharedFocus")==1;}
    void manualBounds(Session s){
        JSONObject bounds=s.status.optJSONObject("display");
        if(!s.monitor.isEmpty()){JSONArray monitors=s.format.optJSONArray("monitors");if(monitors!=null)for(int i=0;i<monitors.length();i++){JSONObject candidate=monitors.optJSONObject(i);if(candidate!=null&&s.monitor.equals(candidate.optString("id"))){bounds=candidate;break;}}}
        if(bounds!=null)s.manual.bounds(bounds.optInt("x"),bounds.optInt("y"),bounds.optInt("width"),bounds.optInt("height"));
        ManualPreview.Box automatic=s.automaticFocus.desktop();if(s.monitor.isEmpty()&&automatic!=null&&automatic.width>=16&&automatic.height>=16)s.manual.bounds(automatic.x,automatic.y,automatic.width,automatic.height);
        s.manual.aspect(typingAspect);
    }
    JSONObject manualBox(ManualPreview.Box box){return box==null?null:Protocol.json("x",box.x,"y",box.y,"width",box.width,"height",box.height);}
    JSONObject manualInfo(Session s){JSONObject frame=s.typingFrame==null?null:Protocol.json("codec","h264","shared",!s.privateTyping,"originX",s.typingFrame.x,"originY",s.typingFrame.y,"width",s.typingFrame.w,"height",s.typingFrame.h);
        return Protocol.json("supported",typingSupported(s),"shared",!s.privateTyping,"height",s.manual.height(),"zoom",ManualPreview.DEFAULT_HEIGHT/s.manual.height(),"desired",manualBox(s.manual.box()),"committed",manualBox(s.manualCommitted),"generation",s.typingGeneration,"videoGeneration",s.generation,"starts",s.manualStarts,"frame",frame,"diagnostic",s.manualDiagnostic);}
    void manualState(Session s){JSONObject data=manualInfo(s);try{data.put("id",s.id);}catch(JSONException ignored){}events.event("manual-preview",data);}
    boolean textFocusLive(Session s){synchronized(authLock){return tabVideoVisible(s)&&s.input.hello.optInt("textFocus")==1&&typingSupported(s);}}
    void clearTextFocus(Session s){synchronized(authLock){s.focusViewEpoch++;s.focusTimer++;s.automaticFocus.clear();textFocusState(s);}}
    void textFocusState(Session s){long now=android.os.SystemClock.elapsedRealtime(),remaining=textFocusLive(s)&&s.automaticFocus.availableIn(textFocusBounds(s),now)?s.automaticFocus.remaining(now):0;
        events.event("text-focus",Protocol.json("id",s.id,"available",remaining>0,"expiresAt",remaining>0?System.currentTimeMillis()+remaining:0));}
    void acceptTextFocus(Session s,int connection,long viewEpoch,long started,JSONObject metadata){synchronized(authLock){
        if(connection!=s.connectionEpoch||viewEpoch!=s.focusViewEpoch||!textFocusLive(s))return;
        TextFocusMetadata.receive(s.automaticFocus,connection,metadata,started,android.os.SystemClock.elapsedRealtime());
        applyTextFocus(s);textFocusState(s);long timer=++s.focusTimer,remaining=s.automaticFocus.remaining(android.os.SystemClock.elapsedRealtime());
        if(remaining>0)deadlines.schedule(()->{synchronized(authLock){if(timer==s.focusTimer&&connection==s.connectionEpoch&&viewEpoch==s.focusViewEpoch)textFocusState(s);}},remaining+1,TimeUnit.MILLISECONDS);
    }}
    ManualPreview.Box textFocusBounds(Session s){
        ManualPreview.Box allowed=s.automaticFocus.desktop();if(allowed==null)return null;
        if(!s.monitor.isEmpty()){
            JSONObject selected=null;JSONArray monitors=s.format.optJSONArray("monitors");if(monitors!=null)for(int i=0;i<monitors.length();i++){JSONObject item=monitors.optJSONObject(i);if(item!=null&&s.monitor.equals(item.optString("id"))){selected=item;break;}}
            if(selected==null)return null;allowed=new ManualPreview.Box(selected.optInt("x"),selected.optInt("y"),selected.optInt("width"),selected.optInt("height"));
        }
        return allowed;
    }
    boolean applyTextFocus(Session s){synchronized(authLock){
        if(!textFocusLive(s)||!keyboardVisible||!s.control||s.controlPending)return false;
        ManualPreview.Box allowed=textFocusBounds(s);if(allowed==null)return false;
        s.manual.bounds(allowed.x,allowed.y,allowed.width,allowed.height);s.manual.aspect(typingAspect);
        if(!s.automaticFocus.apply(s.manual,allowed,android.os.SystemClock.elapsedRealtime()))return false;
        manualState(s);startTyping(s);events.repaint();return true;
    }}
    void keyboard(boolean visible,double aspect,double left,double width){
        boolean previouslyVisible=keyboardVisible;
        boolean opening=visible&&!keyboardVisible;keyboardVisible=visible&&screen.equals("desktop");
        if(previouslyVisible!=keyboardVisible&&!castId.isEmpty()){
            castPauseReady=false;tvLink.castAction(this::pollCast);
        }
        typingAspect=Double.isFinite(aspect)?Math.max(1,Math.min(128,aspect)):16;
        typingLeft=Double.isFinite(left)?Math.max(0,Math.min(.9,left)):0;
        typingWidth=Double.isFinite(width)?Math.max(.1,Math.min(1-typingLeft,width)):1;
        Session s=current();if(s==null)return;manualBounds(s);
        if(keyboardVisible&&typingSupported(s)){if(opening){s.privateTyping=tvLinked;s.manualReference=s.desktop!=null?s.desktop:s.frame;s.automaticFocus.open();}manualState(s);if(!applyTextFocus(s)&&opening)startTyping(s);}
        else{stopTyping(s);if(keyboardVisible)typingState(s,false,"Update this host to use shared text focus.");}
        if(screen.equals("desktop"))startVideo(s);
        events.repaint();
    }
    void previewZoom(Session s,double factor){
        if(s==null||s!=current()||!keyboardVisible||!typingSupported(s)||!Double.isFinite(factor)||factor<.5||factor>2)return;
        s.automaticFocus.manual();manualBounds(s);s.manual.zoom(factor);
        s.automaticFocus.resume(s.manual,textFocusBounds(s),android.os.SystemClock.elapsedRealtime());
        if(manualPreferences!=null)manualPreferences.save(relay,username,s.id,s.manual.savedHeight());
        manualState(s);startTyping(s);events.repaint();
    }
    void previewPan(Session s,String phase,double dx,double dy){
        if(s==null||s!=current()||!keyboardVisible||!typingSupported(s))return;
        if(phase.equals("begin")){s.automaticFocus.manual();s.manual.begin();}
        else if(phase.equals("move"))s.manual.pan(dx,dy);
        else if(phase.equals("cancel")){s.manual.cancel();s.automaticFocus.cancelManual();}
        else if(phase.equals("commit")&&s.manual.finish()){
            manualBounds(s);s.automaticFocus.resume(s.manual,textFocusBounds(s),android.os.SystemClock.elapsedRealtime());startTyping(s);
        }
        events.repaint();
    }
    void typingState(Session s,boolean active,String message){events.event("typing-state",Protocol.json("id",s.id,"supported",typingSupported(s),"active",active,"message",message,"manual",manualInfo(s)));}
    boolean typingTicketLive(Session s,Protocol wire,SharedTypingFocus.Ticket ticket){synchronized(authLock){return s.input==wire&&s.ownerEpoch==authEpoch&&s.sharedTyping.allows(ticket,sessions.get(s.id)==s,s.connected,s.control&&!s.controlPending,tabVideoVisible(s),keyboardVisible,s.inputEpoch,s.connectionEpoch);}}
    void dropTypingWire(Session s,Protocol wire,SharedTypingFocus.Ticket ticket,Exception failure){synchronized(authLock){if(SharedTypingFocus.sameConnection(ticket,sessions.get(s.id)==s,s.input==wire,s.ownerEpoch==authEpoch,s.connectionEpoch))dropWire(s,failure);}}
    void startTyping(Session s){
        if(!keyboardVisible||!s.connected||s.input==null||!tabVideoVisible(s)||!typingSupported(s))return;
        if(!s.control||s.controlPending){typingState(s,false,"Enable Control to preview the selected text region.");return;}
        if(s.privateTyping||tvLinked||s.id.equals(castMachine)&&!castPauseReady){
            s.privateTyping=true;manualBounds(s);s.manualCommitted=s.manual.box();s.typingGeneration++;manualState(s);
            updatePrivateTyping(s);events.repaint();return;
        }
        manualBounds(s);final ManualPreview.Box box=s.manual.box();final Protocol wire=s.input;
        final SharedTypingFocus.Ticket ticket=s.sharedTyping.commit(s.inputEpoch,s.connectionEpoch,box);s.typingGeneration++;s.manualDiagnostic=null;typingState(s,false,"Focusing shared preview…");
        s.commands.execute(()->{if(!typingTicketLive(s,wire,ticket))return;try{
            call(s,Protocol.json("op","typing-focus","text","on","typingFocusId",ticket.scope,"x",box.x,"y",box.y,"width",box.width,"captureHeight",box.height));
            if(!typingTicketLive(s,wire,ticket))return;s.manualCommitted=box;s.manualStarts++;manualState(s);
        }catch(Exception e){if(!typingTicketLive(s,wire,ticket))return;if(e instanceof IOException&&!(e instanceof Protocol.RemoteFailure)){dropTypingWire(s,wire,ticket,e);return;}typingState(s,false,"Could not focus shared preview. Move the joystick to retry.");}});
    }
    private void updatePrivateTyping(Session s){
        boolean wasActive=s.typingStreaming;
        s.typingFrame=s.format.optBoolean("focused")?null:s.desktop;
        s.typingStreaming=s.typingFrame!=null;
        if(wasActive!=s.typingStreaming||!s.typingStreaming)
            typingState(s,s.typingStreaming,"Waiting for a full desktop frame…");
    }
    private void closeSharedTyping(Session s){
        final Protocol wire=s.input;final SharedTypingFocus.Ticket ticket=s.sharedTyping.close(s.inputEpoch,s.connectionEpoch);
        if(ticket!=null&&!s.commands.isShutdown())s.commands.execute(()->{if(!typingTicketLive(s,wire,ticket))return;try{call(s,Protocol.json("op","typing-focus","text","off","typingFocusId",ticket.scope));}catch(Exception e){if(e instanceof IOException&&!(e instanceof Protocol.RemoteFailure))dropTypingWire(s,wire,ticket,e);}});
    }
    void stopTyping(Session s){
        s.automaticFocus.close();if(!textFocusLive(s))clearTextFocus(s);
        s.manual.cancel();closeSharedTyping(s);s.privateTyping=false;
        s.typingStreaming=false;s.typingGeneration++;s.typingFrame=null;s.manualCommitted=null;
        typingState(s,false,"");events.repaint();
    }
    void setMediaHubEnabled(boolean enabled){
        auth.setMediaHubEnabled(enabled);
        MediaHubClient.clearCache();
        events.event("mediaHubState",Protocol.json("enabled",enabled));
        async(()->{
            synchronized(authLock){
                Session s=current();
                if(s!=null&&screen.equals("desktop")&&s.connected){stopVideo(s);startVideo(s);}
            }
        });
    }
    void checkMediaHubInfo(){
        Identity who=identity();
        String targetRelay=who.relay.isEmpty()?auth.preferredRelay():who.relay;
        work.execute(()->{
            JSONObject info=MediaHubClient.fetchInfo(targetRelay,true);
            events.event("mediaHubInfo",Protocol.json(
                "available",info!=null,
                "enabled",info!=null&&info.optBoolean("enabled"),
                "hardwareTranscode",info!=null&&info.optBoolean("hardwareTranscode"),
                "gpuName",info==null?"":info.optString("gpuName","")));
        });
    }
    void startVideo(Session s){synchronized(authLock){synchronized(s){if(s.streaming||!tabVideoVisible(s))return;s.streaming=true;s.mediaRoute="";int gen=++s.generation;
        s.video=new Video(mediaEndpoint(s),s.input.hello.optString("viewerLink"),s.monitor,()->castLinked&&s.id.equals(castMachine),events.videoSurface(),s.input,auth.mediaHubEnabled(),s.playoutClock,new Video.Listener(){
            public void route(String actualRoute){synchronized(authLock){if(gen!=s.generation||!tabVideoVisible(s))return;s.mediaRoute=actualRoute;state(s);}}
            public void frame(Bitmap b,JSONObject f,int rate){synchronized(authLock){if(!TabMediaPolicy.frame(tabVideoVisible(s),s.streaming,gen,s.generation)){if(b!=null&&!b.isRecycled())b.recycle();return;}try{acceptVideoFrame(s,b,f);}catch(Exception e){failed(e);}}}
            public void failed(Exception e){synchronized(authLock){if(gen!=s.generation||!tabVideoVisible(s))return;s.streaming=false;s.mediaRoute="";s.problem="Video interrupted: reconnecting · "+ConnectionRecovery.message(e);state(s);int delay=Math.min(4000,500*(1<<Math.min(3,s.failures++)));async(()->{try{Thread.sleep(delay);}catch(InterruptedException ignored){return;}synchronized(authLock){if(gen==s.generation&&tabVideoVisible(s))startVideo(s);}});}}
        });work.execute(s.video);
    }}}
    static Frame frame(JSONObject r)throws Exception{byte[] jpeg=android.util.Base64.decode(r.getString("jpeg"),android.util.Base64.DEFAULT);Bitmap b=BitmapFactory.decodeByteArray(jpeg,0,jpeg.length);if(b==null)throw new IOException("Invalid desktop image");return new Frame(b,r.optInt("originX"),r.optInt("originY"),r.getInt("sourceWidth"),r.getInt("sourceHeight"));}
    void stopVideo(Session s){stopVideo(s,null);}
    void stopVideo(Session s,Runnable afterStopped){Video prev;synchronized(s){s.streaming=false;s.mediaRoute="";++s.generation;prev=s.video;s.video=null;}if(prev!=null)prev.stop(afterStopped);else if(afterStopped!=null)afterStopped.run();}
    void mode(Session s,String name){final int epoch=s.inputEpoch,connection=s.connectionEpoch;final long captureRequest=s.modeCapture.begin();s.commands.execute(()->{if(connection!=s.connectionEpoch)return;try{
        boolean before=name.equals("snapshot")?s.snapshot:s.full;
        boolean snapshot=name.equals("snapshot")?!s.snapshot:false,full=name.equals("full")?!s.full:false;
        ModeCaptureIntent.Ticket capture=s.modeCapture.change(captureRequest,before,name.equals("snapshot")?snapshot:full,epoch,connection,name.equals("snapshot"));
        boolean hostFocused=s.format.optBoolean("focused");boolean toggleHost=snapshot!=hostFocused||s.requestedFocus!=null;
        if(toggleHost&&(!s.control||epoch!=s.inputEpoch))throw new Protocol.RemoteFailure("Enable Control to change Snapshot encoding.");
        if(snapshot){if(s.retained==null)s.retained=s.desktop!=null?s.desktop:s.frame;s.window=null;}
        s.snapshot=snapshot;s.full=full;s.manualZoom=false;if(toggleHost)s.requestedFocus=snapshot;
        events.repaint();state(s);
        // The host supplies a high-quality screenshot keyframe, then live focused H.264 frames.
        if(toggleHost)call(s,Protocol.json("op","focused-window-zoom","text",snapshot?"on":"off"));
        if(!snapshot&&!toggleHost){s.window=null;s.retained=null;}
        // Clipboard failure must not roll back a successful view-mode change.
        if(capture!=null)try{events.captureMode(s,capture);}catch(Exception captureError){events.event("notice",Protocol.json("message","View changed; screenshot could not be copied."));}
    }catch(Exception e){s.requestedFocus=null;s.snapshot=s.format.optBoolean("focused");if(s.snapshot)s.full=false;s.problem=e.getMessage();if(e instanceof IOException&&!(e instanceof Protocol.RemoteFailure))dropWire(s,e,connection);else state(s);}});}
    void disconnect(String id){synchronized(authLock){if(id.equals(castMachine))stopCast(castId);foreground.disconnect(id);presentationOrder.remove(id);Session s=sessions.remove(id);if(s==null)return;s.recovery.cancel();birdEye.wireUnavailable(id);s.controlRevision.incrementAndGet();s.controlPending=false;s.connected=false;s.connectionEpoch++;s.playoutClock.reset();s.inputEpoch++;stopVideo(s);stopTyping(s);s.audio=false;stopAudio(s);try{if(s.input!=null)s.input.close();}catch(Exception ignored){}s.commands.shutdownNow();if(active.equals(id))active="";publishMachines();events.event("closed",Protocol.json("id",id));}syncAudioService();}
    void route(String id,String route,String uiToken){
        if(!Arrays.asList("direct","cloud","local-first").contains(route))return;
        final Identity requested;final String expectedUi;final long expectedRevision;final ForegroundSelection.Ticket routeTicket;final boolean reopen;
        synchronized(authLock){
            requested=identity();reopen=!uiToken.isEmpty()||active.equals(id)&&screen.equals("desktop");
            if(!uiToken.isEmpty()){latestUiToken=uiToken;routeTicket=foreground.begin(id,"desktop",uiToken);}else routeTicket=null;
            expectedUi=latestUiToken;expectedRevision=foreground.revision();
        }
        async(()->{try{
            synchronized(authLock){if(!same(requested)||!latestUiToken.equals(expectedUi)||foreground.revision()!=expectedRevision)return;}
            Session s=obtain(id,requested);
            synchronized(authLock){
                if(!same(requested)||sessions.get(id)!=s||s.ownerEpoch!=requested.epoch||!latestUiToken.equals(expectedUi)||foreground.revision()!=expectedRevision||routeTicket!=null&&!foreground.owns(routeTicket))return;
                JSONObject profile=profiles.get(id);if(profile==null)throw new IOException("Nest has not granted access to this machine");
                s.endpoint.put("route",route);profile.put("endpoint",s.endpoint);disconnect(id);
                if(reopen)select(id,"desktop",uiToken);else publishMachines();
            }
        }catch(Exception e){synchronized(authLock){if(same(requested)&&latestUiToken.equals(expectedUi)&&foreground.revision()==expectedRevision)error("route",e);}}});
    }
    void state(Session s){synchronized(authLock){if(sessions.get(s.id)!=s)return;JSONObject projected=Protocol.json("id",s.id,"name",s.name,"connected",s.connected,"control",s.control,"controlPending",s.controlPending,"controlTarget",s.controlTarget,"waiting",s.waiting,"audio",s.audio,"audioPlaying",s.audioPlaying,"full",s.full,"snapshot",s.snapshot,"route",s.route,"mediaRoute",s.mediaRoute,"problem",s.problem,"latency",s.latency,"fps",Math.round(s.fps),"format",s.format,"typingSupported",typingSupported(s),"manualSupported",typingSupported(s),"manualPreview",manualInfo(s),"manualZoom",s.manualZoom,"zoomScale",s.viewScale,"focusedFrames",s.focusedFrames,"focusPending",s.requestedFocus!=null,"snapshotWidth",s.window==null?0:(s.window.bitmap!=null?s.window.bitmap.getWidth():s.window.w),"snapshotHeight",s.window==null?0:(s.window.bitmap!=null?s.window.bitmap.getHeight():s.window.h),"status",s.status);birdEye.writeFields(s.id,projected);events.event("state",projected);}}
    void error(String where,Exception e){events.event("error",Protocol.json("where",where,"message",e.getMessage()==null?e.getClass().getSimpleName():e.getMessage()));}
    boolean chatOwner(Session s,ForegroundSelection.Ticket ticket){return foreground.owns(ticket,s.id,"chat")&&active.equals(s.id)&&screen.equals("chat")&&sessions.get(s.id)==s&&s.ownerEpoch==authEpoch;}
    void readChat(Session s){synchronized(authLock){ForegroundSelection.Ticket ticket=foreground.current();if(chatOwner(s,ticket))readChat(s,ticket);}}
    void readChat(Session s,ForegroundSelection.Ticket ticket){s.commands.execute(()->{try{
        synchronized(authLock){if(!chatOwner(s,ticket))return;}
        JSONObject status=call(s,Protocol.json("op","status")),presence=status.optJSONObject("presence");
        synchronized(authLock){if(!chatOwner(s,ticket))return;}
        JSONObject actor=presence==null?null:presence.optJSONObject("badgeActor");if(actor==null)throw new IOException("No connected Codex session is publishing a conversation on this machine.");
        String agent=actor.getString("id");JSONObject panel=call(s,Protocol.json("op","agent-read","token",agent));
        synchronized(authLock){if(!chatOwner(s,ticket))return;s.agentId=agent;s.chat=panel;events.event("chat",Protocol.json("id",s.id,"panel",panel));}
    }catch(Exception e){synchronized(authLock){if(chatOwner(s,ticket))events.event("chat",Protocol.json("id",s.id,"panel",Protocol.json("items",new JSONArray(),"acceptingPrompts",false,"notice",e.getMessage())));}}});}
    void prompt(Session s,String text){s.commands.execute(()->{try{if(!s.chat.optBoolean("acceptingPrompts"))throw new IOException("This Codex session is not accepting prompts");JSONObject p=Protocol.json("id",UUID.randomUUID().toString(),"text",text);JSONObject r=call(s,Protocol.json("op","agent-prompt","token",s.agentId,"text",p.toString()));events.event("prompt",Protocol.json("id",s.id,"state",r.optString("state","queued")));readChat(s);}catch(Exception e){error("chat",e);}});}
    void audio(Session s){
        synchronized(s){
            s.audio=!s.audio;
            if(!s.audio)stopAudio(s);
        }
        startAudio(s);
        syncAudioService();
        state(s);
    }
    boolean enterBackgroundPlay(Session s){
        boolean releaseControl;
        synchronized(authLock){
            if(sessions.get(s.id)!=s||!s.connected)return false;
            synchronized(s){
                s.audio=true;
                s.audioFailures=0;
                s.nextAudio=0;
            }
            releaseControl=s.control||s.controlPending;
            visible=false;
            s.inputEpoch++;
            stopVideo(s);
            stopTyping(s);
        }
        startAudio(s);
        boolean serviceStarted=syncAudioService(true);
        if(releaseControl)changeControl(s,false,false);
        if(nearbyTvs!=null)nearbyTvs.stop();
        tvInstaller.setForeground(false);
        state(s);
        return serviceStarted;
    }
    boolean hasActiveAudio(){
        for(Session s:sessions.values())if(s.audio)return true;
        return false;
    }
    String audioServiceLabel(){
        String first="";int count=0;
        for(Session s:sessions.values()){
            if(!s.audio)continue;
            if(count++==0)first=s.name;
        }
        if(count==0)return "";
        return count==1?first:(count+" desktops");
    }
    void muteAllAudio(){
        for(Session s:sessions.values()){
            boolean changed;
            synchronized(s){changed=s.audio;s.audio=false;stopAudio(s);}
            if(changed)state(s);
        }
        syncAudioService();
    }
    private void syncAudioService(){syncAudioService(false);}
    private boolean syncAudioService(boolean force){
        String label=audioServiceLabel();
        return events.audioService(!label.isEmpty(),label,force);
    }
    private void startAudio(Session s){
        synchronized(s){
            if(sessions.get(s.id)!=s||!s.connected||!s.audio||s.audioWorker!=null||
                android.os.SystemClock.elapsedRealtime()<s.nextAudio)return;
            int epoch=++s.audioEpoch;
            AudioPlayback next=new AudioPlayback(()->Protocol.open(mediaEndpoint(s),true),new AudioPlayback.Listener(){
                public void playing(String output,boolean synchronizedPlayback){
                    synchronized(s){if(epoch!=s.audioEpoch)return;s.audioPlaying=true;s.audioFailures=0;s.nextAudio=0;}
                    state(s);
                }
                public void failed(Exception failure){
                    long delay;
                    synchronized(s){if(epoch!=s.audioEpoch)return;s.audioWorker=null;s.audioPlaying=false;
                        delay=Math.min(15000,1000L<<Math.min(4,s.audioFailures++));
                        s.nextAudio=android.os.SystemClock.elapsedRealtime()+delay;}
                    android.util.Log.w("BiRDAudio","["+s.name+"] audio stream failed (retry in "+delay+"ms): "+ConnectionRecovery.message(failure));
                    state(s);
                    if(!deadlines.isShutdown())deadlines.schedule(()->{
                        synchronized(s){if(epoch==s.audioEpoch){s.nextAudio=0;startAudio(s);}}
                    },delay,TimeUnit.MILLISECONDS);
                }
            },65536,s.playoutClock);
            s.audioWorker=next;
            work.execute(next);
        }
    }
    void checkClocks(Session s){
        final Identity who;
        final JSONObject endpoint;
        synchronized(authLock){
            who=identity();endpoint=s.endpoint;
            if(current()!=s||s.ownerEpoch!=who.epoch||!s.connected||!s.checkingClocks.compareAndSet(false,true))return;
        }
        work.execute(()->{
            try{
                String viewer=PublicTimeCheck.local(),host;
                synchronized(authLock){if(!same(who)||sessions.get(s.id)!=s||s.endpoint!=endpoint)return;}
                try(Protocol p=Protocol.open(endpoint)){
                    host=PublicTimeCheck.host(p.hello,operation->p.call(Protocol.json("op",operation)));
                }catch(Exception unavailable){host="Host clock check unavailable";}
                synchronized(authLock){if(same(who)&&sessions.get(s.id)==s&&s.endpoint==endpoint)
                    events.event("publicClocks",Protocol.json("id",s.id,"viewer",viewer,"host",host));}
            }finally{s.checkingClocks.set(false);}
        });
    }
    void stopAudio(Session s){synchronized(s){
        s.audioEpoch++;s.audioPlaying=false;s.audioFailures=0;s.nextAudio=0;AudioPlayback worker=s.audioWorker;s.audioWorker=null;
        if(worker!=null)worker.stop();
    }}
    void shutdown(){tvLink.shutdown();cancelHostUpdate();for(String id:new ArrayList<>(sessions.keySet()))disconnect(id);syncAudioService();work.shutdownNow();deadlines.shutdownNow();}
}


