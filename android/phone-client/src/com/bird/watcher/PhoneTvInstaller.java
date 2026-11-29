package com.bird.watcher;

import android.content.Context;
import android.content.SharedPreferences;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.net.InetAddresses;
import android.util.Base64;
import com.bird.watcher.link.NearbyTv;
import io.github.muntashirakon.adb.AbsAdbConnectionManager;
import io.github.muntashirakon.adb.AdbStream;
import io.github.muntashirakon.adb.AdbAuthenticationFailedException;
import io.github.muntashirakon.adb.AdbPairingRequiredException;
import java.io.*;
import java.math.BigInteger;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.security.*;
import java.security.cert.Certificate;
import java.security.cert.CertificateFactory;
import java.security.spec.PKCS8EncodedKeySpec;
import java.util.Date;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import org.bouncycastle.asn1.x500.X500Name;
import org.bouncycastle.cert.jcajce.JcaX509CertificateConverter;
import org.bouncycastle.cert.jcajce.JcaX509v3CertificateBuilder;
import org.bouncycastle.operator.jcajce.JcaContentSignerBuilder;
import org.json.*;

/** Downloads from Nest and installs over ADB on the selected local TV. */
final class PhoneTvInstaller {
    private static final String PACKAGE="com.bird.watcher.tv";
    private static final int DIRECT_ADB_PORT=5555;
    private static final Pattern INSTALLED=Pattern.compile("(?m)^package:com\\.bird\\.watcher\\.tv versionCode:([0-9]+)\\s*$");
    private final Engine engine;
    private Context context;
    private SharedPreferences paired;
    private AuthStore identityStore;
    private DeploymentPackageCache packages;
    private NearbyTv.Discovery devices,pairing,perches;
    private String selected="",state="choose",message="";
    private boolean open,running;
    private AdbIdentity adb;

    PhoneTvInstaller(Engine engine){this.engine=engine;}

    void initialize(Context application){
        context=application.getApplicationContext();
        paired=context.getSharedPreferences("tv-debug-pairings",Context.MODE_PRIVATE);
        identityStore=new AuthStore(context,"tv-debug-key","com.bird.watcher.tv-adb.v1");
        packages=new DeploymentPackageCache(context);
        devices=new NearbyTv.Discovery(context,"_adb-tls-connect._tcp.",()->engine.async(this::publish));
        pairing=new NearbyTv.Discovery(context,"_adb-tls-pairing._tcp.",()->engine.async(this::publish));
        perches=new NearbyTv.Discovery(context,()->engine.async(this::publish));
    }

    private boolean admin(Engine.Identity who){
        synchronized(engine.authLock){return !who.token.isEmpty()&&engine.same(who)&&"Admin".equals(engine.role);}
    }

    synchronized void open(){
        if(devices==null||!admin(engine.identity()))return;
        open=true;devices.start();perches.start();
        if(running)pairing.start();
        publish();
    }

    synchronized void close(){
        open=false;
        if(!running&&devices!=null){devices.stop();pairing.stop();perches.stop();selected="";state="choose";message="";}
    }

    synchronized void setForeground(boolean visible){
        if(!open||running||devices==null)return;
        if(!visible){devices.stop();pairing.stop();perches.stop();return;}
        devices.start();perches.start();
        if(!selected.isEmpty()&&!remembered(devices.get(selected)))pairing.start();
        publish();
    }

    synchronized void select(String id){
        if(!open||running||!admin(engine.identity()))return;
        if(id.isEmpty()){selected="";state="choose";message="";pairing.stop();publish();return;}
        NearbyTv.Target target=devices.get(id);
        if(target==null||!visibleTv(target)){update("choose","That TV is no longer available.");return;}
        selectTarget(target);
    }

    private void selectTarget(NearbyTv.Target target){
        selected=target.id;message="";
        if(remembered(target)){state="ready";pairing.stop();}
        else{state="pair";pairing.start();}
        publish();
    }

    synchronized void publish(){
        if(!open||!admin(engine.identity()))return;
        NearbyTv.Target target=devices.get(selected);
        boolean pairReady=target!=null&&pairing.matchingAddress(target.endpoint().getAddress())!=null;
        engine.events.event("tv-install",Protocol.json("state",state,"message",message,"targets",devices.targets(this::visibleTv),
            "selected",selected,"name",target==null?"Android TV":target.name,"pairReady",pairReady,"remembered",remembered(target)));
    }

    private boolean remembered(NearbyTv.Target target){return target!=null&&paired.getBoolean(target.name,false);}

