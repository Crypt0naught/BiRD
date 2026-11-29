package com.bird.watcher;

import android.content.Context;
import android.content.SharedPreferences;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;

/** Only manual magnification is saved. No anchor, image, credential or text. */
final class ManualPreviewPreferences {
    private final SharedPreferences preferences;
    ManualPreviewPreferences(Context context){preferences=context.getSharedPreferences("manual-preview-zoom-v1",Context.MODE_PRIVATE);}
    private String key(String relay,String user,String machine){
        try{byte[] hash=MessageDigest.getInstance("SHA-256").digest((relay+"\n"+user+"\n"+machine).getBytes(StandardCharsets.UTF_8));StringBuilder key=new StringBuilder("height-");for(byte value:hash)key.append(String.format(java.util.Locale.ROOT,"%02x",value&255));return key.toString();}catch(Exception error){throw new IllegalStateException("Preview settings unavailable",error);}
    }
    double load(String relay,String user,String machine){return preferences.getFloat(key(relay,user,machine),ManualPreview.DEFAULT_HEIGHT);}
    void save(String relay,String user,String machine,double height){preferences.edit().putFloat(key(relay,user,machine),(float)height).apply();}
}
