package com.bird.watcher;

import android.graphics.Bitmap;
import java.awt.image.BufferedImage;
import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Random;
import javax.imageio.ImageIO;
import org.json.JSONObject;

/** Executes the unchanged production ManualPreviewVideo against in-memory frames. */
public final class ManualReaderCheck {
    private static int checks;
    private static final String LINK="private-fixture-link",MONITOR="private-fixture-monitor";
    private static final class Packet {
        final JSONObject format;final int declared,bitrate;final byte[] bytes;
        Packet(JSONObject format,byte[] bytes){this(format,bytes.length,0,bytes);}
        Packet(JSONObject format,int declared,int bitrate,byte[] bytes){this.format=format;this.declared=declared;this.bitrate=bitrate;this.bytes=bytes;}
    }
    private static final class Recording implements ManualPreviewVideo.Listener {
        final List<Bitmap> images=new ArrayList<Bitmap>();final List<JSONObject> formats=new ArrayList<JSONObject>();
        Exception error;String diagnostic;int rate;
        public void frame(Bitmap bitmap,JSONObject format,int rate){images.add(bitmap);formats.add(format);this.rate=rate;}
        public void failed(Exception error){this.error=error;}
        public void diagnostic(String record){diagnostic=record;}
    }
    private static final class Result {
        final Protocol protocol;final Recording listener;
        Result(Protocol p,Recording l){protocol=p;listener=l;}
    }
    private static JSONObject format(int w,int h,int x,int y){return Protocol.json("typingPreview",true,"manual",true,"available",true,"codec","png","width",w,"height",h,"sourceWidth",w,"sourceHeight",h,"originX",x,"originY",y,"epoch",1,"frameId",1,"frameRate",10);}
    private static byte[] png(int w,int h,boolean noise)throws Exception{
        BufferedImage image=new BufferedImage(w,h,BufferedImage.TYPE_INT_ARGB);Random random=new Random(12345);
        for(int y=0;y<h;y++)for(int x=0;x<w;x++)image.setRGB(x,y,noise?(0xff000000|random.nextInt(0x1000000)):pixel(x,y));
        ByteArrayOutputStream output=new ByteArrayOutputStream();if(!ImageIO.write(image,"png",output))throw new IllegalStateException("PNG fixture unavailable");return output.toByteArray();
    }
    private static int pixel(int x,int y){return 0xff000000|((x*17&255)<<16)|((y*29&255)<<8)|((x+y)*31&255);}
    private static Result run(ManualPreview.Box box,JSONObject hello,Packet...packets)throws Exception{
        ByteArrayOutputStream bytes=new ByteArrayOutputStream();DataOutputStream output=new DataOutputStream(bytes);JSONObject[] metadata=new JSONObject[packets.length];
        for(int i=0;i<packets.length;i++){Packet p=packets[i];metadata[i]=p.format;output.writeInt(p.declared);output.writeInt(p.bitrate);output.write(p.bytes);}
        Protocol protocol=new Protocol(bytes.toByteArray(),metadata);if(hello!=null)protocol.hello=hello;Protocol.next=protocol;Recording listener=new Recording();
        new ManualPreviewVideo(Protocol.json("private","private-fixture-endpoint"),LINK,MONITOR,box,listener).run();
        require(protocol.closed,"Transport cleanup missing");require(Protocol.next==null,"Transport was not consumed");return new Result(protocol,listener);
    }
    private static Result run(Packet...packets)throws Exception{return run(new ManualPreview.Box(-700,-200,321,49),null,packets);}
    private static void require(boolean condition,String fixed){if(!condition)throw new IllegalStateException(fixed);}
    private static void acks(Result result,long...expected)throws Exception{
        DataInputStream input=new DataInputStream(new ByteArrayInputStream(result.protocol.acknowledgments.toByteArray()));
        for(long value:expected)require(input.readLong()==value,"ACK sequence mismatch");require(input.available()==0,"Unexpected ACK bytes");
    }
    private static void validEnd(Result result,int expectedFrames){require(result.listener.images.size()==expectedFrames,"Frame count mismatch");require(result.listener.error instanceof EOFException,"Finite fixture must end in transport EOF");}
    private static void rejected(Result result){require(result.listener.images.isEmpty(),"Rejected packet delivered pixels");require(result.listener.error!=null,"Malformed packet accepted");require(result.listener.diagnostic!=null&&!result.listener.diagnostic.contains("private-fixture"),"Diagnostic privacy regression");}
    private static void pass(String name){checks++;System.out.println("PASS "+name);}
    public static void main(String[] args)throws Exception{
        byte[] small=png(321,49,false);
        Result odd=run(new Packet(format(321,49,-700,-200),small));validEnd(odd,1);acks(odd,0,1);
        Bitmap image=odd.listener.images.get(0);require(image.getWidth()==321&&image.getHeight()==49,"Odd native dimensions changed");
        for(int[] xy:new int[][]{{0,0},{320,48},{159,24}})require(image.getPixel(xy[0],xy[1])==pixel(xy[0],xy[1]),"PNG pixel detail changed");
        require(odd.listener.formats.get(0).getInt("originX")==-700&&odd.listener.formats.get(0).getInt("originY")==-200,"Negative origins changed");require(odd.listener.rate==0,"Zero bitrate rejected");pass("Odd native PNG dimensions, negative origins and exact pixels are retained");
        JSONObject request=odd.protocol.request;require("typing-manual-v1".equals(request.getString("op"))&&LINK.equals(request.getString("viewerLink"))&&MONITOR.equals(request.getString("monitor")),"Manual request identity changed");require(request.getInt("x")==-700&&request.getInt("y")==-200&&request.getInt("width")==321&&request.getInt("captureHeight")==49,"Manual ROI request changed");pass("Request uses canonical capability operation, viewer link and native ROI fields");
        JSONObject keepalive=format(321,49,-700,-200).put("keepAlive",true);Result idle=run(new Packet(format(321,49,-700,-200),small),new Packet(keepalive,new byte[0]));validEnd(idle,1);acks(idle,0,1,2);require(!idle.listener.images.get(0).isRecycled(),"Keepalive discarded cached PNG");pass("Flagged idle keepalive acknowledges without replacing or recycling the prior image");
        Result movedIdle=run(new Packet(format(321,49,-700,-200),small),new Packet(format(321,49,-699,-200).put("keepAlive",true),new byte[0]));require(movedIdle.listener.images.size()==1&&movedIdle.listener.error!=null,"Wrong-region keepalive accepted");acks(movedIdle,0,1);require(movedIdle.protocol.in.available()==8,"Wrong-region keepalive consumed header");pass("Keepalive must retain the exact requested region and cannot ACK a different origin");
        Result missingFlag=run(new Packet(format(321,49,-700,-200),new byte[0]));rejected(missingFlag);acks(missingFlag,0);pass("Zero payload without keepalive is rejected");
        Result premature=run(new Packet(keepalive,new byte[0]));rejected(premature);acks(premature,0);pass("Keepalive before a fresh first PNG is rejected");
        Result tooLarge=run(new Packet(format(321,49,-700,-200),4194305,0,new byte[0]));rejected(tooLarge);acks(tooLarge,0);pass("Payload above four MiB is rejected before payload allocation");
        byte[] badSignature=small.clone();badSignature[0]=0;Result signature=run(new Packet(format(321,49,-700,-200),badSignature));rejected(signature);acks(signature,0);pass("Non-PNG signature is rejected");
        byte[] fake=Arrays.copyOf(small,24);Arrays.fill(fake,8,fake.length,(byte)0);Result undecodable=run(new Packet(format(321,49,-700,-200),fake));rejected(undecodable);acks(undecodable,0);pass("PNG-like but undecodable payload is rejected by real image inspection");
        Result mismatch=run(new ManualPreview.Box(-700,-200,320,49),null,new Packet(format(320,49,-700,-200),small));rejected(mismatch);acks(mismatch,0);pass("Decoded PNG bounds must match metadata");
        for(int[] xy:new int[][]{{-699,-200},{-700,-199}}){Result wrongOrigin=run(new Packet(format(321,49,xy[0],xy[1]),small));rejected(wrongOrigin);acks(wrongOrigin,0);require(wrongOrigin.protocol.in.available()==small.length+8,"Wrong origin consumed payload/header");}pass("Wrong requested X or Y origin is rejected before header, payload allocation or ACK");
        for(int[] wh:new int[][]{{320,49},{321,48}}){byte[] changed=png(wh[0],wh[1],false);Result wrongSize=run(new Packet(format(wh[0],wh[1],-700,-200),changed));rejected(wrongSize);acks(wrongSize,0);require(wrongSize.protocol.in.available()==changed.length+8,"Wrong size consumed payload/header");}pass("Internally valid PNG with wrong requested width or height is rejected before allocation or ACK");
        Result sourceMismatch=run(new Packet(format(321,49,-700,-200).put("sourceWidth",320),small));rejected(sourceMismatch);acks(sourceMismatch,0);pass("Source dimensions cannot contradict native PNG dimensions");
        Result oversizedDimensions=run(new Packet(format(1921,49,-700,-200),small));rejected(oversizedDimensions);acks(oversizedDimensions,0);pass("Dimensions above the manual maximum are rejected");
        Result wrongCodec=run(new Packet(format(321,49,-700,-200).put("codec","h264"),small));rejected(wrongCodec);acks(wrongCodec,0);pass("Manual preview never accepts an H264 frame");
        Result automatic=run(new Packet(format(321,49,-700,-200).put("manual",false),small));rejected(automatic);acks(automatic,0);pass("Automatic or non-manual metadata is rejected");
        Result setup=run(new ManualPreview.Box(-700,-200,321,49),Protocol.json("typingManualPreview",1,"codec","h264"),new Packet(format(321,49,-700,-200),small));rejected(setup);acks(setup);pass("Setup must explicitly promise the PNG-only manual capability");
        byte[] large=png(1919,511,true);require(large.length>1048576&&large.length<=4194304,"Large PNG fixture does not cover packet range");Result nativeLarge=run(new ManualPreview.Box(-1919,-511,1919,511),null,new Packet(format(1919,511,-1919,-511),large));validEnd(nativeLarge,1);acks(nativeLarge,0,1);require(nativeLarge.listener.images.get(0).getWidth()==1919,"Large odd frame changed");pass("Native 1919 by 511 PNG larger than one MiB is decoded without downsampling");
        byte[] atLimit=Arrays.copyOf(small,4194304);Result limit=run(new Packet(format(321,49,-700,-200),atLimit));validEnd(limit,1);acks(limit,0,1);pass("Exactly four MiB remains within the PNG packet limit");
        System.out.println("{\"schema\":1,\"manualReaderChecks\":"+checks+",\"realPngDecode\":true,\"platformShim\":\"ImageIO-backed Android interfaces\",\"deviceContacted\":false,\"networkUsed\":false,\"productionReaderExercised\":true}");
    }
}
