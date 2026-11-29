package com.bird.watcher;

import org.json.JSONObject;

/** Strict optional metadata decoder. Missing/unknown state fails closed to manual fallback. */
final class TextFocusMetadata {
    static boolean receive(AutomaticTextFocus focus,int epoch,JSONObject metadata,long requestStarted,long now){
        synchronized(focus){
            if(!focus.connection(epoch))return false;
            try{
                if(metadata==null||integer(metadata,"version")!=1)throw new IllegalArgumentException();
                Object name=metadata.opt("session");
                if(!(name instanceof String)||!((String)name).matches("[A-Za-z0-9-]{1,64}"))throw new IllegalArgumentException();
                long sequence=integer(metadata,"sequence"),generation=integer(metadata,"desktopGeneration");
                if(sequence<0||generation<0)throw new IllegalArgumentException();
                // Older Hosts can claim UIA editability without verifying it.
                // Current Hosts validate the target before it crosses the native bridge.
                boolean verified = metadata.has("verifiedEditableCaret")
                    ? Boolean.TRUE.equals(metadata.opt("verifiedEditableCaret"))
                    : "win32".equals(metadata.opt("source"));
                boolean valid = verified
                    && Boolean.TRUE.equals(metadata.opt("focusedEditable"))
                    && Boolean.TRUE.equals(metadata.opt("caretValid"));
                ManualPreview.Box desktop=rectangle(metadata.optJSONObject("desktop"));
                ManualPreview.Box caret=valid?rectangle(metadata.optJSONObject("caret")):null;
                return focus.receive(epoch,(String)name,sequence,generation,desktop,caret,valid,
                    integer(metadata,"validForMs"),requestStarted,now);
            }catch(IllegalArgumentException failure){focus.clear();return false;}
        }
    }
    private static ManualPreview.Box rectangle(JSONObject value){
        if(value==null)throw new IllegalArgumentException();
        long x=integer(value,"x"),y=integer(value,"y"),width=integer(value,"width"),height=integer(value,"height");
        if(x<Integer.MIN_VALUE||x>Integer.MAX_VALUE||y<Integer.MIN_VALUE||y>Integer.MAX_VALUE||
            width<0||width>Integer.MAX_VALUE||height<0||height>Integer.MAX_VALUE||
            x+width>Integer.MAX_VALUE||y+height>Integer.MAX_VALUE)throw new IllegalArgumentException();
        return new ManualPreview.Box((int)x,(int)y,(int)width,(int)height);
    }
    private static long integer(JSONObject object,String name){
        Object value=object.opt(name);if(!(value instanceof Number))throw new IllegalArgumentException();
        if(value instanceof Integer||value instanceof Long)return ((Number)value).longValue();
        double number=((Number)value).doubleValue();
        if(!Double.isFinite(number)||Math.rint(number)!=number||Math.abs(number)>9007199254740991d)throw new IllegalArgumentException();
        return (long)number;
    }
}
