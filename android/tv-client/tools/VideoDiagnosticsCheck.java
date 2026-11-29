package com.bird.watcher.tv;
import java.io.*;
import java.net.*;
import javax.net.ssl.SSLException;
import java.util.*;

final class VideoDiagnosticsCheck {
    static int checks;static final List<String> records=new ArrayList<>();
    static void check(boolean pass,String name){if(!pass)throw new AssertionError(name);checks++;}
    public static void main(String[] args)throws Exception{
        check(VideoDiagnostics.classify(new EOFException())==VideoDiagnostics.Kind.EOF,"EOF");
        check(VideoDiagnostics.classify(new SocketTimeoutException())==VideoDiagnostics.Kind.TIMEOUT,"timeout");
        check(VideoDiagnostics.classify(new SSLException("private-fixture-secret"))==VideoDiagnostics.Kind.SSL,"SSL");
        check(VideoDiagnostics.classify(new SocketException("private-fixture-secret"))==VideoDiagnostics.Kind.SOCKET,"socket");
        check(VideoDiagnostics.classify(new IOException(new EOFException()))==VideoDiagnostics.Kind.EOF,"wrapped EOF");
        check(VideoDiagnostics.classify(new VideoDiagnostics.LocalFailure(VideoDiagnostics.Kind.DECODER_STALL,"private-fixture-secret"))==VideoDiagnostics.Kind.DECODER_STALL,"decoder stall");
        check(VideoDiagnostics.classify(new VideoDiagnostics.LocalFailure(VideoDiagnostics.Kind.PROTOCOL,"private-fixture-secret"))==VideoDiagnostics.Kind.PROTOCOL,"protocol");
        for(VideoDiagnostics.Kind kind:new VideoDiagnostics.Kind[]{VideoDiagnostics.Kind.TRANSPORT_EOF,VideoDiagnostics.Kind.TLS_CLOSED,VideoDiagnostics.Kind.RELAY_CLOSED})check(VideoDiagnostics.classify(new VideoDiagnostics.Closed(kind,1001))==kind,"transport subtype");
        check(VideoDiagnostics.closeCode(new byte[0])==1005,"absent WebSocket status");
        check(VideoDiagnostics.closeCode(new byte[]{3})==1005,"incomplete WebSocket status");
        check(VideoDiagnostics.closeCode(new byte[]{3,(byte)233,'s','e','c','r','e','t'})==1001,"WebSocket reason not decoded");
        VideoDiagnostics d=new VideoDiagnostics();d.connected("direct","ABCDEF0123456789ABCDEF0123456789");d.phase=VideoDiagnostics.Phase.ACK;d.width=1920;d.height=1088;d.epoch=7;d.receipt=8;d.packetBytes=15000;
        records.add(d.record(VideoDiagnostics.Kind.SOCKET,32,0,false,false,0));check(d.route==VideoDiagnostics.Route.DIRECT,"actual direct route");
        check(d.diagnosticId.equals("abcdef0123456789abcdef0123456789"),"public nonce normalization");
        d.connected("cloud",null);records.add(d.record(VideoDiagnostics.Kind.RELAY_CLOSED,0,0,false,false,1001));check(d.route==VideoDiagnostics.Route.CLOUD&&d.diagnosticId==null,"old host nonce optional");
        for(String bad:new String[]{"private-fixture-secret","https://private-fixture-secret/","a".repeat(31),"a".repeat(33),"z".repeat(32),"\"}\\private-fixture-secret"}){
            d.connected("private-fixture-secret",bad);String line=d.record(VideoDiagnostics.Kind.OTHER,0,0,false,false,0);records.add(line);
            check(d.diagnosticId==null&&d.route==VideoDiagnostics.Route.UNKNOWN&&!line.contains("private-fixture-secret"),"invalid nonce/route never serialized");
        }
        for(VideoDiagnostics.Phase phase:VideoDiagnostics.Phase.values()){d.phase=phase;records.add(d.record(VideoDiagnostics.Kind.FORMAT,0,0,false,false,0));}
        for(int i=0;i<100;i++)d.record(VideoDiagnostics.Kind.STOP,0,0,false,false,0);
        check(VideoDiagnostics.recent().size()==32,"bounded diagnostics ring");
        VideoDiagnostics.recent().clear();check(VideoDiagnostics.recent().size()==32,"ring snapshots are independent");
        records.add(d.record(VideoDiagnostics.Kind.CODEC,0,-1100,true,false,0));
        System.out.println("{\"checks\":"+checks+",\"records\":["+String.join(",",records)+"]}");
    }
}
