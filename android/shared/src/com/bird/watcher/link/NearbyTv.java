package com.bird.watcher.link;

import android.content.Context;
import android.net.nsd.NsdManager;
import android.net.nsd.NsdServiceInfo;
import android.net.wifi.WifiManager;
import android.os.Handler;
import android.os.Looper;
import android.util.Base64;
import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.security.*;
import java.security.spec.ECGenParameterSpec;
import java.util.*;
import java.util.function.Predicate;
import java.util.concurrent.Semaphore;
import org.json.JSONArray;
import org.json.JSONObject;

/** Local discovery and delivery of cast invitations. Account and stream credentials stay on Nest. */
public final class NearbyTv {
    private static final String TYPE="_bird-cast._tcp.";
    private static final String INVITATION="bird-tv-cast-v1";
    private NearbyTv(){}

    public static final class InvitationUnavailable extends IOException {
        InvitationUnavailable(IOException cause){super("Could not reach Perch on the local network.",cause);}
    }

    public static final class Target {
        public final String id,name,key;
        private final InetSocketAddress address;
        Target(String id,String name,String key,InetSocketAddress address){
            this.id=id;this.name=name;this.key=key;this.address=address;
        }
        public InetSocketAddress endpoint(){return address;}
        public void invite(String cast,String relay,String desktop)throws IOException{
            if(!validRelay(relay))throw new IOException("The Nest address is invalid.");
            if(!localAddress(address.getAddress()))throw new InvitationUnavailable(new IOException("The TV is outside the phone's local subnet."));
            boolean accepted;
            try(Socket socket=new Socket()){
                socket.connect(address,2000);socket.setSoTimeout(3000);
                DataOutputStream out=new DataOutputStream(socket.getOutputStream());
                out.writeUTF(INVITATION);out.writeUTF(id);out.writeUTF(cast);out.writeUTF(relay);out.writeUTF(desktop);out.flush();
                accepted=new DataInputStream(socket.getInputStream()).readBoolean();
            }catch(IOException unavailable){throw new InvitationUnavailable(unavailable);}
            if(!accepted)throw new IOException("The TV is busy.");
        }
    }

