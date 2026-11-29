package com.bird.watcher;

/** Mirrors BrdUpdateState's existing numeric wire values; older string peers are accepted too. */
final class HostUpdatePolicy {
    static boolean available(Object state){return state instanceof Number?((Number)state).doubleValue()==4:"available".equalsIgnoreCase(String.valueOf(state));}
    static boolean notChecked(Object state){return state==null||state instanceof Number&&((Number)state).doubleValue()==0||"notchecked".equalsIgnoreCase(String.valueOf(state));}
    static boolean unknownVersion(String version){return version==null||version.trim().isEmpty()||version.equalsIgnoreCase("unknown")||version.equalsIgnoreCase("not reported");}
}
