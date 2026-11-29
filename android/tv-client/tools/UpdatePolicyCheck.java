package com.bird.watcher.tv;
import java.io.*;
import java.net.URI;
import java.nio.charset.StandardCharsets;

final class UpdatePolicyCheck {
    interface Attempt {void run()throws Exception;}
    static int count;
    static void reject(String label,Attempt action)throws Exception{try{action.run();throw new AssertionError(label+" accepted");}catch(IOException expected){count++;System.out.println("PASS rejects "+label);}}
    public static void main(String[] args)throws Exception{
        URI origin=UpdatePolicy.origin("wss://nest.example:8443/relay");String sha="A".repeat(64),path="/download/android-tv/"+sha+"/BiRD-Watcher-TV.apk";
        if(!UpdatePolicy.artifact(origin,1,"com.bird.watcher.tv",6,29,20,sha,path,35).toString().equals("https://nest.example:8443"+path))throw new AssertionError();count++;
        reject("HTTP origin",()->UpdatePolicy.origin("ws://nest.example/relay"));
        reject("embedded credentials",()->UpdatePolicy.origin("wss://user:secret@nest.example/relay"));
        reject("external artifact",()->UpdatePolicy.artifact(origin,1,"com.bird.watcher.tv",6,29,20,sha,"https://elsewhere.example"+path,35));
        reject("protocol-relative artifact",()->UpdatePolicy.artifact(origin,1,"com.bird.watcher.tv",6,29,20,sha,"//elsewhere.example"+path,35));
        reject("path traversal",()->UpdatePolicy.artifact(origin,1,"com.bird.watcher.tv",6,29,20,sha,path+"/../other.apk",35));
        reject("query redirect",()->UpdatePolicy.artifact(origin,1,"com.bird.watcher.tv",6,29,20,sha,path+"?next=x",35));
        reject("wrong package",()->UpdatePolicy.artifact(origin,1,"other.package",6,29,20,sha,path,35));
        reject("future manifest format",()->UpdatePolicy.artifact(origin,2,"com.bird.watcher.tv",6,29,20,sha,path,35));
        reject("unsupported SDK",()->UpdatePolicy.artifact(origin,1,"com.bird.watcher.tv",6,36,20,sha,path,35));
        reject("invalid hash",()->UpdatePolicy.artifact(origin,1,"com.bird.watcher.tv",6,29,20,"xyz",path,35));
        reject("unbounded size",()->UpdatePolicy.artifact(origin,1,"com.bird.watcher.tv",6,29,UpdatePolicy.LIMIT+1,sha,path,35));
        byte[] bytes="abc".getBytes(StandardCharsets.US_ASCII);ByteArrayOutputStream out=new ByteArrayOutputStream();String hash=UpdatePolicy.copy(new ByteArrayInputStream(bytes),out,3);
        if(!hash.equals("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD")||!java.util.Arrays.equals(bytes,out.toByteArray()))throw new AssertionError("content hash");count++;
        reject("truncated APK",()->UpdatePolicy.copy(new ByteArrayInputStream(bytes),new ByteArrayOutputStream(),4));
        reject("oversized APK",()->UpdatePolicy.copy(new ByteArrayInputStream(bytes),new ByteArrayOutputStream(),2));
        System.out.println("PASS "+count+" update integrity checks");
    }
}

