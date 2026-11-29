package com.bird.watcher;

/** Latest foreground request wins. No Android, protocol or input dependencies. */
final class ForegroundSelection {
    static final class Ticket {final long generation;final String host,screen,uiToken;Ticket(long generation,String host,String screen,String uiToken){this.generation=generation;this.host=host;this.screen=screen;this.uiToken=uiToken;}}
    private long generation;private Ticket current;private boolean pending;
    synchronized Ticket begin(String host,String screen){return begin(host,screen,"");}
    synchronized Ticket begin(String host,String screen,String uiToken){current=new Ticket(++generation,host,screen,uiToken);pending=true;return current;}
    synchronized Ticket current(){return current;}
    synchronized long revision(){return generation;}
    synchronized boolean owns(Ticket ticket){return ticket!=null&&current==ticket&&ticket.generation==generation;}
    synchronized boolean owns(Ticket ticket,String host,String screen){return owns(ticket)&&ticket.host.equals(host)&&ticket.screen.equals(screen);}
    synchronized boolean commit(Ticket ticket,Runnable activation){if(!owns(ticket)||!pending)return false;pending=false;activation.run();return true;}
    synchronized boolean acknowledge(String host,String screen,long generation,String uiToken){return !pending&&owns(current,host,screen)&&current.generation==generation&&current.uiToken.equals(uiToken);}
    synchronized void cancel(){generation++;current=null;pending=false;}
    synchronized void disconnect(String host){if(current!=null&&current.host.equals(host))cancel();}
    synchronized void foreground(String host,String screen){
        // Only acknowledge() preserves a commit; explicit navigation always invalidates it.
        cancel();
        if(host!=null&&!host.isEmpty()&&(screen.equals("desktop")||screen.equals("chat"))){current=new Ticket(generation,host,screen,"");pending=false;}
    }
}
