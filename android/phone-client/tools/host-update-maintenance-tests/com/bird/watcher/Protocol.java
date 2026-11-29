package com.bird.watcher;
import org.json.JSONObject;
/** Test bridge only: typed messages and remote failures, with no transport. */
final class Protocol {
 static final class RemoteFailure extends java.io.IOException {RemoteFailure(String message){super(message);}}
 static JSONObject json(Object... fields){JSONObject value=new JSONObject();for(int i=0;i<fields.length;i+=2)value.put((String)fields[i],fields[i+1]);return value;}
}
