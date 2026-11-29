package com.bird.watcher.tv;

import android.app.Activity;
import android.content.*;
import android.graphics.*;
import android.media.*;
import android.os.*;
import android.view.*;
import android.webkit.*;
import android.widget.FrameLayout;
import android.widget.ImageView;
import com.bird.watcher.link.LocalHostRoute;
import com.bird.watcher.link.NearbyTv;
import com.bird.watcher.link.NestSetupLink;
import java.util.*;
import org.json.*;

public final class MainActivity extends Activity implements Engine.Events {
    final Handler ui=new Handler(Looper.getMainLooper());
    Engine engine;WebView web;FrameLayout root,stage;UpdateManager updates;
    NearbyTv.Receiver castReceiver;
    final Map<String,Tile> tiles=new LinkedHashMap<>();int layoutCount=1;
    FrameLayout mosaicContainer;SurfaceView mosaicVideo;View mosaicCover;Surface mosaicOwned;boolean mosaicActive;
    AudioManager audioManager;AudioFocusRequest focusRequest;boolean focusHeld,resumed,ready,destroyed;
    SharedPreferences settings;volatile boolean textEditing,findMachineFocused;
    @Override public void onCreate(Bundle state){super.onCreate(state);
        LocalHostRoute.init(this);
        settings=getSharedPreferences("tv-settings",MODE_PRIVATE);engine=new Engine(this,new AuthStore(this));updates=new UpdateManager(this,engine);
        castReceiver=new NearbyTv.Receiver(this,engine::nearbyOffer);
        engine.configureCastReceiver(castReceiver::identity,settings);
        layoutCount=settings.getInt("layout",1);if(layoutCount!=1&&layoutCount!=4&&layoutCount!=9)layoutCount=1;engine.layout=layoutCount;
        engine.mediaHubEnabled=settings.getBoolean("media-hub",false);
        audioManager=(AudioManager)getSystemService(AUDIO_SERVICE);setVolumeControlStream(AudioManager.STREAM_MUSIC);
        AudioAttributes attributes=new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MOVIE).build();
        focusRequest=new AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN).setAudioAttributes(attributes)
            .setOnAudioFocusChangeListener(change->{
                focusHeld=change==AudioManager.AUDIOFOCUS_GAIN;engine.focus(focusHeld);
                event("audioFocus",Protocol.json("available",focusHeld));
            },ui).build();
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);immersive();
        root=new FrameLayout(this);root.setBackgroundColor(Color.BLACK);
        stage=new FrameLayout(this);root.addView(stage,new FrameLayout.LayoutParams(-1,-1));
        mosaicContainer=new FrameLayout(this);mosaicContainer.setBackgroundColor(Color.BLACK);mosaicContainer.setFocusable(false);mosaicContainer.setVisibility(View.GONE);
        mosaicVideo=new SurfaceView(this);mosaicVideo.setFocusable(false);
        mosaicVideo.getHolder().addCallback(new SurfaceHolder.Callback(){
            @Override public void surfaceCreated(SurfaceHolder holder){mosaicOwned=holder.getSurface();engine.setMosaicSurface(mosaicOwned);}
            @Override public void surfaceChanged(SurfaceHolder holder,int format,int width,int height){mosaicOwned=holder.getSurface();engine.setMosaicSurface(mosaicOwned);}
            @Override public void surfaceDestroyed(SurfaceHolder holder){Surface s=mosaicOwned;mosaicOwned=null;if(s!=null)engine.clearMosaicSurface(s);}
        });
        mosaicContainer.addView(mosaicVideo,new FrameLayout.LayoutParams(-1,-1));
        mosaicCover=new View(this);mosaicCover.setBackgroundColor(Color.BLACK);mosaicCover.setFocusable(false);
        mosaicContainer.addView(mosaicCover,new FrameLayout.LayoutParams(-1,-1));
        stage.addView(mosaicContainer,new FrameLayout.LayoutParams(-1,-1));
        web=new WebView(this);web.setBackgroundColor(Color.TRANSPARENT);
        web.getSettings().setJavaScriptEnabled(true);web.getSettings().setDomStorageEnabled(false);
        web.getSettings().setAllowFileAccess(false);web.getSettings().setAllowContentAccess(false);
        web.getSettings().setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);web.getSettings().setTextZoom(100);
        web.addJavascriptInterface(new Bridge(),"BiRD");
        web.setWebViewClient(new WebViewClient(){
            @Override public boolean shouldOverrideUrlLoading(WebView v,WebResourceRequest r){return true;}
            @Override public WebResourceResponse shouldInterceptRequest(WebView v,WebResourceRequest r){
                String url=r.getUrl().toString();if(url.startsWith("file:///android_asset/"))return null;
                return new WebResourceResponse("text/plain","UTF-8",new java.io.ByteArrayInputStream(new byte[0]));
            }
        });
        root.addView(web,new FrameLayout.LayoutParams(-1,-1));setContentView(root);
        root.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob)->positionTiles());
        web.loadUrl("file:///android_asset/app.html");web.requestFocus();
    }
    @Override protected void onNewIntent(Intent intent){super.onNewIntent(intent);setIntent(intent);if(ready)handleNestSetup(intent);}
    void handleNestSetup(Intent intent){
        if(engine.token.isEmpty()&&engine.auth.canUseSetupRelay())NestSetupLink.offer(this,intent,"bird-perch",engine.auth::saveSetupRelay,relay->event("nestSetup",Protocol.json("relay",relay)));
    }
    void immersive(){getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY|
        View.SYSTEM_UI_FLAG_FULLSCREEN|View.SYSTEM_UI_FLAG_HIDE_NAVIGATION|View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN|
        View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION|View.SYSTEM_UI_FLAG_LAYOUT_STABLE);}
    @Override protected void onResume(){super.onResume();resumed=true;immersive();engine.setForeground(true);updates.resume();if(ready&&web!=null){castReceiver.start();web.evaluateJavascript("window.controlsActivity()",null);}}
    @Override protected void onPause(){resumed=false;engine.setForeground(false);castReceiver.stop();for(Tile tile:tiles.values()){tile.clearStill();tile.clearTransition();}audioFocus(false);super.onPause();}
    @Override protected void onDestroy(){destroyed=true;castReceiver.stop();updates.close();engine.shutdown();audioFocus(false);
        if(web!=null){web.removeJavascriptInterface("BiRD");root.removeView(web);web.destroy();web=null;}
        for(Tile tile:tiles.values())tile.release();tiles.clear();super.onDestroy();}
    @Override public boolean dispatchKeyEvent(KeyEvent event){
        String key=null;switch(event.getKeyCode()){
            case KeyEvent.KEYCODE_DPAD_UP:key="ArrowUp";break;case KeyEvent.KEYCODE_DPAD_DOWN:key="ArrowDown";break;
            case KeyEvent.KEYCODE_DPAD_LEFT:key="ArrowLeft";break;case KeyEvent.KEYCODE_DPAD_RIGHT:key="ArrowRight";break;
            case KeyEvent.KEYCODE_DPAD_CENTER:case KeyEvent.KEYCODE_ENTER:case KeyEvent.KEYCODE_NUMPAD_ENTER:key="Enter";break;
        }
        boolean searchNavigation=findMachineFocused&&("ArrowUp".equals(key)||"ArrowDown".equals(key))&&!keyboardShown();
        if(key!=null&&(!textEditing||searchNavigation)&&ready&&web!=null){
            if(event.getAction()==KeyEvent.ACTION_DOWN&&(!key.equals("Enter")||event.getRepeatCount()==0))
                web.evaluateJavascript("window.remoteKey("+JSONObject.quote(key)+")",null);
            return true;
        }
        // D-pad/OK and Back wake through their own handlers so the first press
        // only reveals controls. Other delivered keys (including volume) also
        // count as activity while retaining Android's normal key behavior.
        if(key==null&&event.getKeyCode()!=KeyEvent.KEYCODE_BACK&&event.getAction()==KeyEvent.ACTION_DOWN&&ready&&web!=null)
            web.evaluateJavascript("window.controlsActivity()",null);
        return super.dispatchKeyEvent(event);
    }
    private boolean keyboardShown(){
        if(root==null)return false;
        WindowInsets insets=root.getRootWindowInsets();
        if(Build.VERSION.SDK_INT>=30&&insets!=null)return insets.isVisible(WindowInsets.Type.ime());
        Rect visible=new Rect();root.getWindowVisibleDisplayFrame(visible);
        return root.getHeight()>0&&root.getHeight()-visible.height()>root.getHeight()/5;
    }
    @Override public void onBackPressed(){if(web!=null)web.evaluateJavascript("window.back()",handled->{if("false".equals(handled))finish();});}
    @Override public void event(String type,JSONObject data){ui.post(()->{
        if(destroyed||web==null)return;
        if((type.equals("opened")||type.equals("layout")||type.equals("tv-presentation"))&&data.has("selection")){
            synchronized(engine.authLock){if(data.optInt("selection")!=engine.selection.get())return;
                if(type.equals("layout"))arrangeTiles(data);
                if(ready)web.evaluateJavascript("window.receive("+JSONObject.quote(type)+","+data+")",null);
            }return;
        }
        if(type.equals("layout"))arrangeTiles(data);
        if(type.equals("tv-cast"))for(Tile tile:tiles.values()){tile.updateStill();tile.invalidate();}
        if(type.equals("signedOut")){for(Tile tile:tiles.values()){tile.clearStill();tile.clearTransition();tile.clearRegions();tile.setVideoVisible(false);}if(mosaicCover!=null)mosaicCover.setVisibility(View.VISIBLE);if(mosaicContainer!=null)mosaicContainer.setVisibility(View.GONE);mosaicActive=false;audioFocus(false);}
        if(type.equals("state")){
            if(mosaicActive&&mosaicCover!=null&&"media-hub-mosaic".equals(data.optString("mediaRoute"))&&data.optBoolean("streaming")&&data.optLong("lastFrame")>0){
                mosaicCover.setVisibility(View.GONE);
            }
            Tile tile=tiles.get(data.optString("id"));
            JSONObject f=data.optJSONObject("format");
            if(tile!=null){
                boolean changed=false;
                if(f!=null&&f.optInt("sourceWidth")>0){
                    int sw=f.optInt("sourceWidth"),sh=f.optInt("sourceHeight"),ox=f.optInt("originX"),oy=f.optInt("originY");
                    if(tile.sourceWidth!=sw||tile.sourceHeight!=sh||tile.originX!=ox||tile.originY!=oy){
                        tile.sourceWidth=sw;tile.sourceHeight=sh;tile.originX=ox;tile.originY=oy;tile.fit();changed=true;
                    }
                }
                boolean streaming=data.optBoolean("streaming");
                if((!streaming||(f!=null&&!f.optBoolean("regionBatch")))&&tile.regions.getVisibility()!=View.GONE){tile.clearRegions();changed=true;}
                boolean showVideo=streaming&&data.optLong("lastFrame")>0;
                if(tile.setVideoVisible(showVideo))changed=true;
                if(showVideo&&tile.owned!=null){
                    engine.castFrameDisplayed(tile.id,tile.owned);
                    if(engine.holdingCast(tile.id))tile.updateStill();else if(tile.still.getDrawable()!=null)tile.clearStill();
                }
                if(changed)tile.invalidate();
            }
        }
        if(ready)web.evaluateJavascript("window.receive("+JSONObject.quote(type)+","+data+")",null);
    });}
    @Override public void castPointer(String id,int generation,int x,int y){ui.post(()->{
        Tile tile=tiles.get(id);Engine.Session session=engine.sessions.get(id);
        if(destroyed||tile==null||session==null||session.connectionEpoch!=generation||!engine.isCasting(id))return;
        tile.pointerGeneration=generation;tile.pointerX=x;tile.pointerY=y;tile.invalidate();
    });}
    @Override public void regionFrame(String id,int generation,Surface surface,Bitmap bitmap,JSONObject format){
        ui.removeCallbacksAndMessages(surface);
        ui.postAtTime(()->{
            Tile tile=tiles.get(id);Engine.Session session=engine.sessions.get(id);
            if(destroyed||!resumed||tile==null||tile.owned!=surface||session==null||session.mediaEpoch!=generation||
                !session.format.optBoolean("regionBatch")||engine.holdingCast(id)&&session.castFrameShown){bitmap.recycle();return;}
            tile.sourceWidth=format.optInt("sourceWidth");tile.sourceHeight=format.optInt("sourceHeight");
            tile.originX=format.optInt("originX");tile.originY=format.optInt("originY");tile.fit();
            tile.regions.setImageBitmap(bitmap);tile.regions.setVisibility(View.VISIBLE);tile.invalidate();
            engine.castFrameDisplayed(id,surface);
        },surface,SystemClock.uptimeMillis());
    }
    @Override public void holdTransitionFrame(String id,int generation,Surface surface,java.util.concurrent.CountDownLatch ready){
        java.util.concurrent.atomic.AtomicBoolean done=new java.util.concurrent.atomic.AtomicBoolean();
        Runnable finish=()->{if(done.compareAndSet(false,true))ready.countDown();};
        if(destroyed||!ui.post(()->{
            try{
                Tile tile=tiles.get(id);Engine.Session session=engine.sessions.get(id);
                if(destroyed||!resumed||tile==null||tile.owned!=surface||!tile.videoVisible||
                    session==null||session.mediaEpoch!=generation||tile.regions.getVisibility()==View.VISIBLE){
                    finish.run();return;
                }
                tile.holdTransitionFrame(generation,surface,finish);
            }catch(Throwable ignored){finish.run();}
        }))finish.run();
    }
    @Override public void clearTransitionFrame(String id,int generation){
        ui.post(()->{
            Tile tile=tiles.get(id);
            if(tile!=null)tile.scheduleClearTransition(generation);
        });
    }
    @Override public void audioFocus(boolean wanted){ui.post(()->{
        if(destroyed||!resumed||!wanted){if(focusHeld)audioManager.abandonAudioFocusRequest(focusRequest);focusHeld=false;if(!destroyed)engine.focus(false);return;}
        if(!focusHeld)focusHeld=audioManager.requestAudioFocus(focusRequest)==AudioManager.AUDIOFOCUS_REQUEST_GRANTED;
        engine.focus(focusHeld);event("audioFocus",Protocol.json("available",focusHeld));
    });}
    void arrangeTiles(JSONObject data){
        layoutCount=data.optInt("count",1);JSONArray ids=data.optJSONArray("ids");Set<String> visible=new LinkedHashSet<>();
        if(ids!=null)for(int n=0;n<ids.length();n++)visible.add(ids.optString(n));
        boolean nextMosaic=data.optBoolean("mosaic",false);
        if(nextMosaic){
            for(Tile tile:tiles.values()){stage.removeView(tile);tile.release();}
            tiles.clear();
            if(!mosaicActive){
                mosaicActive=true;
                if(mosaicCover!=null)mosaicCover.setVisibility(View.VISIBLE);
                if(mosaicContainer!=null)mosaicContainer.setVisibility(View.VISIBLE);
            }
            return;
        }
        if(mosaicActive){
            mosaicActive=false;
            if(mosaicContainer!=null)mosaicContainer.setVisibility(View.GONE);
            if(mosaicCover!=null)mosaicCover.setVisibility(View.VISIBLE);
        }
        Iterator<Map.Entry<String,Tile>> iterator=tiles.entrySet().iterator();
        while(iterator.hasNext()){Map.Entry<String,Tile> entry=iterator.next();if(!visible.contains(entry.getKey())){stage.removeView(entry.getValue());entry.getValue().release();iterator.remove();}}
        Map<String,Tile> ordered=new LinkedHashMap<>();
        for(String id:visible){Tile tile=tiles.get(id);if(tile==null){tile=new Tile(id);stage.addView(tile,new FrameLayout.LayoutParams(1,1));}ordered.put(id,tile);}
        tiles.clear();tiles.putAll(ordered);positionTiles();
    }
    void positionTiles(){if(stage==null||root.getWidth()==0)return;int columns=layoutCount==9?3:layoutCount==4?2:1,index=0;
        for(Tile tile:tiles.values()){int col=index%columns,row=index/columns;
            int left=root.getWidth()*col/columns,top=root.getHeight()*row/columns;
            int width=root.getWidth()*(col+1)/columns-left,height=root.getHeight()*(row+1)/columns-top;
            FrameLayout.LayoutParams existing=(FrameLayout.LayoutParams)tile.getLayoutParams();
            if(existing==null||existing.width!=width||existing.height!=height||existing.leftMargin!=left||existing.topMargin!=top){
                FrameLayout.LayoutParams params=new FrameLayout.LayoutParams(width,height);
                params.leftMargin=left;params.topMargin=top;tile.setLayoutParams(params);
            }
            index++;}
    }
    final class Tile extends FrameLayout implements SurfaceHolder.Callback {
        final String id;final SurfaceView video;final View cover;final ImageView transition,still,regions;Surface owned;
        Bitmap transitionBitmap;int transitionEpoch=-1;Runnable transitionTimeout;
        boolean videoVisible;
        final Path pointerPath=new Path();final Paint pointerPaint=new Paint(Paint.ANTI_ALIAS_FLAG);
        int sourceWidth=16,sourceHeight=9,originX,originY,pointerGeneration=-1,pointerX=Integer.MIN_VALUE,pointerY=Integer.MIN_VALUE;
        Tile(String id){super(MainActivity.this);this.id=id;setBackgroundColor(Color.BLACK);setFocusable(false);
            // SurfaceView renders MediaCodec frames directly to SurfaceFlinger's hardware overlay plane,
            // bypassing UI thread / RenderThread / Skia compositing for zero-jank TV playback.
            video=new SurfaceView(MainActivity.this);video.setFocusable(false);video.getHolder().addCallback(this);
            addView(video,new FrameLayout.LayoutParams(-1,-1));video.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob)->invalidate());
            // Holds the last displayed frame via PixelCopy during MediaCodec resolution reconfigurations
            // so MStar/MediaTek HWComposerMMVideo overlay disconnects never flash a black screen.
            transition=new ImageView(MainActivity.this);transition.setScaleType(ImageView.ScaleType.FIT_XY);transition.setVisibility(View.GONE);
            addView(transition,new FrameLayout.LayoutParams(-1,-1));
            cover=new View(MainActivity.this);cover.setBackgroundColor(Color.BLACK);cover.setFocusable(false);
            addView(cover,new FrameLayout.LayoutParams(-1,-1));
            regions=new ImageView(MainActivity.this);regions.setScaleType(ImageView.ScaleType.FIT_XY);regions.setVisibility(View.GONE);
            addView(regions,new FrameLayout.LayoutParams(-1,-1));
            still=new ImageView(MainActivity.this);still.setScaleType(ImageView.ScaleType.FIT_CENTER);still.setVisibility(View.GONE);
            addView(still,new FrameLayout.LayoutParams(-1,-1));addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob)->{if(r-l!=or-ol||b-t!=ob-ot)post(this::fit);});}
        boolean setVideoVisible(boolean visible){
            if(videoVisible==visible)return false;
            videoVisible=visible;
            cover.setVisibility(visible?View.GONE:View.VISIBLE);
            return true;
        }
        @Override protected void dispatchDraw(Canvas canvas){
            super.dispatchDraw(canvas);
            Engine.Session session=engine.sessions.get(id);
            if(session==null||session.connectionEpoch!=pointerGeneration||!engine.isCasting(id)||engine.holdingCast(id)||
                !videoVisible&&regions.getVisibility()!=View.VISIBLE||
                video.getWidth()==0||video.getHeight()==0||!CastPointer.inside(pointerX,pointerY,originX,originY,sourceWidth,sourceHeight))return;
            float x=video.getLeft()+CastPointer.project(pointerX,originX,sourceWidth,video.getWidth());
            float y=video.getTop()+CastPointer.project(pointerY,originY,sourceHeight,video.getHeight());
            float scale=getResources().getDisplayMetrics().density;
            int saved=canvas.save();
            canvas.clipRect(video.getLeft(),video.getTop(),video.getRight(),video.getBottom());
            pointerPath.rewind();pointerPath.moveTo(x,y);pointerPath.lineTo(x+7*scale,y+23*scale);
            pointerPath.lineTo(x+12*scale,y+15*scale);pointerPath.lineTo(x+22*scale,y+13*scale);pointerPath.close();
            pointerPaint.setColor(Color.WHITE);pointerPaint.setStyle(Paint.Style.FILL);canvas.drawPath(pointerPath,pointerPaint);
            pointerPaint.setColor(Color.BLACK);pointerPaint.setStyle(Paint.Style.STROKE);pointerPaint.setStrokeWidth(1.5f*scale);
            canvas.drawPath(pointerPath,pointerPaint);canvas.restoreToCount(saved);
        }
        void fit(){if(getWidth()==0||getHeight()==0||sourceHeight<1)return;float scale=Math.min(getWidth()/(float)sourceWidth,getHeight()/(float)sourceHeight);
            int width=Math.round(sourceWidth*scale),height=Math.round(sourceHeight*scale);
            if(video.getLayoutParams().width!=width||video.getLayoutParams().height!=height){
                video.setLayoutParams(new FrameLayout.LayoutParams(width,height,Gravity.CENTER));
                transition.setLayoutParams(new FrameLayout.LayoutParams(width,height,Gravity.CENTER));
                regions.setLayoutParams(new FrameLayout.LayoutParams(width,height,Gravity.CENTER));
            }}
        void holdTransitionFrame(int generation,Surface surface,Runnable finish){
            int vw=video.getWidth(),vh=video.getHeight();
            if(vw<=0||vh<=0||surface==null||!surface.isValid()){finish.run();return;}
            float scale=Math.min(1f,Math.min(640f/vw,360f/vh));
            int bw=Math.max(16,Math.round(vw*scale)),bh=Math.max(16,Math.round(vh*scale));
            if(transitionBitmap==null||transitionBitmap.isRecycled()||transitionBitmap.getWidth()!=bw||transitionBitmap.getHeight()!=bh){
                if(transitionBitmap!=null){transition.setImageDrawable(null);transitionBitmap.recycle();}
                transitionBitmap=Bitmap.createBitmap(bw,bh,Bitmap.Config.ARGB_8888);
            }
            final Bitmap bmp=transitionBitmap;
            final long startNs=System.nanoTime();
            try{
                PixelCopy.request(video,bmp,result->{
                    long elapsedMs=(System.nanoTime()-startNs)/1_000_000L;
                    Engine.Session session=engine.sessions.get(id);
                    if(result==PixelCopy.SUCCESS&&!destroyed&&resumed&&owned==surface&&transitionBitmap==bmp&&
                        videoVisible&&session!=null&&session.mediaEpoch==generation){
                        transitionEpoch=generation;
                        transition.setImageBitmap(bmp);
                        transition.setVisibility(View.VISIBLE);
                        transition.invalidate();
                        if(transitionTimeout!=null)ui.removeCallbacks(transitionTimeout);
                        transitionTimeout=()->{if(transitionEpoch==generation)clearTransition();};
                        ui.postDelayed(transitionTimeout,2500);
                        android.util.Log.i("BiRDVideo","transition hold ok "+bw+"x"+bh+" copyMs="+elapsedMs);
                        transition.postOnAnimation(finish);
                    }else{
                        android.util.Log.i("BiRDVideo","transition hold skipped result="+result+" copyMs="+elapsedMs);
                        finish.run();
                    }
                },ui);
            }catch(IllegalArgumentException|IllegalStateException unavailable){
                finish.run();
            }
        }
        void scheduleClearTransition(int generation){
            if(transition.getVisibility()!=View.VISIBLE)return;
            if(transitionEpoch!=-1&&transitionEpoch!=generation)return;
            // Wait one VSYNC after the new decoder renders so HWComposerMMVideo has latched the new resolution.
            video.postOnAnimation(()->{if(transitionEpoch==generation||transitionEpoch==-1)clearTransition();});
        }
        void clearTransition(){
            if(transitionTimeout!=null){ui.removeCallbacks(transitionTimeout);transitionTimeout=null;}
            transitionEpoch=-1;
            transition.setVisibility(View.GONE);
        }
        void updateStill(){
            if(!engine.isCasting(id)){clearStill();return;}
            if(!engine.holdingCast(id)||regions.getVisibility()==View.VISIBLE||still.getDrawable()!=null||owned==null||!owned.isValid()||
                !engine.castFrameDisplayed(id,owned))return;
            int width=Math.min(1920,video.getWidth()),height=Math.min(1080,video.getHeight());
            if(width<=0||height<=0)return;
            try{
                Bitmap frame=Bitmap.createBitmap(width,height,Bitmap.Config.ARGB_8888);
                PixelCopy.request(video,frame,result->{
                    if(result==PixelCopy.SUCCESS&&!destroyed&&engine.holdingCast(id)&&still.getDrawable()==null){
                        still.setImageBitmap(frame);still.setVisibility(View.VISIBLE);
                    }else{frame.recycle();}
                },ui);
            }catch(IllegalArgumentException|IllegalStateException unavailable){/* Keep the last frame visible if PixelCopy is unavailable. */}
        }
        void clearStill(){still.setVisibility(View.GONE);still.setImageDrawable(null);}
        void clearRegions(){regions.setVisibility(View.GONE);regions.setImageDrawable(null);}
        void release(){clearStill();clearTransition();transition.setImageDrawable(null);if(transitionBitmap!=null){transitionBitmap.recycle();transitionBitmap=null;}clearRegions();setVideoVisible(false);if(owned!=null){ui.removeCallbacksAndMessages(owned);engine.clearSurface(id,owned);owned=null;}}
        public void surfaceCreated(SurfaceHolder holder){owned=holder.getSurface();engine.setSurface(id,owned);}
        public void surfaceChanged(SurfaceHolder holder,int format,int width,int height){}
        public void surfaceDestroyed(SurfaceHolder holder){release();}
    }
    final class Bridge {
        @JavascriptInterface public void send(String raw){try{
            JSONObject q=new JSONObject(raw);String action=q.getString("action");
            if(!ViewPolicy.bridgeAction(action))throw new SecurityException("Unavailable in the TV viewer");
            switch(action){
                case "ready":ui.post(()->{ready=true;event("settings",Protocol.json("theme",settings.getString("theme","dark"),"version",BuildConfig.VERSION_NAME,"relay",engine.auth.preferredRelay(),"layout",layoutCount,"castRemembered",engine.hasRememberedPhone(),"mediaHub",settings.getBoolean("media-hub",false)));engine.restoreLogin();if(resumed)castReceiver.start();handleNestSetup(getIntent());});break;
                case "login":engine.login(q.getString("url"),q.getString("username"),q.getString("password"));break;
                case "restore-login":engine.restoreLogin();break;
                case "logout":engine.selection.incrementAndGet();engine.stopActiveMedia();engine.async(engine::logout);break;
                case "refresh":engine.refreshVisible(true);break;
                case "connect":engine.select(q.getString("id"),q.optString("requestId"));break;
                case "disconnect":String id=q.getString("id");engine.async(()->engine.closeLocalTab(id));break;
                case "tv-link-offer":engine.offerTvLink();break;
                case "tv-link-close":engine.stopTvLink();break;
                case "tv-link-forget":engine.forgetPhone();break;
                case "tv-cast-reply":engine.answerCast(q.optString("id"),q.optBoolean("accept"));break;
                case "audio":engine.toggleAudio();break;
                case "time-check":engine.checkClocks(q.getString("id"));break;
                case "update-check":updates.check();break;
                case "update-install":updates.install();break;
                case "theme":String theme=q.getString("theme");if(!theme.equals("light")&&!theme.equals("dark"))break;settings.edit().putString("theme",theme).apply();break;
                case "media-hub":boolean mh=q.optBoolean("enabled",false);settings.edit().putBoolean("media-hub",mh).apply();engine.setMediaHubEnabled(mh);break;
                case "media-hub-info":engine.checkMediaHubInfo();break;
                case "layout":int count=q.getInt("count");if(count!=1&&count!=4&&count!=9)break;settings.edit().putInt("layout",count).apply();engine.changeLayout(count);break;
                case "editing":textEditing=q.optBoolean("enabled");findMachineFocused=q.optBoolean("findMachine");break;
                case "exit":ui.post(()->finish());break;
            }
        }catch(Exception e){event("error",Protocol.json("message",Engine.message(e)));}}
    }
}
