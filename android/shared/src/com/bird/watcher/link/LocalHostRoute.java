package com.bird.watcher.link;

import android.content.Context;
import android.net.ConnectivityManager;
import android.net.InetAddresses;
import android.net.LinkAddress;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;
import java.net.*;
import java.util.*;
import org.json.*;

/** Resolves direct LAN host candidates matching active non-VPN interfaces on Phone and Perch TV. */
public final class LocalHostRoute {
    private static volatile Context appContext;
    private LocalHostRoute(){}

    public static void init(Context context){
        appContext=context==null?null:context.getApplicationContext();
    }

    private static final class LocalSubnet {
        final InetAddress address;
        final int prefix;
        LocalSubnet(InetAddress address,int prefix){this.address=address;this.prefix=prefix;}
    }

    private static List<LocalSubnet> localSubnets(){
        List<LocalSubnet> local=new ArrayList<>();
        Set<String> seen=new HashSet<>();
        Context ctx=appContext;
        if(ctx!=null){
            try{
                ConnectivityManager cm=(ConnectivityManager)ctx.getSystemService(Context.CONNECTIVITY_SERVICE);
                if(cm!=null){
                    List<Network> networks=new ArrayList<>();
                    Network active=cm.getActiveNetwork();
                    if(active!=null)networks.add(active);
                    Network[] all=cm.getAllNetworks();
                    if(all!=null)for(Network n:all)if(n!=null&&!networks.contains(n))networks.add(n);
                    for(Network n:networks){
                        NetworkCapabilities caps=cm.getNetworkCapabilities(n);
                        if(caps!=null&&caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN))continue;
                        LinkProperties lp=cm.getLinkProperties(n);
                        if(lp==null)continue;
                        for(LinkAddress link:lp.getLinkAddresses()){
                            InetAddress addr=link.getAddress();
                            int prefix=link.getPrefixLength();
                            if(usable(addr)&&prefix>0&&prefix<=addr.getAddress().length*8){
                                String key=addr.getHostAddress()+"/"+prefix;
                                if(seen.add(key))local.add(new LocalSubnet(addr,prefix));
                            }
                        }
                    }
                }
            }catch(Throwable ignored){}
        }
        try{
            Enumeration<NetworkInterface> ifaces=NetworkInterface.getNetworkInterfaces();
            if(ifaces!=null){
                for(NetworkInterface network:Collections.list(ifaces)){
                    if(!network.isUp()||network.isLoopback()||network.isVirtual())continue;
                    String name=network.getName()==null?"":network.getName().toLowerCase(Locale.ROOT);
                    if(name.startsWith("tun")||name.startsWith("wg")||name.startsWith("ppp"))continue;
                    for(InterfaceAddress link:network.getInterfaceAddresses()){
                        InetAddress addr=link.getAddress();
                        int prefix=link.getNetworkPrefixLength();
                        if(usable(addr)&&prefix>0&&prefix<=addr.getAddress().length*8){
                            String key=addr.getHostAddress()+"/"+prefix;
                            if(seen.add(key))local.add(new LocalSubnet(addr,prefix));
                        }
                    }
                }
            }
        }catch(SocketException|IllegalArgumentException unavailable){}
        return local;
    }

    public static String describeLocalSubnets(){
        List<LocalSubnet> local=localSubnets();
        if(local.isEmpty())return "none";
        StringBuilder sb=new StringBuilder();
        for(int i=0;i<local.size();i++){
            if(i>0)sb.append(',');
            sb.append(local.get(i).address.getHostAddress()).append('/').append(local.get(i).prefix);
        }
        return sb.toString();
    }

    public static List<InetAddress> candidates(JSONArray hints){
        Set<InetAddress> result=new LinkedHashSet<>();
        if(hints==null||hints.length()==0)return new ArrayList<>();
        try{
            List<LocalSubnet> local=localSubnets();
            for(int i=0;i<Math.min(32,hints.length())&&result.size()<4;i++){
                JSONObject entry=hints.optJSONObject(i);
                if(entry==null)continue;
                String address=entry.optString("address");
                if(!InetAddresses.isNumericAddress(address))continue;
                InetAddress peer=InetAddresses.parseNumericAddress(address);
                int prefix=entry.optInt("prefixLength");
                for(LocalSubnet link:local){
                    if(contains(link.address,peer,link.prefix)&&contains(peer,link.address,prefix)){
                        result.add(peer);break;
                    }
                }
            }
        }catch(IllegalArgumentException unavailable){}
        return new ArrayList<>(result);
    }

    public static boolean contains(InetAddress network,InetAddress peer,int prefix){
        if(!usable(network)||!usable(peer))return false;
        byte[] left=network.getAddress(),right=peer.getAddress();
        if(left.length!=right.length||prefix<=0||prefix>right.length*8)return false;
        int whole=prefix/8,bits=prefix%8;
        for(int i=0;i<whole;i++)if(left[i]!=right[i])return false;
        if(bits!=0&&((left[whole]^right[whole])&(255<<(8-bits)))!=0)return false;
        if(right.length==4&&prefix<31){
            int hostMask=-1>>>prefix, host=0;
            for(byte value:right)host=(host<<8)|(value&255);
            host&=hostMask;
            if(host==0||host==hostMask)return false;
        }
        return true;
    }

    private static boolean usable(InetAddress ip){
        return ip!=null&&!ip.isAnyLocalAddress()&&!ip.isLoopbackAddress()&&!ip.isLinkLocalAddress()&&!ip.isMulticastAddress();
    }
}
