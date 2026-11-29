package com.bird.watcher;

import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import java.io.IOException;
import org.json.JSONObject;

/** Explicit lossless PNG manual stream. It never creates a MediaCodec. */
final class ManualPreviewVideo implements Runnable {
    interface Listener {void frame(Bitmap bitmap,JSONObject format,int bitrate);void failed(Exception error);void diagnostic(String safeRecord);}
    final JSONObject endpoint;final String link,monitor;final ManualPreview.Box box;final Listener listener;
    volatile boolean stopped;volatile Protocol wire;String stage="OPEN";int packetBytes,width,height;long receipt,started=System.nanoTime();
    ManualPreviewVideo(JSONObject endpoint,String link,String monitor,ManualPreview.Box box,Listener listener){this.endpoint=endpoint;this.link=link;this.monitor=monitor;this.box=box;this.listener=listener;}
    void stop(){stopped=true;try{if(wire!=null)wire.close();}catch(Exception ignored){}}
    public void run(){try{
        stage="OPEN";wire=Protocol.open(endpoint);if(stopped)return;
        stage="REQUEST";
        JSONObject request=Protocol.json("op","typing-manual-v1","viewerLink",link,"x",box.x,"y",box.y,"width",box.width,"captureHeight",box.height);if(monitor!=null&&!monitor.isEmpty())request.put("monitor",monitor);
        JSONObject hello=wire.call(request);
        if(hello.optInt("typingManualPreview")!=1||!"png".equals(hello.optString("codec")))throw new IOException("Invalid manual preview setup");
        stage="INITIAL_ACK";wire.out.writeLong(0);wire.out.flush();long sequence=0;boolean receivedFrame=false;
        while(!stopped){
            stage="METADATA";JSONObject format=Protocol.readJson(wire.in);
            if(!format.optBoolean("typingPreview")||!format.optBoolean("manual")||!format.optBoolean("available")||!"png".equals(format.optString("codec")))throw new IOException("Invalid manual preview format");
            stage="DIMENSIONS";width=format.getInt("width");height=format.getInt("height");
            if(width<1||height<1||width>1920||height>512||(long)width*height>1920L*512||format.getInt("sourceWidth")!=width||format.getInt("sourceHeight")!=height)throw new IOException("Invalid manual preview dimensions");
            if(format.getInt("originX")!=box.x||format.getInt("originY")!=box.y||width!=box.width||height!=box.height)throw new IOException("Unexpected manual preview region");
            stage="HEADER";int n=wire.in.readInt(),rate=wire.in.readInt();packetBytes=n;
            if(n<0||n>4*1024*1024||n==0&&!format.optBoolean("keepAlive"))throw new IOException("Invalid manual preview packet");
            if(n==0){if(!receivedFrame)throw new IOException("Manual preview requires a first PNG");stage="ACK";receipt=++sequence;wire.out.writeLong(sequence);wire.out.flush();continue;}
            stage="PAYLOAD";byte[] packet=new byte[n];wire.in.readFully(packet);
            if(n<8||(packet[0]&255)!=137||packet[1]!=80||packet[2]!=78||packet[3]!=71||packet[4]!=13||packet[5]!=10||packet[6]!=26||packet[7]!=10)throw new IOException("Invalid PNG signature");
            BitmapFactory.Options bounds=new BitmapFactory.Options();bounds.inJustDecodeBounds=true;BitmapFactory.decodeByteArray(packet,0,n,bounds);
            if(!"image/png".equals(bounds.outMimeType)||bounds.outWidth!=width||bounds.outHeight!=height)throw new IOException("Invalid manual PNG bounds");
            stage="PNG_DECODE";BitmapFactory.Options options=new BitmapFactory.Options();options.inPreferredConfig=Bitmap.Config.ARGB_8888;Bitmap bitmap=BitmapFactory.decodeByteArray(packet,0,n,options);
            if(bitmap==null||bitmap.getWidth()!=width||bitmap.getHeight()!=height)throw new IOException("Invalid manual PNG");
            stage="CALLBACK";listener.frame(bitmap,format,rate);receivedFrame=true;
            stage="ACK";receipt=++sequence;wire.out.writeLong(sequence);wire.out.flush();
        }
    }catch(Exception error){if(!stopped){listener.diagnostic("{\"schema\":1,\"stage\":\""+stage+"\",\"kind\":\""+(error instanceof org.json.JSONException?"JSON":"IO")+"\",\"width\":"+Math.max(0,Math.min(1920,width))+",\"height\":"+Math.max(0,Math.min(512,height))+",\"packetBytes\":"+Math.max(0,Math.min(4194304,packetBytes))+",\"receipt\":"+Math.max(0,Math.min(1000000000L,receipt))+"}");listener.failed(error);}}finally{stop();}}
}