    public static final class Discovery {
        private static final Semaphore RESOLUTION=new Semaphore(1);
        private final NsdManager nsd;
        private final WifiManager wifi;
        private final Runnable changed;
        private final String type;
        private final Handler handler=new Handler(Looper.getMainLooper());
        private final Map<String,Target> resolved=new LinkedHashMap<>();
        private final Map<String,NsdServiceInfo> discovered=new LinkedHashMap<>();
        private final ArrayDeque<NsdServiceInfo> waiting=new ArrayDeque<>();
        private NsdManager.DiscoveryListener discovery;
        private WifiManager.MulticastLock multicast;
        private boolean resolving,retryQueued;
        public Discovery(Context context,Runnable changed){
            this(context,TYPE,changed);
        }
        public Discovery(Context context,String type,Runnable changed){
            nsd=(NsdManager)context.getSystemService(Context.NSD_SERVICE);
            wifi=(WifiManager)context.getApplicationContext().getSystemService(Context.WIFI_SERVICE);
            this.changed=changed;
            this.type=type;
        }
        public JSONArray targets(){return targets(target->true);}
        public synchronized JSONArray targets(java.util.function.Predicate<Target> include){
            JSONArray result=new JSONArray();
            for(Target target:resolved.values()){
                if(!include.test(target))continue;
                Map<String,String> item=new LinkedHashMap<>();
                item.put("id",target.id);item.put("name",target.name);
                if(!TYPE.equals(type))item.put("address",target.address.getAddress().getHostAddress());
                result.put(new JSONObject(item));
            }
            return result;
        }
        public synchronized Target matchingAddress(InetAddress address){
            Target found=null;
            for(Target target:resolved.values())if(address.equals(target.address.getAddress())){
                if(found!=null)return null;
                found=target;
            }
            return found;
        }
        public synchronized Target get(String id){
            for(Target target:resolved.values())if(target.id.equals(id))return target;
            return null;
        }
        public synchronized void start(){
            if(discovery!=null||nsd==null)return;
            if(wifi!=null)try{multicast=wifi.createMulticastLock("BiRD nearby TVs");multicast.acquire();}catch(RuntimeException ignored){}
            discovery=new NsdManager.DiscoveryListener(){
                public void onDiscoveryStarted(String type){}
                public void onDiscoveryStopped(String type){}
                public void onStartDiscoveryFailed(String type,int error){synchronized(Discovery.this){if(discovery==this)stop();}}
                public void onStopDiscoveryFailed(String type,int error){}
                public void onServiceFound(NsdServiceInfo service){synchronized(Discovery.this){
                    if(discovery!=this||discovered.size()>=32||discovered.putIfAbsent(service.getServiceName(),service)!=null)return;
                    waiting.addLast(service);resolve();
                }}
                public void onServiceLost(NsdServiceInfo service){synchronized(Discovery.this){
                    if(discovery!=this)return;
                    discovered.remove(service.getServiceName());
                    if(resolved.remove(service.getServiceName())!=null)changed.run();
                }}
            };
            try{nsd.discoverServices(type,NsdManager.PROTOCOL_DNS_SD,discovery);}catch(RuntimeException unavailable){stop();}
        }
        private void resolve(){
            while(discovery!=null&&!resolving&&!waiting.isEmpty()){
                NsdServiceInfo found=waiting.peekFirst();
                if(discovered.get(found.getServiceName())!=found){waiting.removeFirst();continue;}
                if(!RESOLUTION.tryAcquire()){
                    if(!retryQueued){
                        retryQueued=true;
                        handler.postDelayed(()->{synchronized(Discovery.this){retryQueued=false;resolve();}},100);
                    }
                    return;
                }
                waiting.removeFirst();
                NsdManager.DiscoveryListener generation=discovery;
                resolving=true;
                try{nsd.resolveService(found,new NsdManager.ResolveListener(){
                    public void onResolveFailed(NsdServiceInfo service,int error){finish(null);}
                    public void onServiceResolved(NsdServiceInfo service){finish(service);}
                    private void finish(NsdServiceInfo service){synchronized(Discovery.this){
                        resolving=false;RESOLUTION.release();
                        if(generation==discovery&&discovered.get(found.getServiceName())==found&&service!=null){
                            Target target=target(service);
                            if(target!=null){resolved.put(found.getServiceName(),target);changed.run();}
                        }
                        resolve();
                    }}
                });}catch(RuntimeException unavailable){resolving=false;RESOLUTION.release();}
            }
        }
        public synchronized void stop(){
            NsdManager.DiscoveryListener current=discovery;discovery=null;waiting.clear();discovered.clear();resolved.clear();
            if(current!=null)try{nsd.stopServiceDiscovery(current);}catch(RuntimeException ignored){}
            if(multicast!=null){if(multicast.isHeld())multicast.release();multicast=null;}
        }
        private Target target(NsdServiceInfo service){
            InetAddress host=service.getHost();int port=service.getPort();
            if(host==null||port<=0||port>65535)return null;
            if(!TYPE.equals(type)){
                try{if(!localAddress(host))return null;}catch(SocketException unavailable){return null;}
                String name=service.getServiceName();
                String label=name.replaceAll("\\p{Cntrl}","");
                String id=UUID.nameUUIDFromBytes((type+"|"+name+"|"+host.getHostAddress()).getBytes(StandardCharsets.UTF_8)).toString();
                return new Target(id,label,"",new InetSocketAddress(host,port));
            }
            String id=attribute(service,"id"),name=attribute(service,"name"),key=attribute(service,"key");
            if(!uuid(id)||name.isEmpty()||name.length()>80||key.length()<100||key.length()>160)return null;
            return new Target(id,name,key,new InetSocketAddress(host,port));
        }
        private static String attribute(NsdServiceInfo service,String name){
            byte[] value=service.getAttributes().get(name);
            return value==null?"":new String(value,StandardCharsets.UTF_8);
        }
    }

