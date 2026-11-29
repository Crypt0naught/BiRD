package com.bird.watcher;

/** Per-session tickets created only by explicit view-mode actions. */
final class ModeCaptureIntent {
    private long revision;
    static final class Ticket {
        final long revision;final int inputEpoch,connectionEpoch;final boolean focused;
        Ticket(long revision,int inputEpoch,int connectionEpoch,boolean focused){this.revision=revision;this.inputEpoch=inputEpoch;this.connectionEpoch=connectionEpoch;this.focused=focused;}
    }
    synchronized long begin(){return ++revision;}
    synchronized Ticket change(long request,boolean before,boolean after,int inputEpoch,int connectionEpoch,boolean focused){
        if(request!=revision||before==after)return null;
        return after?new Ticket(request,inputEpoch,connectionEpoch,focused):null;
    }
    synchronized boolean current(Ticket ticket,int inputEpoch,int connectionEpoch){return ticket.revision==revision&&ticket.inputEpoch==inputEpoch&&ticket.connectionEpoch==connectionEpoch;}
    synchronized void cancel(){revision++;}
}
