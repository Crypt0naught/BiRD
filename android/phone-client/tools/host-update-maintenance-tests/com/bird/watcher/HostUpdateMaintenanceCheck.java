package com.bird.watcher;
import org.json.JSONObject;
import java.util.*;

public final class HostUpdateMaintenanceCheck {
 static int checks;
 static void check(boolean value,String name){if(!value)throw new AssertionError(name);checks++;System.out.println("PASS "+name);}
 static JSONObject available(){return Protocol.json("version","1.0.25","updates",Protocol.json("state",4),"canRequestUpdate",true);}
 static final class Wire implements HostUpdateMaintenance.Wire {
  final List<String> calls=new ArrayList<>();boolean closed,waiting,deny,timeout,unsupported,becomeCurrent;int abouts;
  Runnable duringAbout=()->{};
  public JSONObject call(JSONObject request)throws Exception{
   String op=request.optString("op");calls.add(op);
   if(op.equals("about")){abouts++;duringAbout.run();return becomeCurrent&&abouts>1?Protocol.json("version","1.0.28","updates",Protocol.json("state",3)):available();}
   if(op.equals("control-request"))return Protocol.json("granted",!waiting&&!deny,"waiting",waiting);
   if(op.equals("control-state"))return Protocol.json("granted",!timeout,"waiting",timeout);
   if(op.equals("update-host")&&unsupported)throw new Protocol.RemoteFailure("Unsupported updater");
   return Protocol.json("queued",true);
  }
  public void close(){closed=true;}
 }
 static final class Clock implements HostUpdateMaintenance.Wait {
  long time;Runnable step=()->{};
  public long now(){return time;}public void pause(){time+=500;step.run();}
 }
 static void run(HostUpdateMaintenance flow,Wire wire,HostUpdateMaintenance.Guard guard,Clock clock)throws Exception{
  flow.run(wire,Protocol.json("op","viewer-register"),Protocol.json("fixture",true),guard,(about,message)->{},clock);
 }
 public static void main(String[] args)throws Exception{
  HostUpdateMaintenance flow=new HostUpdateMaintenance();Wire wire=new Wire();run(flow,wire,()->{},new Clock());
  check(wire.calls.equals(Arrays.asList("viewer-register","about","control-request","about","update-host","control-release")),"direct settings update uses the normal request, fresh check, update and lease release");
  check(wire.closed,"successful update closes only its maintenance connection");
  check(!wire.calls.contains("control-claim")&&!wire.calls.contains("h264-stream-v1"),"maintenance never claims another controller or opens a video stream");
  flow=new HostUpdateMaintenance();wire=new Wire();wire.waiting=true;run(flow,wire,()->{},new Clock());
  check(wire.calls.indexOf("control-state")<wire.calls.indexOf("update-host"),"waiting requires an actual granted control state before applying");
  flow=new HostUpdateMaintenance();wire=new Wire();wire.deny=true;boolean failed=false;
  try{run(flow,wire,()->{},new Clock());}catch(Exception expected){failed=true;}
  check(failed&&wire.closed&&!wire.calls.contains("update-host"),"denied control cannot apply an update");
  flow=new HostUpdateMaintenance();wire=new Wire();wire.waiting=true;wire.timeout=true;failed=false;
  try{run(flow,wire,()->{},new Clock());}catch(Exception expected){failed=true;}
  check(failed&&wire.closed&&!wire.calls.contains("update-host"),"approval timeout closes the pending request without updating");
  final HostUpdateMaintenance cancelled=new HostUpdateMaintenance();wire=new Wire();wire.waiting=true;Clock clock=new Clock();clock.step=cancelled::cancel;failed=false;
  try{run(cancelled,wire,()->{},clock);}catch(Exception expected){failed=true;}
  check(failed&&wire.closed&&!wire.calls.contains("update-host"),"cancelling while waiting prevents a late update");
  flow=new HostUpdateMaintenance();wire=new Wire();final boolean[] authorized={true};final Wire revokedWire=wire;
  wire.duringAbout=()->{if(revokedWire.abouts==2)authorized[0]=false;};failed=false;
  try{run(flow,wire,()->{if(!authorized[0])throw new java.io.IOException("Sign-in or assignment changed");},new Clock());}catch(Exception expected){failed=true;}
  check(failed&&!wire.calls.contains("update-host")&&wire.calls.contains("control-release")&&wire.closed,"authorization changes after approval release the maintenance lease without updating");
  flow=new HostUpdateMaintenance();wire=new Wire();wire.becomeCurrent=true;run(flow,wire,()->{},new Clock());
  check(!wire.calls.contains("update-host")&&wire.calls.contains("control-release")&&wire.closed,"a host that becomes current during handoff is not updated again");
  flow=new HostUpdateMaintenance();wire=new Wire();wire.unsupported=true;failed=false;
  try{run(flow,wire,()->{},new Clock());}catch(Exception expected){failed=true;}
  check(failed&&wire.calls.contains("control-release")&&wire.closed,"a rejected or uncertain update still releases and closes its own maintenance connection");
  check(HostUpdateMaintenance.offered(Protocol.json("version","Unknown")),"unknown older hosts remain eligible for the guarded upgrade attempt");
  check(!HostUpdateMaintenance.offered(Protocol.json("version","1.0.28","updates",Protocol.json("state",3),"canRequestUpdate",true)),"reported current hosts do not start maintenance");
  System.out.println("Host update maintenance checks passed: "+checks+". Synthetic typed messages only; no host, device or input.");
 }
}