    public static final class Offer {
        public final String id,relay,desktop;
        private final PrivateKey key;
        Offer(String id,String relay,String desktop,PrivateKey key){this.id=id;this.relay=relay;this.desktop=desktop;this.key=key;}
        public String proof()throws GeneralSecurityException{
            return sign(key,INVITATION+"\n"+id+"\n"+relay);
        }
    }

    public static final class ReceiverIdentity {
        public final String id;
        private final PrivateKey key;
        ReceiverIdentity(String id,PrivateKey key){this.id=id;this.key=key;}
        public String inboxProof()throws GeneralSecurityException{return sign(key,"bird-tv-cast-inbox-v1\n"+id);}
        public Offer offer(String id,String relay,String desktop){return new Offer(id,relay,desktop,key);}
    }

    private static String sign(PrivateKey key,String message)throws GeneralSecurityException{
        Signature signature=Signature.getInstance("SHA256withECDSA");
        signature.initSign(key);
        signature.update(message.getBytes(StandardCharsets.UTF_8));
        return Base64.encodeToString(signature.sign(),Base64.NO_WRAP);
    }

    public static boolean sameRelay(String first,String second){
        if(!validRelay(first)||!validRelay(second))return false;
        URI a=URI.create(first),b=URI.create(second);
        return a.getHost().equalsIgnoreCase(b.getHost())&&
            (a.getPort()<0?443:a.getPort())==(b.getPort()<0?443:b.getPort())&&a.getRawPath().equals(b.getRawPath());
    }

