package com.bird.watcher.tv;

import android.media.*;
import android.graphics.Bitmap;
import android.view.Surface;
import com.bird.watcher.media.AudioPlayout;
import com.bird.watcher.media.RegionVideo;
import com.bird.watcher.media.VideoOutputQueue;
import com.bird.watcher.media.VideoPlayout;
import com.bird.watcher.media.VideoWire;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.BooleanSupplier;
import org.json.*;

/** Decode the shared Host stream directly to the TV surface. */
final class Video implements Runnable {
    interface Listener {void frame(JSONObject format, int bitrate);void regionFrame(Bitmap bitmap,JSONObject format,int bitrate);void failed(Exception failure);default void route(String actualRoute){}default void beforeDecoderReconfigure(){}default void afterReconfigureFrame(){}}
    final JSONObject endpoint;final String link;final Surface surface;final Listener listener;final int layout;
    final Protocol inputSession;final boolean mediaHubOptIn;final AudioPlayout.SessionClock sessionClock;
    final BooleanSupplier casting,hold;
    volatile boolean stopped;volatile Protocol wire;MediaCodec decoder;
    private volatile boolean castProtected;
    private volatile VideoPlayout playout;
    private RegionVideo regions;
    private volatile VideoDiagnostics.Phase decoderPhase=VideoDiagnostics.Phase.CONFIGURE;
    private final AtomicInteger discarded=new AtomicInteger();
    final VideoOutputQueue outputs=new VideoOutputQueue();
    private final VideoWire.FormatReader formats=new VideoWire.FormatReader();
    private final VideoWire.PacketPool packetPool=new VideoWire.PacketPool(32);
    int width,height,currentFrameRate;long epoch=-1;
    private byte[] activeSps;
    private int postReconfigureFrames;
    private long lastRenderNs,reconfigureGraceUntilNs;
    String currentMime="video/avc";
    final VideoDiagnostics diagnostics=new VideoDiagnostics();long lastFormatLog;
    Video(JSONObject endpoint,String link,Surface surface,int layout,BooleanSupplier casting,BooleanSupplier hold,Protocol inputSession,boolean mediaHubOptIn,AudioPlayout.SessionClock sessionClock,Listener listener) {
        this.endpoint=endpoint;this.link=link;this.surface=surface;this.layout=layout;this.casting=casting;this.hold=hold;this.inputSession=inputSession;this.mediaHubOptIn=mediaHubOptIn;this.sessionClock=sessionClock;this.listener=listener;
    }
    void stop(){stopped=true;VideoPlayout scheduled=playout;if(scheduled!=null)scheduled.stop();closeWire();}
    private void closeWire(){Protocol p=wire;if(p!=null)try{p.close();}catch(IOException ignored){}}
    public void run(){boolean failed=false;try{
        diagnostics.phase=VideoDiagnostics.Phase.OPEN;
        Protocol hub=mediaHubOptIn&&inputSession!=null&&inputSession.usesRelay()?Protocol.tryOpenMediaHubVideo(endpoint,inputSession):null;
        Protocol opened=null;
        AudioPlayout.Clock clock=null;
        JSONObject initial=null;
        if(hub!=null){
            try{
                wire=hub;if(stopped)return;
                diagnostics.phase=VideoDiagnostics.Phase.REQUEST;
                AudioPlayout.Clock rawClock=hub.premeasuredClock!=null?hub.premeasuredClock:(VideoPlayout.offered(hub.hello)?hub.mediaClock():null);
                int offeredDelay=VideoPlayout.offeredDelayMs(hub.hello);
                clock=rawClock==null?null:(sessionClock!=null?sessionClock.share(rawClock,offeredDelay):rawClock.withDelayMs(offeredDelay));
                initial=hub.call(Protocol.json("op","h264-stream-v1","width",layout==1?1920:layout==4?960:640,"videoBitrate",layout==1?3000000:layout==4?1500000:800000,
                    "videoCodecs",new JSONArray().put("h264"),"videoDetail",layout==1,"videoFast",false,
                    "videoTiming",clock!=null,"videoRelay30",true,"sharedVideo",true,
                    "focusVideo",true,"videoFrameFeedback",true,"videoCast",casting.getAsBoolean(),"videoRegionUpdates",false,"viewerLink",link));
                opened=hub;
            }catch(Exception hubFailure){
                try{hub.close();}catch(Exception ignored){}
                wire=null;
                if(stopped)return;
                android.util.Log.w("BiRDVideo","Media Hub video open failed; falling back to E2E relay: "+hubFailure.getMessage());
            }
        }
        if(opened==null){
            diagnostics.phase=VideoDiagnostics.Phase.OPEN;
            opened=Protocol.open(endpoint);
            wire=opened;if(stopped)return;
            // focusVideo is the required shared-stream metadata capability, not a zoom command.
            diagnostics.phase=VideoDiagnostics.Phase.REQUEST;
            AudioPlayout.Clock rawClock=opened.premeasuredClock!=null?opened.premeasuredClock:(VideoPlayout.offered(opened.hello)?opened.mediaClock():null);
            int offeredDelay=VideoPlayout.offeredDelayMs(opened.hello);
            clock=rawClock==null?null:(sessionClock!=null?sessionClock.share(rawClock,offeredDelay):rawClock.withDelayMs(offeredDelay));
            JSONArray offeredCodecs=new JSONArray().put("h264");
            if(VideoWire.hasHardwareHevcDecoder())offeredCodecs.put("h265");
            boolean cloud=opened.route.equals("cloud");
            int requestedBitrate=layout==1?(cloud?3000000:6000000):layout==4?1500000:800000;
            initial=opened.call(Protocol.json("op","h264-stream-v1","width",layout==1?1920:layout==4?960:640,"videoBitrate",requestedBitrate,
                "videoCodecs",offeredCodecs,"videoDetail",layout==1,"videoFast",false,
                "videoHighBandwidth",layout==1,"videoNativeSize",layout==1,
                "videoTiming",clock!=null,"videoRelay30",cloud,"sharedVideo",true,
                "focusVideo",true,"videoFrameFeedback",true,"videoCast",casting.getAsBoolean(),"videoRegionUpdates",true,"viewerLink",link));
        }
        final Protocol p=opened;
        diagnostics.connected(p.route,p.hello.optString("diagnosticId",null));log(VideoDiagnostics.Kind.CONNECTED,null);if(stopped)return;listener.route(p.route);
        if(VideoPlayout.enabled(initial,clock))playout=VideoPlayout.pipelined(clock,()->p.openMediaClockProbe(false),
            this::runPipelined,this::closeWire);
        boolean feedback=initial.optBoolean("frameFeedback");
        diagnostics.phase=VideoDiagnostics.Phase.ACK;p.out.writeLong(0);p.out.flush();long sequence=0;
        byte[] skipped=null;
        while(!stopped){
            diagnostics.phase=VideoDiagnostics.Phase.METADATA;JSONObject format=formats.read(p.in,Protocol.MAX);
            int w=format.getInt("width"),h=format.getInt("height");long nextEpoch=format.optLong("epoch");
            diagnostics.width=w;diagnostics.height=h;diagnostics.epoch=nextEpoch;
            if(w<16||h<16||w>1920||h>1088)throw new VideoDiagnostics.LocalFailure(VideoDiagnostics.Kind.PROTOCOL,"Unsupported video dimensions");
            diagnostics.phase=VideoDiagnostics.Phase.PACKET;int length=p.in.readInt(),bitrate=p.in.readInt();diagnostics.packetBytes=length;
            if(length<1||length>16*1024*1024)throw new VideoDiagnostics.LocalFailure(VideoDiagnostics.Kind.PROTOCOL,"Invalid video packet");
            long timestamp=format.optBoolean("timed")?p.in.readLong():0;
            if(castProtected()&&!presentationFrame(format)){
                // The shared encoder sends a fresh keyframe when keyboard focus closes.
                // Keep the TV's existing decoder and last picture through the typing epoch.
                if(skipped==null)skipped=new byte[8192];
                for(int remaining=length;remaining>0;){
                    int count=Math.min(skipped.length,remaining);p.in.readFully(skipped,0,count);remaining-=count;
                }
                acknowledge(p,++sequence,0,feedback);continue;
            }
            byte[] data=packetPool.rent(length);p.in.readFully(data,0,length);
            VideoPlayout.Packet packet=new VideoPlayout.Packet(format,bitrate,timestamp,data,length);
            int skippedFrames;
            if(playout==null){try{skippedFrames=decode(packet);}finally{packetPool.recycle(data);}}
            else{playout.receive(packet);skippedFrames=discarded.getAndSet(0);}
            acknowledge(p,++sequence,skippedFrames,feedback);
        }
    }catch(Exception e){if(!stopped){
        Exception decodeFailure=playout==null?null:playout.failure();
        if(decodeFailure!=null){e=decodeFailure;diagnostics.phase=decoderPhase;}
        failed=true;log(e instanceof MediaCodec.CodecException?VideoDiagnostics.Kind.CODEC:VideoDiagnostics.classify(e),e);listener.failed(e);
    }}finally{if(!failed)log(VideoDiagnostics.Kind.STOP,null);stop();if(playout!=null)playout.close();release();}}
    static final class DecodedOutput {
        final int index;
        final VideoOutputQueue.Frame frame;
        DecodedOutput(int index,VideoOutputQueue.Frame frame){this.index=index;this.frame=frame;}
    }
    private void runPipelined(VideoPlayout p)throws Exception{
        try{android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_DISPLAY);}catch(SecurityException ignored){}
        // OMX.MS.AVC.Decoder caps output buffers at 9 total (DPB references + SurfaceFlinger/vsyncbridge + ready).
        // Keeping at most 2 pre-decoded frames in Java preserves >= 1 free hardware decode buffer and prevents 125 ms pool stalls.
        final int maxReadyOutputs=2;
        final long ms=1_000_000L;
        ArrayList<DecodedOutput> ready=new ArrayList<>(4);
        MediaCodec.BufferInfo info=new MediaCodec.BufferInfo();
        long stallSince=0;
        try{
            while(!stopped&&!p.isClosed()){
                // 1. Non-blocking drain of newly decoded hardware frames into ready queue first so
                // step 2 sees all already-decoded outputs when coalescing late frames.
                if(decoder!=null&&ready.size()<maxReadyOutputs){
                    decodePhase(VideoDiagnostics.Phase.DRAIN);
                    for(int n=0;n<16&&!stopped&&ready.size()<maxReadyOutputs;n++){
                        int output=decoder.dequeueOutputBuffer(info,0);
                        if(output==MediaCodec.INFO_OUTPUT_FORMAT_CHANGED)continue;
                        if(output<0)break;
                        VideoOutputQueue.Frame meta=outputs.take(info.presentationTimeUs);
                        if(meta==null||!canRender(meta)){decoder.releaseOutputBuffer(output,false);continue;}
                        ready.add(new DecodedOutput(output,meta));
                    }
                }

                long now=System.nanoTime();
                final long presentLeadNs=22*ms;
                // 2. Present or discard already-decoded outputs on the exact AudioPlayout timeline.
                boolean releasedOutput=false;
                while(!ready.isEmpty()){
                    DecodedOutput head=ready.get(0);
                    long rem=p.remainingNs(head.frame.timestamp,now);
                    long newerRem=ready.size()>=2?p.remainingNs(ready.get(1).frame.timestamp,now):Long.MAX_VALUE;
                    long candidateNs=Math.max(now,now+rem);
                    boolean catchupCrowded=rem<-8*ms&&lastRenderNs!=0&&candidateNs-lastRenderNs<12*ms;
                    if(VideoPlayout.discard(rem,newerRem)||catchupCrowded){
                        ready.remove(0);
                        decoder.releaseOutputBuffer(head.index,false);
                        if(now>=reconfigureGraceUntilNs)discarded.incrementAndGet();
                        releasedOutput=true;
                        continue;
                    }
                    // Hand frames to SurfaceFlinger ~1.3 vsyncs early (<= 22 ms) with exact monotonic
                    // AudioPlayout render timestamps so DispSync latches on exact 60 Hz VSync edges
                    // without Java Object.wait() wakeup jitter slipping 3:2 pulldown frames.
                    if(rem<=presentLeadNs){
                        ready.remove(0);
                        boolean render=canRender(head.frame);
                        if(render){
                            long renderNs=Math.max(candidateNs,lastRenderNs+8_500_000L);
                            decoder.releaseOutputBuffer(head.index,renderNs);
                            lastRenderNs=renderNs;
                            listener.frame(head.frame.format,head.frame.bitrate);
                            if(postReconfigureFrames>0&&--postReconfigureFrames==0)listener.afterReconfigureFrame();
                        }else{
                            decoder.releaseOutputBuffer(head.index,false);
                        }
                        releasedOutput=true;
                        continue;
                    }
                    break;
                }
                if(releasedOutput&&decoder!=null&&ready.size()<maxReadyOutputs&&outputs.size()>0)continue;

                // 3. Feed next packet up to DECODE_LEAD ahead while keeping output buffer headroom.
                VideoPlayout.Packet peek=p.peekForDecode();
                if(peek!=null){
                    if(castProtected()&&!presentationFrame(peek.format)){VideoPlayout.Packet drop=p.pollForDecode();if(drop!=null)packetPool.recycle(drop.data);continue;}
                    if(peek.format.optBoolean("regionBatch")){
                        releaseReady(ready);
                        VideoPlayout.Packet packet=p.pollForDecode();
                        if(packet!=null){
                            try{
                                if(regions==null){release();regions=new RegionVideo();}
                                int rw=packet.format.getInt("width"),rh=packet.format.getInt("height");
                                byte[] regionBytes=packet.length==packet.data.length?packet.data:Arrays.copyOf(packet.data,packet.length);
                                regions.apply(regionBytes,rw,rh,packet.format.optLong("epoch"),packet.format.getLong("frameId"),packet.format.optBoolean("regionReset"));
                                if(!hold.getAsBoolean()&&!stopped){
                                    if(p.present(packet.timestamp)){
                                        if(!hold.getAsBoolean()&&!stopped)listener.regionFrame(regions.bitmap(),packet.format,packet.bitrate);
                                    }else discarded.incrementAndGet();
                                }
                            }finally{packetPool.recycle(packet.data);}
                        }
                        continue;
                    }
                    regions=null;
                    int w=peek.format.getInt("width"),h=peek.format.getInt("height");
                    int nextFrameRate=peek.format.optInt("frameRate",0);
                    long nextEpoch=peek.format.optLong("epoch");
                    String nextMime=VideoWire.mimeFor(peek.format);
                    byte[] nextSps=nextEpoch!=epoch&&"video/avc".equals(nextMime)?extractAvcSps(peek.data,peek.length):null;
                    boolean canContinueInBand=canReuseDecoder(w,h,nextFrameRate,nextMime,nextSps);
                    if(canContinueInBand&&(w!=width||h!=height||nextEpoch!=epoch)){
                        // Same-dimension, same-FPS, compatible-profile epochs (e.g. in-band viewer joins) start with
                        // an IDR + parameter sets; feed them in-band without a 750 ms MediaCodec teardown freeze.
                        width=w;height=h;if(nextFrameRate>0)currentFrameRate=nextFrameRate;if(nextSps!=null)activeSps=nextSps;epoch=nextEpoch;
                        long logNow=System.nanoTime();if(lastFormatLog==0||logNow-lastFormatLog>=1000000000L){log(VideoDiagnostics.Kind.FORMAT,null);lastFormatLog=logNow;}
                    }
                    boolean needReset=!canContinueInBand;
                    if(needReset){
                        // Finish presenting queued old-epoch frames while there is still decode headroom.
                        if(!ready.isEmpty()&&p.remainingNs(peek.timestamp,now)>120*ms){
                            // Wait for ready outputs to present before flushing/reconfiguring.
                        }else{
                            releaseReady(ready);
                            ensureDecoder(w,h,nextFrameRate,nextEpoch,nextMime,nextSps);
                            stallSince=0;
                            continue;
                        }
                    }else if(ready.size()<maxReadyOutputs){
                        decodePhase(VideoDiagnostics.Phase.INPUT);
                        int input=decoder.dequeueInputBuffer(0);
                        if(input>=0){
                            stallSince=0;
                            VideoPlayout.Packet packet=p.pollForDecode();
                            if(packet!=null){
                                try{
                                    ByteBuffer buffer=decoder.getInputBuffer(input);
                                    if(buffer==null||buffer.capacity()<packet.length)
                                        throw new VideoDiagnostics.LocalFailure(VideoDiagnostics.Kind.PROTOCOL,"Video packet exceeds decoder capacity");
                                    decodePhase(VideoDiagnostics.Phase.QUEUE);
                                    buffer.clear();buffer.put(packet.data,0,packet.length);
                                    decoder.queueInputBuffer(input,0,packet.length,outputs.enqueueSynthetic60Hz(packet.format,packet.bitrate,packet.timestamp),0);
                                }finally{packetPool.recycle(packet.data);}
                            }
                            continue;
                        }else if(ready.isEmpty()){
                            if(stallSince==0)stallSince=now;
                            else if(now-stallSince>1500*ms)
                                throw new VideoDiagnostics.LocalFailure(VideoDiagnostics.Kind.DECODER_STALL,"Video decoder stalled");
                        }
                    }
                }

                // 4. Sleep precisely until next presentation handoff window, decode lead window, or codec poll.
                long waitNs=Long.MAX_VALUE;
                long waitNow=System.nanoTime();
                if(!ready.isEmpty()){
                    long nextShow=p.remainingNs(ready.get(0).frame.timestamp,waitNow);
                    waitNs=Math.min(waitNs,Math.max(0L,nextShow-20*ms));
                }
                if(decoder!=null&&ready.size()<maxReadyOutputs&&(outputs.size()>0||peek!=null)){
                    // Only poll the hardware codec when ready queue needs frames; when full, sleep directly to nextShow.
                    waitNs=Math.min(waitNs,(ready.isEmpty()?3:6)*ms);
                }
                if(waitNs>0)p.awaitPipelinedActivity(waitNs,peek==null&&ready.size()<maxReadyOutputs);
            }
        }finally{
            releaseReady(ready);
        }
    }
    private void releaseReady(ArrayList<DecodedOutput> ready){releaseReady(decoder,ready);}
    static void releaseReady(MediaCodec decoder,ArrayList<DecodedOutput> ready){
        for(int i=0;i<ready.size();i++){
            DecodedOutput item=ready.get(i);
            if(decoder!=null){try{decoder.releaseOutputBuffer(item.index,false);}catch(Exception ignored){}}
        }
        ready.clear();
    }
    static MediaCodec openSurfaceDecoder(String mime,int w,int h,Surface surface)throws IOException{
        MediaCodec codec=MediaCodec.createDecoderByType(mime);
        try{
            codec.configure(buildTvFormat(mime,w,h),surface,null,0);
            codec.setVideoScalingMode(MediaCodec.VIDEO_SCALING_MODE_SCALE_TO_FIT);
            codec.start();
            return codec;
        }catch(RuntimeException e){
            try{codec.release();}catch(Exception ignored){}
            throw e;
        }
    }
    static void releaseCodec(MediaCodec codec){
        if(codec==null)return;
        try{codec.stop();}catch(Exception ignored){}
        try{codec.release();}catch(Exception ignored){}
    }
    static boolean sameFrameRate(int currentRate,int nextRate){
        return currentRate<=0||nextRate<=0||currentRate==nextRate;
    }
    static byte[] extractAvcSps(byte[] data,int length){
        if(data==null||length<5)return null;
        int limit=Math.min(length,data.length);
        int start=-1,header=-1;
        for(int i=0;i+3<=limit;i++){
            int prefix=data[i]==0&&data[i+1]==0
                ?(data[i+2]==1?3:(i+4<=limit&&data[i+2]==0&&data[i+3]==1?4:0))
                :0;
            if(prefix==0)continue;
            if(start>=0&&header<i&&(data[header]&0x1f)==7){
                int end=i;
                while(end>header+1&&data[end-1]==0)end--;
                return Arrays.copyOfRange(data,header,end);
            }
            start=i;header=i+prefix;i+=prefix-1;
        }
        if(start>=0&&header<limit&&(data[header]&0x1f)==7){
            int end=limit;
            while(end>header+1&&data[end-1]==0)end--;
            return Arrays.copyOfRange(data,header,end);
        }
        return null;
    }
    static boolean sameAvcProfile(byte[] a,byte[] b){
        if(a==null||b==null)return true;
        if(a.length<4||b.length<4)return Arrays.equals(a,b);
        return a[1]==b[1]&&a[2]==b[2];
    }
    static boolean canContinueAvcInBand(int currentRate,int nextRate,byte[] activeSps,byte[] nextSps){
        if(!sameFrameRate(currentRate,nextRate))return false;
        if(activeSps==null||nextSps==null)return true;
        if(currentRate<=0||nextRate<=0)return Arrays.equals(activeSps,nextSps);
        return sameAvcProfile(activeSps,nextSps);
    }
    private boolean canReuseDecoder(int w,int h,int nextFrameRate,String mime,byte[] nextSps){
        if(decoder==null||!mime.equals(currentMime)||w!=width||h!=height)return false;
        // Reconfigure cleanly via PixelCopy hold when encoder frameRate changes (e.g. 60 <-> 30 FPS when a Phone/Cloud
        // viewer joins), or if AVC profile changes; allow minor NVENC VUI HRD bitrate updates at identical WxH@FPS
        // to decode in-band without a 750 ms MStar vsyncbridge teardown freeze.
        if("video/avc".equals(mime))return canContinueAvcInBand(currentFrameRate,nextFrameRate,activeSps,nextSps);
        return sameFrameRate(currentFrameRate,nextFrameRate);
    }
    private void ensureDecoder(int w,int h,int nextFrameRate,long nextEpoch,String mime,byte[] nextSps)throws Exception{
        if(canReuseDecoder(w,h,nextFrameRate,mime,nextSps)){
            if(w!=width||h!=height||nextEpoch!=epoch||(nextFrameRate>0&&nextFrameRate!=currentFrameRate)){
                width=w;height=h;if(nextFrameRate>0)currentFrameRate=nextFrameRate;if(nextSps!=null)activeSps=nextSps;epoch=nextEpoch;
                long now=System.nanoTime();if(lastFormatLog==0||now-lastFormatLog>=1000000000L){log(VideoDiagnostics.Kind.FORMAT,null);lastFormatLog=now;}
            }
            return;
        }
        decodePhase(VideoDiagnostics.Phase.CONFIGURE);
        boolean reconfiguring=decoder!=null;
        if(reconfiguring)listener.beforeDecoderReconfigure();
        release();width=w;height=h;currentFrameRate=Math.max(0,nextFrameRate);epoch=nextEpoch;currentMime=mime;activeSps=nextSps;
        // Always cleanly reconfigure MediaCodec on resolution or encoder-rate/SPS changes; MStar/MediaTek TV
        // hardware decoders can stall or drop forceFrameRate 60000 when fed in-band stream parameter changes.
        decoder=openSurfaceDecoder(mime,w,h,surface);
        lastRenderNs=0;
        reconfigureGraceUntilNs=reconfiguring?System.nanoTime()+1_000_000_000L:0L;
        if(reconfiguring)postReconfigureFrames=2;
        long now=System.nanoTime();if(lastFormatLog==0||now-lastFormatLog>=1000000000L){log(VideoDiagnostics.Kind.FORMAT,null);lastFormatLog=now;}
    }
    static MediaFormat buildTvFormat(String mime,int w,int h){
        MediaFormat mf=MediaFormat.createVideoFormat(mime,w,h);
        // Declare 60 Hz demux frame rate alongside synthetic 60 Hz (16,667 us) input PTS so MStar OMX
        // stays locked at 60000 instead of guessing 25/50 Hz PAL FRC from 24p content intervals.
        mf.setInteger(MediaFormat.KEY_FRAME_RATE,60);
        mf.setInteger("low-latency",1);
        mf.setInteger(MediaFormat.KEY_PRIORITY,0);
        mf.setInteger(MediaFormat.KEY_COLOR_STANDARD,MediaFormat.COLOR_STANDARD_BT709);
        mf.setInteger(MediaFormat.KEY_COLOR_RANGE,MediaFormat.COLOR_RANGE_LIMITED);
        return mf;
    }
    private int decode(VideoPlayout.Packet packet)throws Exception{
        JSONObject format=packet.format;int w=format.getInt("width"),h=format.getInt("height");long nextEpoch=format.optLong("epoch");
        if(castProtected()&&!presentationFrame(format))return 0;
        if(format.optBoolean("regionBatch")){
            if(regions==null){release();regions=new RegionVideo();}
            byte[] regionBytes=packet.length==packet.data.length?packet.data:Arrays.copyOf(packet.data,packet.length);
            regions.apply(regionBytes,w,h,nextEpoch,format.getLong("frameId"),format.optBoolean("regionReset"));
            if(hold.getAsBoolean()||stopped)return 0;
            if(playout!=null&&!playout.present(packet.timestamp))return 1;
            if(!hold.getAsBoolean()&&!stopped)listener.regionFrame(regions.bitmap(),format,packet.bitrate);
            return 0;
        }
        regions=null;
        String mime=VideoWire.mimeFor(format);
        int nextFrameRate=format.optInt("frameRate",0);
        byte[] nextSps=nextEpoch!=epoch&&"video/avc".equals(mime)?extractAvcSps(packet.data,packet.length):null;
        ensureDecoder(w,h,nextFrameRate,nextEpoch,mime,nextSps);
        int input=-1,skipped=0;decodePhase(VideoDiagnostics.Phase.INPUT);
        for(int attempt=0;attempt<50&&!stopped&&input<0;attempt++){
            input=decoder.dequeueInputBuffer(10000);
            if(input<0){decodePhase(VideoDiagnostics.Phase.DRAIN);skipped+=drain();decodePhase(VideoDiagnostics.Phase.INPUT);}
        }
        if(stopped)return skipped;
        if(input<0)throw new VideoDiagnostics.LocalFailure(VideoDiagnostics.Kind.DECODER_STALL,"Video decoder stalled");
        ByteBuffer buffer=decoder.getInputBuffer(input);
        if(buffer==null||buffer.capacity()<packet.length)throw new VideoDiagnostics.LocalFailure(VideoDiagnostics.Kind.PROTOCOL,"Video packet exceeds decoder capacity");
        decodePhase(VideoDiagnostics.Phase.QUEUE);
        buffer.clear();buffer.put(packet.data,0,packet.length);
        decoder.queueInputBuffer(input,0,packet.length,outputs.enqueueSynthetic60Hz(format,packet.bitrate,packet.timestamp),0);
        decodePhase(VideoDiagnostics.Phase.DRAIN);
        return skipped+drain();
    }
    private void decodePhase(VideoDiagnostics.Phase phase){decoderPhase=phase;if(playout==null)diagnostics.phase=phase;}
    void log(VideoDiagnostics.Kind kind,Exception failure){int errno=0,codecCode=0,closeCode=0;boolean transientError=false,recoverable=false;
        Throwable current=failure;for(int depth=0;current!=null&&depth<4;depth++,current=current.getCause()){
            if(current instanceof android.system.ErrnoException)errno=((android.system.ErrnoException)current).errno;
            if(current instanceof VideoDiagnostics.Closed)closeCode=((VideoDiagnostics.Closed)current).closeCode;
        }
        if(failure instanceof MediaCodec.CodecException){MediaCodec.CodecException codec=(MediaCodec.CodecException)failure;codecCode=codec.getErrorCode();transientError=codec.isTransient();recoverable=codec.isRecoverable();}
        android.util.Log.i("BiRDVideo",diagnostics.record(kind,errno,codecCode,transientError,recoverable,closeCode));
    }
    int drain()throws InterruptedException{
        MediaCodec.BufferInfo info=new MediaCodec.BufferInfo();
        int latest=-1,skipped=0;
        VideoOutputQueue.Frame frame=null;
        for(int n=0;n<16&&!stopped;n++){
            int output=decoder.dequeueOutputBuffer(info,n==0?10000:0);
            if(output==MediaCodec.INFO_OUTPUT_FORMAT_CHANGED)continue;if(output<0)break;
            VideoOutputQueue.Frame next=outputs.take(info.presentationTimeUs);
            if(next==null){decoder.releaseOutputBuffer(output,false);continue;}
            if(playout!=null){
                if(!playout.isCandidate(next.timestamp)){decoder.releaseOutputBuffer(output,false);skipped++;continue;}
                latest=output;frame=next;break;
            }
            if(latest>=0){decoder.releaseOutputBuffer(latest,false);skipped++;}
            latest=output;frame=next;
        }
        if(latest<0)return 0;
        boolean render=false;
        try{
            if(!canRender(frame))return 0;
            if(playout!=null&&!playout.present(frame.timestamp))return skipped+1;
            render=canRender(frame);
        }finally{decoder.releaseOutputBuffer(latest,render);}
        if(render){
            listener.frame(frame.format,frame.bitrate);
            if(postReconfigureFrames>0&&--postReconfigureFrames==0)listener.afterReconfigureFrame();
        }
        return render?skipped:0;
    }
    private boolean canRender(VideoOutputQueue.Frame frame){return !stopped&&!hold.getAsBoolean()&&(!castProtected()||presentationFrame(frame.format));}
    private boolean castProtected(){if(casting.getAsBoolean())castProtected=true;return castProtected;}
    static boolean presentationFrame(JSONObject format){return !format.optBoolean("typingPreview");}
    void acknowledge(Protocol p,long sequence,int skipped,boolean feedback)throws IOException{
        diagnostics.phase=VideoDiagnostics.Phase.ACK;diagnostics.receipt=sequence;p.out.writeLong(VideoOutputQueue.receipt(sequence,skipped,feedback));p.out.flush();
    }
    void release(){outputs.clear();activeSps=null;currentFrameRate=0;lastRenderNs=0;releaseCodec(decoder);decoder=null;}
}
