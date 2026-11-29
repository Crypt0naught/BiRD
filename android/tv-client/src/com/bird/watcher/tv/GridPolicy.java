package com.bird.watcher.tv;
import java.util.*;
final class GridPolicy {
    static List<String> visible(List<String> tabs,String active,int count){
        if(count!=1&&count!=4&&count!=9)throw new IllegalArgumentException("Unsupported screen layout");
        int index=tabs.indexOf(active);if(index<0)return Collections.emptyList();int start=index/count*count;
        return new ArrayList<>(tabs.subList(start,Math.min(tabs.size(),start+count)));
    }
}
