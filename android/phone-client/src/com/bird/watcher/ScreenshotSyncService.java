package com.bird.watcher;

import android.Manifest;
import android.app.*;
import android.content.*;
import android.content.pm.PackageManager;
import android.content.pm.ServiceInfo;
import android.database.*;
import android.net.Uri;
import android.os.*;
import android.provider.MediaStore;

/** Watches only newly created screenshot files after the user explicitly enables sync. */
public final class ScreenshotSyncService extends Service {
    static final String STOP="com.bird.watcher.STOP_SCREENSHOT_SYNC";
    static final int NOTIFICATION=42;
    final HandlerThread thread=new HandlerThread("BiRD screenshots");Handler handler;ScreenshotCursor cursor;WatcherApp app;volatile boolean initializing,destroyed;
    final Object observerLock=new Object();
    ContentObserver observer;final Runnable scan=new Runnable(){public void run(){scanNew();if(app.clipboard.screenshots)handler.postDelayed(this,5000);}};
    static boolean permitted(Context c){NotificationManager nm=c.getSystemService(NotificationManager.class);NotificationChannel channel=nm.getNotificationChannel("screenshot-sync");return c.checkSelfPermission(Build.VERSION.SDK_INT>=33?Manifest.permission.READ_MEDIA_IMAGES:Manifest.permission.READ_EXTERNAL_STORAGE)==PackageManager.PERMISSION_GRANTED&&(Build.VERSION.SDK_INT<33||c.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS)==PackageManager.PERMISSION_GRANTED)&&nm.areNotificationsEnabled()&&(channel==null||channel.getImportance()!=NotificationManager.IMPORTANCE_NONE);}
    @Override public void onCreate(){super.onCreate();app=(WatcherApp)getApplication();thread.start();handler=new Handler(thread.getLooper());}
    @Override public int onStartCommand(Intent intent,int flags,int startId){
        if(intent!=null&&STOP.equals(intent.getAction())){app.clipboard.setScreenshotRequested(false);stopSelf();return START_NOT_STICKY;}
        NotificationManager nm=getSystemService(NotificationManager.class);nm.createNotificationChannel(new NotificationChannel("screenshot-sync","Screenshot clipboard sync",NotificationManager.IMPORTANCE_LOW));
        PendingIntent open=PendingIntent.getActivity(this,0,new Intent(this,MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),PendingIntent.FLAG_IMMUTABLE|PendingIntent.FLAG_UPDATE_CURRENT);
        PendingIntent stop=PendingIntent.getService(this,0,new Intent(this,ScreenshotSyncService.class).setAction(STOP),PendingIntent.FLAG_IMMUTABLE|PendingIntent.FLAG_UPDATE_CURRENT);
        Notification notification=new Notification.Builder(this,"screenshot-sync").setSmallIcon(android.R.drawable.ic_menu_camera).setContentTitle("BiRD screenshot sync is on").setContentText("New screenshots share with your synced desktops.").setOngoing(true).setContentIntent(open).addAction(new Notification.Action.Builder(null,"Stop",stop).build()).build();
        // Always enter foreground promptly so Android 12-15 never raises ForegroundServiceDidNotStartInTimeException.
        startForeground(NOTIFICATION,notification,ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC);
        if(!app.signedIn||!app.engine.sessionLive()||app.clipboard.targets.isEmpty()||!permitted(this)){stopForeground(STOP_FOREGROUND_REMOVE);stopSelf();return START_NOT_STICKY;}
        app.clipboard.setScreenshotRequested(true);
        boolean shouldInit;
        synchronized(observerLock){shouldInit=!app.clipboard.screenshots&&!initializing&&observer==null;if(shouldInit)initializing=true;}
        if(shouldInit){app.clipboard.screenshotGeneration++;handler.post(()->{try(Cursor c=getContentResolver().query(MediaStore.Images.Media.EXTERNAL_CONTENT_URI,new String[]{MediaStore.Images.Media._ID},null,null,MediaStore.Images.Media._ID+" DESC")){cursor=new ScreenshotCursor(c!=null&&c.moveToFirst()?c.getLong(0):0);}catch(Exception e){synchronized(observerLock){initializing=false;}app.clipboard.screenshotProblem="Screenshot sync could not read new screenshots. Open Clipboard to retry.";stopSelf();return;}
            ContentObserver nextObserver=new ContentObserver(handler){@Override public void onChange(boolean change){handler.removeCallbacks(scan);handler.postDelayed(scan,350);}};
            synchronized(observerLock){
                if(destroyed){initializing=false;return;}
                observer=nextObserver;
                getContentResolver().registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI,true,nextObserver);
                initializing=false;
            }
            app.clipboard.screenshots=true;app.clipboard.screenshotProblem="";app.clipboard.publish();handler.post(scan);});}
        return START_NOT_STICKY;
    }
    static boolean isScreenshot(String path,String name){return ScreenshotPolicy.accepts(path);}
    void scanNew(){if(!app.signedIn||!app.clipboard.screenshots||app.clipboard.targets.isEmpty()||!permitted(this)){stopSelf();return;}
        if(cursor==null)return;java.util.List<String> arguments=new java.util.ArrayList<>();arguments.add(Long.toString(cursor.baseline));String selection=MediaStore.Images.Media._ID+">?";
        java.util.List<Long> pending=cursor.pendingIds();if(!pending.isEmpty()){selection+=" OR "+MediaStore.Images.Media._ID+" IN ("+String.join(",",java.util.Collections.nCopies(pending.size(),"?"))+")";for(Long id:pending)arguments.add(Long.toString(id));}
        try(Cursor c=getContentResolver().query(MediaStore.Images.Media.EXTERNAL_CONTENT_URI,new String[]{MediaStore.Images.Media._ID,MediaStore.Images.Media.DISPLAY_NAME,MediaStore.Images.Media.RELATIVE_PATH,MediaStore.Images.Media.IS_PENDING,MediaStore.Images.Media.SIZE},selection,arguments.toArray(new String[0]),MediaStore.Images.Media._ID+" ASC")){
            int count=0;while(c!=null&&c.moveToNext()&&count++<128){long id=c.getLong(0);if(cursor.observe(id,isScreenshot(c.getString(2),c.getString(1)),c.getInt(3)==0&&c.getLong(4)>0,System.currentTimeMillis()))app.clipboard.screenshot(ContentUris.withAppendedId(MediaStore.Images.Media.EXTERNAL_CONTENT_URI,id));}
            if(cursor.expire(System.currentTimeMillis())>0){app.clipboard.screenshotProblem="A screenshot did not finish saving. Capture a new screenshot to retry.";app.clipboard.publish();}
        }catch(SecurityException e){app.clipboard.notice("Screenshot sync paused because photo permission was removed.");stopSelf();}catch(Exception e){app.clipboard.notice("Screenshot sync paused. Open Clipboard to start it again.");stopSelf();}
    }
    @Override public void onTimeout(int startId,int foregroundServiceType){app.clipboard.notice("Android paused background screenshot sync. Open Clipboard to restart it.");stopSelf();}
    @Override public void onDestroy(){ContentObserver toRemove;synchronized(observerLock){destroyed=true;toRemove=observer;observer=null;initializing=false;}if(toRemove!=null)getContentResolver().unregisterContentObserver(toRemove);if(handler!=null)handler.removeCallbacksAndMessages(null);thread.quitSafely();app.clipboard.screenshotGeneration++;app.clipboard.screenshots=false;app.clipboard.publish();stopForeground(STOP_FOREGROUND_REMOVE);super.onDestroy();}
    @Override public IBinder onBind(Intent intent){return null;}
}
