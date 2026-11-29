package com.bird.watcher;

import java.io.*;
import javax.net.ssl.SSLException;
import java.security.cert.CertificateException;

/** A single bounded recovery of an existing visible connection; never replays commands. */
final class ConnectionRecovery {
    static final int ATTEMPTS=8;
    static final long WINDOW_MS=120000;
    static class Rejected extends IOException {Rejected(String message){super(message);}}
    interface Context {boolean current();}
    interface Attempt {void connect()throws Exception;}
    interface Retry {boolean allowed(Exception error);}
    interface Events {void trying(int attempt);void connected();void failed(Exception error);default void stopped(){}}
    interface Clock {long now();void waitFor(long milliseconds)throws Exception;}
    static final class Ticket {final long generation;Ticket(long value){generation=value;}}
    private long generation;private boolean running;
    synchronized Ticket begin(){if(running)return null;running=true;return new Ticket(++generation);}
    synchronized boolean current(Ticket ticket){return running&&ticket.generation==generation;}
    synchronized boolean owns(Ticket ticket){return ticket.generation==generation;}
    synchronized void cancel(){running=false;generation++;}
    private synchronized void finish(Ticket ticket){if(current(ticket))running=false;}
    void run(Ticket ticket,Context context,Attempt attempt,Retry retry,Events events,Clock clock){
        long started=clock.now();boolean notified=false;Exception failure=new IOException("The host did not return before recovery ended.");
        try{
            for(int count=0;count<ATTEMPTS&&clock.now()-started<WINDOW_MS;count++){
                if(!current(ticket)||!context.current())return;
                try{clock.waitFor(Math.min(4000,500L<<Math.min(count,3)));}
                catch(Exception interrupted){Thread.currentThread().interrupt();return;}
                if(!current(ticket)||!context.current()||clock.now()-started>=WINDOW_MS)break;
                events.trying(count+1);
                try{attempt.connect();if(current(ticket)&&context.current()){finish(ticket);notified=true;events.connected();}return;}
                catch(Exception error){failure=error;if(!retry.allowed(error))break;}
            }
            if(current(ticket)&&context.current()){finish(ticket);notified=true;events.failed(failure);}
        }finally{finish(ticket);if(!notified)events.stopped();}
    }
    static boolean retryable(Throwable error){
        boolean transport=false,tls=false,network=false;
        for(int depth=0;error!=null&&depth<32;depth++,error=error.getCause()){
            if(error instanceof Rejected||error instanceof javax.net.ssl.SSLPeerUnverifiedException||error instanceof CertificateException||error instanceof SecurityException)return false;
            transport|=error instanceof IOException;
            tls|=error instanceof SSLException;
            network|=error instanceof EOFException||error instanceof java.net.SocketException||error instanceof java.net.SocketTimeoutException;
        }
        return transport&&(!tls||network);
    }
    static String message(Throwable error){
        if(error instanceof EOFException)return "The host closed the connection.";
        String value=error.getMessage();
        return value==null||value.trim().isEmpty()||value.equalsIgnoreCase("null")?error.getClass().getSimpleName():value;
    }
}
