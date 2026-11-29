package com.bird.watcher;

import android.graphics.*;
import android.media.*;
import android.view.Surface;
import com.bird.watcher.media.AudioPlayout;
import com.bird.watcher.media.RegionVideo;
import com.bird.watcher.media.VideoOutputQueue;
import com.bird.watcher.media.VideoPlayout;
import com.bird.watcher.media.VideoWire;
import java.io.*;
import java.nio.*;
import java.util.ArrayDeque;
import java.util.Iterator;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.BooleanSupplier;
import org.json.*;

final class Video implements Runnable {
    interface Listener {void frame(Bitmap b,JSONObject format,int bitrate);void failed(Exception e);default void route(String actualRoute){}}
    final JSONObject endpoint;final String link,monitor;final Surface surface;final Listener listener;
    final Protocol inputSession;final boolean mediaHubOptIn;final AudioPlayout.SessionClock sessionClock;
    volatile boolean stopped;volatile Protocol wire;MediaCodec decoder;int width,height;long epoch=-1;
    String currentMime="video/avc";
    boolean surfaceMode;
    private volatile VideoPlayout playout;
    private RegionVideo regions;
    private final BooleanSupplier casting;
    private final CastPreviewCadence previewCadence=new CastPreviewCadence();
    private final AtomicInteger discarded=new AtomicInteger();
    final VideoOutputQueue outputs=new VideoOutputQueue();
    private final VideoWire.FormatReader formats=new VideoWire.FormatReader();
    private final VideoWire.PacketPool packetPool=new VideoWire.PacketPool(24);
    private final Object stopLock=new Object();
    private boolean finished;
    private java.util.ArrayList<Runnable> onStoppedCallbacks;
    Video(JSONObject endpoint,String link,String monitor,BooleanSupplier casting,Surface surface,Protocol inputSession,boolean mediaHubOptIn,AudioPlayout.SessionClock sessionClock,Listener listener){this.endpoint=endpoint;this.link=link;this.monitor=monitor;this.casting=casting;this.surface=surface;this.inputSession=inputSession;this.mediaHubOptIn=mediaHubOptIn;this.sessionClock=sessionClock;this.listener=listener;}
    void stop(){stop(null);}
    void stop(Runnable afterStopped){
        stopped=true;
        boolean alreadyFinished=false;
        if(afterStopped!=null){
            synchronized(stopLock){
                if(finished)alreadyFinished=true;
                else{if(onStoppedCallbacks==null)onStoppedCallbacks=new java.util.ArrayList<>(2);onStoppedCallbacks.add(afterStopped);}
            }
        }
        VideoPlayout scheduled=playout;if(scheduled!=null)scheduled.stop();closeWire();
        if(alreadyFinished)afterStopped.run();
    }
    private void closeWire(){Protocol p=wire;try{if(p!=null)p.close();}catch(IOException ignored){}}
    public void run(){try{
        if(stopped)return;
        Protocol hub=mediaHubOptIn&&(monitor==null||monitor.isEmpty())&&inputSession!=null&&inputSession.usesRelay()?Protocol.tryOpenMediaHubVideo(endpoint,inputSession):null;
        Protocol opened=null;
        AudioPlayout.Clock clock=null;
        JSONObject initial=null;
        if(hub!=null){
            try{
                wire=hub;if(stopped)return;
                AudioPlayout.Clock rawClock=hub.premeasuredClock!=null?hub.premeasuredClock:(VideoPlayout.offered(hub.hello)?hub.mediaClock():null);
                int offeredDelay=VideoPlayout.offeredDelayMs(hub.hello);
                clock=rawClock==null?null:(sessionClock!=null?sessionClock.share(rawClock,offeredDelay):rawClock.withDelayMs(offeredDelay));
                JSONObject hubRequest=Protocol.json("op","h264-stream-v1","width",1600,"videoBitrate",3000000,"videoCodecs",new JSONArray().put("h264"),"videoDetail",true,"videoFast",false,"videoTiming",clock!=null,"videoRelay30",true,"sharedVideo",true,"focusVideo",true,"videoFrameFeedback",true,"viewerLink",link,"videoRegionUpdates",false);
                initial=hub.call(hubRequest);
                opened=hub;
            }catch(Exception hubFailure){
                try{hub.close();}catch(Exception ignored){}
                wire=null;
                if(stopped)return;
                android.util.Log.w("BiRDVideo","Media Hub video open failed; falling back to E2E relay: "+hubFailure.getMessage());
            }
        }
        if(opened==null){
            opened=Protocol.open(endpoint);
            wire=opened;if(stopped)return;
            AudioPlayout.Clock rawClock=opened.premeasuredClock!=null?opened.premeasuredClock:(VideoPlayout.offered(opened.hello)?opened.mediaClock():null);
            int offeredDelay=VideoPlayout.offeredDelayMs(opened.hello);
            clock=rawClock==null?null:(sessionClock!=null?sessionClock.share(rawClock,offeredDelay):rawClock.withDelayMs(offeredDelay));
            JSONArray offeredCodecs=new JSONArray().put("h264");
            if(VideoWire.hasHardwareHevcDecoder())offeredCodecs.put("h265");
            JSONObject request=Protocol.json("op","h264-stream-v1","width",1600,"videoBitrate",3000000,"videoCodecs",offeredCodecs,"videoDetail",true,"videoFast",false,"videoTiming",clock!=null,"videoRelay30",opened.route.equals("cloud"),"sharedVideo",true,"focusVideo",true,"videoFrameFeedback",true,"viewerLink",link);
            request.put("videoRegionUpdates",true);
            if(monitor!=null&&!monitor.isEmpty())request.put("monitor",monitor);
            initial=opened.call(request);
        }
        final Protocol p=opened;
        listener.route(p.route);
        android.util.Log.i("BiRDVideo","Watcher route="+p.route);
        if(VideoPlayout.enabled(initial,clock))playout=VideoPlayout.pipelined(clock,()->p.openMediaClockProbe(false),
            this::runPipelined,this::closeWire);
        boolean feedback=initial.optBoolean("frameFeedback");p.out.writeLong(0);p.out.flush();long sequence=0;
        while(!stopped){JSONObject format=formats.read(p.in,Protocol.MAX);
            int n=p.in.readInt(),rate=p.in.readInt();if(n<1||n>16*1024*1024)throw new IOException("Invalid video frame");
            long timestamp=format.optBoolean("timed")?p.in.readLong():0;byte[] data=packetPool.rent(n);p.in.readFully(data,0,n);
            VideoPlayout.Packet packet=new VideoPlayout.Packet(format,rate,timestamp,data,n);
            int skipped;
            if(playout==null){try{skipped=decode(packet);}finally{packetPool.recycle(data);}}
            else{playout.receive(packet);skipped=discarded.getAndSet(0);}
            p.out.writeLong(VideoOutputQueue.receipt(++sequence,skipped,feedback));p.out.flush();
        }
    }catch(Exception e){
        if(!stopped){Exception decodeFailure=playout==null?null:playout.failure();listener.failed(decodeFailure==null?e:decodeFailure);}
    }finally{stop();if(playout!=null)playout.close();release();java.util.ArrayList<Runnable> callbacks;synchronized(stopLock){finished=true;callbacks=onStoppedCallbacks;onStoppedCallbacks=null;}if(callbacks!=null)for(Runnable r:callbacks)try{r.run();}catch(Exception ignored){}}}
    private final byte[][] planeScratch=new byte[3][];
    private final int[][] pixelScratch=new int[1][];
    private static final class ReadyFrame {
        final Bitmap bitmap; // null when hardware Surface mode owns output index
        final int outputIndex; // >= 0 only in hardware Surface mode
        final VideoOutputQueue.Frame frame;
        ReadyFrame(Bitmap bitmap,VideoOutputQueue.Frame frame){this.bitmap=bitmap;this.outputIndex=-1;this.frame=frame;}
        ReadyFrame(int outputIndex,VideoOutputQueue.Frame frame){this.bitmap=null;this.outputIndex=outputIndex;this.frame=frame;}
    }
    private void runPipelined(VideoPlayout p)throws Exception{
        try{android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_DISPLAY);}catch(SecurityException ignored){}
        final int maxReadyFrames=3;
        final long ms=1_000_000L;
        ArrayDeque<ReadyFrame> ready=new ArrayDeque<>();
        MediaCodec.BufferInfo info=new MediaCodec.BufferInfo();
        long stallSince=0;
        try{
            while(!stopped&&!p.isClosed()){
                long now=System.nanoTime();
                // 1. Present or discard already-decoded outputs on the exact AudioPlayout timeline.
                while(!ready.isEmpty()){
                    ReadyFrame head=ready.peekFirst();
                    long rem=p.remainingNs(head.frame.timestamp,now);
                    long newerRem=secondRemainingNs(ready,p,now);
                    boolean limited=casting.getAsBoolean()&&!head.frame.format.optBoolean("typingPreview");
                    if(VideoPlayout.discard(rem,newerRem)){
                        ready.removeFirst();
                        releaseReadyItem(head);
                        if(!limited)discarded.incrementAndGet();
                        continue;
                    }
                    long leadNs=head.outputIndex>=0?26*ms:0L;
                    if(rem<=leadNs){
                        ready.removeFirst();
                        if(!stopped){
                            previewCadence.displayed(limited,head.frame.format.optLong("epoch"),now);
                            if(head.outputIndex>=0){
                                if(decoder!=null)decoder.releaseOutputBuffer(head.outputIndex,now+Math.max(0L,rem));
                                listener.frame(null,head.frame.format,head.frame.bitrate);
                            }else{
                                listener.frame(head.bitmap,head.frame.format,head.frame.bitrate);
                            }
                        }else releaseReadyItem(head);
                        continue;
                    }
                    break;
                }

                // 2. Drain decoded frames.
                // Surface mode: keep up to 3 hardware GPU surfaces queued with zero CPU copy.
                // ByteBuffer/Image fallback mode: convert and IMMEDIATELY release every MediaCodec output buffer.
                if(decoder!=null&&(!surfaceMode||ready.size()<maxReadyFrames)){
                    boolean drained=false;
                    for(int n=0;n<16&&!stopped&&(!surfaceMode||ready.size()<maxReadyFrames);n++){
                        int output=decoder.dequeueOutputBuffer(info,0);
                        if(output==MediaCodec.INFO_OUTPUT_FORMAT_CHANGED)continue;
                        if(output<0)break;
                        drained=true;
                        VideoOutputQueue.Frame meta=outputs.take(info.presentationTimeUs);
                        if(surfaceMode){
                            if(meta==null||stopped){decoder.releaseOutputBuffer(output,false);continue;}
                            long drainNow=System.nanoTime();
                            long rem=p.remainingNs(meta.timestamp,drainNow);
                            boolean limited=casting.getAsBoolean()&&!meta.format.optBoolean("typingPreview");
                            if(VideoPlayout.discard(rem,Long.MAX_VALUE)){
                                decoder.releaseOutputBuffer(output,false);
                                if(!limited)discarded.incrementAndGet();
                            }else if((!limited||ready.isEmpty())&&previewCadence.due(limited,meta.format.optLong("epoch"),drainNow+Math.max(0L,rem))){
                                ready.addLast(new ReadyFrame(output,meta));
                            }else{
                                decoder.releaseOutputBuffer(output,false);
                            }
                            continue;
                        }
                        Bitmap bmp=null;
                        boolean skippedLate=false;
                        try{
                            if(meta!=null&&!stopped){
                                long drainNow=System.nanoTime();
                                long rem=p.remainingNs(meta.timestamp,drainNow);
                                boolean limited=casting.getAsBoolean()&&!meta.format.optBoolean("typingPreview");
                                if(VideoPlayout.discard(rem,Long.MAX_VALUE)){
                                    skippedLate=!limited;
                                }else if((!limited||ready.isEmpty())&&previewCadence.due(limited,meta.format.optLong("epoch"),drainNow+Math.max(0L,rem))){
                                    Image image=decoder.getOutputImage(output);
                                    if(image!=null){
                                        boolean halfScale=(limited||!meta.format.optBoolean("focused"))&&width>=1280;
                                        try{bmp=bitmap(image,decoder.getOutputFormat(),halfScale,planeScratch,pixelScratch);}
                                        finally{image.close();}
                                    }
                                }
                            }
                        }finally{
                            try{decoder.releaseOutputBuffer(output,false);}
                            catch(Exception releaseError){if(bmp!=null&&!bmp.isRecycled())bmp.recycle();throw releaseError;}
                        }
                        if(skippedLate)discarded.incrementAndGet();
                        else if(bmp!=null)ready.addLast(new ReadyFrame(bmp,meta));
                    }
                    if(drained)continue;
                }

                // 3. Feed next packet up to DECODE_LEAD ahead while output pool stays free.
                VideoPlayout.Packet peek=p.peekForDecode();
                if(peek!=null){
                    if(peek.format.optBoolean("regionBatch")){
                        releaseReady(ready);
                        VideoPlayout.Packet packet=p.pollForDecode();
                        if(packet!=null){
                            try{
                                int rw=packet.format.getInt("width"),rh=packet.format.getInt("height");
                                if(rw<16||rh<16||rw>8192||rh>8192||(long)rw*rh>4000000)throw new IOException("Invalid video dimensions");
                                if(regions==null){release();regions=new RegionVideo();}
                                long nextEpoch=packet.format.optLong("epoch");
                                byte[] regionBytes=packet.length==packet.data.length?packet.data:java.util.Arrays.copyOf(packet.data,packet.length);
                                regions.apply(regionBytes,rw,rh,nextEpoch,packet.format.getLong("frameId"),packet.format.optBoolean("regionReset"));
                                boolean limited=casting.getAsBoolean();
                                if(previewCadence.due(limited,nextEpoch,System.nanoTime())){
                                    if(p.present(packet.timestamp)){
                                        if(!stopped){previewCadence.displayed(limited,nextEpoch,System.nanoTime());listener.frame(regions.bitmap(),packet.format,packet.bitrate);}
                                    }else if(!limited)discarded.incrementAndGet();
                                }
                            }finally{packetPool.recycle(packet.data);}
                        }
                        continue;
                    }
                    regions=null;
                    int w=peek.format.getInt("width"),h=peek.format.getInt("height");
                    if(w<16||h<16||w>8192||h>8192||(long)w*h>4000000)throw new IOException("Invalid video dimensions");
                    long nextEpoch=peek.format.optLong("epoch");
                    String nextMime=VideoWire.mimeFor(peek.format);
                    boolean canContinueInBand=decoder!=null&&nextMime.equals(currentMime)&&w==width&&h==height;
                    if(canContinueInBand&&nextEpoch!=epoch){
                        epoch=nextEpoch;
                    }
                    boolean needReset=!canContinueInBand;
                    if(needReset){
                        if(!ready.isEmpty()&&surfaceMode&&p.remainingNs(peek.timestamp,now)>120*ms){
                            // Let queued GPU outputs finish presenting before reconfiguring MediaCodec.
                        }else{
                            if(surfaceMode)releaseReady(ready);
                            ensureDecoder(w,h,nextEpoch,nextMime);
                            stallSince=0;
                            continue;
                        }
                    }else if(ready.size()<maxReadyFrames){
                        int input=decoder.dequeueInputBuffer(0);
                        if(input>=0){
                            stallSince=0;
                            VideoPlayout.Packet packet=p.pollForDecode();
                            if(packet!=null){
                                try{
                                    ByteBuffer buffer=decoder.getInputBuffer(input);
                                    if(buffer==null||buffer.capacity()<packet.length)throw new IOException("Video packet exceeds decoder input");
                                    buffer.clear();buffer.put(packet.data,0,packet.length);
                                    long targetNs=p.targetNs(packet.timestamp,System.nanoTime());
                                    decoder.queueInputBuffer(input,0,packet.length,outputs.enqueue(packet.format,packet.bitrate,packet.timestamp,targetNs),0);
                                }finally{packetPool.recycle(packet.data);}
                            }
                            continue;
                        }else if(ready.isEmpty()){
                            if(stallSince==0)stallSince=now;
                            else if(now-stallSince>1500*ms)throw new IOException("Video decoder is busy");
                        }
                    }
                }

                long waitNs=Long.MAX_VALUE;
                long waitNow=System.nanoTime();
                if(!ready.isEmpty()){
                    ReadyFrame head=ready.peekFirst();
                    long nextShow=p.remainingNs(head.frame.timestamp,waitNow);
                    long lead=head.outputIndex>=0?24*ms:0L;
                    waitNs=Math.min(waitNs,Math.max(0L,nextShow-lead));
                }
                if(decoder!=null&&(outputs.size()>0||(peek!=null&&ready.size()<maxReadyFrames))){
                    waitNs=Math.min(waitNs,(surfaceMode?3:2)*ms);
                }
                if(waitNs>0)p.awaitPipelinedActivity(waitNs,peek==null&&ready.size()<maxReadyFrames);
            }
        }finally{releaseReady(ready);}
    }
    private long secondRemainingNs(ArrayDeque<ReadyFrame> ready,VideoPlayout p,long now){
        if(ready.size()<2)return Long.MAX_VALUE;
        Iterator<ReadyFrame> it=ready.iterator();
        it.next();
        return p.remainingNs(it.next().frame.timestamp,now);
    }
    private void releaseReadyItem(ReadyFrame item){
        if(item.outputIndex>=0){
            if(decoder!=null){try{decoder.releaseOutputBuffer(item.outputIndex,false);}catch(Exception ignored){}}
        }else if(item.bitmap!=null&&!item.bitmap.isRecycled()){
            item.bitmap.recycle();
        }
    }
    private void releaseReady(ArrayDeque<ReadyFrame> ready){
        while(!ready.isEmpty())releaseReadyItem(ready.removeFirst());
    }
    private void ensureDecoder(int w,int h,long nextEpoch,String mime)throws IOException{
        if(decoder!=null&&mime.equals(currentMime)&&w==width&&h==height){
            epoch=nextEpoch;
            return;
        }
        release();width=w;height=h;epoch=nextEpoch;currentMime=mime;
        Surface target=surface!=null&&surface.isValid()?surface:null;
        surfaceMode=target!=null;
        MediaCodec codec=MediaCodec.createDecoderByType(mime);
        try{
            // Always reconfigure MediaCodec cleanly on resolution changes (avoid OEM adaptive-playback stalls).
            codec.configure(buildPhoneFormat(mime,w,h,surfaceMode),target,null,0);
            if(surfaceMode)codec.setVideoScalingMode(MediaCodec.VIDEO_SCALING_MODE_SCALE_TO_FIT);
            codec.start();
            decoder=codec;
        }catch(RuntimeException e){
            try{codec.release();}catch(Exception ignored){}
            throw e;
        }
    }
    private static MediaFormat buildPhoneFormat(String mime,int w,int h,boolean useSurface){
        MediaFormat mf=MediaFormat.createVideoFormat(mime,w,h);
        if(!useSurface)mf.setInteger(MediaFormat.KEY_COLOR_FORMAT,MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Flexible);
        mf.setInteger("low-latency",1);
        mf.setInteger(MediaFormat.KEY_PRIORITY,0);
        mf.setInteger(MediaFormat.KEY_COLOR_STANDARD,MediaFormat.COLOR_STANDARD_BT709);
        mf.setInteger(MediaFormat.KEY_COLOR_RANGE,MediaFormat.COLOR_RANGE_LIMITED);
        return mf;
    }
    private int decode(VideoPlayout.Packet packet)throws Exception{
        JSONObject format=packet.format;int w=format.getInt("width"),h=format.getInt("height");
        if(w<16||h<16||w>8192||h>8192||(long)w*h>4000000)throw new IOException("Invalid video dimensions");
        long nextEpoch=format.optLong("epoch");
        if(format.optBoolean("regionBatch")){
            if(regions==null){release();regions=new RegionVideo();}
            byte[] regionBytes=packet.length==packet.data.length?packet.data:java.util.Arrays.copyOf(packet.data,packet.length);
            regions.apply(regionBytes,w,h,nextEpoch,format.getLong("frameId"),format.optBoolean("regionReset"));
            boolean limited=casting.getAsBoolean();
            if(!previewCadence.due(limited,nextEpoch,System.nanoTime()))return 0;
            if(playout!=null&&!playout.present(packet.timestamp))return 1;
            if(!stopped){previewCadence.displayed(limited,nextEpoch,System.nanoTime());listener.frame(regions.bitmap(),format,packet.bitrate);}
            return 0;
        }
        regions=null;
        ensureDecoder(w,h,nextEpoch,VideoWire.mimeFor(format));
        int input=-1,skipped=0;
        for(int attempt=0;attempt<50&&!stopped&&input<0;attempt++){
            input=decoder.dequeueInputBuffer(10000);
            if(input<0)skipped+=drain();
        }
        if(stopped)return skipped;
        if(input<0)throw new IOException("Video decoder is busy");
        ByteBuffer buffer=decoder.getInputBuffer(input);
        if(buffer==null||buffer.capacity()<packet.length)throw new IOException("Video packet exceeds decoder input");
        buffer.clear();buffer.put(packet.data,0,packet.length);
        decoder.queueInputBuffer(input,0,packet.length,outputs.enqueue(format,packet.bitrate,packet.timestamp),0);
        return skipped+drain();
    }
    int drain()throws Exception{
        MediaCodec.BufferInfo info=new MediaCodec.BufferInfo();
        int latest=-1,skipped=0;
        VideoOutputQueue.Frame frame=null;
        try{
            for(int count=0;count<16&&!stopped;count++){
                int output=decoder.dequeueOutputBuffer(info,count==0?10000:0);
                if(output==MediaCodec.INFO_OUTPUT_FORMAT_CHANGED)continue;
                if(output<0)break;
                VideoOutputQueue.Frame next=outputs.take(info.presentationTimeUs);
                if(next==null){decoder.releaseOutputBuffer(output,false);continue;}
                if(latest>=0){decoder.releaseOutputBuffer(latest,false);skipped++;}
                latest=output;frame=next;
            }
            if(latest>=0&&!stopped){
                boolean limited=casting.getAsBoolean()&&!frame.format.optBoolean("typingPreview");
                if(!previewCadence.due(limited,epoch,System.nanoTime()))return skipped;
                if(playout!=null&&!playout.isCandidate(frame.timestamp))return skipped+1;
                if(surfaceMode){
                    boolean show=(playout==null||playout.present(frame.timestamp))&&!stopped;
                    int renderIdx=latest;latest=-1;
                    decoder.releaseOutputBuffer(renderIdx,show);
                    if(show){previewCadence.displayed(limited,epoch,System.nanoTime());listener.frame(null,frame.format,frame.bitrate);}else skipped++;
                    return skipped;
                }
                Image image=decoder.getOutputImage(latest);
                if(image!=null){
                    Bitmap bitmap;
                    boolean halfScale=(limited||!frame.format.optBoolean("focused"))&&width>=1280;
                    try{bitmap=bitmap(image,decoder.getOutputFormat(),halfScale,null,null);}finally{image.close();}
                    boolean show=false;
                    try{show=(playout==null||playout.present(frame.timestamp))&&!stopped;}
                    finally{if(!show)bitmap.recycle();}
                    if(show){previewCadence.displayed(limited,epoch,System.nanoTime());listener.frame(bitmap,frame.format,frame.bitrate);}else skipped++;
                }
            }
            return skipped;
        }finally{if(latest>=0)decoder.releaseOutputBuffer(latest,false);}
    }
    void release(){outputs.clear();if(decoder!=null){try{decoder.stop();}catch(Exception ignored){}decoder.release();decoder=null;}}
    static Bitmap bitmap(Image image,MediaFormat format,boolean halfScale,byte[][] planeScratch,int[][] pixelScratch)throws Exception{
        Rect crop=image.getCropRect();int w=crop.width(),h=crop.height();if(w<1||h<1||(long)w*h>4000000)throw new IOException("Invalid video image");
        Image.Plane[] planes=image.getPlanes();byte[][] data=new byte[3][];int[] rows=new int[3],steps=new int[3];
        for(int k=0;k<3;k++){
            ByteBuffer source=planes[k].getBuffer().duplicate();
            int rem=source.remaining();
            byte[] buf=planeScratch!=null&&planeScratch[k]!=null&&planeScratch[k].length>=rem?planeScratch[k]:new byte[rem];
            if(planeScratch!=null)planeScratch[k]=buf;
            source.get(buf,0,rem);
            data[k]=buf;rows[k]=planes[k].getRowStride();steps[k]=planes[k].getPixelStride();
        }
        boolean hd=format.getInteger(MediaFormat.KEY_COLOR_STANDARD,MediaFormat.COLOR_STANDARD_BT709)==MediaFormat.COLOR_STANDARD_BT709;
        boolean full=format.getInteger(MediaFormat.KEY_COLOR_RANGE,MediaFormat.COLOR_RANGE_LIMITED)==MediaFormat.COLOR_RANGE_FULL;
        int rv=full?(hd?1613:1436):(hd?1836:1634),gu=full?(hd?192:352):(hd?218:400),gv=full?(hd?479:731):(hd?546:833),bu=full?(hd?1900:1815):(hd?2163:2066);
        int yOff=full?0:16,yMul=full?1024:1192;
        int step=halfScale&&w>=2&&h>=2?2:1;
        int outW=(w+step-1)/step,outH=(h+step-1)/step;
        int needed=outW*outH;
        int[] pixels=pixelScratch!=null&&pixelScratch[0]!=null&&pixelScratch[0].length>=needed?pixelScratch[0]:new int[needed];
        if(pixelScratch!=null)pixelScratch[0]=pixels;
        byte[] yBuf=data[0],uBuf=data[1],vBuf=data[2];
        int yRowStride=rows[0],uRowStride=rows[1],vRowStride=rows[2];
        int yStep=steps[0],uStep=steps[1],vStep=steps[2];
        int cropTop=crop.top,cropLeft=crop.left;
        // Preserve the host's first high-quality keyframe: never JPEG-encode decoded video.
        for(int oy=0,y=0;oy<outH;oy++,y+=step){
            int sy=y+cropTop,yr=sy*yRowStride,ur=(sy>>1)*uRowStride,vr=(sy>>1)*vRowStride,outRow=oy*outW;
            for(int ox=0,x=0;ox<outW;ox++,x+=step){
                int col=x+cropLeft,uv=col>>1;
                int yRaw=(yBuf[yr+col*yStep]&255)-yOff;
                int yy=(yRaw>0?yRaw:0)*yMul;
                int u=(uBuf[ur+uv*uStep]&255)-128,v=(vBuf[vr+uv*vStep]&255)-128;
                int r=(yy+rv*v)>>10,g=(yy-gu*u-gv*v)>>10,b=(yy+bu*u)>>10;
                if(r<0)r=0;else if(r>255)r=255;
                if(g<0)g=0;else if(g>255)g=255;
                if(b<0)b=0;else if(b>255)b=255;
                pixels[outRow+ox]=0xff000000|(r<<16)|(g<<8)|b;
            }
        }
        return Bitmap.createBitmap(pixels,0,outW,outW,outH,halfScale?Bitmap.Config.RGB_565:Bitmap.Config.ARGB_8888);
    }

}