    public static final class Receiver {
        private final NsdManager nsd;
        private final Predicate<Offer> invite;
        private ServerSocket listener;
        private ReceiverIdentity identity;
        private NsdManager.RegistrationListener registration;
        public Receiver(Context context,Predicate<Offer> invite){
            nsd=(NsdManager)context.getSystemService(Context.NSD_SERVICE);this.invite=invite;
        }
        public synchronized void start(){
            if(listener!=null||nsd==null)return;
            try{
                KeyPairGenerator generator=KeyPairGenerator.getInstance("EC");
                generator.initialize(new ECGenParameterSpec("secp256r1"));
                KeyPair key=generator.generateKeyPair();
                String id=UUID.randomUUID().toString();
                String name=android.os.Build.MODEL.trim().replaceAll("\\p{Cntrl}","");
                if(name.isEmpty())name="Android TV";
                ServerSocket server=new ServerSocket(0,4);
                listener=server;
                identity=new ReceiverIdentity(id,key.getPrivate());
                NsdServiceInfo service=new NsdServiceInfo();
                service.setServiceName("BiRD TV "+id);service.setServiceType(TYPE);service.setPort(server.getLocalPort());
                service.setAttribute("id",id);service.setAttribute("name",name.substring(0,Math.min(50,name.length())));
                service.setAttribute("key",Base64.encodeToString(key.getPublic().getEncoded(),Base64.NO_WRAP));
                registration=new NsdManager.RegistrationListener(){
                    public void onServiceRegistered(NsdServiceInfo info){}
                    public void onServiceUnregistered(NsdServiceInfo info){}
                    public void onRegistrationFailed(NsdServiceInfo info,int error){synchronized(Receiver.this){if(registration==this)stop();}}
                    public void onUnregistrationFailed(NsdServiceInfo info,int error){}
                };
                nsd.registerService(service,NsdManager.PROTOCOL_DNS_SD,registration);
                new Thread(()->serve(server,id,key.getPrivate()),"BiRD nearby TV").start();
            }catch(GeneralSecurityException|IOException|RuntimeException failure){stop();}
        }
        public synchronized ReceiverIdentity identity(){return identity;}
        private void serve(ServerSocket server,String id,PrivateKey key){
            java.util.concurrent.ExecutorService handlers=new java.util.concurrent.ThreadPoolExecutor(
                0,4,30L,java.util.concurrent.TimeUnit.SECONDS,new java.util.concurrent.ArrayBlockingQueue<>(4),
                new java.util.concurrent.ThreadPoolExecutor.AbortPolicy());
            try{
                while(!server.isClosed()){
                    Socket accepted;
                    try{accepted=server.accept();}catch(IOException ignored){break;}
                    final Socket socket=accepted;
                    try{
                        handlers.execute(()->handleOfferSocket(server,socket,id,key));
                    }catch(java.util.concurrent.RejectedExecutionException saturated){
                        try{socket.close();}catch(IOException ignored){}
                    }
                }
            }finally{
                handlers.shutdownNow();
            }
        }
        private void handleOfferSocket(ServerSocket server,Socket socket,String id,PrivateKey key){
            try(Socket s=socket){
                if(!localAddress(s.getInetAddress()))return;
                long deadlineNs=System.nanoTime()+java.util.concurrent.TimeUnit.SECONDS.toNanos(4);
                DataInputStream in=new DataInputStream(s.getInputStream());
                String header=readBoundedUtf(s,in,deadlineNs);
                String targetId=readBoundedUtf(s,in,deadlineNs);
                if(!INVITATION.equals(header)||!id.equals(targetId))return;
                String cast=readBoundedUtf(s,in,deadlineNs);
                String relay=readBoundedUtf(s,in,deadlineNs);
                String desktop=readBoundedUtf(s,in,deadlineNs);
                boolean valid=uuid(cast)&&validRelay(relay)&&desktop.length()<=80&&!desktop.isEmpty()&&
                    desktop.chars().noneMatch(Character::isISOControl);
                new DataOutputStream(s.getOutputStream()).writeBoolean(valid&&!server.isClosed()&&invite.test(new Offer(cast,relay,desktop,key)));
            }catch(IOException ignored){}
        }
        private static String readBoundedUtf(Socket s,DataInputStream in,long deadlineNs)throws IOException{
            long remMs=java.util.concurrent.TimeUnit.NANOSECONDS.toMillis(deadlineNs-System.nanoTime());
            if(remMs<=0)throw new SocketTimeoutException("Nearby offer timed out");
            s.setSoTimeout((int)Math.min(2000L,remMs));
            return in.readUTF();
        }
        public synchronized void stop(){
            identity=null;
            if(listener!=null){try{listener.close();}catch(IOException ignored){}listener=null;}
            NsdManager.RegistrationListener current=registration;registration=null;
            if(current!=null)try{nsd.unregisterService(current);}catch(RuntimeException ignored){}
        }
    }

    private static boolean uuid(String value){
        try{return UUID.fromString(value).toString().equals(value);}catch(IllegalArgumentException invalid){return false;}
    }
    private static boolean validRelay(String value){
        try{
            URI uri=new URI(value);
            return value.length()<=512&&"wss".equals(uri.getScheme())&&uri.getHost()!=null&&uri.getUserInfo()==null&&
                uri.getQuery()==null&&uri.getFragment()==null&&!uri.getPath().isEmpty();
        }catch(URISyntaxException invalid){return false;}
    }
    public static boolean localAddress(InetAddress peer)throws SocketException{
        if(peer.isAnyLocalAddress()||peer.isLoopbackAddress()||peer.isMulticastAddress())return false;
        byte[] address=peer.getAddress();
        for(NetworkInterface network:Collections.list(NetworkInterface.getNetworkInterfaces())){
            if(!network.isUp()||network.isLoopback())continue;
            for(InterfaceAddress candidate:network.getInterfaceAddresses()){
                byte[] other=candidate.getAddress().getAddress();
                int bits=candidate.getNetworkPrefixLength();
                if(bits<=0||bits>address.length*8||address.length!=other.length)continue;
                int index=0;
                for(;bits>=8&&address[index]==other[index];bits-=8)index++;
                if(bits<8&&(bits==0||((address[index]^other[index])&(0xff<<(8-bits)))==0))return true;
            }
        }
        return false;
    }
}
