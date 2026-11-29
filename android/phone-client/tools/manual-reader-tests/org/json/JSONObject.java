package org.json;

import java.util.LinkedHashMap;
import java.util.Map;

/** Test-only typed JSON object interface. Production metadata parsing is not reimplemented. */
public final class JSONObject {
    private final Map<String,Object> values=new LinkedHashMap<String,Object>();
    public JSONObject put(String name,Object value){values.put(name,value);return this;}
    public Object get(String name){if(!values.containsKey(name))throw new JSONException("Missing fixture field");return values.get(name);}
    public int getInt(String name){Object value=get(name);if(!(value instanceof Number))throw new JSONException("Invalid fixture number");return ((Number)value).intValue();}
    public String getString(String name){Object value=get(name);if(!(value instanceof String))throw new JSONException("Invalid fixture string");return (String)value;}
    public int optInt(String name){Object value=values.get(name);return value instanceof Number?((Number)value).intValue():0;}
    public String optString(String name){Object value=values.get(name);return value instanceof String?(String)value:"";}
    public boolean optBoolean(String name){return Boolean.TRUE.equals(values.get(name));}
}