    private boolean visibleTv(NearbyTv.Target target){
        InetAddress host=target.endpoint().getAddress();
        return remoteAddress(host)&&(remembered(target)||perches.matchingAddress(host)!=null);
    }

    private static boolean remoteAddress(InetAddress host){
        try{return NearbyTv.localAddress(host)&&NetworkInterface.getByInetAddress(host)==null;}
        catch(SocketException unavailable){return false;}
    }

    synchronized void selectAddress(String address){
        if(!open||running||!admin(engine.identity())||!"choose".equals(state))return;
        InetAddress host;
        try{host=InetAddresses.parseNumericAddress(address.trim());}
        catch(IllegalArgumentException invalid){update("choose","Enter the TV’s IP address from its network settings.");return;}
        NearbyTv.Target target=remoteAddress(host)?devices.matchingAddress(host):null;
        if(target==null){update("choose","No TV at that address is advertising Wireless debugging. Check the TV’s IP address and try again.");return;}
        selectTarget(target);
    }

    synchronized void start(String id,String code){
        Engine.Identity owner=engine.identity();
        if(!open||running||!admin(owner)||!selected.equals(id))return;
        NearbyTv.Target target=devices.get(id);
        boolean reuse=remembered(target)&&code.isEmpty();
        NearbyTv.Target pair=reuse||target==null?null:pairing.matchingAddress(target.endpoint().getAddress());
        if(target==null||!remoteAddress(target.endpoint().getAddress())){
            update("choose","That TV is no longer available.");return;
        }
        if(!reuse&&(pair==null||!code.matches("[0-9]{6}"))){
            update("pair","Open the pairing-code screen on that TV, then enter the six digits.");return;
        }
        beginInstall(owner,target.endpoint(),target,pair,code);
    }

    synchronized void startDirect(String address){
        Engine.Identity owner=engine.identity();
        if(!open||running||!admin(owner)||!"choose".equals(state))return;
        InetAddress host;
        try{host=InetAddresses.parseNumericAddress(address.trim());}
        catch(IllegalArgumentException invalid){
            update("choose","Enter the TV’s IP address from its network settings.");return;
        }
        beginInstall(owner,new InetSocketAddress(host,DIRECT_ADB_PORT),null,null,null);
    }

    private void beginInstall(Engine.Identity owner,InetSocketAddress endpoint,NearbyTv.Target target,NearbyTv.Target pair,String code){
        running=true;
        update("installing","Checking the Perch package on Nest…");
        engine.async(()->install(owner,endpoint,target,pair,code));
    }

    private synchronized void update(String next,String text){state=next;message=text;publish();}

