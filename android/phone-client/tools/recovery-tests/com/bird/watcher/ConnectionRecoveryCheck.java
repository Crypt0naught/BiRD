package com.bird.watcher;
import java.io.*;
import java.net.*;
import javax.net.ssl.SSLHandshakeException;
import java.util.concurrent.*;

public final class ConnectionRecoveryCheck {
 static int checks;
 static void check(boolean value,String label){if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);}
 static class Clock implements ConnectionRecovery.Clock {
  long time;Runnable step=()->{};
  public long now(){return time;}public void waitFor(long milliseconds){time+=milliseconds;step.run();}
 }
 static class Events implements ConnectionRecovery.Events {
  int trying,connected,failed,stopped;
  public void trying(int attempt){trying++;}public void connected(){connected++;}public void failed(Exception error){failed++;}public void stopped(){stopped++;}
 }
 static void run(ConnectionRecovery plan,ConnectionRecovery.Ticket ticket,ConnectionRecovery.Context context,ConnectionRecovery.Attempt attempt,Events events,Clock clock){plan.run(ticket,context,attempt,ConnectionRecovery::retryable,events,clock);}
 public static void main(String[] args)throws Exception{
  ConnectionRecovery plan=new ConnectionRecovery();ConnectionRecovery.Ticket ticket=plan.begin();Events events=new Events();
  check(plan.begin()==null,"one existing desktop can have only one recovery in progress");
  try(ServerSocket listener=new ServerSocket(0,4,InetAddress.getLoopbackAddress())){
   ExecutorService server=Executors.newSingleThreadExecutor();
   Future<?> worker=server.submit(()->{try{for(int generation=0;generation<2;generation++){try(Socket peer=listener.accept()){if(generation==1)peer.getOutputStream().write(1);}}}catch(IOException error){throw new UncheckedIOException(error);}});
   try{
    run(plan,ticket,()->true,()->{try(Socket wire=new Socket(InetAddress.getLoopbackAddress(),listener.getLocalPort())){wire.setSoTimeout(3000);if(wire.getInputStream().read()!=1)throw new EOFException();}},events,new Clock());
    worker.get(5,TimeUnit.SECONDS);
    check(events.trying==2&&events.connected==1&&events.failed==0,"production recovery resumes after a real command socket EOF and replacement worker");
   }finally{server.shutdownNow();}
  }
  check(plan.begin()!=null,"successful recovery releases its one-attempt-set gate");plan.cancel();
  plan=new ConnectionRecovery();events=new Events();final int[] attempts={0};
  run(plan,plan.begin(),()->true,()->{attempts[0]++;throw new ConnectionRecovery.Rejected("Access revoked");},events,new Clock());
  check(attempts[0]==1&&events.failed==1,"host access rejection stops immediately without reconnect or reauthentication loops");
  plan=new ConnectionRecovery();events=new Events();attempts[0]=0;
  run(plan,plan.begin(),()->true,()->{attempts[0]++;throw new IOException("Cloud open failed",new SSLHandshakeException("Identity rejected"));},events,new Clock());
  check(attempts[0]==1&&events.failed==1,"nested TLS identity failure is never retried as a cloud transport interruption");
  SSLHandshakeException workerExit=new SSLHandshakeException("Worker closed during handshake");workerExit.initCause(new EOFException());
  check(ConnectionRecovery.retryable(new IOException("Cloud open",workerExit)),"a worker EOF during TLS setup can recover while certificate rejection remains fatal");
  final ConnectionRecovery cancelled=new ConnectionRecovery();events=new Events();attempts[0]=0;Clock clock=new Clock();clock.step=cancelled::cancel;
  run(cancelled,cancelled.begin(),()->true,()->attempts[0]++,events,clock);
  check(attempts[0]==0&&events.connected==0&&events.failed==0,"explicit close while waiting cannot reopen or activate the desktop");
  for(String reason:new String[]{"background","navigation","logout","machine removal"}){
   plan=new ConnectionRecovery();events=new Events();attempts[0]=0;final boolean[] current={true};clock=new Clock();clock.step=()->current[0]=false;
   run(plan,plan.begin(),()->current[0],()->attempts[0]++,events,clock);
   check(attempts[0]==0&&events.connected==0,reason+" prevents an automatic connection attempt");
  }
  plan=new ConnectionRecovery();events=new Events();final boolean[] current={true};
  run(plan,plan.begin(),()->current[0],()->current[0]=false,events,new Clock());
  check(events.connected==0&&events.stopped==1,"an opened connection finishing after selection changes cannot report recovery success");
  plan=new ConnectionRecovery();events=new Events();attempts[0]=0;
  run(plan,plan.begin(),()->true,()->{attempts[0]++;throw new EOFException();},events,new Clock());
  check(attempts[0]==ConnectionRecovery.ATTEMPTS&&events.failed==1,"persistent worker failure exhausts a bounded retry count once");
  plan=new ConnectionRecovery();events=new Events();attempts[0]=0;clock=new Clock();final Clock expired=clock;clock.step=()->expired.time+=ConnectionRecovery.WINDOW_MS;
  run(plan,plan.begin(),()->true,()->attempts[0]++,events,clock);
  check(attempts[0]==0&&events.failed==1,"expired recovery budget does not start another network attempt");
  check(!ConnectionRecovery.message(new EOFException()).contains("null")&&!ConnectionRecovery.message(new SocketException()).isEmpty(),"missing transport messages never produce a null user error");
  check(!ConnectionRecovery.retryable(new IllegalArgumentException("Bad profile")),"invalid connection settings are not retried");
  System.out.println("Connection recovery checks passed: "+checks+". Real loopback TCP and synthetic lifecycle; no phone, Host or input.");
 }
}
