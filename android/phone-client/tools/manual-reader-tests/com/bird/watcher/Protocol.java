package com.bird.watcher;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.Closeable;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.util.ArrayDeque;
import java.util.IdentityHashMap;
import java.util.Map;
import org.json.JSONObject;

/** Test-only protocol transport. No sockets, endpoints, credentials or Android calls. */
final class Protocol implements Closeable {
    static Protocol next;
    private static final Map<DataInputStream,Protocol> streams=new IdentityHashMap<DataInputStream,Protocol>();
    final DataInputStream in;final DataOutputStream out;
    final ByteArrayOutputStream acknowledgments=new ByteArrayOutputStream();
    final ArrayDeque<JSONObject> formats=new ArrayDeque<JSONObject>();
    JSONObject hello=json("typingManualPreview",1,"codec","png"),request;
    boolean closed;
    Protocol(byte[] input,JSONObject...metadata){in=new DataInputStream(new ByteArrayInputStream(input));out=new DataOutputStream(acknowledgments);for(JSONObject format:metadata)formats.add(format);streams.put(in,this);}
    static Protocol open(JSONObject ignored)throws Exception{if(next==null)throw new EOFException();Protocol result=next;next=null;return result;}
    static Protocol open(JSONObject endpoint,boolean audio)throws Exception{return open(endpoint);}
    JSONObject call(JSONObject request){this.request=request;return hello;}
    static JSONObject readJson(DataInputStream input)throws Exception{Protocol owner=streams.get(input);if(owner==null||owner.formats.isEmpty())throw new EOFException();return owner.formats.remove();}
    static JSONObject json(Object...pairs){JSONObject result=new JSONObject();for(int i=0;i<pairs.length;i+=2)result.put((String)pairs[i],pairs[i+1]);return result;}
    public void close(){closed=true;streams.remove(in);}
}
