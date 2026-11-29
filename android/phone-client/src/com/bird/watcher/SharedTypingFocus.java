package com.bird.watcher;

import java.util.UUID;

/** Ownership of one keyboard opening; video always stays on the ordinary shared stream. */
final class SharedTypingFocus {
    static final class Ticket {
        final String scope;final long revision;final boolean enabled;final int inputEpoch,connectionEpoch;
        Ticket(String scope,long revision,boolean enabled,int inputEpoch,int connectionEpoch){this.scope=scope;this.revision=revision;this.enabled=enabled;this.inputEpoch=inputEpoch;this.connectionEpoch=connectionEpoch;}
    }
    private String scope="";private long revision;private ManualPreview.Box region;
    synchronized Ticket commit(int inputEpoch,int connectionEpoch,ManualPreview.Box region){
        if(scope.isEmpty())scope=UUID.randomUUID().toString();
        this.region=region;
        return new Ticket(scope,++revision,true,inputEpoch,connectionEpoch);
    }
    synchronized Ticket close(int inputEpoch,int connectionEpoch){
        if(scope.isEmpty())return null;
        String previous=scope;scope="";region=null;revision++;
        return new Ticket(previous,revision,false,inputEpoch,connectionEpoch);
    }
    synchronized void forget(){scope="";region=null;revision++;}
    synchronized boolean hasScope(){return !scope.isEmpty();}
    static boolean sameConnection(Ticket ticket,boolean present,boolean sameWire,boolean ownerCurrent,int connectionEpoch){return ticket!=null&&present&&sameWire&&ownerCurrent&&ticket.connectionEpoch==connectionEpoch;}
    synchronized boolean acceptsFrame(String id,int x,int y,int width,int height){return !scope.isEmpty()&&scope.equals(id)&&region!=null&&width>0&&height>0&&x<=region.x&&y<=region.y&&(long)x+width>=(long)region.x+region.width&&(long)y+height>=(long)region.y+region.height;}
    synchronized boolean allows(Ticket ticket,boolean present,boolean connected,boolean control,boolean current,boolean keyboard,int inputEpoch,int connectionEpoch){
        if(ticket==null||ticket.revision!=revision||!present||!connected||!control||ticket.inputEpoch!=inputEpoch||ticket.connectionEpoch!=connectionEpoch)return false;
        return ticket.enabled?current&&keyboard&&scope.equals(ticket.scope):scope.isEmpty();
    }
}
