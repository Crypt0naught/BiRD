package com.bird.watcher;
import java.util.ArrayList;
import java.util.List;
/** Executes the production ownership helper in deliberate callback orders, not Android threads. */
public final class ForegroundSelectionCheck {
 static int checks;
 static void check(boolean ok,String name){if(!ok)throw new AssertionError(name);checks++;System.out.println("PASS "+name);}
 static void complete(ForegroundSelection f,ForegroundSelection.Ticket ticket,List<String> events){f.commit(ticket,()->events.add(ticket.host+":"+ticket.screen));}
 public static void main(String[] args){
  ForegroundSelection f=new ForegroundSelection();List<String> events=new ArrayList<>();
  ForegroundSelection.Ticket a=f.begin("A","desktop"),b=f.begin("B","desktop");complete(f,a,events);complete(f,b,events);
  check(events.size()==1&&events.get(0).equals("B:desktop"),"A then B callbacks activate only latest B");
  events.clear();a=f.begin("A","desktop");b=f.begin("B","desktop");complete(f,b,events);complete(f,a,events);
  check(events.size()==1&&events.get(0).equals("B:desktop"),"B then late A callback cannot restore A or start A media");
  events.clear();a=f.begin("A","desktop");b=f.begin("A","chat");complete(f,a,events);complete(f,b,events);
  check(events.size()==1&&events.get(0).equals("A:chat"),"Same-host desktop then chat still has distinct latest ownership");
  events.clear();a=f.begin("A","chat");b=f.begin("A","desktop");complete(f,b,events);complete(f,a,events);
  check(events.size()==1&&events.get(0).equals("A:desktop"),"Same-host late chat cannot start after desktop wins");
  events.clear();a=f.begin("A","desktop");f.cancel();complete(f,a,events);check(events.isEmpty(),"Logout/auth cancellation suppresses queued completion");
  a=f.begin("A","desktop");f.foreground("A","birds-eye");complete(f,a,events);check(events.isEmpty(),"Explicit foreground navigation cancels pending work before callback");
  a=f.begin("A","chat");f.foreground("A","chat");complete(f,a,events);check(events.isEmpty()&&!f.owns(a),"Same-screen navigation while pending cancels the pending request");
  a=f.begin("A","chat");complete(f,a,events);check(f.acknowledge("A","chat",a.generation,"")&&f.owns(a,"A","chat"),"Committed same-screen opened acknowledgement preserves the chat owner");
  f.foreground("A","desktop");check(!f.owns(a)&&f.owns(f.current(),"A","desktop"),"A different foreground mode cancels prior chat and adopts the visible desktop");
  events.clear();a=f.begin("A","desktop");f.disconnect("B");complete(f,a,events);check(events.size()==1,"Disconnecting an unrelated tab cannot cancel the current selection");
  events.clear();a=f.begin("A","desktop");f.disconnect("A");complete(f,a,events);check(events.isEmpty(),"Matching disconnect cancels even before session activation");
  a=f.begin("A","desktop");complete(f,a,events);complete(f,a,events);check(events.size()==1,"Duplicate completion cannot activate twice");
  check(!f.owns(a,"B","desktop")&&!f.owns(a,"A","chat"),"Ticket requires both host and screen ownership");
  events.clear();a=f.begin("A","desktop","ui:A");complete(f,a,events);b=f.begin("B","desktop","ui:B");
  check(!f.acknowledge("A","desktop",a.generation,"ui:A")&&f.owns(b),"Delayed opened A acknowledgement is a no-op while B is pending");
  complete(f,b,events);check(f.acknowledge("B","desktop",b.generation,"ui:B"),"B can still complete and acknowledge after stale A delivery");
  check(!f.acknowledge("B","desktop",b.generation,"wrong-token"),"Matching generation cannot acknowledge a different UI request token");
  f.foreground("B","birds-eye");check(!f.acknowledge("B","desktop",b.generation,"ui:B")&&f.current()==null,"Queued opened acknowledgement cannot undo explicit navigation");
  int[] routeMutations={0};ForegroundSelection.Ticket route=f.begin("A","desktop","ui:route");b=f.begin("A","desktop","ui:new-selection");if(f.owns(route))routeMutations[0]++;
  check(routeMutations[0]==0&&f.owns(b),"Late route A callback cannot mutate or disconnect a newer same-host selection");
  complete(f,b,events);if(f.owns(route))routeMutations[0]++;check(routeMutations[0]==0&&f.owns(b),"Old route remains inert after the newer same-host selection commits");
  route=f.begin("A","desktop","ui:current-route");if(f.owns(route))routeMutations[0]++;check(routeMutations[0]==1,"Still-current route intent retains its normal mutation opportunity");
  long catalogRevision=f.revision();f.foreground("A","birds-eye");check(f.revision()!=catalogRevision,"Foreground navigation invalidates a catalog-route context even without a pending ticket");
  System.out.println("{\"checks\":"+checks+",\"passed\":true,\"productionSelectionHelperExercised\":true,\"mode\":\"Deterministic callback order, not Android concurrency\",\"deviceContacted\":false}");
 }
}
