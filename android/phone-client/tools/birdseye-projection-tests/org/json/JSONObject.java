package org.json;
import java.util.LinkedHashMap;
import java.util.Map;
/** Test-only typed object shim; no wire parsing or serialization is claimed. */
public final class JSONObject {
 public static final Object NULL=new Object(){public String toString(){return "null";}};
 private final Map<String,Object> values=new LinkedHashMap<>();
 public JSONObject put(String key,Object value){if(value==null)values.remove(key);else values.put(key,value);return this;}
 public boolean has(String key){return values.containsKey(key);}
 public Object opt(String key){return values.get(key);}
 public Object remove(String key){return values.remove(key);}
 public boolean isNull(String key){return !has(key)||opt(key)==NULL;}
 public JSONObject optJSONObject(String key){return opt(key) instanceof JSONObject?(JSONObject)opt(key):null;}
 public boolean optBoolean(String key){return Boolean.TRUE.equals(opt(key));}
 public JSONArray optJSONArray(String key){return opt(key) instanceof JSONArray?(JSONArray)opt(key):null;}
 public String optString(String key){return opt(key) instanceof String?(String)opt(key):"";}
 public long number(String key){return ((Number)opt(key)).longValue();}
 public String toString(){return values.toString();}
}
