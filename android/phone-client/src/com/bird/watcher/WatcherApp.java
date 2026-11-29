package com.bird.watcher;

import android.app.Application;
import android.content.Intent;
import android.view.Surface;
import com.bird.watcher.link.LocalHostRoute;
import org.json.*;
import java.lang.ref.WeakReference;

public final class WatcherApp extends Application implements Engine.Events {
    Engine engine;ClipboardSync clipboard;volatile boolean signedIn,focused;
    private final Object audioServiceLock=new Object();
    private boolean audioServiceRunning;
    private String audioServiceLabel="";
    private long audioServiceGeneration;
    WeakReference<MainActivity> activity=new WeakReference<>(null);
    @Override public void onCreate(){super.onCreate();LocalHostRoute.init(this);engine=new Engine(this,new AuthStore(this),new ManualPreviewPreferences(this));engine.discoverTvs(this);engine.tvInstaller.initialize(this);clipboard=new ClipboardSync(this,engine);}
    void attach(MainActivity a){activity=new WeakReference<>(a);}
    void detach(MainActivity a){if(activity.get()==a){activity.clear();focused=false;}}
    @Override public void event(String type,JSONObject data){
        if(type.equals("signedIn")){signedIn=true;clipboard.accountChanged();}
        if(type.equals("signedOut")||type.equals("reauthRequired")){signedIn=false;clipboard.signedOut();audioService(false,"",false);}
        if(type.equals("closed"))clipboard.remove(data.optString("id"));
        MainActivity a=activity.get();if(a!=null)a.event(type,data);
    }
    @Override public Surface videoSurface(){MainActivity a=activity.get();return a!=null?a.videoSurface():null;}
    @Override public void repaint(){MainActivity a=activity.get();if(a!=null)a.repaint();}
    @Override public void captureMode(Engine.Session session,ModeCaptureIntent.Ticket ticket){clipboard.captureMode(session,ticket);}
    void audioServiceStopped(long generation){
        synchronized(audioServiceLock){
            if(generation==audioServiceGeneration){
                audioServiceRunning=false;
                audioServiceLabel="";
            }
        }
    }
    void refreshAudioNotification(){
        String label=engine!=null?engine.audioServiceLabel():"";
        if(!label.isEmpty())audioService(true,label,true);
    }
    @Override public boolean audioService(boolean active,String label,boolean force){
        String nextLabel=label==null?"":label;
        synchronized(audioServiceLock){
            if(!active){
                if(audioServiceRunning){
                    audioServiceRunning=false;
                    audioServiceLabel="";
                    audioServiceGeneration++;
                    try{stopService(new Intent(this,AudioPlaybackService.class));}catch(Exception ignored){}
                }
                return true;
            }
            if(!force&&audioServiceRunning&&nextLabel.equals(audioServiceLabel))return true;
            long generation=++audioServiceGeneration;
            audioServiceRunning=true;
            audioServiceLabel=nextLabel;
            try{
                startForegroundService(new Intent(this,AudioPlaybackService.class)
                    .putExtra(AudioPlaybackService.EXTRA_LABEL,nextLabel)
                    .putExtra(AudioPlaybackService.EXTRA_GENERATION,generation));
                return true;
            }catch(Exception unavailable){
                android.util.Log.e("BiRDAudio","Failed to start AudioPlaybackService",unavailable);
                if(generation==audioServiceGeneration){
                    audioServiceRunning=false;
                    audioServiceLabel="";
                }
                return false;
            }
        }
    }
}
