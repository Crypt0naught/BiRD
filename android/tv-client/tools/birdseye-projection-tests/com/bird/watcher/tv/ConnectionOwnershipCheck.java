package com.bird.watcher.tv;
import java.util.ArrayList;
import java.util.List;
/** Executes the same pure ownership helper used by Engine; deferred callbacks
 * model ordering only, not Android threads, sockets or UI behavior. */
public final class ConnectionOwnershipCheck {
 static int checks;
 static void check(boolean value,String name){if(!value)throw new AssertionError(name);checks++;System.out.println("PASS "+name);}
 public static void main(String[] args){
  ConnectionOwnership.Selection slots=new ConnectionOwnership.Selection();List<String> events=new ArrayList<>();
  int a=slots.incrementAndGet();Runnable finishA=()->slots.runIfCurrent(a,()->events.add("A opened/layout/media"));
  int b=slots.incrementAndGet();Runnable finishB=()->slots.runIfCurrent(b,()->events.add("B opened/layout/media"));
  finishB.run();finishA.run();check(events.size()==1&&events.get(0).startsWith("B"),"Slower A completion cannot activate after the newer B selection");
  events.clear();int first=slots.incrementAndGet();Runnable oldSame=()->slots.runIfCurrent(first,()->events.add("old same-target"));int second=slots.incrementAndGet();
  slots.runIfCurrent(second,()->events.add("new same-target"));oldSame.run();check(events.size()==1&&events.get(0).equals("new same-target"),"Same-target repeated selection still supersedes its older callback");
  events.clear();int logoutTicket=slots.incrementAndGet();Runnable afterLogout=()->slots.runIfCurrent(logoutTicket,()->events.add("opened after logout"));slots.incrementAndGet();afterLogout.run();check(events.isEmpty(),"Logout invalidation blocks deferred activation even for the first empty slot");
  events.add("legitimate visible tile");int selected=slots.incrementAndGet();slots.runIfCurrent(selected,()->events.add("new foreground"));check(events.size()==2&&events.get(0).equals("legitimate visible tile"),"Selection ownership does not remove another legitimate visible tile");
  Object session=new Object(),wire=new Object();
  check(ConnectionOwnership.current(7,7,7,session,session,wire,wire,2,2),"Matching identity, session, wire and generation permit the captured Host context");
  check(!ConnectionOwnership.current(7,8,8,session,session,wire,wire,2,2),"Old session with a newly captured identity cannot authorize an old wire");
  check(!ConnectionOwnership.current(7,7,8,session,session,wire,wire,2,2),"Logout between capture and send/reply invalidates the Host context");
  check(!ConnectionOwnership.current(7,7,7,session,new Object(),wire,wire,2,2),"Session map replacement rejects the previous callback");
  check(!ConnectionOwnership.current(7,7,7,session,session,wire,new Object(),2,2)&&!ConnectionOwnership.current(7,7,7,session,session,wire,wire,2,3),"Wire replacement and reconnect generation independently reject the previous context");
  System.out.println("{\"checks\":"+checks+",\"passed\":true,\"mode\":\"Executed production pure helper with deferred completion order; no Android concurrency simulation\",\"deviceContacted\":false}");
 }
}
