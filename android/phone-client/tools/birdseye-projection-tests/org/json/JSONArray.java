package org.json;
import java.util.ArrayList;
import java.util.List;
public final class JSONArray {
 private final List<Object> values=new ArrayList<>();
 public JSONArray put(Object value){values.add(value);return this;}
 public int length(){return values.size();}
 public JSONObject optJSONObject(int index){return values.get(index) instanceof JSONObject?(JSONObject)values.get(index):null;}
 public String toString(){return values.toString();}
}
