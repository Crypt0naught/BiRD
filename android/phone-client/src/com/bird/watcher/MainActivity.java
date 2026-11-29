package com.bird.watcher;

import android.app.*;
import android.os.*;
import android.content.*;
import android.content.pm.ActivityInfo;
import android.graphics.*;
import android.view.*;
import android.webkit.*;
import android.widget.*;
import com.bird.watcher.link.NestSetupLink;
import java.io.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import org.json.*;

public final class MainActivity extends Activity implements Engine.Events {
    WebView web;TextureView videoSurfaceView;volatile Surface videoSurface;Scene scene;TypingStrip typingStrip;Engine engine;boolean demo,uiReady;AuthStore auth;UpdateManager updates;WatcherApp runtime;boolean screenshotPermissionPending,backgroundPlayPermissionPending;volatile boolean minimizingToBackground;JSONObject safeInsets=Protocol.json("top",0,"right",0,"bottom",0,"left",0);
    private static final int REQUEST_BACKGROUND_AUDIO_NOTIFICATIONS=43;
    Bitmap typingSurfaceSnapshot,typingSurfaceStaging;boolean typingCopyInFlight;long lastTypingCopyNs;
    final Handler ui=new Handler(Looper.getMainLooper());
    @Override public Surface videoSurface(){Surface s=videoSurface;return s!=null&&s.isValid()?s:null;}
    private void clearTypingSnapshot(){
        Bitmap old=typingSurfaceSnapshot,staging=typingSurfaceStaging;
        typingSurfaceSnapshot=null;typingSurfaceStaging=null;typingCopyInFlight=false;
        if(old!=null&&!old.isRecycled())old.recycle();
        if(staging!=null&&!staging.isRecycled())staging.recycle();
    }
    private void requestTypingSurfaceCopy(){
        if(typingCopyInFlight)return;
        Engine.Session s=engine!=null?engine.current():null;
        if(s==null||!engine.keyboardVisible||!engine.typingSupported(s))return;
        Surface surf=videoSurface;
        if(surf==null||!surf.isValid()||videoSurfaceView==null||!videoSurfaceView.isAvailable())return;
        long now=System.nanoTime();
        if(lastTypingCopyNs!=0&&now-lastTypingCopyNs<66_000_000L)return;
        int srcW=videoSurfaceView.getWidth(),srcH=videoSurfaceView.getHeight();
        Engine.Frame ref=s.typingFrame!=null?s.typingFrame:s.frame;
        if(ref!=null&&ref.w>0&&ref.h>0){srcW=ref.w;srcH=ref.h;}
        if(srcW<=0||srcH<=0)return;
        int w=Math.min(1280,srcW);
        int h=Math.max(1,(int)Math.round(srcH*(w/(double)srcW)));
        lastTypingCopyNs=now;
        typingCopyInFlight=true;
        Bitmap dst=typingSurfaceStaging;
        typingSurfaceStaging=null;
        if(dst!=null&&(dst.isRecycled()||dst.getWidth()!=w||dst.getHeight()!=h)){
            if(!dst.isRecycled())dst.recycle();
            dst=null;
        }
        if(dst==null)dst=Bitmap.createBitmap(w,h,Bitmap.Config.ARGB_8888);
        final Bitmap target=dst;
        try{
            PixelCopy.request(surf,target,result->{
                typingCopyInFlight=false;
                if(result==PixelCopy.SUCCESS&&engine!=null&&engine.keyboardVisible&&!isDestroyed()){
                    Bitmap prev=typingSurfaceSnapshot;
                    typingSurfaceSnapshot=target;
                    if(prev!=null&&!prev.isRecycled()){
                        if(typingSurfaceStaging!=null&&!typingSurfaceStaging.isRecycled())typingSurfaceStaging.recycle();
                        typingSurfaceStaging=prev;
                    }
                    if(typingStrip!=null)typingStrip.invalidate();
                }else if(!isDestroyed()&&engine!=null&&engine.keyboardVisible&&typingSurfaceStaging==null&&!target.isRecycled()){
                    typingSurfaceStaging=target;
                }else if(!target.isRecycled()){
                    target.recycle();
                }
            },ui);
        }catch(RuntimeException unavailable){
            typingCopyInFlight=false;
            if(!target.isRecycled())target.recycle();
        }
    }
    @Override public void onCreate(Bundle state){super.onCreate(state);demo=getIntent().getBooleanExtra("demo",false);getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);immersive();auth=new AuthStore(this);runtime=(WatcherApp)getApplication();engine=demo?new Engine(this,auth):runtime.engine;if(!demo)runtime.attach(this);updates=new UpdateManager(this,engine);videoSurfaceView=new TextureView(this);videoSurfaceView.setOpaque(true);videoSurfaceView.setVisibility(View.INVISIBLE);videoSurfaceView.setSurfaceTextureListener(new TextureView.SurfaceTextureListener(){
        @Override public void onSurfaceTextureAvailable(SurfaceTexture st,int w,int h){
            Surface old=videoSurface;videoSurface=new Surface(st);
            Engine.Session s=engine!=null?engine.current():null;
            if(s!=null&&!demo&&!minimizingToBackground&&engine.screen.equals("desktop")&&s.connected){
                engine.stopVideo(s,()->{
                    if(old!=null)try{old.release();}catch(Exception ignored){}
                    engine.async(()->{if(!minimizingToBackground&&engine.current()==s&&engine.screen.equals("desktop")&&s.connected)engine.startVideo(s);});
                });
            }else if(old!=null){try{old.release();}catch(Exception ignored){}}
        }
        @Override public void onSurfaceTextureSizeChanged(SurfaceTexture st,int w,int h){repaint();}
        @Override public boolean onSurfaceTextureDestroyed(SurfaceTexture st){
            clearTypingSnapshot();
            Surface old=videoSurface;videoSurface=null;
            Engine.Session s=engine!=null?engine.current():null;
            if(s!=null&&!demo){
                engine.stopVideo(s,()->ui.post(()->{
                    if(old!=null)try{old.release();}catch(Exception ignored){}
                    try{st.release();}catch(Exception ignored){}
                }));
                return false;
            }
            if(old!=null)old.release();
            return true;
        }
        @Override public void onSurfaceTextureUpdated(SurfaceTexture st){
            if(engine!=null&&engine.keyboardVisible)requestTypingSurfaceCopy();
        }
    });scene=new Scene();web=new WebView(this);if((getApplicationInfo().flags&android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE)!=0)WebView.setWebContentsDebuggingEnabled(true);web.setBackgroundColor(Color.TRANSPARENT);web.getSettings().setJavaScriptEnabled(true);web.getSettings().setDomStorageEnabled(false);web.getSettings().setAllowFileAccess(false);web.getSettings().setAllowContentAccess(false);web.getSettings().setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);web.getSettings().setTextZoom(100);web.addJavascriptInterface(new Bridge(),"BiRD");web.setWebViewClient(new WebViewClient(){@Override public boolean shouldOverrideUrlLoading(WebView v,WebResourceRequest r){return !r.getUrl().toString().equals("file:///android_asset/app.html");}@Override public WebResourceResponse shouldInterceptRequest(WebView v,WebResourceRequest r){String url=r.getUrl().toString();if(url.startsWith("file:///android_asset/"))return null;return new WebResourceResponse("text/plain","UTF-8",new java.io.ByteArrayInputStream(new byte[0]));}});FrameLayout root=new FrameLayout(this);root.setBackgroundColor(Color.rgb(8,25,40));root.addView(videoSurfaceView,new FrameLayout.LayoutParams(-1,-1));root.addView(scene,new FrameLayout.LayoutParams(-1,-1));typingStrip=new TypingStrip();root.addView(typingStrip,new FrameLayout.LayoutParams(-1,1));root.addOnLayoutChangeListener((view,l,t,r,b,ol,ot,or,ob)->{FrameLayout.LayoutParams row=(FrameLayout.LayoutParams)typingStrip.getLayoutParams();int height=Math.max(1,Math.max(Math.round(root.getHeight()*3f/14f),Math.round(88*getResources().getDisplayMetrics().density)));if(row.height!=height){row.height=height;typingStrip.setLayoutParams(row);}});root.addView(web,new FrameLayout.LayoutParams(-1,-1));root.setOnApplyWindowInsetsListener((view,insets)->{reportInsets(insets);return insets;});setContentView(root);root.requestApplyInsets();setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_PORTRAIT);web.loadUrl("file:///android_asset/app.html");}
    void immersive(){
        if(Build.VERSION.SDK_INT>=30)getWindow().setDecorFitsSystemWindows(false);
        WindowManager.LayoutParams attributes=getWindow().getAttributes();
        attributes.layoutInDisplayCutoutMode=Build.VERSION.SDK_INT>=30?WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS:WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
        getWindow().setAttributes(attributes);getWindow().getDecorView().setSystemUiVisibility(5894);
        getWindow().setStatusBarColor(Color.TRANSPARENT);getWindow().setNavigationBarColor(Color.TRANSPARENT);
    }
    void reportInsets(WindowInsets insets){
        int top,right,bottom,left;
        if(Build.VERSION.SDK_INT>=30){Insets safe=insets.getInsets(WindowInsets.Type.systemBars()|WindowInsets.Type.displayCutout());top=safe.top;right=safe.right;bottom=safe.bottom;left=safe.left;}
        else{top=insets.getSystemWindowInsetTop();right=insets.getSystemWindowInsetRight();bottom=insets.getSystemWindowInsetBottom();left=insets.getSystemWindowInsetLeft();DisplayCutout cutout=insets.getDisplayCutout();if(cutout!=null){top=Math.max(top,cutout.getSafeInsetTop());right=Math.max(right,cutout.getSafeInsetRight());bottom=Math.max(bottom,cutout.getSafeInsetBottom());left=Math.max(left,cutout.getSafeInsetLeft());}}
        safeInsets=Protocol.json("top",top,"right",right,"bottom",bottom,"left",left);if(uiReady)event("insets",safeInsets);
    }
    @Override public void event(String type,JSONObject data){ui.post(()->{if(web!=null&&(!type.equals("opened")||demo||engine.openedEventCurrent(data)))web.evaluateJavascript("window.receive("+JSONObject.quote(type)+","+data.toString()+")",null);});}
    @Override public void repaint(){ui.post(()->{scene.invalidate();if(typingStrip!=null)typingStrip.invalidate();});}
    void notice(String text){event("notice",Protocol.json("message",text));}
    @Override public void onBackPressed(){web.evaluateJavascript("window.back()",null);}
    @Override protected void onStop(){super.onStop();minimizingToBackground=false;if(engine!=null&&!demo){engine.cancelHostUpdate();if(runtime!=null&&runtime.activity.get()==this)engine.setForeground(false);}if(runtime!=null&&!demo&&runtime.activity.get()==this)runtime.clipboard.focused(false);Engine.Session s=engine.current();if(s!=null){engine.stopVideo(s);engine.stopTyping(s);if(!demo&&(s.control||s.controlPending))engine.changeControl(s,false,false);}}
    @Override protected void onResume(){super.onResume();if(minimizingToBackground){if(!backgroundPlayPermissionPending)ui.post(this::finishMinimizeToBackground);return;}if(engine!=null&&!demo)engine.setForeground(true);if(engine!=null&&engine.current()!=null&&engine.screen.equals("desktop")&&!demo){Engine.Session s=engine.current();engine.async(()->{try{if(!s.connected){engine.recover(s,new java.io.EOFException());return;}engine.connect(s);engine.startVideo(s);engine.state(s);}catch(Exception e){engine.error("resume",e);}});}}
    @Override protected void onDestroy(){clearTypingSnapshot();Surface old=videoSurface;videoSurface=null;Engine.Session s=engine!=null?engine.current():null;if(old!=null){if(s!=null&&!demo)engine.stopVideo(s,()->{try{old.release();}catch(Exception ignored){}});else try{old.release();}catch(Exception ignored){}}if(engine!=null&&demo)engine.shutdown();else if(runtime!=null)runtime.detach(this);if(web!=null){web.removeJavascriptInterface("BiRD");ViewParent parent=web.getParent();if(parent instanceof ViewGroup)((ViewGroup)parent).removeView(web);web.destroy();web=null;}super.onDestroy();}
    final class Bridge {
        @JavascriptInterface public void send(String raw){try{JSONObject q=new JSONObject(raw);String action=q.getString("action"),id=q.optString("id",engine.active);Engine.Session s=engine.sessions.get(id);
            switch(action){
                case "ready":uiReady=true;event("insets",safeInsets);event("ready",Protocol.json("version",BuildConfig.VERSION_NAME,"demo",demo,"relay",auth.preferredRelay(),"mediaHub",auth.mediaHubEnabled()));if(demo)ui.post(()->startDemo());else if(getIntent().getBooleanExtra("deviceTest",false))startDeviceTest();else if(runtime.signedIn){engine.publishMachines();event("signedIn",Protocol.json("username",engine.username,"role",engine.role));JSONArray openTabs=new JSONArray();for(Engine.Session open:engine.sessions.values()){openTabs.put(Protocol.json("id",open.id,"name",open.name));engine.state(open);}event("resumeUI",Protocol.json("tabs",openTabs,"active",engine.active,"screen",engine.screen));runtime.clipboard.publish();handleShareIntent(getIntent());}else{engine.restoreLogin();handleShareIntent(getIntent());ui.post(()->handleNestSetup(getIntent()));}break;
                case "media-hub":if(!demo)engine.setMediaHubEnabled(q.optBoolean("enabled",false));else event("mediaHubState",Protocol.json("enabled",q.optBoolean("enabled",false)));break;
                case "media-hub-info":if(!demo)engine.checkMediaHubInfo();else event("mediaHubInfo",Protocol.json("available",false,"enabled",false,"hardwareTranscode",false,"gpuName",""));break;
                case "update-check":if(!demo)updates.check();break;
                case "update-install":if(!demo)updates.install();break;
                case "tv-install-start":if(!demo)engine.tvInstaller.start(id,q.getString("code"));break;
                case "tv-install-direct":if(!demo)engine.tvInstaller.startDirect(q.getString("address"));break;
                case "tv-install-select-address":if(!demo)engine.tvInstaller.selectAddress(q.getString("address"));break;
                case "tv-install-state":if(!demo)engine.tvInstaller.open();break;
                case "tv-install-select":if(!demo)engine.tvInstaller.select(id);break;
                case "tv-install-close":if(!demo)engine.tvInstaller.close();break;
                case "host-update-check":if(!demo)engine.hostUpdate(id,q.getString("request"),false);break;
                case "host-update-install":if(!demo)engine.hostUpdate(id,q.getString("request"),true);break;
                case "host-update-cancel":if(!demo)engine.cancelHostUpdate(id);break;
                case "restore-login":engine.restoreLogin();break;
                case "login":engine.login(q.getString("url"),q.getString("username"),q.getString("password"));break;
                case "screen":String name=q.getString("screen"),uiToken=q.optString("uiToken");if(!demo&&!engine.foregroundScreen(id,name,uiToken,q.optLong("openedGeneration",-1)))break;if(demo)engine.screen=name;else engine.reconcileScreen(id,name,uiToken);ui.post(()->{synchronized(engine.authLock){if(!demo&&!engine.displayedScreen(id,name,uiToken))return;boolean landscape=name.equals("desktop")||name.equals("chat");getWindow().setSoftInputMode(landscape?WindowManager.LayoutParams.SOFT_INPUT_ADJUST_NOTHING:WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE);if(landscape){android.view.inputmethod.InputMethodManager ime=(android.view.inputmethod.InputMethodManager)getSystemService(INPUT_METHOD_SERVICE);ime.hideSoftInputFromWindow(web.getWindowToken(),0);immersive();}setRequestedOrientation(landscape?ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE:ActivityInfo.SCREEN_ORIENTATION_PORTRAIT);boolean showDesktop=landscape&&name.equals("desktop");scene.setVisibility(showDesktop?View.VISIBLE:View.INVISIBLE);if(!showDesktop&&videoSurfaceView!=null)videoSurfaceView.setVisibility(View.INVISIBLE);}});break;
                case "connect":if(demo){engine.active=id;engine.screen="desktop";event("opened",Protocol.json("id",id,"name",s.name,"screen","desktop","uiToken",q.optString("uiToken")));engine.state(s);}else engine.select(id,"desktop",q.optString("uiToken"));break;
                case "chat":if(demo){engine.active=id;event("opened",Protocol.json("id",id,"name",s.name,"screen","chat","uiToken",q.optString("uiToken")));event("chat",Protocol.json("id",id,"panel",Protocol.json("items",new JSONArray().put(Protocol.json("kind","status","text","Demo conversation. No messages are sent.")),"acceptingPrompts",false)));}else engine.select(id,"chat",q.optString("uiToken"));break;
                case "management-read":case "management-card":case "management-approve":case "management-deny":case "management-user-add":case "management-user-remove":if(!demo)engine.management(action,q);else event("management-error",Protocol.json("request",q.optString("request"),"action",action,"message","Machine management is unavailable in demo mode","rejected",true,"uncertain",false));break;
                case "workspace-read":case "workspace-reply":case "workspace-receipt":if(!demo)engine.workspace(action,q);else event("workspace-error",Protocol.json("kind",q.optString("kind"),"request",q.optString("request"),"message","Workspace feeds are read-only in demo mode","rejected",action.equals("workspace-reply")));break;
                case "workspace-copy-id":String sendId=WorkspaceFeedPolicy.uuid(q.optString("requestId"));ui.post(()->{((android.content.ClipboardManager)getSystemService(CLIPBOARD_SERVICE)).setPrimaryClip(ClipData.newPlainText("BirdBox send ID",sendId));});break;
                case "refresh":if(!demo)engine.refreshVisible(false);break;
                case "refresh-background":if(!demo&&(engine.screen.equals("birds-eye")||engine.screen.equals("connections")))engine.refreshVisible(true);break;
                case "tv-link-join":if(!demo)engine.connectTv(q.optString("code"));break;
                case "tv-link-close":if(!demo)engine.disconnectTv();break;
                case "tv-cast-start":if(!demo)engine.castDesktop(id,q.optString("receiver"));break;
                case "tv-cast-close":if(!demo)engine.stopCast(q.optString("castId"));break;
                case "disconnect":if(!demo)engine.disconnect(id);else event("closed",Protocol.json("id",id));break;
                case "route":if(!demo)engine.route(id,q.getString("route"),q.optString("uiToken"));else{s.endpoint.put("route",q.getString("route"));engine.state(s);}break;
                case "full":if(s!=null&&!demo){engine.mode(s,"full");break;}if(s!=null){s.full=!s.full;s.manualZoom=false;s.snapshot=false;s.window=null;s.retained=null;repaint();engine.state(s);}break;
                case "snapshot":if(s!=null&&!demo){engine.mode(s,"snapshot");break;}if(s!=null){s.snapshot=!s.snapshot;s.manualZoom=false;s.full=false;if(s.snapshot){if(demo){s.retained=s.frame;Bitmap b=Bitmap.createBitmap(s.frame.bitmap,240,160,1100,700);s.window=new Engine.Frame(b,240,160,1100,700);}else{s.window=null;}}else{s.window=null;s.retained=null;}repaint();engine.state(s);}break;
                case "control":if(s!=null){if(demo){s.control=q.has("enabled")?q.optBoolean("enabled"):!s.control;engine.state(s);}else engine.changeControl(s,q.has("enabled")?q.optBoolean("enabled"):!(s.controlPending?s.controlTarget:s.control),false);}break;
                case "request":if(s!=null){if(demo){s.waiting=true;engine.state(s);}else engine.changeControl(s,true,true);}break;
                case "audio":if(s!=null){if(demo){s.audio=!s.audio;engine.state(s);}else engine.audio(s);}break;
                case "background-play":startBackgroundPlay(s);break;
                case "time-check":if(s!=null&&!demo)engine.checkClocks(s);break;
                case "zoom":if(s!=null){scene.zoom(s,q.optDouble("factor",1),q.optDouble("x"),q.optDouble("y"));repaint();engine.state(s);}break;
                case "move":if(s!=null){s.cursorX+=q.optDouble("dx");s.cursorY+=q.optDouble("dy");scene.follow(s);repaint();if(s.control&&!demo)engine.command(s,q.optBoolean("dragging")?"drag-move":"move",Protocol.json("x",(int)s.cursorX,"y",(int)s.cursorY));}break;
                case "click":if(s!=null&&!demo){if(s.control)engine.command(s,"click",Protocol.json("x",(int)s.cursorX,"y",(int)s.cursorY,"button",q.optString("button","left")));else notice(s.connected?"Enable Control to click on the remote desktop.":"Reconnect to use the remote desktop.");}break;
                case "scroll":if(s!=null&&s.control&&!demo)engine.command(s,"scroll",Protocol.json("delta",q.optInt("delta")));break;
                case "drag":if(s!=null&&s.control&&!demo)engine.command(s,q.optBoolean("down")?"drag-start":"drag-end",Protocol.json("x",(int)s.cursorX,"y",(int)s.cursorY,"button","left"));break;
                case "key":if(s!=null&&s.control&&!demo)engine.command(s,"key",Protocol.json("text",q.getString("key")));break;
                case "text":if(s!=null&&s.control&&!demo)engine.command(s,"text",Protocol.json("text",q.getString("text")));break;
                case "keyboard-mode":if(!demo){boolean kbOn=q.optBoolean("enabled");engine.keyboard(kbOn,q.optDouble("aspect",16),q.optDouble("left",0),q.optDouble("width",1));ui.post(()->{if(kbOn)requestTypingSurfaceCopy();else clearTypingSnapshot();});}break;
                case "preview-zoom":if(!demo)engine.previewZoom(s,q.optDouble("factor",1));break;
                case "preview-pan":if(!demo)engine.previewPan(s,q.optString("phase"),q.optDouble("dx"),q.optDouble("dy"));break;
                case "monitor":if(s!=null){JSONArray monitors=s.format.optJSONArray("monitors");if(monitors==null||monitors.length()<1){notice("Monitor information is not yet available.");break;}int selected=0;for(int n=0;n<monitors.length();n++)if(monitors.getJSONObject(n).optString("id").equals(s.monitor))selected=n+1;s.monitor=monitors.getJSONObject(selected%monitors.length()).getString("id");s.snapshot=false;s.window=null;s.retained=null;engine.stopVideo(s);if(!demo)engine.startVideo(s);engine.state(s);}break;
                case "clipboard-state":if(!demo)runtime.clipboard.publish();break;
                case "clipboard-sync":if(!demo)runtime.clipboard.toggle(id,q.optBoolean("enabled"));break;
                case "screenshot-sync":if(!demo)ui.post(()->setScreenshotSync(q.optBoolean("enabled")));break;
                case "clipboard":if(s!=null&&!demo)clipboard(s,q.optString("direction"));else notice("Clipboard is not changed in demo mode.");break;
                case "prompt":if(s!=null&&!demo)engine.prompt(s,q.getString("text"));break;
                case "chat-refresh":if(s!=null&&!demo)engine.readChat(s);break;
                case "logout":engine.logout();break;
            }
        }catch(Exception e){notice(e.getMessage()==null?"This action is unavailable":e.getMessage());}}
    }
    // One-shot, app-private provisioning for USB verification. Never packaged in the APK.
    void startDeviceTest(){engine.async(()->{File f=new File(getFilesDir(),"device-test.json");try{
        if((getApplicationInfo().flags&android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE)==0)throw new IOException("Device provisioning is debug-only");
        JSONObject test;try(InputStream input=new FileInputStream(f)){test=new JSONObject(new String(Engine.read(input,65536),StandardCharsets.UTF_8));}finally{f.delete();}
        String id=test.getString("id"),name=test.getString("name");engine.username="USB device test";engine.role="User";
        engine.profiles.put(id,Protocol.json("id",id,"name",name,"endpoint",test.getJSONObject("endpoint")));
        engine.inventory=new JSONArray().put(Protocol.json("id",id,"name",name,"online",true));engine.publishMachines();
        event("signedIn",Protocol.json("username",engine.username,"role",engine.role));engine.select(id,"desktop");
    }catch(Exception e){f.delete();engine.error("device test",e);}});}
    @Override public void onWindowFocusChanged(boolean hasFocus){super.onWindowFocusChanged(hasFocus);if(hasFocus){immersive();if(web!=null)web.requestApplyInsets();}if(runtime!=null&&!demo&&runtime.activity.get()==this)runtime.clipboard.focused(hasFocus);}
    @Override protected void onNewIntent(Intent intent){super.onNewIntent(intent);setIntent(intent);if(runtime!=null&&!demo){handleShareIntent(intent);if(uiReady)handleNestSetup(intent);}}
    void handleNestSetup(Intent intent){
        if(!runtime.signedIn&&auth.canUseSetupRelay())NestSetupLink.offer(this,intent,"bird-watcher",auth::saveSetupRelay,relay->event("nestSetup",Protocol.json("relay",relay)));
    }
    void handleShareIntent(Intent intent){if(Intent.ACTION_SEND.equals(intent.getAction())){runtime.clipboard.share(intent);setIntent(new Intent(Intent.ACTION_MAIN).setComponent(getComponentName()));}}
    void startBackgroundPlay(Engine.Session s){
        if(s==null){notice("Open a desktop first.");return;}
        if(demo){s.audio=true;engine.state(s);ui.post(()->moveTaskToBack(true));return;}
        if(!s.connected){notice("Connect to this desktop first.");return;}
        minimizingToBackground=true;
        boolean serviceStarted=engine.enterBackgroundPlay(s);
        ui.post(()->{
            if(videoSurfaceView!=null)videoSurfaceView.setVisibility(View.INVISIBLE);
            if(!serviceStarted)notice("Background audio service could not start; Android may pause playback.");
            if(Build.VERSION.SDK_INT>=33&&checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS)!=android.content.pm.PackageManager.PERMISSION_GRANTED){
                SharedPreferences prefs=getSharedPreferences("bird-audio",MODE_PRIVATE);
                if(!prefs.getBoolean("notificationPrompted",false)){
                    prefs.edit().putBoolean("notificationPrompted",true).apply();
                    backgroundPlayPermissionPending=true;
                    requestPermissions(new String[]{android.Manifest.permission.POST_NOTIFICATIONS},REQUEST_BACKGROUND_AUDIO_NOTIFICATIONS);
                    return;
                }
            }
            finishMinimizeToBackground();
        });
    }
    void finishMinimizeToBackground(){
        if(isFinishing()||isDestroyed())return;
        if(!moveTaskToBack(true)){
            minimizingToBackground=false;
            if(engine!=null&&!demo)engine.setForeground(true);
            notice("Could not minimize BiRD Watcher.");
        }
    }
    void setScreenshotSync(boolean enabled){if(!enabled){runtime.clipboard.stopScreenshots();return;}if(!runtime.signedIn||runtime.clipboard.targets.isEmpty()){notice("Sign in and enable clipboard sync for a desktop first.");return;}if(!ScreenshotSyncService.permitted(this)){ArrayList<String> permissions=new ArrayList<>();permissions.add(Build.VERSION.SDK_INT>=33?android.Manifest.permission.READ_MEDIA_IMAGES:android.Manifest.permission.READ_EXTERNAL_STORAGE);if(Build.VERSION.SDK_INT>=33)permissions.add(android.Manifest.permission.POST_NOTIFICATIONS);screenshotPermissionPending=true;requestPermissions(permissions.toArray(new String[0]),42);return;}startForegroundService(new Intent(this,ScreenshotSyncService.class));}
    @Override public void onRequestPermissionsResult(int code,String[] permissions,int[] grants){super.onRequestPermissionsResult(code,permissions,grants);if(code==42&&screenshotPermissionPending){screenshotPermissionPending=false;if(ScreenshotSyncService.permitted(this))setScreenshotSync(true);else notice("Automatic screenshot sync needs full photo access and notifications. You can still use Share to BiRD Watcher.");}if(code==REQUEST_BACKGROUND_AUDIO_NOTIFICATIONS&&backgroundPlayPermissionPending){backgroundPlayPermissionPending=false;if(runtime!=null)runtime.refreshAudioNotification();ui.post(this::finishMinimizeToBackground);}}
    void clipboard(Engine.Session s,String direction){runtime.clipboard.manual(s,direction);}
    void startDemo(){try{engine.username="Demo";engine.role="Admin";JSONArray machines=new JSONArray();for(String name:new String[]{"Example workstation","Example laptop","Example studio"}){Engine.Session s=new Engine.Session(name,name,Protocol.json("route","local-first"));s.connected=true;Bitmap b=Bitmap.createBitmap(1920,1080,Bitmap.Config.RGB_565);Canvas c=new Canvas(b);Paint p=new Paint(3);p.setShader(new LinearGradient(0,0,1920,1080,0xff075f9b,0xff0a183b,Shader.TileMode.CLAMP));c.drawRect(0,0,1920,1080,p);p.setShader(null);p.setColor(0xffedf3fa);c.drawRoundRect(240,160,1340,860,12,12,p);p.setColor(0xff24384a);p.setTextSize(30);c.drawText(name+" — BiRD Watcher desktop",270,210,p);p.setTextSize(25);for(int n=0;n<6;n++)c.drawText(new String[]{"File   Edit   View","BiRD Watcher design review","Overlay controls never resize the desktop.","Snapshot captures the full active window.","Keyboard is user initiated.","Use + to disconnect or change routing."}[n],280,280+n*75,p);s.frame=new Engine.Frame(b,0,0,1920,1080);s.cursorX=800;s.cursorY=450;s.status=Protocol.json("display",Protocol.json("x",0,"y",0,"width",1920,"height",1080));engine.sessions.put(name,s);JSONObject mock=Protocol.json("id",name,"name",name,"online",true,"connected",true,"route","local-first");if(name.equals("Example studio"))mock.put("activity",Protocol.json("actor",Protocol.json("id","demo-agent","name","Demo Codex","clientKind","codex","agentThread","00000000-0000-4000-8000-000000000001","interactionPlatform","android"),"connected",true,"persistent",true));machines.put(mock);}engine.active="Example workstation";engine.screen="desktop";event("machines",Protocol.json("items",machines));event("signedIn",Protocol.json("username","Demo","role","Admin"));event("opened",Protocol.json("id","Example workstation","name","Example workstation","screen","desktop"));for(Engine.Session s:engine.sessions.values())engine.state(s);repaint();}catch(Exception e){notice(e.getMessage());}}
    final class TypingStrip extends View {
        final Paint paint=new Paint(Paint.FILTER_BITMAP_FLAG);
        final RectF dstRect=new RectF();
        TypingStrip(){super(MainActivity.this);setClickable(false);setFocusable(false);}
        void drawManual(Canvas canvas,Engine.Frame frame,float left,float scale,ManualPreview.View view){
            if(frame==null)return;
            Bitmap bmp=frame.bitmap;
            if(bmp==null){
                bmp=typingSurfaceSnapshot;
                if(bmp==null||bmp.isRecycled()){requestTypingSurfaceCopy();return;}
            }
            if(bmp.isRecycled())return;
            dstRect.set(left+(float)((frame.x-view.x)*scale),(float)((frame.y-view.y)*scale),left+(float)((frame.x+frame.w-view.x)*scale),(float)((frame.y+frame.h-view.y)*scale));
            canvas.drawBitmap(bmp,null,dstRect,paint);
        }
        @Override protected void onDraw(Canvas canvas){super.onDraw(canvas);Engine.Session s=engine.current();if(!engine.keyboardVisible||s==null||!engine.typingSupported(s))return;
            ManualPreview.View view=s.manual.view();float left=(float)(getWidth()*engine.typingLeft),right=(float)(getWidth()*(engine.typingLeft+engine.typingWidth)),scale=(float)(getHeight()/view.height);
            canvas.clipRect(left,0,right,getHeight());canvas.drawColor(Color.rgb(8,25,40));drawManual(canvas,s.manualReference,left,scale,view);drawManual(canvas,s.typingFrame,left,scale,view);
        }
    }
    final class Scene extends View {
        final Paint paint=new Paint(3);
        final Matrix surfaceMatrix=new Matrix();
        final RectF drawRect=new RectF();
        final Path pointer=new Path();
        Scene(){super(MainActivity.this);setBackgroundColor(Color.TRANSPARENT);}
        Engine.Frame visibleFrame(Engine.Session s){return s.snapshot&&s.window!=null?s.window:s.format.optBoolean("focused")&&s.desktop!=null?s.desktop:s.frame;}
        double[] transform(Engine.Session s){if(s.manualZoom)return new double[]{s.viewScale,s.viewX,s.viewY};Engine.Frame f=visibleFrame(s);if(f==null)return new double[]{1,0,0};double scale=1,x=-s.panX,y=-s.panY;if(s.full||s.snapshot&&s.window!=null){scale=Math.min(getWidth()/(double)f.w,getHeight()/(double)f.h);x=(getWidth()-f.w*scale)/2-f.x*scale;y=(getHeight()-f.h*scale)/2-f.y*scale;}return new double[]{scale,x,y};}
        void clampZoom(Engine.Session s){Engine.Frame f=visibleFrame(s);if(f==null)return;double w=f.w*s.viewScale,h=f.h*s.viewScale;
            s.viewX=w<=getWidth()?(getWidth()-w)/2-f.x*s.viewScale:Math.max(getWidth()-(f.x+f.w)*s.viewScale,Math.min(-f.x*s.viewScale,s.viewX));
            s.viewY=h<=getHeight()?(getHeight()-h)/2-f.y*s.viewScale:Math.max(getHeight()-(f.y+f.h)*s.viewScale,Math.min(-f.y*s.viewScale,s.viewY));}
        void zoom(Engine.Session s,double factor,double x,double y){Engine.Frame f=visibleFrame(s);if(f==null||!Double.isFinite(factor)||factor<=0)return;double[] old=transform(s);
            double minimum=Math.min(1,Math.min(getWidth()/(double)f.w,getHeight()/(double)f.h))*.5;
            s.viewScale=Math.max(minimum,Math.min(8,old[0]*factor));double ratio=s.viewScale/old[0];s.viewX=x-(x-old[1])*ratio;s.viewY=y-(y-old[2])*ratio;
            s.manualZoom=true;s.full=false;clampZoom(s);}
        void follow(Engine.Session s){Engine.Frame f=s.snapshot&&s.retained!=null?s.retained:visibleFrame(s);if(f==null)return;s.cursorX=Math.max(f.x,Math.min(f.x+f.w-1,s.cursorX));s.cursorY=Math.max(f.y,Math.min(f.y+f.h-1,s.cursorY));if(s.manualZoom){double px=s.cursorX*s.viewScale+s.viewX,py=s.cursorY*s.viewScale+s.viewY;if(px<100)s.viewX+=100-px;else if(px>getWidth()-100)s.viewX+=getWidth()-100-px;if(py<90)s.viewY+=90-py;else if(py>getHeight()-90)s.viewY+=getHeight()-90-py;clampZoom(s);return;}if(s.full||s.snapshot)return;double mx=100,my=90;if(s.cursorX-s.panX<mx)s.panX=s.cursorX-mx;else if(s.cursorX-s.panX>getWidth()-mx)s.panX=s.cursorX-getWidth()+mx;if(s.cursorY-s.panY<my)s.panY=s.cursorY-my;else if(s.cursorY-s.panY>getHeight()-my)s.panY=s.cursorY-getHeight()+my;s.panX=f.w<=getWidth()?f.x-(getWidth()-f.w)/2.0:Math.max(f.x,Math.min(f.x+f.w-getWidth(),s.panX));s.panY=f.h<=getHeight()?f.y-(getHeight()-f.h)/2.0:Math.max(f.y,Math.min(f.y+f.h-getHeight(),s.panY));}
        void frame(Canvas c,Engine.Frame f,double[] t){if(f==null||f.bitmap==null||f.bitmap.isRecycled())return;paint.setFilterBitmap(true);drawRect.set((float)(t[1]+f.x*t[0]),(float)(t[2]+f.y*t[0]),(float)(t[1]+(f.x+f.w)*t[0]),(float)(t[2]+(f.y+f.h)*t[0]));c.drawBitmap(f.bitmap,null,drawRect,paint);}
        void applySurfaceTransform(Engine.Frame f,double[] t){
            if(videoSurfaceView==null||f==null||getWidth()<=0||getHeight()<=0)return;
            surfaceMatrix.reset();
            float sx=(float)(f.w*t[0]/getWidth()),sy=(float)(f.h*t[0]/getHeight());
            float tx=(float)(t[1]+f.x*t[0]),ty=(float)(t[2]+f.y*t[0]);
            surfaceMatrix.setScale(sx,sy);
            surfaceMatrix.postTranslate(tx,ty);
            videoSurfaceView.setTransform(surfaceMatrix);
        }
        @Override protected void onDraw(Canvas c){super.onDraw(c);Engine.Session s=engine.current();if(s==null||s.frame==null){if(videoSurfaceView!=null)videoSurfaceView.setVisibility(View.INVISIBLE);return;}if(!s.manualZoom)follow(s);double[] t=transform(s);Engine.Frame activeFrame=visibleFrame(s);boolean gpuSurface=activeFrame!=null&&activeFrame.bitmap==null&&videoSurfaceView!=null&&getVisibility()==View.VISIBLE;if(gpuSurface){if(videoSurfaceView.getVisibility()!=View.VISIBLE)videoSurfaceView.setVisibility(View.VISIBLE);applySurfaceTransform(activeFrame,t);}else{if(videoSurfaceView!=null&&videoSurfaceView.getVisibility()!=View.INVISIBLE)videoSurfaceView.setVisibility(View.INVISIBLE);c.drawColor(Color.rgb(8,25,40));if(s.snapshot&&s.window!=null){frame(c,s.retained,t);frame(c,s.window,t);}else frame(c,activeFrame,t);}float x=(float)(t[1]+s.cursorX*t[0]),y=(float)(t[2]+s.cursorY*t[0]);pointer.rewind();pointer.moveTo(x,y);pointer.lineTo(x+9,y+30);pointer.lineTo(x+15,y+20);pointer.lineTo(x+28,y+18);pointer.close();paint.setShader(null);paint.setStyle(Paint.Style.FILL);paint.setColor(Color.WHITE);c.drawPath(pointer,paint);paint.setColor(Color.BLACK);paint.setStrokeWidth(2);paint.setStyle(Paint.Style.STROKE);c.drawPath(pointer,paint);paint.setStyle(Paint.Style.FILL);}
    }
}