    private void install(Engine.Identity owner,InetSocketAddress endpoint,NearbyTv.Target target,NearbyTv.Target pair,String code){
        boolean direct=target==null;
        String failureState=direct?"choose":"failed";
        Thread worker=Thread.currentThread();
        ScheduledFuture<?> deadline=engine.deadlines.schedule(worker::interrupt,120,TimeUnit.SECONDS);
        try{
            checkOwner(owner);
            TvPackage payload=download(owner);
            File apk=payload.file;
            if(!remoteAddress(endpoint.getAddress()))
                throw new IOException("Keep the phone and TV on the same local network, then check the TV’s IP address.");
            if(!direct&&(!sameEndpoint(devices.get(target.id),target)||
                pair!=null&&!sameEndpoint(pairing.matchingAddress(endpoint.getAddress()),pair)))
                throw new IOException("The selected TV changed. Reopen its pairing-code screen.");
            checkOwner(owner);
            if(adb==null)adb=new AdbIdentity(identityStore);
            String host=endpoint.getAddress().getHostAddress();
            if(pair!=null){
                update("installing","Pairing this phone with the TV…");
                try{if(!adb.pair(host,pair.endpoint().getPort(),code))throw new IOException();}
                catch(Exception invalid){throw new IOException("Pairing failed. Open a fresh code on the selected TV and try again.");}
            }
            checkOwner(owner);
            if(direct){
                update("installing","Connecting to "+host+"… Accept the USB debugging prompt on the TV if it appears.");
                // Let ADB send our public key so a TV that has never seen this phone can ask for approval.
                adb.setThrowOnUnauthorised(false);
                adb.setTimeout(45,TimeUnit.SECONDS);
                String failure="Could not connect on port 5555. Check the TV’s IP address and USB debugging, and accept any prompt on the TV before retrying.";
                boolean connected;
                try{connected=adb.connect(host,endpoint.getPort());}
                catch(AdbAuthenticationFailedException|AdbPairingRequiredException|IOException unavailable){throw new IOException(failure,unavailable);}
                if(!connected)throw new IOException(failure);
            }else{
                if(!sameEndpoint(devices.get(target.id),target))throw new IOException("The TV disconnected after pairing.");
                update("installing","Connecting to the selected TV…");
                adb.setThrowOnUnauthorised(true);
                adb.setTimeout(10,TimeUnit.SECONDS);
                try{if(!adb.connect(host,endpoint.getPort()))throw new IOException("Could not connect to the paired TV.");}
                catch(AdbAuthenticationFailedException|AdbPairingRequiredException revoked){
                    paired.edit().remove(target.name).apply();
                    pairing.start();
                    if(admin(owner))update("pair","The TV needs to pair with this phone again.");
                    return;
                }
            }
            checkOwner(owner);
            String features=command("pm list features");
            if(!features.contains("feature:android.software.leanback")&&!features.contains("feature:android.hardware.type.television"))
                throw new IOException("The selected device is not an Android TV.");
            if(!direct)paired.edit().putBoolean(target.name,true).apply();
            int sdk=Integer.parseInt(command("getprop ro.build.version.sdk").trim());
            if(sdk<payload.minSdk)throw new IOException("This TV needs a newer Android version.");
            checkOwner(owner);
            update("installing","Installing Perch…");
            try(AdbStream stream=adb.openStream("exec:"+TvInstallShell.withStatus("cmd package install -r -S "+apk.length()));
                InputStream file=new FileInputStream(apk)){
                OutputStream destination=stream.openOutputStream();
                byte[] block=new byte[32768];int size;
                while((size=file.read(block))!=-1){
                    checkOwner(owner);
                    destination.write(block,0,size);
                }
                destination.flush();
                TvInstallShell.Result result=TvInstallShell.read(stream.openInputStream());
                if(result.exitCode!=0||!"Success".equals(result.output.trim()))
                    throw new IOException("The TV declined the install. Its current app was kept.");
            }
            checkOwner(owner);
            update("installing","Verifying the installed Perch version…");
            Matcher installed=INSTALLED.matcher(command("pm list packages --show-versioncode "+PACKAGE));
            if(!installed.find()||Long.parseLong(installed.group(1))!=payload.versionCode)
                throw new IOException("The TV did not confirm the installed version.");
            if(admin(owner))update("installed","Perch "+payload.version+" is installed. Open it on the TV.");
        }catch(InterruptedException interrupted){
            if(admin(owner))update(failureState,"Installation timed out. Check the TV before retrying.");
        }catch(Exception failure){
            if(admin(owner))update(failureState,failure.getCause() instanceof InterruptedException
                ?"Installation timed out. Check the TV before retrying.":failure instanceof IOException&&failure.getMessage()!=null
                ?failure.getMessage():"Could not install on the selected TV.");
        }catch(LinkageError unavailable){
            if(admin(owner))update(failureState,"Network installation is unavailable on this phone.");
        }finally{
            deadline.cancel(false);
            Thread.interrupted();
            if(adb!=null)try{adb.disconnect();}catch(IOException ignored){}
            synchronized(this){running=false;if(!open)close();else publish();}
        }
    }

    private static boolean sameEndpoint(NearbyTv.Target current,NearbyTv.Target pinned){
        return current!=null&&current.id.equals(pinned.id)&&current.endpoint().equals(pinned.endpoint());
    }
    private void checkOwner(Engine.Identity owner)throws IOException,InterruptedException{
        if(Thread.currentThread().isInterrupted())throw new InterruptedException();
        synchronized(engine.authLock){if(!admin(owner))throw new IOException("Nest sign-in changed.");}
    }
    private String command(String operation)throws Exception{
        try(AdbStream stream=adb.openStream("shell:"+TvInstallShell.withStatus(operation))){
            TvInstallShell.Result result=TvInstallShell.read(stream.openInputStream());
            if(result.exitCode!=0)throw new IOException("The TV could not confirm its device or app information.");
            return result.output;
        }
    }

    private static final class TvPackage {
        final String version;
        final long versionCode;
        final int minSdk;
        File file;
        TvPackage(JSONObject manifest)throws JSONException{
            version=manifest.getString("version");versionCode=manifest.getLong("versionCode");minSdk=manifest.getInt("minSdk");
        }
    }

