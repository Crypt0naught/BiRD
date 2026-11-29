package com.bird.watcher.tv;

import java.io.*;
import java.net.*;
import javax.net.ssl.SSLException;
import java.util.*;
import java.util.concurrent.atomic.AtomicLong;

/** Only fixed enums, bounded numbers, and a validated public channel nonce. */
final class VideoDiagnostics {
    enum Phase { OPEN, REQUEST, METADATA, PACKET, CONFIGURE, INPUT, QUEUE, ACK, DRAIN }
    enum Route { UNKNOWN, DIRECT, CLOUD, MEDIA_HUB }
    enum Kind { CONNECTED, FORMAT, STOP, EOF, TRANSPORT_EOF, TLS_CLOSED, RELAY_CLOSED, TIMEOUT, SSL, SOCKET, DECODER_STALL, CODEC, PROTOCOL, OTHER }
    static final class Closed extends EOFException {
        final Kind kind;final int closeCode;
        Closed(Kind kind,int code){super("Video transport closed");if(kind!=Kind.TRANSPORT_EOF&&kind!=Kind.TLS_CLOSED&&kind!=Kind.RELAY_CLOSED)throw new IllegalArgumentException();this.kind=kind;closeCode=code>=0&&code<=65535?code:0;}
    }
    static final class LocalFailure extends IOException {
        final Kind kind;
        LocalFailure(Kind kind,String publicMessage){super(publicMessage);if(kind!=Kind.DECODER_STALL&&kind!=Kind.PROTOCOL)throw new IllegalArgumentException();this.kind=kind;}
    }
    private static final AtomicLong ids=new AtomicLong();
    private static final ArrayDeque<String> ring=new ArrayDeque<>();
    final long localId=ids.incrementAndGet(),started=System.nanoTime();
    Phase phase=Phase.OPEN;Route route=Route.UNKNOWN;String diagnosticId;
    int width,height,packetBytes;long epoch=-1,receipt;
    void connected(String actual,String nonce){route="direct".equals(actual)?Route.DIRECT:"cloud".equals(actual)?Route.CLOUD:"media-hub".equals(actual)?Route.MEDIA_HUB:Route.UNKNOWN;diagnosticId=nonce!=null&&nonce.matches("[a-fA-F0-9]{32}")?nonce.toLowerCase(Locale.ROOT):null;}
    static Kind classify(Throwable error){
        for(int depth=0;error!=null&&depth<4;depth++,error=error.getCause()){
            if(error instanceof Closed)return ((Closed)error).kind;
            if(error instanceof LocalFailure)return ((LocalFailure)error).kind;
            if(error instanceof SocketTimeoutException)return Kind.TIMEOUT;
            if(error instanceof SSLException)return Kind.SSL;
            if(error instanceof EOFException)return Kind.EOF;
            if(error instanceof SocketException)return Kind.SOCKET;
        }
        return Kind.OTHER;
    }
    static int closeCode(byte[] payload){return payload.length>=2?((payload[0]&255)<<8)|(payload[1]&255):1005;}
    String record(Kind kind,int errno,int codecCode,boolean transientError,boolean recoverable,int closeCode){
        long elapsed=Math.max(0,Math.min(86400000L,(System.nanoTime()-started)/1000000));
        String line="{\"schema\":1,\"localId\":"+localId+",\"diagnosticId\":"+(diagnosticId==null?"null":"\""+diagnosticId+"\"")+",\"kind\":\""+kind.name()+"\",\"phase\":\""+phase.name()+"\",\"route\":\""+route.name()+"\",\"width\":"+width+",\"height\":"+height+",\"epoch\":"+epoch+",\"receipt\":"+receipt+",\"packetBytes\":"+packetBytes+",\"elapsedMs\":"+elapsed+",\"errno\":"+errno+",\"codecCode\":"+codecCode+",\"transient\":"+transientError+",\"recoverable\":"+recoverable+",\"closeCode\":"+closeCode+"}";
        synchronized(ring){while(ring.size()>=32)ring.removeFirst();ring.addLast(line);}return line;
    }
    static List<String> recent(){synchronized(ring){return new ArrayList<>(ring);}}
}
