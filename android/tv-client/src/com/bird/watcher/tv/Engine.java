package com.bird.watcher.tv;

import com.bird.watcher.media.AudioPlayback;
import com.bird.watcher.media.AudioPlayout;
import com.bird.watcher.media.MediaHubClient;
import com.bird.watcher.media.PublicTimeCheck;
import com.bird.watcher.link.LocalHostRoute;
import com.bird.watcher.link.TvPresentationLink;
import com.bird.watcher.link.NearbyTv;

import android.view.Surface;
import android.graphics.Bitmap;
import android.os.SystemClock;
import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.*;
import org.json.*;

/** All account/session mutations are serialized; media workers own their own resources. */
final class Engine {
    interface Events {void event(String type,JSONObject data);void audioFocus(boolean wanted);void castPointer(String id,int generation,int x,int y);
        void regionFrame(String id,int generation,Surface surface,Bitmap bitmap,JSONObject format);
        default void holdTransitionFrame(String id,int generation,Surface surface,CountDownLatch ready){ready.countDown();}
        default void clearTransitionFrame(String id,int generation){}}
    final Events events;final AuthStore auth;final BirdEyeProjection birdEye=new BirdEyeProjection();
    final ExecutorService work=Executors.newCachedThreadPool();
    final ScheduledExecutorService commands=Executors.newSingleThreadScheduledExecutor();
    final ScheduledExecutorService deadlines=Executors.newSingleThreadScheduledExecutor();
    final Map<String,JSONObject> profiles=new ConcurrentHashMap<>();
    final Map<String,Session> sessions=new ConcurrentHashMap<>();
    final List<String> tabs=new CopyOnWriteArrayList<>();
    final Map<String,Surface> surfaces=new ConcurrentHashMap<>();
    private final TvPresentationLink tvLink=new TvPresentationLink();
    private volatile boolean tvLinked;
    private volatile NearbyTv.Offer nearbyOffer;
    private volatile String nearbyProof="",castViewId="";
    private java.util.function.Supplier<NearbyTv.ReceiverIdentity> castReceiver=()->null;
    private android.content.SharedPreferences castPreferences;
    private volatile String castId="",castMachine="";
    private volatile boolean castActive,castPaused;
    private long castSeen,lastInboxPollNs;
    private List<String> savedTabs=Collections.emptyList(),requestedTvTabs=Collections.emptyList();
    private String savedActive="",requestedTvActive="";
    private int savedLayout;
    private boolean linkedLayoutChosen;
    private final AtomicReference<Runnable> pendingTvUpdate=new AtomicReference<>();
    private final AtomicBoolean tvUpdateQueued=new AtomicBoolean();
    final Object authLock=new Object();volatile long authEpoch;
    volatile String relay="",token="",username="",role="",active="",sessionExpires="";
    volatile JSONArray inventory=new JSONArray();volatile JSONArray recentCodexTriggers=new JSONArray();final AtomicBoolean refreshQueued=new AtomicBoolean();
    final ConnectionOwnership.Selection selection=new ConnectionOwnership.Selection();volatile boolean foreground,hasAudioFocus,closed,mediaHubEnabled;
    volatile int layout=1;
    volatile Surface mosaicSurface;
    volatile MosaicVideo activeMosaic;
    volatile int mosaicEpoch,mosaicLayout;
    volatile boolean mosaicMode,nestSupportsMosaic;
    volatile List<String> mosaicIds=Collections.emptyList();
    volatile long nextMosaicRetryAt,mosaicFallbackUntil,lastMosaicProbeAt;
    final AtomicBoolean mosaicProbeBusy=new AtomicBoolean();
    int mosaicFailures;
    long mosaicFrameStart,mosaicFrames;
    volatile int mosaicFps;
    Engine(Events events,AuthStore auth){this.events=events;this.auth=auth;commands.scheduleWithFixedDelay(this::tick,2,2,TimeUnit.SECONDS);tvLink.watchCast(this::pollCast);}
    static final class NestFailure extends IOException {final int status;NestFailure(int status,String message){super(message);this.status=status;}}
    static final class Session {
        final String id;final String name;final JSONObject endpoint;
        volatile JSONObject status=new JSONObject(),format=new JSONObject();
        volatile Protocol input;volatile Video video;volatile AudioPlayback audio;
        final AudioPlayout.SessionClock playoutClock=new AudioPlayout.SessionClock();
        volatile boolean connected,streaming,audioPlaying,audioEnabled,audioSynchronized;
        boolean phoneCast;
        volatile String route="",mediaRoute="",problem="",audioProblem="",audioOutput="";
        final AtomicBoolean activityReported=new AtomicBoolean(),linkedConnection=new AtomicBoolean();
        final AtomicBoolean checkingClocks=new AtomicBoolean(),directProbing=new AtomicBoolean(),stateQueued=new AtomicBoolean();
        volatile boolean castFrameShown;
        int failures,videoFailures,audioFailures;volatile int mediaEpoch,audioEpoch,connectionEpoch;
        long nextConnect,nextVideo,nextAudio,nextDirectProbe,lastRouteRefreshAt,lastFrame,frameStart,frames,latency,authorizedEpoch,lastIngestWakeAt;int fps,bitrate;
        volatile String lastDirectDiag="";
        Session(String id,String name,JSONObject endpoint){this.id=id;this.name=name;this.endpoint=endpoint;}
    }
    Session current(){return sessions.get(active);}
    void async(Runnable action){if(!closed)commands.execute(action);}
    static final class Identity {final long epoch;final String relay,token;Identity(long e,String r,String t){epoch=e;relay=r;token=t;}}
    Identity identity(){synchronized(authLock){return new Identity(authEpoch,relay,token);}}
    boolean same(Identity i){return authEpoch==i.epoch&&relay.equals(i.relay)&&token.equals(i.token);}
    void offerTvLink(){
        Identity who=identity();if(who.token.isEmpty())return;
        tvLink.offer(command->nest(who,command,5000),data->{
            synchronized(authLock){if(!same(who))return;}
            pendingTvUpdate.set(()->applyTvLink(who,data));queueTvUpdate();
        });
    }
    void stopTvLink(){if(castActive)answerCast(castId,false);else tvLink.stop();}
    void configureCastReceiver(java.util.function.Supplier<NearbyTv.ReceiverIdentity> receiver,android.content.SharedPreferences preferences){
        castReceiver=receiver;castPreferences=preferences;
    }
    boolean hasRememberedPhone(){return !castPreferences.getString("cast-phone","").isEmpty();}
    void forgetPhone(){
        synchronized(authLock){
            castPreferences.edit().remove("cast-phone").apply();
            events.event("tv-cast-trust",Protocol.json("remembered",false));
        }
    }
    boolean nearbyOffer(NearbyTv.Offer offer){
        synchronized(authLock){
            if(!foreground||closed||tvLinked||!castId.isEmpty())return false;
            if(!token.isEmpty()&&!relay.isEmpty()&&!NearbyTv.sameRelay(offer.relay,relay))return false;
            nearbyOffer=offer;
            castId=offer.id;
            castSeen=System.nanoTime();
            tvLink.castAction(()->verifyOffer(offer));
            return true;
        }
    }
    private void verifyOffer(NearbyTv.Offer offer){
        Identity who=identity();
        try{
            String proof=offer.proof();
            JSONObject reply=castRequest(new Identity(who.epoch,offer.relay,proof),"tv-nearby-cast-receiver-state",
                Protocol.json("id",offer.id));
            synchronized(authLock){
                if(!same(who)||!foreground||nearbyOffer!=offer)return;
                if(!"pending".equals(reply.optString("state"))){receiveCast(who,reply);return;}
                nearbyProof=proof;
            }
            JSONObject cast=reply.getJSONObject("cast");
            String remembered=castPreferences.getString("cast-phone","");
            if(!remembered.isEmpty()&&NearbyTv.sameRelay(offer.relay,castPreferences.getString("cast-relay",""))&&
                (remembered.equals(cast.optString("sender"))||remembered.equals(cast.optString("sessionSender")))){
                answerOffer(who,offer,true);
            }else receiveCast(who,reply);
        }catch(Exception unavailable){
            synchronized(authLock){
                if(same(who)&&nearbyOffer==offer){receiveCast(who,Protocol.json("state","closed"));error("casting",unavailable);}
            }
        }
    }
    private void pollCastInbox(Identity who){
        NearbyTv.ReceiverIdentity receiver=castReceiver.get();
        if(receiver==null)return;
        java.util.List<String> checked=new java.util.ArrayList<>();
        for(String relay:java.util.Arrays.asList(who.relay,castPreferences.getString("cast-relay",""),auth.preferredRelay())){
            if(relay.isEmpty()||checked.stream().anyMatch(previous->NearbyTv.sameRelay(previous,relay)))continue;
            checked.add(relay);
            try{
                JSONObject reply=castRequest(new Identity(who.epoch,relay,receiver.inboxProof()),"tv-nearby-cast-receiver-inbox",
                    Protocol.json("cast",Protocol.json("receiver",receiver.id)));
                if(!"pending".equals(reply.optString("state")))continue;
                JSONObject cast=reply.getJSONObject("cast");
                String senderRelay=cast.optString("inviteRelay");
                if(!NearbyTv.sameRelay(relay,senderRelay)||receiver!=castReceiver.get())continue;
                if(nearbyOffer(receiver.offer(reply.getString("id"),senderRelay,cast.getString("name"))))return;
            }catch(Exception unavailable){/* An older or temporarily unreachable Nest has no inbox. */}
        }
    }
    private void pollCast(){
        Identity who=identity();
        NearbyTv.Offer offer=nearbyOffer;
        String proof=nearbyProof;
        if(!foreground)return;
        if(offer==null){
            long nowNs=System.nanoTime();
            long pollEveryNs=!active.isEmpty()&&!tvLinked?TimeUnit.SECONDS.toNanos(20):TimeUnit.SECONDS.toNanos(8);
            if(lastInboxPollNs!=0&&nowNs-lastInboxPollNs<pollEveryNs)return;
            lastInboxPollNs=nowNs;
            pollCastInbox(who);return;
        }
        if(proof.isEmpty()){
            if(System.nanoTime()-castSeen>=TimeUnit.SECONDS.toNanos(45))receiveCast(who,Protocol.json("state","closed"));
            return;
        }
        Session view=sessions.get(castViewId);
        JSONObject data=Protocol.json("machine",castMachine,"pauseReady",castActive&&castPaused&&view!=null&&view.castFrameShown);
        JSONObject payload=Protocol.json("id",offer.id,"cast",data);
        try{receiveCast(who,castRequest(new Identity(who.epoch,offer.relay,proof),"tv-nearby-cast-receiver-state",payload));}
        catch(Exception unavailable){
            if(System.nanoTime()-castSeen>=TimeUnit.SECONDS.toNanos(12))receiveCast(who,Protocol.json("state","closed"));
        }
    }
    void answerCast(String id,boolean accept){
        Identity who=identity();
        NearbyTv.Offer offer=nearbyOffer;
        if(!foreground||offer==null||id.isEmpty()||!id.equals(castId))return;
        tvLink.castAction(()->{
            try{answerOffer(who,offer,accept);}
            catch(Exception failure){synchronized(authLock){if(same(who))error("casting",failure);}}
        });
    }
    private void answerOffer(Identity who,NearbyTv.Offer offer,boolean accept)throws Exception{
        final String proof;
        final boolean end;
        synchronized(authLock){
            if(!same(who)||!foreground||nearbyOffer!=offer)return;
            proof=nearbyProof;
            if(proof.isEmpty())return;
            end=castActive||!accept;
            if(end)receiveCast(who,Protocol.json("state","closed"));
        }
        JSONObject reply=castRequest(new Identity(who.epoch,offer.relay,proof),
            end?"tv-nearby-cast-receiver-close":"tv-nearby-cast-receiver-reply",
            Protocol.json("id",offer.id,"cast",Protocol.json("accept",accept)));
        synchronized(authLock){
            if(end||!same(who)||!foreground||nearbyOffer!=offer)return;
            if("linked".equals(reply.optString("state"))){
                String sender=reply.getJSONObject("cast").optString("sender");
                if(sender.matches("[A-F0-9]{64}")&&(!sender.equals(castPreferences.getString("cast-phone",""))||
                    !NearbyTv.sameRelay(offer.relay,castPreferences.getString("cast-relay","")))){
                    if(castPreferences.edit().putString("cast-phone",sender).putString("cast-relay",offer.relay).commit())
                        events.event("tv-cast-trust",Protocol.json("remembered",true));
                    else events.event("notice",Protocol.json("message","Could not save the phone's approval."));
                }
            }
            receiveCast(who,reply);
        }
    }
    private JSONObject castRequest(Identity who,String op,JSONObject payload)throws Exception{
        return TvPresentationLink.castRequest(command->nest(who,command,3500),op,payload);
    }
    private void receiveCast(Identity who,JSONObject data){
        synchronized(authLock){
            if(!same(who)||!foreground)return;
            castSeen=System.nanoTime();
            String state=data.optString("state");
            boolean wasActive=castActive;
            String oldId=castId;
            JSONObject cast=data.optJSONObject("cast");
            if("closed".equals(state)||cast==null){clearCast();}
            else{
                castId=data.optString("id");castMachine=cast.optString("machine");
                castActive="linked".equals(state);castPaused=cast.optBoolean("paused");
            }
            if(!oldId.isEmpty()||!castId.isEmpty()){
                String offerRelayHost="";
                NearbyTv.Offer currentOffer=nearbyOffer;
                if(currentOffer!=null){
                    try{String host=new URI(currentOffer.relay).getHost();if(host!=null)offerRelayHost=host;}catch(Exception ignored){}
                }
                events.event("tv-cast",Protocol.json("id",castId,"state",state,"name",cast==null?"":cast.optString("name"),
                    "machine",castMachine,"paused",castPaused,"relayHost",offerRelayHost));
            }
            if(castActive||wasActive){
                pendingTvUpdate.set(()->{if(foreground)applyNearbyCast(who,data);});queueTvUpdate();
            }
        }
    }
    private void clearCast(){castId="";castMachine="";castActive=false;castPaused=false;nearbyOffer=null;nearbyProof="";}
    boolean isCasting(String id){return castActive&&castViewId.equals(id);}
    boolean holdingCast(String id){return isCasting(id)&&castPaused;}
    boolean castFrameDisplayed(String id,Surface surface){
        synchronized(authLock){
            Session s=sessions.get(id);
            if(!isCasting(id)||s==null||surfaces.get(id)!=surface||s.lastFrame<=0||!Video.presentationFrame(s.format))return false;
            if(!s.castFrameShown){s.castFrameShown=true;if(castPaused)tvLink.castAction(this::pollCast);}
            return true;
        }
    }
    private void queueTvUpdate(){
        if(closed||!tvUpdateQueued.compareAndSet(false,true))return;
        async(()->{try{Runnable update=pendingTvUpdate.getAndSet(null);if(update!=null)update.run();}
            finally{tvUpdateQueued.set(false);if(pendingTvUpdate.get()!=null)queueTvUpdate();}});
    }
    private void applyNearbyCast(Identity who,JSONObject data){
        final int intent;
        synchronized(authLock){
            if(!same(who)||!foreground)return;
            if(!"linked".equals(data.optString("state"))){restoreTvTabs();castViewId="";return;}
            if(!castActive||!castId.equals(data.optString("id")))return;
            JSONObject cast=data.optJSONObject("cast");
            JSONObject endpoint=cast==null?null:cast.optJSONObject("endpoint");
            if(endpoint==null||!"cloud".equals(endpoint.optString("route")))return;
            String viewId="cast:"+castId+":"+castMachine;
            Session current=sessions.get(viewId);
            if(current!=null&&current.endpoint.toString().equals(endpoint.toString()))return;
            if(!tvLinked){
                savedTabs=new ArrayList<>(tabs);savedActive=active;savedLayout=layout;tvLinked=true;
                for(String id:savedTabs){Session s=sessions.get(id);if(s!=null)stopMedia(s);}
            }
            if(!castViewId.isEmpty())removeSession(castViewId);
            Session view=new Session(viewId,cast.optString("name"),endpoint);
            view.phoneCast=true;view.audioEnabled=true;view.authorizedEpoch=who.epoch;
            sessions.put(viewId,view);castViewId=viewId;
            tabs.clear();tabs.add(viewId);active=viewId;layout=1;intent=selection.incrementAndGet();
            events.event("tv-presentation",Protocol.json("linked",true,"casting",true,"tabs",
                new JSONArray().put(Protocol.json("id",viewId,"name",view.name)),"active",viewId,"selection",intent));
            arrange();events.audioFocus(wantsAudio());
        }
        ensureVisible(intent);
    }
    private void applyTvLink(Identity who,JSONObject data){
        String state=data.optString("state");int intent;
        synchronized(authLock){
            if(!same(who))return;
            if(!"linked".equals(state)){
                if("closed".equals(state))restoreTvTabs();
                events.event("tv-link",data);
                return;
            }
        }
        JSONArray machines=data.optJSONArray("machines");List<String> requested=new ArrayList<>();
        if(machines!=null)for(int i=0;i<machines.length()&&i<32;i++)requested.add(machines.optString(i));
        String chosen=data.optString("active");boolean first;
        synchronized(authLock){
            if(!same(who))return;
            first=!tvLinked;
            if(first){savedTabs=new ArrayList<>(tabs);savedActive=active;savedLayout=layout;linkedLayoutChosen=false;tvLinked=true;}
            if(!first&&requestedTvTabs.equals(requested)&&requestedTvActive.equals(chosen))return;
        }
        // All endpoints are looked up locally through the TV's existing Nest account.
        // A linked selection contains machine IDs only.
        List<Session> opened=new ArrayList<>();
        boolean complete=true;
        if(requested.stream().anyMatch(id->!profiles.containsKey(id))){
            try{if(same(who))refresh();}catch(Exception unavailable){complete=false;}
        }
        for(String id:requested){
            try{opened.add(obtain(id,who));}
            catch(Exception unavailable){complete=false;}
        }
        synchronized(authLock){
            if(!same(who)||!tvLinked)return;
            List<String> desired=new ArrayList<>();JSONArray tabData=new JSONArray();
            for(Session s:opened)if(authorized(s)){desired.add(s.id);tabData.put(Protocol.json("id",s.id,"name",s.name));}else complete=false;
            for(String id:new ArrayList<>(sessions.keySet()))if(!desired.contains(id)){
                Session s=sessions.get(id);if(s==null)continue;
                if(savedTabs.contains(id))stopMedia(s);else removeSession(id);
            }
            requestedTvTabs=complete?new ArrayList<>(requested):Collections.emptyList();requestedTvActive=complete?chosen:"";
            String target=desired.contains(chosen)?chosen:desired.isEmpty()?"":desired.get(0);
            int layoutForLink=castActive?1:linkedLayoutChosen?layout:desired.size()>4?9:desired.size()>1?4:1;
            if(layoutForLink!=layout){layout=layoutForLink;stopActiveVideo();}
            tabs.clear();tabs.addAll(desired);active=target;intent=selection.incrementAndGet();
            events.event("tv-link",Protocol.json("state","linked"));
            events.event("tv-presentation",Protocol.json("linked",true,"tabs",tabData,"active",active,"selection",intent));
            arrange();events.audioFocus(wantsAudio());
        }
        ensureVisible(intent);
    }
    private void restoreTvTabs(){
        if(!tvLinked)return;
        tvLinked=false;
        for(String id:new ArrayList<>(sessions.keySet()))if(!savedTabs.contains(id))removeSession(id);
        tabs.clear();tabs.addAll(savedTabs);active=savedActive;
        layout=savedLayout;stopActiveVideo();
        savedTabs=requestedTvTabs=Collections.emptyList();savedActive=requestedTvActive="";
        JSONArray tabData=new JSONArray();
        for(String id:tabs){Session s=sessions.get(id);if(s!=null)tabData.put(Protocol.json("id",id,"name",s.name));}
        int intent=selection.incrementAndGet();
        events.event("tv-presentation",Protocol.json("linked",false,"tabs",tabData,"active",active,"selection",intent));
        arrange();events.audioFocus(wantsAudio());async(()->ensureVisible(intent));
    }
    private void resetTvLink(){
        tvLink.reset();pendingTvUpdate.set(null);tvLinked=false;clearCast();
        savedTabs=requestedTvTabs=Collections.emptyList();savedActive=requestedTvActive="";
    }
    static final class StaleHost extends IOException {StaleHost(){super("Connection ownership changed");}}
    static final class HostContext {
        final Identity who;final Session session;final Protocol wire;final int generation;final long projectionEpoch,incarnation;
        HostContext(Identity who,Session session,Protocol wire,int generation,long projectionEpoch,long incarnation){this.who=who;this.session=session;this.wire=wire;this.generation=generation;this.projectionEpoch=projectionEpoch;this.incarnation=incarnation;}
    }
    // Caller holds authLock. Inventory/profile authorization is current and the
    // session keeps the endpoint pinned when it was explicitly authorized.
    boolean authorized(Session s){
        if(s.authorizedEpoch!=authEpoch||sessions.get(s.id)!=s)return false;
        if(s.phoneCast)return isCasting(s.id);
        JSONObject item=null;JSONArray snapshot=inventory;
        if(snapshot!=null)for(int i=0;i<snapshot.length();i++){JSONObject candidate=snapshot.optJSONObject(i);if(candidate!=null&&s.id.equals(candidate.optString("id"))){item=candidate;break;}}
        if(item==null||Boolean.FALSE.equals(item.opt("allowed")))return false;
        JSONObject profile=profiles.get(s.id);
        return profile==null?role.equals("Admin"):sameEndpoint(s.endpoint,profile.optJSONObject("endpoint"));
    }
    private static boolean sameEndpoint(JSONObject saved,JSONObject current){
        if(current==null)return false;
        if(saved.toString().equals(current.toString()))return true;
        return sameEndpointFields(saved,current)&&sameEndpointFields(current,saved);
    }
    private static boolean sameEndpointFields(JSONObject left,JSONObject right){
        for(Iterator<String> keys=left.keys();keys.hasNext();){
            String key=keys.next();
            if(!key.equals("localNetworks")&&!key.equals("route")&&(!right.has(key)||!String.valueOf(left.opt(key)).equals(String.valueOf(right.opt(key)))))return false;
        }
        return true;
    }
    private JSONObject routeEndpoint(Session s){
        JSONObject profile=profiles.get(s.id);
        JSONObject current=profile==null?null:profile.optJSONObject("endpoint");
        JSONObject ep=!s.phoneCast&&sameEndpoint(s.endpoint,current)?current:s.endpoint;
        if(!s.phoneCast&&ep!=null){
            JSONArray hints=ep.optJSONArray("localNetworks");
            if(hints==null||hints.length()==0){
                JSONObject item=inventoryItem(s.id,s.name);
                JSONObject localTarget=item==null?null:item.optJSONObject("localTarget");
                JSONArray invNets=localTarget==null?null:localTarget.optJSONArray("networks");
                String expectedFp=ep.optString("fingerprint","");
                if(invNets!=null&&invNets.length()>0&&!expectedFp.isEmpty()&&expectedFp.equalsIgnoreCase(localTarget.optString("fingerprint",""))){
                    try{ep=new JSONObject(ep.toString()).put("localNetworks",invNets);}catch(JSONException ignored){}
                }
            }
        }
        return ep;
    }
    private JSONObject mediaEndpoint(Session s){
        Protocol p=s.input;
        if(!s.phoneCast&&p!=null&&!p.usesRelay()&&"direct".equals(p.route)){
            try{return p.directMediaEndpoint();}catch(JSONException ignored){}
        }
        return routeEndpoint(s);
    }
    boolean currentHost(HostContext call){
        return same(call.who)&&authorized(call.session)&&(call.session.phoneCast||call.incarnation>0&&call.incarnation==birdEye.incarnation(call.session.id))&&ConnectionOwnership.current(call.session.authorizedEpoch,call.who.epoch,authEpoch,
            call.session,sessions.get(call.session.id),call.wire,call.session.input,call.generation,call.session.connectionEpoch);
    }
    HostContext hostContext(Session s)throws StaleHost{
        synchronized(authLock){Identity who=identity();if(!authorized(s)||s.input==null)throw new StaleHost();return new HostContext(who,s,s.input,s.connectionEpoch,birdEye.epoch(),birdEye.incarnation(s.id));}
    }
    JSONObject hostCall(HostContext call,JSONObject request)throws Exception{
        synchronized(authLock){if(!currentHost(call))throw new StaleHost();}
        JSONObject reply=call.wire.call(request); // No identity lock held during IO.
        synchronized(authLock){if(!currentHost(call))throw new StaleHost();}
        return reply;
    }
    JSONObject nest(Identity who,JSONObject command,int timeout)throws Exception{
        URI u=new URI(who.relay);String scheme=u.getScheme();if(!"wss".equals(scheme)&&!"ws".equals(scheme))throw new IOException("Enter a wss:// Nest address");if(scheme.equals("ws")&&!"127.0.0.1".equals(u.getHost())&&!"localhost".equals(u.getHost()))throw new IOException("Nest sign-in requires HTTPS");
        if(u.getUserInfo()!=null||u.getFragment()!=null||u.getQuery()!=null)throw new IOException("Invalid Nest address");
        URL url=new URI(scheme.equals("wss")?"https":"http",null,u.getHost(),u.getPort(),u.getPath(),null,null).toURL();HttpURLConnection c=(HttpURLConnection)url.openConnection();c.setInstanceFollowRedirects(false);c.setConnectTimeout(Math.min(8000,timeout));c.setReadTimeout(timeout);c.setRequestMethod("POST");c.setDoOutput(true);c.setRequestProperty("Content-Type","application/json");if(!who.token.isEmpty())c.setRequestProperty("Authorization","Bearer "+who.token);byte[] body=command.toString().getBytes(StandardCharsets.UTF_8);c.setFixedLengthStreamingMode(body.length);
        ScheduledFuture<?> deadline=deadlines.schedule(c::disconnect,timeout,TimeUnit.MILLISECONDS);
        boolean keepAlive=false;
        try{
            try(OutputStream out=c.getOutputStream()){out.write(body);}
            int code=c.getResponseCode();
            long contentLen=c.getContentLengthLong();
            int lenHint=contentLen>0&&contentLen<=4*1024*1024?(int)contentLen:-1;
            byte[] payloadBytes;
            try(InputStream input=code<400?c.getInputStream():c.getErrorStream()){
                payloadBytes=read(input,4*1024*1024,lenHint);
            }
            keepAlive=true;
            JSONObject reply=new JSONObject(new String(payloadBytes,StandardCharsets.UTF_8));
            if(code<200||code>=300)throw new NestFailure(code,reply.optString("error","Nest request failed ("+code+")"));
            return reply;
        }finally{deadline.cancel(false);if(!keepAlive)c.disconnect();}
    }
    static byte[] read(InputStream in,int maximum)throws Exception{return read(in,maximum,-1);}
    static byte[] read(InputStream in,int maximum,int lenHint)throws Exception{
        if(in==null)throw new IOException("Empty response");
        if(lenHint>0&&lenHint<=maximum){
            byte[] exact=new byte[lenHint];
            int pos=0;
            while(pos<lenHint){
                int n=in.read(exact,pos,lenHint-pos);
                if(n<0)break;
                pos+=n;
            }
            return pos==lenHint?exact:Arrays.copyOf(exact,pos);
        }
        ByteArrayOutputStream out=new ByteArrayOutputStream(8192);byte[] b=new byte[8192];int n;
        while((n=in.read(b))!=-1){if(out.size()+n>maximum)throw new IOException("Response too large");out.write(b,0,n);}
        return out.toByteArray();
    }
    void saveIdentity(){try{auth.save(relay,username,role,token,sessionExpires);}catch(Exception e){events.event("notice",Protocol.json("message","Signed in, but this TV could not save the session."));}}
    void login(String url,String user,String password){final long epoch;synchronized(authLock){resetTvLink();epoch=++authEpoch;selection.incrementAndGet();birdEye.reset();}async(()->{try{
        String normalized=url.trim();if(!normalized.contains("://"))normalized="wss://"+normalized;URI u=new URI(normalized);if(u.getPath().isEmpty()||u.getPath().equals("/"))normalized=normalized.replaceAll("/+$","")+"/relay";
        JSONObject r=nest(new Identity(epoch,normalized,""),Protocol.json("op","login","username",user,"password",password),10000),login=r.getJSONObject("login");if(login.optBoolean("mustChange"))throw new IOException("Set a new password in your Windows Nest viewer before signing in here.");
        synchronized(authLock){if(authEpoch!=epoch)return;for(String id:new ArrayList<>(sessions.keySet()))disconnect(id);profiles.clear();birdEye.reset();relay=normalized;token=login.getString("token");username=login.getString("username");role=login.optString("role","User");sessionExpires=login.optString("expires",r.optString("sessionExpires",""));saveIdentity();}
        refresh();synchronized(authLock){if(authEpoch==epoch)events.event("signedIn",Protocol.json("username",username,"role",role));}
    }catch(Exception e){synchronized(authLock){if(authEpoch==epoch)error("login",e);}}});}
    void restoreLogin(){final long epoch;synchronized(authLock){epoch=++authEpoch;selection.incrementAndGet();birdEye.reset();}async(()->{boolean loaded=false;try{JSONObject saved=auth.load();if(saved==null)return;
        synchronized(authLock){if(authEpoch!=epoch)return;birdEye.reset();relay=saved.getString("relay");username=saved.getString("username");role=saved.optString("role","User");token=saved.getString("token");sessionExpires=saved.optString("sessionExpires","");loaded=true;events.event("restoring",Protocol.json("url",relay,"username",username));}
        refresh();synchronized(authLock){if(authEpoch==epoch)events.event("signedIn",Protocol.json("username",username,"role",role));}
    }catch(Exception e){synchronized(authLock){if(authEpoch!=epoch)return;if(e instanceof NestFailure&&(((NestFailure)e).status==401||((NestFailure)e).status==403)){auth.clear();token="";events.event("restoreFailed",Protocol.json("retry",false,"message","Your saved Nest sign-in expired. Sign in again."));}
        else if(loaded){events.event("restoreFailed",Protocol.json("retry",true,"message","Could not reach Nest. Your saved sign-in is kept; select Retry."));}
        else{auth.clear();token="";events.event("restoreFailed",Protocol.json("retry",false,"message","Saved sign-in is unavailable. Sign in again."));}}
    }});}
    void logout(){Identity old;synchronized(authLock){old=identity();resetTvLink();authEpoch++;selection.incrementAndGet();auth.clear();token="";username="";role="";relay="";sessionExpires="";profiles.clear();birdEye.reset();inventory=new JSONArray();recentCodexTriggers=new JSONArray();for(String id:new ArrayList<>(sessions.keySet()))disconnect(id);events.event("signedOut",Protocol.json("relay",auth.preferredRelay()));}async(()->{try{if(!old.token.isEmpty())nest(old,Protocol.json("op","logout"),3000);}catch(Exception ignored){}});}
    void refresh()throws Exception{
        Identity who=identity();long catalogEpoch=birdEye.epoch();JSONObject r=nest(who,Protocol.json("op","list"),10000);String newRole=r.optString("role",role);Map<String,JSONObject> nextProfiles=new LinkedHashMap<>();JSONArray items=r.optJSONArray("profiles");if(items!=null)for(int i=0;i<items.length();i++){JSONObject p=items.getJSONObject(i),ep=p.getJSONObject("endpoint");JSONArray cloud=ep.optJSONArray("cloud");String id=cloud!=null&&cloud.length()>0?cloud.getJSONObject(0).getString("hostId"):p.getString("id");nextProfiles.put(id,p);}
        JSONObject catalog=newRole.equals("Admin")?nest(who,Protocol.json("op","admin-machines"),10000):r;JSONArray nextInventory;long inventoryReceipt=SystemClock.elapsedRealtime();if(newRole.equals("Admin")){nextInventory=catalog.optJSONArray("inventory");inventoryReceipt=SystemClock.elapsedRealtime();}else{nextInventory=new JSONArray();for(Map.Entry<String,JSONObject> p:nextProfiles.entrySet())nextInventory.put(BirdEyeProjection.profileInventory(p.getKey(),p.getValue()));}
        synchronized(authLock){if(!same(who))return;role=newRole;profiles.clear();profiles.putAll(nextProfiles);inventory=nextInventory;recentCodexTriggers=BirdEyeProjection.recentCodexTriggers(catalog.optJSONArray("recentCodexTriggers"));Set<String> authorizedWires=new HashSet<>();for(Session s:sessions.values())if(authorized(s)&&s.connected&&s.input!=null)authorizedWires.add(s.id);if(inventoryReceipt>=0)birdEye.receiveInventory(nextInventory,inventoryReceipt,catalogEpoch,authorizedWires);if(r.has("sessionExpires")){sessionExpires=r.optString("sessionExpires",sessionExpires);saveIdentity();}publishMachines();}
    }
    String enrollmentHost(Protocol wire,Identity who)throws Exception{
        JSONObject challenge=wire==null?null:wire.hello.optJSONObject("controlChallenge");
        if(challenge==null)return null;
        URI signed=new URI(who.relay);
        String signedHost=signed.getHost();
        if(signedHost==null)return null;
        JSONArray enrollments=challenge.optJSONArray("enrollments");
        if(enrollments==null)return null;
        int signedPort=signed.getPort()>0?signed.getPort():("wss".equals(signed.getScheme())?443:80);
        for(int i=0;i<enrollments.length();i++){
            JSONObject enrollment=enrollments.getJSONObject(i);
            URI candidate=new URI(enrollment.getString("url"));
            int candidatePort=candidate.getPort()>0?candidate.getPort():("wss".equals(candidate.getScheme())?443:80);
            if(signedHost.equalsIgnoreCase(candidate.getHost())&&signedPort==candidatePort)return enrollment.getString("hostId");
        }
        return null;
    }
    void sessionActivity(Session s){
        final HostContext call;final String profileId;
        synchronized(authLock){try{call=hostContext(s);}catch(StaleHost ignored){return;}JSONObject profile=profiles.get(s.id);if(profile==null||call.who.token.isEmpty()||!s.activityReported.compareAndSet(false,true))return;profileId=profile.optString("id");}
        async(()->{try{String host=enrollmentHost(call.wire,call.who);if(host==null)return;synchronized(authLock){if(!currentHost(call))return;}
            JSONObject reply=nest(call.who,Protocol.json("op","session-activity","id",profileId,"hostId",host),3000);
            synchronized(authLock){if(currentHost(call)&&reply.has("sessionExpires")){sessionExpires=reply.getString("sessionExpires");saveIdentity();}}
        }catch(Exception e){synchronized(authLock){if(currentHost(call))events.event("notice",Protocol.json("message","Connected. Nest could not extend saved sign-in; its current expiry is unchanged."));}}});
    }
    void refreshVisible(boolean quiet){if(!refreshQueued.compareAndSet(false,true))return;Identity who=identity();async(()->{try{if(!who.token.isEmpty())refresh();}catch(Exception e){synchronized(authLock){if(!same(who))return;if(e instanceof NestFailure&&(((NestFailure)e).status==401||((NestFailure)e).status==403)){logout();events.event("notice",Protocol.json("message","Nest sign-in expired. Sign in again."));return;}events.event("inventoryError",Protocol.json());if(!quiet)error("refresh",e);}}finally{refreshQueued.set(false);}});}
    JSONObject inventoryItem(String id,String name){
        JSONArray snapshot=inventory;if(snapshot!=null)for(int i=0;i<snapshot.length();i++){JSONObject item=snapshot.optJSONObject(i);if(item!=null&&id.equals(item.optString("id")))return item;}
        return Protocol.json("id",id,"name",name);
    }
    JSONObject publicMachine(JSONObject item,Session s){return birdEye.project(item,s!=null&&s.connected,s==null?"local-first":!s.route.isEmpty()?s.route:s.endpoint.optString("route","local-first"),s==null?null:s.problem,SystemClock.elapsedRealtime());}
    void publishMachines(){synchronized(authLock){JSONArray list=new JSONArray();JSONArray snapshot=inventory;if(snapshot!=null)for(int i=0;i<snapshot.length();i++){JSONObject item=snapshot.optJSONObject(i);if(item!=null)list.put(publicMachine(item,sessions.get(item.optString("id"))));}events.event("machines",Protocol.json("items",list,"recentCodexTriggers",recentCodexTriggers));}}
    Session obtain(String id,Identity who)throws Exception{
        if(!same(who))throw new IOException("Sign-in changed before this connection opened");Session exists=sessions.get(id);if(exists!=null&&exists.authorizedEpoch==who.epoch)return exists;
        JSONObject profile=profiles.get(id);if(profile==null&&role.equals("Admin")){JSONArray a=nest(who,Protocol.json("op","admin-connect","hostId",id),10000).getJSONArray("profiles");profile=a.getJSONObject(0);}if(profile==null)throw new IOException("Nest has not granted access to this machine");
        synchronized(authLock){if(!same(who))throw new IOException("Sign-in changed before this connection opened");profiles.put(id,profile);Session s=new Session(id,profile.optString("name",id),new JSONObject(profile.getJSONObject("endpoint").toString()));s.authorizedEpoch=who.epoch;sessions.put(id,s);return s;}
    }


