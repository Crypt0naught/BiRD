package android.content;
public interface SharedPreferences {float getFloat(String key,float fallback);Editor edit();interface Editor{Editor putFloat(String key,float value);void apply();}}