    private TvPackage download(Engine.Identity owner)throws Exception{
        URI origin=UpdatePolicy.origin(owner.relay);
        HttpURLConnection metadata=DeploymentPackageCache.open(origin.resolve("/download/android-tv/manifest.json"));
        JSONObject manifest;
        try{
            if(metadata.getResponseCode()!=200)throw new IOException("This Nest has no Watcher TV download available.");
            manifest=new JSONObject(new String(Engine.read(metadata.getInputStream(),32768),StandardCharsets.UTF_8));
        }finally{metadata.disconnect();}
        TvPackage pkg=new TvPackage(manifest);
        long length=manifest.getLong("length");
        String hash=manifest.getString("sha256");
        String path="/download/android-tv/"+hash.toUpperCase(java.util.Locale.ROOT)+"/BiRD-Watcher-TV.apk";
        if(manifest.getInt("format")!=1||!PACKAGE.equals(manifest.getString("package"))||pkg.minSdk<29||pkg.versionCode<1||
            length<1||length>UpdatePolicy.LIMIT||!hash.matches("(?i)[0-9a-f]{64}")||!path.equals(manifest.getString("apkUrl")))
            throw new IOException("Nest returned an invalid Watcher TV download.");
        pkg.file=packages.obtain(origin,"perch",origin.resolve(path),length,hash,()->admin(owner));
        PackageInfo archive=context.getPackageManager().getPackageArchiveInfo(pkg.file.getAbsolutePath(),PackageManager.GET_SIGNING_CERTIFICATES);
        if(archive==null||!PACKAGE.equals(archive.packageName)||archive.getLongVersionCode()!=pkg.versionCode||
            archive.signingInfo==null||!matchesPinnedTvSigner(archive.signingInfo.getApkContentsSigners()))
            throw new IOException("The downloaded APK does not match the pinned Watcher TV signing certificate.");
        return pkg;
    }

    private static final String PINNED_TV_SIGNER_SHA256="8c6bd6fae0ccd382c63482663a1514c730c69e66d4e3b1ee72a09a16db27d3ab";
    private static boolean matchesPinnedTvSigner(android.content.pm.Signature[] signers){
        if(signers==null||signers.length==0)return false;
        try{
            java.security.MessageDigest sha=java.security.MessageDigest.getInstance("SHA-256");
            for(android.content.pm.Signature signer:signers){
                byte[] digest=sha.digest(signer.toByteArray());
                StringBuilder hex=new StringBuilder(64);
                for(byte b:digest)hex.append(String.format(java.util.Locale.ROOT,"%02x",b&0xff));
                if(PINNED_TV_SIGNER_SHA256.equals(hex.toString()))return true;
            }
        }catch(Exception ignored){}
        return false;
    }

    private static final class AdbIdentity extends AbsAdbConnectionManager {
        private final KeyPair key;
        private final Certificate certificate;
        AdbIdentity(AuthStore store)throws Exception{
            JSONObject saved=store.load();
            if(saved==null){
                KeyPairGenerator generator=KeyPairGenerator.getInstance("RSA");
                generator.initialize(2048);
                key=generator.generateKeyPair();
                X500Name name=new X500Name("CN=BiRD Watcher phone");
                long now=System.currentTimeMillis();
                certificate=new JcaX509CertificateConverter().getCertificate(new JcaX509v3CertificateBuilder(
                    name,new BigInteger(128,new SecureRandom()),new Date(now-60000),new Date(now+TimeUnit.DAYS.toMillis(3650)),name,key.getPublic())
                    .build(new JcaContentSignerBuilder("SHA256withRSA").build(key.getPrivate())));
                store.saveProtected(Protocol.json("key",Base64.encodeToString(key.getPrivate().getEncoded(),Base64.NO_WRAP),
                    "certificate",Base64.encodeToString(certificate.getEncoded(),Base64.NO_WRAP)));
            }else{
                byte[] cert=Base64.decode(saved.getString("certificate"),Base64.NO_WRAP);
                certificate=CertificateFactory.getInstance("X.509").generateCertificate(new ByteArrayInputStream(cert));
                byte[] encoded=Base64.decode(saved.getString("key"),Base64.NO_WRAP);
                try{key=new KeyPair(certificate.getPublicKey(),KeyFactory.getInstance("RSA").generatePrivate(new PKCS8EncodedKeySpec(encoded)));}
                finally{java.util.Arrays.fill(encoded,(byte)0);}
            }
            setApi(30);setTimeout(10,TimeUnit.SECONDS);setThrowOnUnauthorised(true);
        }
        @Override protected PrivateKey getPrivateKey(){return key.getPrivate();}
        @Override protected Certificate getCertificate(){return certificate;}
        @Override protected String getDeviceName(){return "BiRD Watcher phone";}
    }
}
