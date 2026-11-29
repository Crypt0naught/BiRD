package com.bird.watcher;

import android.content.Context;
import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.Locale;
import java.util.function.BooleanSupplier;

/** Private, verified downloads shared by the phone's deployment flows. */
final class DeploymentPackageCache {
    private final File root;
    DeploymentPackageCache(Context context){root=new File(context.getFilesDir(),"deployment-packages");}

    File obtain(URI origin,String component,URI uri,long length,String sha,BooleanSupplier current)throws Exception{
        if(!"https".equals(uri.getScheme())||!origin.getHost().equals(uri.getHost())||origin.getPort()!=uri.getPort()||
            uri.getUserInfo()!=null||uri.getQuery()!=null||uri.getFragment()!=null||
            !component.matches("[a-z]+")||!sha.matches("(?i)[a-f0-9]{64}")||length<=0||length>UpdatePolicy.LIMIT)
            throw new IOException("Nest returned an invalid deployment package.");
        String nestKey=digest(new ByteArrayInputStream(origin.toString().getBytes(StandardCharsets.UTF_8)),128*1024);
        File folder=new File(new File(root,nestKey),component);
        if(!folder.isDirectory()&&!folder.mkdirs())throw new IOException("Could not store deployment packages on this phone.");
        String extension="perch".equals(component)?".apk":".exe";
        File packageFile=new File(folder,sha.toUpperCase(Locale.ROOT)+extension);
        if(matches(packageFile,length,sha))return packageFile;
        File partial=File.createTempFile("download-", ".pending",folder);
        try{
            HttpURLConnection response=open(uri);
            try{
                if(response.getResponseCode()!=200)throw new IOException("Could not download the deployment package.");
                try(InputStream input=response.getInputStream();OutputStream output=new FileOutputStream(partial)){
                    if(!UpdatePolicy.copy(input,output,length).equalsIgnoreCase(sha))
                        throw new IOException("The downloaded package did not match Nest.");
                }
            }finally{response.disconnect();}
            if(!current.getAsBoolean())throw new IOException("Nest sign-in changed during download.");
            Files.move(partial.toPath(),packageFile.toPath(),StandardCopyOption.ATOMIC_MOVE,StandardCopyOption.REPLACE_EXISTING);
            File[] older=folder.listFiles((directory,name)->name.matches("[A-F0-9]{64}\\.(apk|exe)"));
            if(older!=null)for(File file:older)if(!file.equals(packageFile))file.delete();
            return packageFile;
        }finally{partial.delete();}
    }

    private static boolean matches(File file,long length,String sha)throws Exception{
        if(!file.isFile()||file.length()!=length)return false;
        try(InputStream input=new FileInputStream(file)){return digest(input,length).equalsIgnoreCase(sha);}
        catch(IOException damaged){return false;}
    }

    private static String digest(InputStream input,long maximum)throws Exception{
        MessageDigest hash=MessageDigest.getInstance("SHA-256");
        byte[] buffer=new byte[32768];long count=0;int read;
        while((read=input.read(buffer))>=0){
            count+=read;if(count>maximum)throw new IOException("Deployment package exceeded its expected size.");
            hash.update(buffer,0,read);
        }
        return Protocol.hex(hash.digest());
    }

    static HttpURLConnection open(URI uri)throws IOException{
        HttpURLConnection request=(HttpURLConnection)uri.toURL().openConnection();
        request.setInstanceFollowRedirects(false);request.setConnectTimeout(8000);request.setReadTimeout(15000);
        request.setRequestProperty("Accept-Encoding","identity");
        return request;
    }
}