    void select(String id,String requestId){
        final Identity selected;final int intent;synchronized(authLock){if(tvLinked)return;selected=identity();intent=selection.incrementAndGet();}
        async(()->{try{
            Session s=obtain(id,selected);
            synchronized(authLock){
                if(tvLinked||!same(selected)||sessions.get(s.id)!=s||s.authorizedEpoch!=selected.epoch||intent!=selection.get())return;
                selection.runIfCurrent(intent,()->{active=id;if(!tabs.contains(id))tabs.add(id);arrange();
                    events.event("opened",Protocol.json("id",id,"name",s.name,"requestId",requestId,"selection",intent,"tabs",new JSONArray(tabs)));state(s);});
            }
            ensureVisible(intent);
        }catch(Exception e){synchronized(authLock){if(same(selected)&&intent==selection.get())error("connect",e);}}});
    }
    void ensureConnected(Session s,int intent){
        if(tvLinked){
            if(s.linkedConnection.compareAndSet(false,true))work.execute(()->{
                try{ensureConnectedNow(s,intent);}finally{s.linkedConnection.set(false);}
            });
            return;
        }
        if(!s.linkedConnection.get())ensureConnectedNow(s,intent);
    }
    private void ensureConnectedNow(Session s,int intent){
        synchronized(authLock){if(intent!=selection.get()||!authorized(s)||!foreground||!visibleIds().contains(s.id))return;}
        try{
            if(!s.connected)connect(s);
            synchronized(authLock){if(intent==selection.get()&&authorized(s)&&foreground&&visibleIds().contains(s.id)){startVideo(s);state(s);}}
        }catch(Exception e){if(!(e instanceof StaleHost))drop(s,e);}
    }
    void connect(Session s)throws Exception{
        final Identity who;final int connection;final long catalogEpoch;final String viewerName;
        synchronized(authLock){who=identity();if(!authorized(s))throw new StaleHost();catalogEpoch=birdEye.epoch();connection=++s.connectionEpoch;s.playoutClock.reset();viewerName=username;}
        Protocol p=Protocol.open(routeEndpoint(s));final HostContext call;
        synchronized(authLock){if(!same(who)||!authorized(s)||connection!=s.connectionEpoch){p.close();return;}s.input=p;call=new HostContext(who,s,p,connection,catalogEpoch,birdEye.incarnation(s.id));}
        try{
            JSONObject registration=Protocol.json("op","viewer-register","text",s.phoneCast?"BiRD phone cast":viewerName+" · Perch","clientVersion",BuildConfig.VERSION_NAME);
            // The phone cast's endpoint already grants viewing access, even while Perch is signed out.
            if(!s.phoneCast){
                String host=enrollmentHost(p,who);
                if(host!=null){
                    JSONObject challenge=p.hello.getJSONObject("controlChallenge");
                    synchronized(authLock){if(!currentHost(call))throw new StaleHost();}
                    JSONObject proof=nest(who,Protocol.json("op","control-proof","hostId",host,"challenge",challenge.getString("nonce")),10000).optJSONObject("controlProof");
                    synchronized(authLock){if(!currentHost(call))throw new StaleHost();}
                    if(proof!=null)registration.put("controlProof",proof);
                }
            }
            hostCall(call,registration);JSONObject status=hostCall(call,Protocol.json("op","status"));long received=SystemClock.elapsedRealtime();
            synchronized(authLock){if(!currentHost(call)||!s.phoneCast&&!birdEye.receiveStatus(s.id,status,received,catalogEpoch,call.incarnation))throw new StaleHost();s.status=status;
                s.route=p.route;s.connected=true;s.problem="";s.failures=0;s.lastDirectDiag="";if(!s.phoneCast){sessionActivity(s);publishMachines();}}
            android.util.Log.i("BiRDRoute","["+s.name+"] connected route="+p.route+" target="+p.directHost());
            if(s.phoneCast&&p.hello.optBoolean("presentationPointer"))work.execute(()->watchCastPointer(call));
        }catch(Exception e){p.close();synchronized(authLock){if(s.input==p&&connection==s.connectionEpoch)s.input=null;}throw e;}
    }
    private void watchCastPointer(HostContext call){
        String id=call.session.id;int x=Integer.MIN_VALUE,y=Integer.MIN_VALUE;
        JSONObject request=Protocol.json("op","presentation-pointer-v1");
        try{
            while(foreground&&!closed&&isCasting(id)){
                JSONObject cursor=hostCall(call,request).optJSONObject("cursor");
                int nextX=cursor==null?Integer.MIN_VALUE:cursor.optInt("x",Integer.MIN_VALUE);
                int nextY=cursor==null?Integer.MIN_VALUE:cursor.optInt("y",Integer.MIN_VALUE);
                if(nextX!=x||nextY!=y){x=nextX;y=nextY;events.castPointer(id,call.generation,x,y);}
                Thread.sleep(80);
            }
        }catch(InterruptedException interrupted){Thread.currentThread().interrupt();}
        catch(Exception unavailable){/* Pointer failure leaves video and audio playing. */}
        finally{events.castPointer(id,call.generation,Integer.MIN_VALUE,Integer.MIN_VALUE);}
    }
    void tick(){if(closed||!foreground)return;try{
        Session selected=current();
        for(Session s:sessions.values()){
            synchronized(authLock){if(!authorized(s))continue;}
            if(!s.connected){
                if((visibleIds().contains(s.id)||s.audioEnabled)&&System.currentTimeMillis()>=s.nextConnect){
                    if(tvLinked){ensureConnected(s,selection.get());continue;}
                    if(!s.linkedConnection.get())try{connect(s);}catch(Exception e){if(!(e instanceof StaleHost))drop(s,e);}
                }
                if(!s.connected)continue;
            }
            HostContext call;try{call=hostContext(s);}catch(StaleHost ignored){continue;}
            try{
                long start=System.nanoTime();JSONObject reply=hostCall(call,Protocol.json("op",s.phoneCast?"status":"control-state"));long received=SystemClock.elapsedRealtime();
                synchronized(authLock){if(!currentHost(call))continue;s.latency=(System.nanoTime()-start)/1000000;JSONObject presence=reply.optJSONObject("presence");
                    if(presence!=null&&birdEye.receivePresence(s.id,presence,received,call.projectionEpoch,call.incarnation))s.status.put("presence",presence);state(s);}
            }catch(Exception e){synchronized(authLock){if(currentHost(call)&&!(e instanceof StaleHost))drop(s,e);}}
            synchronized(authLock){if(currentHost(call)){startAudio(s);startVideo(s);maybeProbeDirect(s);}}
        }
        if(mediaHubEnabled&&(layout==4||layout==9)&&!nestSupportsMosaic)probeMosaicSupport(false);
        if(mosaicMode)startMosaic();
        if(selected!=null&&selected==current()&&selected.connected)startVideo(selected);
    }catch(Exception e){error("monitoring",e);}}
    private void logRouteDiag(Session s,String message){
        if(!message.equals(s.lastDirectDiag)){
            s.lastDirectDiag=message;
            android.util.Log.i("BiRDRoute","["+s.name+"] "+message);
        }
    }
    private void maybeProbeDirect(Session s){
        if(s.phoneCast||!s.connected)return;
        boolean onCloud="cloud".equals(s.route)||"cloud".equals(s.mediaRoute)||"media-hub".equals(s.mediaRoute);
        if(!onCloud)return;
        long now=System.currentTimeMillis();
        JSONObject ep=routeEndpoint(s);
        String policy=ep.optString("route","local-first");
        if(!"local-first".equals(policy)){
            logRouteDiag(s,"direct handover skipped: saved route="+policy+" (active="+s.route+" media="+s.mediaRoute+")");
            // Periodically refresh in case an admin changed this machine's Nest routing policy to local-first.
            if(now-s.lastRouteRefreshAt>=60000L&&s.directProbing.compareAndSet(false,true)){
                s.lastRouteRefreshAt=now;
                work.execute(()->{try{refresh();}catch(Exception ignored){}finally{s.directProbing.set(false);}});
            }
            return;
        }
        if(now<s.nextDirectProbe||!s.directProbing.compareAndSet(false,true))return;
        s.nextDirectProbe=now+20000L;
        final Identity who=identity();
        final int connEpoch=s.connectionEpoch;
        final String viewerName=username;
        work.execute(()->{
            Protocol direct=null;
            try{
                JSONObject targetEp;
                long refreshedAt;
                synchronized(authLock){
                    if(!same(who)||!authorized(s)||!s.connected||connEpoch!=s.connectionEpoch)return;
                    if(!"cloud".equals(s.route)&&!"cloud".equals(s.mediaRoute)&&!"media-hub".equals(s.mediaRoute))return;
                    targetEp=routeEndpoint(s);
                    refreshedAt=s.lastRouteRefreshAt;
                }
                JSONArray hints=targetEp.optJSONArray("localNetworks");
                if(hints==null||hints.length()==0||now-refreshedAt>=60000L){
                    try{refresh();s.lastRouteRefreshAt=System.currentTimeMillis();}catch(Exception ignored){}
                    synchronized(authLock){
                        if(!same(who)||!authorized(s)||!s.connected||connEpoch!=s.connectionEpoch)return;
                        if(!"cloud".equals(s.route)&&!"cloud".equals(s.mediaRoute)&&!"media-hub".equals(s.mediaRoute))return;
                        targetEp=routeEndpoint(s);
                    }
                    hints=targetEp.optJSONArray("localNetworks");
                }
                int hintCount=hints==null?0:hints.length();
                List<InetAddress> candidates=LocalHostRoute.candidates(hints);
                android.util.Log.i("BiRDRoute","["+s.name+"] probing direct LAN: route="+s.route+" media="+s.mediaRoute+
                    " host="+targetEp.optString("host","")+" port="+targetEp.optInt("port",0)+
                    " hints="+hintCount+" candidates="+candidates+" local="+LocalHostRoute.describeLocalSubnets());
                direct=Protocol.openDirectOnly(targetEp,1500);
                JSONObject registration=Protocol.json("op","viewer-register","text",viewerName+" · Perch","clientVersion",BuildConfig.VERSION_NAME);
                String host=enrollmentHost(direct,who);
                if(host!=null){
                    JSONObject challenge=direct.hello.getJSONObject("controlChallenge");
                    JSONObject proof=nest(who,Protocol.json("op","control-proof","hostId",host,"challenge",challenge.getString("nonce")),5000).optJSONObject("controlProof");
                    if(proof!=null)registration.put("controlProof",proof);
                }
                direct.call(registration);
                JSONObject status=direct.call(Protocol.json("op","status"));
                Protocol replaced=null;
                String directHost=direct.directHost();
                synchronized(authLock){
                    if(!same(who)||!authorized(s)||!s.connected||connEpoch!=s.connectionEpoch){
                        direct.close();direct=null;return;
                    }
                    replaced=s.input;
                    s.input=direct;direct=null;
                    s.connectionEpoch++;
                    s.playoutClock.reset();
                    s.route="direct";
                    s.status=status;
                    s.problem="";
                    s.nextVideo=0;s.nextAudio=0;s.videoFailures=0;s.audioFailures=0;
                    s.lastDirectDiag="";
                    stopMedia(s);
                    startVideo(s);
                    startAudio(s);
                    state(s);publishMachines();
                }
                android.util.Log.i("BiRDRoute","["+s.name+"] Cloud -> Direct LAN handover succeeded via "+directHost);
                if(replaced!=null)try{replaced.close();}catch(Exception ignored){}
            }catch(Exception unavailable){
                s.lastRouteRefreshAt=0;
                logRouteDiag(s,"direct LAN probe failed: "+unavailable.getClass().getSimpleName()+": "+message(unavailable));
                if(direct!=null)try{direct.close();}catch(Exception ignored){}
            }finally{
                s.directProbing.set(false);
            }
        });
    }
    List<String> visibleIds(){return GridPolicy.visible(new ArrayList<>(tabs),active,layout);}
    private JSONObject cloudEntryFor(Session s,String expectedUrl){
        if(s==null||s.phoneCast||s.endpoint==null)return null;
        JSONArray clouds=s.endpoint.optJSONArray("cloud");
        if(clouds==null||clouds.length()==0)return null;
        for(int i=0;i<clouds.length();i++){
            JSONObject c=clouds.optJSONObject(i);
            if(c==null)continue;
            String url=c.optString("url","");
            if(url.isEmpty()||c.optString("hostId","").isEmpty()||c.optString("key","").isEmpty())continue;
            if(expectedUrl==null||NearbyTv.sameRelay(url,expectedUrl))return c;
        }
        return null;
    }
    private String commonMosaicRelay(List<String> visible){
        if(visible.size()<2)return null;
        String baseUrl=null;
        for(String id:visible){
            Session s=sessions.get(id);
            JSONObject c=cloudEntryFor(s,baseUrl);
            if(c==null)return null;
            if(baseUrl==null)baseUrl=c.optString("url","");
        }
        return baseUrl;
    }
    private boolean shouldUseMosaic(List<String> visible){
        return mediaHubEnabled&&!castActive&&(layout==4||layout==9)&&visible.size()>1&&
            nestSupportsMosaic&&System.currentTimeMillis()>=mosaicFallbackUntil&&commonMosaicRelay(visible)!=null;
    }
    private void probeMosaicSupport(boolean force){
        if(!mediaHubEnabled||closed)return;
        long now=System.currentTimeMillis();
        if(!force&&now-lastMosaicProbeAt<20000L)return;
        if(!mosaicProbeBusy.compareAndSet(false,true))return;
        lastMosaicProbeAt=now;
        Identity who=identity();
        String targetRelay=who.relay.isEmpty()?auth.preferredRelay():who.relay;
        work.execute(()->{
            try{
                JSONObject info=MediaHubClient.fetchInfo(targetRelay,force);
                boolean supported=info!=null&&info.optBoolean("enabled")&&info.optBoolean("mosaic");
                boolean flipped=supported!=nestSupportsMosaic;
                nestSupportsMosaic=supported;
                if(flipped&&foreground&&!closed){
                    async(()->{
                        if(shouldUseMosaic(visibleIds())!=mosaicMode){
                            arrange();ensureVisible(selection.get());
                        }
                    });
                }
            }finally{mosaicProbeBusy.set(false);}
        });
    }
    void setMosaicSurface(Surface next){
        mosaicSurface=next;
        if(next!=null&&mosaicMode)async(this::startMosaic);
    }
    void clearMosaicSurface(Surface expected){
        if(mosaicSurface==expected){
            mosaicSurface=null;
            stopMosaic(false);
        }
    }
    private void wakeMosaicIngest(Session s,String cloudUrl){
        if(s==null||!s.connected||s.phoneCast||cloudUrl==null||cloudUrl.isEmpty())return;
        long now=System.currentTimeMillis();
        if(now-s.lastIngestWakeAt<10000L)return;
        s.lastIngestWakeAt=now;
        final HostContext call;
        try{call=hostContext(s);}catch(StaleHost ignored){return;}
        work.execute(()->{
            try{hostCall(call,Protocol.json("op",MediaHubClient.INGEST_OP,"text",cloudUrl));}
            catch(Exception ignored){s.lastIngestWakeAt=0;}
        });
    }
    void stopMosaic(boolean clearRetry){
        MosaicVideo prev;
        synchronized(this){
            mosaicEpoch++;
            prev=activeMosaic;
            activeMosaic=null;
            mosaicIds=Collections.emptyList();
            mosaicLayout=0;
            mosaicFrameStart=0;mosaicFrames=0;mosaicFps=0;
            if(clearRetry){mosaicFailures=0;nextMosaicRetryAt=0;}
        }
        if(prev!=null)prev.stop();
        for(Session s:sessions.values()){
            if("media-hub-mosaic".equals(s.mediaRoute)){
                s.streaming=false;s.mediaRoute="";s.lastFrame=0;s.fps=0;
            }
        }
    }
    void startMosaic(){
        if(!foreground||closed||!mosaicMode)return;
        List<String> visible=visibleIds();
        if(!shouldUseMosaic(visible)){arrange();return;}
        String cloudUrl=commonMosaicRelay(visible);
        if(cloudUrl==null)return;
        for(String id:visible){Session s=sessions.get(id);if(s!=null&&s.connected)wakeMosaicIngest(s,cloudUrl);}
        Surface target=mosaicSurface;
        if(target==null||!target.isValid())return;
        if(activeMosaic!=null&&visible.equals(mosaicIds)&&layout==mosaicLayout)return;
        if(System.currentTimeMillis()<nextMosaicRetryAt)return;

        JSONArray slots=new JSONArray();
        boolean allDirect=true;
        int audioDelay=0;
        for(String id:visible){
            Session s=sessions.get(id);
            JSONObject c=cloudEntryFor(s,cloudUrl);
            if(s==null||c==null)return;
            slots.put(Protocol.json("hostId",c.optString("hostId"),"key",c.optString("key")));
            if("cloud".equals(s.route))allDirect=false;
            Protocol p=s.input;
            if(p!=null&&p.hello!=null){
                int offered=p.hello.optInt("videoPlayoutMs",p.hello.optInt("audioPlayoutDelayMs",400));
                if(offered>=120&&offered<=400)audioDelay=Math.max(audioDelay,offered);
            }
        }
        if(audioDelay==0)audioDelay=400;

        final int currentLayout=layout;
        final List<String> slotIds=new ArrayList<>(visible);
        int fps=currentLayout==9?20:30;
        int bitrate=allDirect?(currentLayout==9?5000000:6000000):3000000;
        stopMosaic(false);
        final int epoch;
        final MosaicVideo next;
        synchronized(this){
            if(!foreground||closed||!mosaicMode||mosaicSurface!=target)return;
            epoch=++mosaicEpoch;
            mosaicIds=slotIds;
            mosaicLayout=currentLayout;
            next=new MosaicVideo(cloudUrl,slots,currentLayout,fps,bitrate,audioDelay,target,new MosaicVideo.Listener(){
                @Override public void connected(String route){
                    async(()->{
                        if(epoch!=mosaicEpoch||!mosaicMode)return;
                        mosaicFailures=0;
                        for(String id:slotIds){
                            Session s=sessions.get(id);
                            if(s!=null){s.mediaRoute=route;s.streaming=true;s.problem="";state(s);}
                        }
                    });
                }
                @Override public void frame(JSONObject format,int pktBitrate){
                    if(epoch!=mosaicEpoch||!mosaicMode)return;
                    long now=System.currentTimeMillis();
                    boolean first=mosaicFrameStart==0;
                    if(first)mosaicFrameStart=now;
                    mosaicFrames++;
                    long span=now-mosaicFrameStart;
                    boolean publish=first||span>=1000;
                    if(span>=1000){
                        mosaicFps=(int)(mosaicFrames*1000/span);
                        mosaicFrames=0;
                        mosaicFrameStart=now;
                    }
                    for(String id:slotIds){
                        Session s=sessions.get(id);
                        if(s!=null){
                            s.format=format;s.bitrate=pktBitrate;s.lastFrame=now;s.fps=mosaicFps;
                            s.mediaRoute="media-hub-mosaic";s.streaming=true;s.problem="";
                            if(publish)queueState(s);
                        }
                    }
                }
                @Override public void failed(Exception failure){
                    async(()->{
                        if(epoch!=mosaicEpoch)return;
                        activeMosaic=null;
                        mosaicIds=Collections.emptyList();
                        mosaicLayout=0;
                        mosaicFailures++;
                        if(mosaicFailures>=2){
                            mosaicFallbackUntil=System.currentTimeMillis()+30000L;
                            mosaicFailures=0;
                            mosaicMode=false;
                            arrange();
                            ensureVisible(selection.get());
                        }else{
                            nextMosaicRetryAt=System.currentTimeMillis()+1500L;
                        }
                    });
                }
            });
            activeMosaic=next;
        }
        events.audioFocus(wantsAudio());
        work.execute(next);
    }
    void ensureVisible(int intent){for(String id:visibleIds()){Session s=sessions.get(id);if(s!=null)ensureConnected(s,intent);}if(mosaicMode)startMosaic();}
    void arrange(){
        List<String> visible=visibleIds();
        if(mediaHubEnabled&&(layout==4||layout==9)&&visible.size()>1&&!nestSupportsMosaic)probeMosaicSupport(false);
        boolean useMosaic=shouldUseMosaic(visible);
        if(useMosaic){
            mosaicMode=true;
            for(Session s:sessions.values())stopVideo(s);
            if(!visible.equals(mosaicIds)||layout!=mosaicLayout)stopMosaic(false);
        }else{
            mosaicMode=false;
            stopMosaic(false);
            for(Session s:sessions.values())if(!visible.contains(s.id))stopVideo(s);
        }
        events.event("layout",Protocol.json("count",layout,"ids",new JSONArray(visible),"active",active,"selection",selection.get(),"mosaic",useMosaic));
        if(useMosaic)startMosaic();
    }
    void setMediaHubEnabled(boolean enabled){
        mediaHubEnabled=enabled;
        mosaicFallbackUntil=0;
        mosaicFailures=0;
        MediaHubClient.clearCache();
        if(enabled)probeMosaicSupport(true);else nestSupportsMosaic=false;
        async(()->{stopActiveVideo();arrange();ensureVisible(selection.get());});
    }
    void checkMediaHubInfo(){
        Identity who=identity();
        String targetRelay=who.relay.isEmpty()?auth.preferredRelay():who.relay;
        work.execute(()->{
            JSONObject info=MediaHubClient.fetchInfo(targetRelay,true);
            boolean mosaicReady=info!=null&&info.optBoolean("enabled")&&info.optBoolean("mosaic");
            nestSupportsMosaic=mosaicReady;
            JSONObject payload=Protocol.json("available",info!=null,
                "enabled",info!=null&&info.optBoolean("enabled"),
                "hardwareTranscode",info!=null&&info.optBoolean("hardwareTranscode"),
                "mosaic",mosaicReady,
                "gpuName",info==null?"":info.optString("gpuName",""));
            events.event("media-hub-info",payload);
        });
    }
    void changeLayout(int count){if(castActive||count!=1&&count!=4&&count!=9)return;async(()->{if(castActive)return;layout=count;if(tvLinked)linkedLayoutChosen=true;
        // Restart at a smaller requested resolution when the layout changes. The host may share its controller's stream.
        stopActiveVideo();arrange();ensureVisible(selection.get());});}
    void setForeground(boolean visible){
        Identity who;
        boolean wasCasting;
        NearbyTv.Offer offer;
        String proof;
        synchronized(authLock){
            foreground=visible;who=identity();wasCasting=castActive;
            offer=nearbyOffer;proof=nearbyProof;
            if(!visible){if(wasCasting)pendingTvUpdate.set(null);clearCast();}
        }
        if(!visible){
            if(wasCasting)async(()->{synchronized(authLock){if(same(who)){restoreTvTabs();castViewId="";}}});
            if(offer!=null&&!proof.isEmpty())tvLink.castAction(()->{
                try{castRequest(new Identity(who.epoch,offer.relay,proof),"tv-nearby-cast-receiver-close",Protocol.json("id",offer.id));}catch(Exception ignored){}
            });
            stopActiveMedia();hasAudioFocus=false;events.audioFocus(false);
        }else{tvLink.castAction(this::pollCast);async(()->ensureVisible(selection.get()));}
    }
    void setSurface(String id,Surface next){Session s=sessions.get(id);if(next==null)surfaces.remove(id);else surfaces.put(id,next);
        if(s!=null)stopVideo(s);if(next!=null&&s!=null)async(()->ensureConnected(s,selection.get()));}
    void clearSurface(String id,Surface expected){if(surfaces.remove(id,expected)){Session s=sessions.get(id);if(s!=null)stopVideo(s);}}
    void focus(boolean granted){hasAudioFocus=granted;if(!granted){for(Session s:sessions.values())stopAudio(s);}else async(()->{for(Session s:sessions.values())startAudio(s);});}
    boolean wantsAudio(){if(!foreground)return false;for(Session s:sessions.values())if(s.audioEnabled&&(!tvLinked||tabs.contains(s.id)))return true;return false;}
    void toggleAudio(){async(()->{Session s=current();if(s==null)return;s.audioEnabled=!s.audioEnabled;s.audioProblem="";s.nextAudio=0;stopAudio(s);events.audioFocus(wantsAudio());if(s.audioEnabled)startAudio(s);state(s);});}
    void checkClocks(String id){
        final Session s;
        final Identity who;
        synchronized(authLock){
            s=current();who=identity();
            if(s==null||!s.id.equals(id)||!authorized(s)||!s.connected||!s.checkingClocks.compareAndSet(false,true))return;
        }
        work.execute(()->{
            try{
                String viewer=PublicTimeCheck.local(),host;
                synchronized(authLock){if(!same(who)||!authorized(s))return;}
                try(Protocol p=Protocol.open(routeEndpoint(s))){
                    host=PublicTimeCheck.host(p.hello,operation->p.call(Protocol.json("op",operation)));
                }catch(Exception unavailable){host="Host clock check unavailable";}
                synchronized(authLock){if(same(who)&&authorized(s))events.event("publicClocks",
                    Protocol.json("id",s.id,"viewer",viewer,"host",host));}
            }finally{s.checkingClocks.set(false);}
        });
    }
    boolean canPlay(Session s){Surface target=surfaces.get(s.id);return s.authorizedEpoch==authEpoch&&sessions.get(s.id)==s&&foreground&&visibleIds().contains(s.id)&&s.connected&&target!=null&&target.isValid();}
    void startVideo(Session s){
        if(mosaicMode){
            if(s.connected&&visibleIds().contains(s.id)){
                String cloudUrl=commonMosaicRelay(visibleIds());
                if(cloudUrl!=null)wakeMosaicIngest(s,cloudUrl);
                startAudio(s);
                startMosaic();
            }
            return;
        }
        if(!canPlay(s)||s.video!=null||System.currentTimeMillis()<s.nextVideo)return;
        final int epoch=s.mediaEpoch;Surface target=surfaces.get(s.id);Protocol p=s.input;if(p==null)return;s.mediaRoute="";
        s.castFrameShown=false;
        Video next=new Video(mediaEndpoint(s),p.hello.optString("viewerLink"),target,layout,
            ()->isCasting(s.id),()->holdingCast(s.id)&&s.castFrameShown,p,mediaHubEnabled,s.playoutClock,new Video.Listener(){
            public void route(String actualRoute){if(epoch!=s.mediaEpoch||!canPlay(s))return;s.mediaRoute=actualRoute;state(s);}
            public void beforeDecoderReconfigure(){
                if(epoch!=s.mediaEpoch||!canPlay(s))return;
                CountDownLatch ready=new CountDownLatch(1);
                events.holdTransitionFrame(s.id,epoch,target,ready);
                try{ready.await(350,TimeUnit.MILLISECONDS);}catch(InterruptedException interrupted){Thread.currentThread().interrupt();}
            }
            public void afterReconfigureFrame(){
                if(epoch!=s.mediaEpoch)return;
                events.clearTransitionFrame(s.id,epoch);
            }
            public void frame(JSONObject format,int bitrate){if(epoch!=s.mediaEpoch||!canPlay(s))return;
                JSONObject previous=s.format;
                boolean firstFrame=s.lastFrame==0;
                s.format=format;s.bitrate=bitrate;s.lastFrame=System.currentTimeMillis();s.videoFailures=0;s.problem="";
                if(s.frameStart==0)s.frameStart=s.lastFrame;s.frames++;
                long span=s.lastFrame-s.frameStart;
                if(firstFrame||span>=1000){if(span>=1000){s.fps=(int)(s.frames*1000/span);s.frames=0;s.frameStart=s.lastFrame;}queueState(s);}
                else if(previous.optInt("sourceWidth")!=format.optInt("sourceWidth")||previous.optInt("sourceHeight")!=format.optInt("sourceHeight")||
                    previous.optInt("originX")!=format.optInt("originX")||previous.optInt("originY")!=format.optInt("originY"))queueState(s);
            }
            public void regionFrame(Bitmap bitmap,JSONObject format,int bitrate){
                if(epoch!=s.mediaEpoch||!canPlay(s)){bitmap.recycle();return;}
                frame(format,bitrate);events.regionFrame(s.id,epoch,target,bitmap,format);
            }
            public void failed(Exception failure){async(()->{if(epoch!=s.mediaEpoch)return;
                events.clearTransitionFrame(s.id,epoch);
                s.video=null;s.streaming=false;s.mediaRoute="";s.problem="Video interrupted; reconnecting. "+message(failure);
                s.nextVideo=System.currentTimeMillis()+ViewPolicy.retryDelay(s.videoFailures++);state(s);
            });}
        });
        synchronized(s){if(!canPlay(s)||epoch!=s.mediaEpoch||s.video!=null)return;s.video=next;s.streaming=true;s.frameStart=0;s.frames=0;}
        events.audioFocus(wantsAudio());work.execute(next);startAudio(s);state(s);
    }
    void startAudio(Session s){
        if(s.authorizedEpoch!=authEpoch||sessions.get(s.id)!=s||!foreground||tvLinked&&!tabs.contains(s.id)||!s.connected||!hasAudioFocus||!s.audioEnabled||s.audio!=null||System.currentTimeMillis()<s.nextAudio)return;
        final int epoch=s.audioEpoch;
        AudioPlayback next=new AudioPlayback(()->Protocol.open(mediaEndpoint(s),true),new AudioPlayback.Listener(){
            public void playing(String output,boolean synchronizedPlayback){async(()->{if(epoch!=s.audioEpoch)return;s.audioPlaying=true;s.audioSynchronized=synchronizedPlayback;s.audioProblem="";s.audioOutput=output;s.audioFailures=0;state(s);});}
            public void failed(Exception failure){async(()->{if(epoch!=s.audioEpoch)return;s.audio=null;s.audioPlaying=false;
                s.audioProblem=message(failure);s.nextAudio=System.currentTimeMillis()+ViewPolicy.retryDelay(s.audioFailures++);state(s);
            });}
        },0,s.playoutClock);
        synchronized(s){if(!foreground||!s.connected||!hasAudioFocus||epoch!=s.audioEpoch||!s.audioEnabled||s.audio!=null)return;s.audio=next;}
        work.execute(next);
    }
    void stopActiveMedia(){for(Session s:sessions.values())stopMedia(s);}
    void stopActiveVideo(){stopMosaic(true);for(Session s:sessions.values())stopVideo(s);}
    void stopVideo(Session s){int stoppedEpoch;Video v;synchronized(s){stoppedEpoch=s.mediaEpoch++;v=s.video;s.video=null;s.streaming=false;s.mediaRoute="";s.lastFrame=0;s.fps=0;}if(v!=null)v.stop();events.clearTransitionFrame(s.id,stoppedEpoch);}
    void stopMedia(Session s){stopVideo(s);stopAudio(s);}
    void stopAudio(Session s){synchronized(s){s.audioEpoch++;AudioPlayback a=s.audio;s.audio=null;s.audioPlaying=false;if(a!=null)a.stop();}}
    void drop(Session s,Exception failure){synchronized(authLock){
        stopMedia(s);s.connectionEpoch++;s.playoutClock.reset();s.connected=false;Protocol p=s.input;s.input=null;if(p!=null)try{p.close();}catch(Exception ignored){}
        s.problem="Connection interrupted; reconnecting. "+message(failure);
        s.nextConnect=System.currentTimeMillis()+ViewPolicy.retryDelay(s.failures++);if(sessions.get(s.id)==s&&s.authorizedEpoch==authEpoch){state(s);publishMachines();}}
    }
    void closeLocalTab(String id){synchronized(authLock){if(!tvLinked)disconnect(id);}}
    private boolean removeSession(String id){Session s=sessions.remove(id);if(s==null)return false;
        stopMedia(s);s.connectionEpoch++;s.playoutClock.reset();s.connected=false;Protocol p=s.input;s.input=null;if(p!=null)try{p.close();}catch(Exception ignored){}
        surfaces.remove(id);return true;
    }
    void disconnect(String id){synchronized(authLock){if(!removeSession(id))return;
        tabs.remove(id);if(active.equals(id)){active="";selection.incrementAndGet();}arrange();events.audioFocus(wantsAudio());
        events.event("closed",Protocol.json("id",id));publishMachines();}
    }
    private String routePolicy(Session s){
        JSONObject profile=profiles.get(s.id);
        JSONObject current=profile==null?null:profile.optJSONObject("endpoint");
        JSONObject ep=!s.phoneCast&&sameEndpoint(s.endpoint,current)?current:s.endpoint;
        return ep==null?"local-first":ep.optString("route","local-first");
    }
    void queueState(Session s){
        if(!s.stateQueued.compareAndSet(false,true))return;
        async(()->{s.stateQueued.set(false);state(s);});
    }
    void state(Session s){synchronized(authLock){if(sessions.get(s.id)!=s||s.authorizedEpoch!=authEpoch||!authorized(s))return;JSONObject data=Protocol.json("id",s.id,"name",s.name,"connected",s.connected,
        "streaming",s.streaming,"audioEnabled",s.audioEnabled,"audioPlaying",s.audioPlaying,"audioSynchronized",s.audioSynchronized,
        "audioProblem",s.audioProblem,"audioOutput",s.audioOutput,"route",s.route,"mediaRoute",s.mediaRoute,"routePolicy",routePolicy(s),"problem",s.problem,
        "latency",s.latency,"fps",s.fps,"bitrate",s.bitrate,"lastFrame",s.lastFrame,"format",s.format);
        JSONObject publicItem=publicMachine(inventoryItem(s.id,s.name),s);for(Iterator<String> keys=publicItem.keys();keys.hasNext();){String key=keys.next();BirdEyeProjection.put(data,key,publicItem.opt(key));}
        JSONObject wireItem=birdEye.wireFields(s.id,s.connected&&s.input!=null,SystemClock.elapsedRealtime());for(Iterator<String> keys=wireItem.keys();keys.hasNext();){String key=keys.next();BirdEyeProjection.put(data,key,wireItem.opt(key));}
        events.event("state",data);}
    }
    static String message(Exception e){return e.getMessage()==null?e.getClass().getSimpleName():e.getMessage();}
    void error(String where,Exception e){events.event("error",Protocol.json("where",where,"message",message(e)));}
    void shutdown(){closed=true;tvLink.shutdown();selection.incrementAndGet();foreground=false;for(String id:new ArrayList<>(sessions.keySet()))disconnect(id);commands.shutdownNow();work.shutdownNow();deadlines.shutdownNow();}
}

