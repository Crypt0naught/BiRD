package com.bird.watcher;

import android.content.*;
import android.database.Cursor;
import android.graphics.*;
import android.net.Uri;
import android.os.*;
import java.io.*;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicLong;
import java.util.function.BooleanSupplier;
import org.json.*;

/** Clipboard channels never acquire control, run video or read Android clipboard in background. */
final class ClipboardSync {
    static final int MAX=32*1024*1024;
    final WatcherApp app;final Engine engine;final Handler main=new Handler(Looper.getMainLooper());
    final ScheduledExecutorService worker=Executors.newSingleThreadScheduledExecutor();
    final Set<String> targets=ConcurrentHashMap.newKeySet();final Map<String,Protocol> wires=new ConcurrentHashMap<>();final Map<String,Long> revisions=new ConcurrentHashMap<>();
    volatile String account="",lastLocalHash="",lastSharedHash="";volatile boolean screenshots;volatile long screenshotGeneration,screenshotSequence,lastScreenshotSent;volatile String screenshotProblem="";
    String boundAccount="";Intent pendingShare;boolean pollQueued;
    final AtomicLong localRevision=new AtomicLong(),modeGeneration=new AtomicLong();
    ClipboardSync(WatcherApp app,Engine engine){this.app=app;this.engine=engine;main.post(()->((ClipboardManager)app.getSystemService(Context.CLIPBOARD_SERVICE)).addPrimaryClipChangedListener(()->{localRevision.incrementAndGet();if(app.focused)readLocal();}));worker.scheduleWithFixedDelay(()->{if(app.focused&&app.signedIn&&!targets.isEmpty())poll();},1500,1500,TimeUnit.MILLISECONDS);}
    String accountKey(){try{return Protocol.hex(MessageDigest.getInstance("SHA-256").digest((UpdatePolicy.origin(engine.relay)+"\n"+engine.username.toLowerCase(Locale.ROOT)).getBytes(StandardCharsets.UTF_8)));}catch(Exception e){return "";}}
    synchronized void accountChanged(){String key=accountKey();if(key.equals(account))return;targets.clear();account=key;lastLocalHash="";lastSharedHash="";if(!key.isEmpty())targets.addAll(app.getSharedPreferences("clipboard-sync",0).getStringSet("targets-"+key,Collections.emptySet()));closeWires();publish();main.post(()->{consumeShare();readLocal();resumeScreenshots();});}
    synchronized void signedOut(){targets.clear();account="";lastLocalHash="";lastSharedHash="";pendingShare=null;stopScreenshots();worker.execute(this::closeWires);publish();}
    synchronized void persist(){if(!account.isEmpty())app.getSharedPreferences("clipboard-sync",0).edit().putStringSet("targets-"+account,new HashSet<>(targets)).apply();}
    void toggle(String id,boolean enabled){modeGeneration.incrementAndGet();if(!app.signedIn||!engine.sessionLive()||account.isEmpty()){notice("Sign in to Nest to sync clipboard.");return;}if(enabled){if(!engine.sessions.containsKey(id)||!engine.sessions.get(id).connected){notice("Connect to this desktop before enabling clipboard sync.");return;}targets.add(id);}else targets.remove(id);persist();if(!enabled)close(id);if(targets.isEmpty())stopScreenshots();publish();if(enabled)main.post(this::readLocal);}
    void remove(String id){if(targets.remove(id)){persist();close(id);if(targets.isEmpty())stopScreenshots();publish();}}
    void publish(){JSONArray list=new JSONArray();for(String id:targets)list.put(id);engine.events.event("clipboardState",Protocol.json("signedIn",app.signedIn&&engine.sessionLive(),"targets",list,"screenshots",screenshots,"screenshotsRequested",screenshotRequested(),"screenshotLastSent",lastScreenshotSent,"screenshotProblem",screenshotProblem));}
    void notice(String text){engine.events.event("notice",Protocol.json("message",text));}
    boolean valid(Engine.Identity who,String group){synchronized(engine.authLock){return app.signedIn&&engine.sessionLive()&&!group.isEmpty()&&group.equals(account)&&engine.same(who);}}
    void close(String id){Protocol wire=wires.remove(id);if(wire!=null)try{wire.close();}catch(Exception ignored){}revisions.remove(id);}
    void closeWires(){for(String id:new ArrayList<>(wires.keySet()))close(id);boundAccount=account;}
    Protocol wire(String id,Engine.Identity who,String group)throws Exception{
        if(!valid(who,group)||!targets.contains(id))throw new IOException("Clipboard sync is no longer enabled.");if(!boundAccount.equals(group))closeWires();Protocol p=wires.get(id);if(p!=null)return p;
        JSONObject profile=engine.profiles.get(id);if(profile==null)throw new IOException("This desktop is no longer assigned by Nest.");p=Protocol.open(profile.getJSONObject("endpoint"));if(!valid(who,group)||!targets.contains(id)){p.close();throw new IOException("Clipboard sync stopped.");}wires.put(id,p);return p;
    }
    static final class Payload {final String kind,hash;final byte[] bytes;Payload(String k,byte[] b)throws Exception{kind=k;bytes=b;MessageDigest h=MessageDigest.getInstance("SHA-256");h.update(k.getBytes(StandardCharsets.US_ASCII));if(k.equals("image")){BitmapFactory.Options bounds=new BitmapFactory.Options();bounds.inJustDecodeBounds=true;BitmapFactory.decodeByteArray(b,0,b.length,bounds);if(bounds.outWidth<1||bounds.outHeight<1||(long)bounds.outWidth*bounds.outHeight>16000000)throw new IOException("Clipboard image exceeds the pixel limit.");Bitmap image=BitmapFactory.decodeByteArray(b,0,b.length);if(image==null)throw new IOException("Invalid clipboard image.");try{java.nio.ByteBuffer row=java.nio.ByteBuffer.allocate(image.getWidth()*4);h.update(java.nio.ByteBuffer.allocate(8).putInt(image.getWidth()).putInt(image.getHeight()).array());int[] pixels=new int[image.getWidth()];for(int y=0;y<image.getHeight();y++){image.getPixels(pixels,0,image.getWidth(),0,y,image.getWidth(),1);row.clear();for(int pixel:pixels)row.putInt(pixel);h.update(row.array());}}finally{image.recycle();}hash=Protocol.hex(h.digest());}else hash=Protocol.hex(h.digest(new String(b,StandardCharsets.UTF_8).replace("\r\n","\n").replace('\r','\n').getBytes(StandardCharsets.UTF_8)));}}
    static Payload text(String value)throws Exception{byte[] b=value.getBytes(StandardCharsets.UTF_8);if(b.length>4*1024*1024)throw new IOException("Clipboard text exceeds 4 MiB.");return new Payload("text",b);}
    Payload image(Uri uri)throws Exception{
        if(uri==null||!"content".equals(uri.getScheme()))throw new IOException("Share an image from an Android content provider.");
        BitmapFactory.Options size=new BitmapFactory.Options();size.inJustDecodeBounds=true;try(InputStream in=app.getContentResolver().openInputStream(uri)){BitmapFactory.decodeStream(in,null,size);}if(size.outWidth<1||size.outHeight<1||(long)size.outWidth*size.outHeight>16000000)throw new IOException("Image is too large for this phone's clipboard (16 megapixels maximum).");
        Bitmap bitmap;try(InputStream in=app.getContentResolver().openInputStream(uri)){bitmap=BitmapFactory.decodeStream(in);}if(bitmap==null)throw new IOException("Cannot read this image.");
        try{ByteArrayOutputStream out=new ByteArrayOutputStream();bitmap.compress(Bitmap.CompressFormat.PNG,100,out);if(out.size()>MAX)throw new IOException("Clipboard image exceeds 32 MiB.");return new Payload("image",out.toByteArray());}finally{bitmap.recycle();}
    }
    Payload receive(Protocol p)throws Exception{JSONObject offer=p.call(Protocol.json("op","clipboard-get"));String kind=offer.optString("kind");JSONArray parts=offer.optJSONArray("parts");if(!Arrays.asList("text","image").contains(kind)||parts==null||parts.length()!=1)throw new IOException("The remote clipboard contains no supported text or image.");long n=parts.getJSONObject(0).getLong("length");if(n<0||n>(kind.equals("text")?4*1024*1024:MAX))throw new IOException("Remote clipboard exceeds the size limit.");byte[] bytes=new byte[(int)n];p.in.readFully(bytes);return new Payload(kind,bytes);}
    void manual(Engine.Session session,String direction){if(!app.focused)return;if(direction.equals("send")){main.post(()->{try{ClipboardManager cm=(ClipboardManager)app.getSystemService(Context.CLIPBOARD_SERVICE);ClipData clip=cm.getPrimaryClip();if(clip==null||clip.getItemCount()!=1)throw new IOException("Copy text or an image first.");ClipData.Item item=clip.getItemAt(0);CharSequence text=item.getText();Uri uri=item.getUri();worker.execute(()->{try{Payload payload=text!=null?text(text.toString()):image(uri);try(Protocol p=Protocol.open(session.endpoint)){p.call(Protocol.json("op","clipboard-put"));p.write(Protocol.json("revision",0,"kind",payload.kind,"parts",new JSONArray().put(Protocol.json("name",payload.kind.equals("image")?"image.png":"clipboard.txt","length",payload.bytes.length))));p.result();p.out.write(payload.bytes);p.out.flush();p.result();notice("Sent to remote clipboard.");}}catch(Exception e){notice(e.getMessage());}});}catch(Exception e){notice(e.getMessage());}});}else worker.execute(()->{try(Protocol p=Protocol.open(session.endpoint)){Payload payload=receive(p);main.post(()->{if(app.focused){lastLocalHash=payload.hash;applyLocal(payload);notice("Remote clipboard copied to phone.");}});}catch(Exception e){notice(e.getMessage());}});}
    void focused(boolean value){app.focused=value;if(value)main.postDelayed(()->{if(app.focused){readLocal();consumeShare();resumeScreenshots();}},250);}
    void readLocal(){if(!app.focused||!app.signedIn||targets.isEmpty()||pendingShare!=null)return;try{ClipboardManager cm=(ClipboardManager)app.getSystemService(Context.CLIPBOARD_SERVICE);if(!cm.hasPrimaryClip())return;ClipData data=cm.getPrimaryClip();if(data==null||data.getItemCount()!=1)return;CharSequence text=data.getItemAt(0).getText();if(text!=null){Payload p=text(text.toString());if(!p.hash.equals(lastLocalHash)){lastLocalHash=p.hash;send(p,null,false);}}}catch(Exception e){notice("Phone clipboard could not be read.");}}
    void send(Payload payload,String except,boolean explicit){Engine.Identity who=engine.identity();String group=account;Set<String> selected=new HashSet<>(targets);worker.execute(()->sendNow(payload,except,explicit,who,group,selected));}
    boolean sendNow(Payload payload,String except,boolean explicit,Engine.Identity who,String group,Set<String> selected){return sendNow(payload,except,explicit,who,group,selected,()->true);}
    boolean sendNow(Payload payload,String except,boolean explicit,Engine.Identity who,String group,Set<String> selected,BooleanSupplier current){if(!current.getAsBoolean()||!valid(who,group))return false;boolean success=false,failed=false;for(String id:selected){if(!current.getAsBoolean())return success;if(id.equals(except)||!targets.contains(id))continue;try{
        Protocol p=wire(id,who,group);ScheduledFuture<?> deadline=engine.deadlines.schedule(()->closeTransport(p),45,TimeUnit.SECONDS);try{p.call(Protocol.json("op","clipboard-put"));if(!current.getAsBoolean()||!valid(who,group)||!targets.contains(id))throw new IOException("Clipboard sync stopped.");p.write(Protocol.json("revision",0,"kind",payload.kind,"parts",new JSONArray().put(Protocol.json("name",payload.kind.equals("image")?"image.png":"clipboard.txt","length",payload.bytes.length))));p.result();if(!current.getAsBoolean())throw new IOException("Screenshot canceled.");p.out.write(payload.bytes);p.out.flush();JSONObject receipt=p.result();revisions.put(id,receipt.optLong("revision",-1));success=true;}finally{deadline.cancel(false);}
    }catch(Exception e){close(id);failed=true;}}if(success)lastSharedHash=payload.hash;if(explicit)notice(success?(failed?"Clipboard shared; some desktops could not be reached.":"Clipboard shared with synced desktops."):"No synced desktop could receive the clipboard.");return success;}
    static void closeTransport(Protocol p){try{p.close();}catch(Exception ignored){}}
    void captureMode(Engine.Session session,ModeCaptureIntent.Ticket ticket){
        Engine.Identity who=engine.identity();String group=account;
        Protocol input=session.input;String key=input==null?"":input.hello.optString("screenshotKey");
        long generation=modeGeneration.get(),local=localRevision.get();Set<String> selected=new HashSet<>(targets);
        BooleanSupplier current=()->app.focused&&valid(who,group)&&modeGeneration.get()==generation&&
            engine.sessions.get(session.id)==session&&session.input==input&&key.length()==64&&session.connected&&session.control&&!session.controlPending&&targets.contains(session.id)&&
            session.modeCapture.current(ticket,session.inputEpoch,session.connectionEpoch);
        // A mode toggle never opts a desktop into sharing, acquires control or starts photo sync.
        if(!current.getAsBoolean()){notice("View changed. Enable clipboard sync and control to copy a screenshot.");return;}
        worker.execute(()->{if(!current.getAsBoolean())return;
            try(Protocol wire=Protocol.open(session.endpoint)){
                ScheduledFuture<?> deadline=engine.deadlines.schedule(()->closeTransport(wire),45,TimeUnit.SECONDS);
                try{
                    if(!current.getAsBoolean())return;
                    // This existing capture API covers every monitor, enforces the input owner's
                    // screenshot key and normal-desktop policy, and returns one PNG payload.
                    JSONObject offer=wire.call(Protocol.json("op",ticket.focused?"clipboard-print-window":"clipboard-print-screen","token",key));
                    JSONArray parts=offer.optJSONArray("parts");
                    if(!offer.optString("kind").equals("image")||parts==null||parts.length()!=1)throw new IOException("The host returned no screenshot.");
                    long length=parts.getJSONObject(0).getLong("length");
                    if(length<1||length>MAX)throw new IOException("Screenshot exceeds the clipboard size limit.");
                    byte[] bytes=new byte[(int)length];wire.in.readFully(bytes);
                    Payload payload=new Payload("image",bytes);
                    if(!current.getAsBoolean())return;
                    if(!sendNow(payload,null,false,who,group,selected,current))throw new IOException("No synced desktop could receive the screenshot.");
                    main.post(()->{if(current.getAsBoolean()&&localRevision.get()==local){lastLocalHash=payload.hash;applyLocal(payload);}});
                    notice("Screenshot shared with synced desktops.");
                }finally{deadline.cancel(false);}
            }catch(Exception e){if(current.getAsBoolean())notice("Screenshot could not be copied: "+e.getMessage());}
        });
    }
    void poll(){Engine.Identity who=engine.identity();String group=account;if(!valid(who,group))return;for(String id:new HashSet<>(targets)){if(!app.focused||!valid(who,group))return;try{Protocol p=wire(id,who,group);JSONObject info=p.call(Protocol.json("op","clipboard-info"));long revision=info.optLong("revision",-1);Long before=revisions.put(id,revision);if(before==null||before==revision)continue;
        JSONObject offer=p.call(Protocol.json("op","clipboard-get"));JSONArray parts=offer.optJSONArray("parts");String kind=offer.optString("kind");if(!Arrays.asList("text","image").contains(kind)||parts==null||parts.length()!=1){close(id);continue;}long length=parts.getJSONObject(0).getLong("length");if(length<0||length>(kind.equals("text")?4*1024*1024:MAX)){close(id);continue;}byte[] bytes=new byte[(int)length];p.in.readFully(bytes);Payload payload=new Payload(kind,bytes);revisions.put(id,offer.optLong("revision",revision));if(payload.hash.equals(lastSharedHash))continue;
        if(kind.equals("image")){BitmapFactory.Options bounds=new BitmapFactory.Options();bounds.inJustDecodeBounds=true;BitmapFactory.decodeByteArray(bytes,0,bytes.length,bounds);if(bounds.outWidth<1||bounds.outHeight<1||(long)bounds.outWidth*bounds.outHeight>16000000)continue;}
        lastSharedHash=payload.hash;lastLocalHash=payload.hash;main.post(()->{if(app.focused&&valid(who,group))applyLocal(payload);});sendNow(payload,id,false,who,group,new HashSet<>(targets));
    }catch(Exception e){close(id);}}}
    void applyLocal(Payload payload){try{ClipboardManager cm=(ClipboardManager)app.getSystemService(Context.CLIPBOARD_SERVICE);if(payload.kind.equals("text"))cm.setPrimaryClip(ClipData.newPlainText("BiRD Watcher",new String(payload.bytes,StandardCharsets.UTF_8)));else{File directory=new File(app.getCacheDir(),"clipboard");directory.mkdirs();File file=new File(directory,UUID.randomUUID()+".png");try(FileOutputStream out=new FileOutputStream(file)){out.write(payload.bytes);}File[] old=directory.listFiles();if(old!=null)for(File entry:old)if(entry.lastModified()<System.currentTimeMillis()-7L*86400000)entry.delete();Uri uri=Uri.parse("content://com.bird.watcher.clipboard/image/"+file.getName());cm.setPrimaryClip(ClipData.newUri(app.getContentResolver(),"BiRD Watcher image",uri));}}catch(Exception e){notice("Remote clipboard could not be copied to this phone.");}}
    synchronized void share(Intent intent){if(!Intent.ACTION_SEND.equals(intent.getAction()))return;pendingShare=new Intent(intent);consumeShare();}
    synchronized void consumeShare(){if(pendingShare==null||!app.focused)return;if(!app.signedIn){notice("Sign in to Nest to share with your synced desktops.");return;}if(targets.isEmpty()){pendingShare=null;notice("Connect to a desktop and enable Clipboard sync, then share again.");return;}Intent intent=pendingShare;pendingShare=null;Engine.Identity who=engine.identity();String group=account;Set<String> selected=new HashSet<>(targets);worker.execute(()->{try{Payload payload;if(intent.getType()!=null&&intent.getType().startsWith("image/")){Uri uri=intent.getParcelableExtra(Intent.EXTRA_STREAM);payload=image(uri);}else{CharSequence value=intent.getCharSequenceExtra(Intent.EXTRA_TEXT);if(value==null)throw new IOException("No text or image was shared.");payload=text(value.toString());}sendNow(payload,null,true,who,group,selected);}catch(Exception e){notice(e.getMessage());}});}
    boolean screenshotRequested(){return !account.isEmpty()&&app.getSharedPreferences("clipboard-sync",0).getBoolean("screenshots-"+account,false);}
    void setScreenshotRequested(boolean value){if(!account.isEmpty())app.getSharedPreferences("clipboard-sync",0).edit().putBoolean("screenshots-"+account,value).apply();}
    void resumeScreenshots(){if(!app.focused||!app.signedIn||!engine.sessionLive()||targets.isEmpty()||screenshots||!screenshotRequested())return;
        if(!ScreenshotSyncService.permitted(app)){screenshotProblem="Screenshot sync needs photo access and notifications. Open Clipboard to resume.";publish();return;}
        try{app.startForegroundService(new Intent(app,ScreenshotSyncService.class));}catch(Exception e){screenshotProblem="Screenshot sync is paused. Open Clipboard to resume.";publish();}
    }
    void screenshot(Uri uri){long generation=screenshotGeneration,sequence=++screenshotSequence;Engine.Identity who=engine.identity();String group=account;Set<String> selected=new HashSet<>(targets);
        sendScreenshot(uri,generation,sequence,who,group,selected,0);
    }
    void sendScreenshot(Uri uri,long generation,long sequence,Engine.Identity who,String group,Set<String> selected,int attempt){worker.execute(()->{
        if(!screenshots||generation!=screenshotGeneration||sequence!=screenshotSequence||!valid(who,group))return;
        try{if(!sendNow(image(uri),null,false,who,group,selected))throw new IOException("No synced desktop could receive it.");
            lastScreenshotSent=System.currentTimeMillis();screenshotProblem="";publish();
        }catch(Exception e){screenshotProblem="Latest screenshot has not been sent; the remote clipboard may still contain an older image.";publish();
            if(attempt<2)worker.schedule(()->sendScreenshot(uri,generation,sequence,who,group,selected,attempt+1),3,TimeUnit.SECONDS);
            else notice("Latest screenshot could not be synced. Check Clipboard and your desktop connection.");
        }
    });}
    void stopScreenshots(){setScreenshotRequested(false);screenshotGeneration++;screenshots=false;app.stopService(new Intent(app,ScreenshotSyncService.class));publish();}
}

