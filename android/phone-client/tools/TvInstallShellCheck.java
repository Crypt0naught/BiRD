package com.bird.watcher;

import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;

public final class TvInstallShellCheck {
    public static void main(String[] args)throws IOException{
        TvInstallShell.Result install=TvInstallShell.read(withoutEof("Success\n\nBiRD ADB status: 0\n"));
        if(install.exitCode!=0||!"Success".equals(install.output.trim()))throw new AssertionError("Install result");
        TvInstallShell.Result verify=TvInstallShell.read(withoutEof("package:com.bird.watcher.tv versionCode:27\r\n\r\nBiRD ADB status: 0\r\n"));
        if(verify.exitCode!=0||!"package:com.bird.watcher.tv versionCode:27".equals(verify.output.trim()))
            throw new AssertionError("Installed package verification");
        TvInstallShell.Result declined=TvInstallShell.read(withoutEof("Failure [INSTALL_FAILED]\n\nBiRD ADB status: 1\n"));
        if(declined.exitCode!=1)throw new AssertionError("Nonzero command status");
        try{
            TvInstallShell.read(new ByteArrayInputStream("Success\n".getBytes(StandardCharsets.UTF_8)));
            throw new AssertionError("Missing status was treated as success");
        }catch(IOException expected){
            if(!expected.getMessage().contains("before confirming"))throw expected;
        }
        System.out.println("TV shell results finish without EOF and reject an unconfirmed install.");
    }

    private static InputStream withoutEof(String response){
        byte[] bytes=response.getBytes(StandardCharsets.UTF_8);
        return new InputStream(){
            private int offset;
            @Override public int read(){
                if(offset==bytes.length)throw new AssertionError("Tried to read past the response");
                return bytes[offset++]&255;
            }
            @Override public int read(byte[] buffer,int start,int length){
                if(offset==bytes.length)throw new AssertionError("Tried to read past the response");
                int count=Math.min(3,Math.min(length,bytes.length-offset));
                System.arraycopy(bytes,offset,buffer,start,count);
                offset+=count;
                return count;
            }
        };
    }
}
