package com.bird.watcher;
import java.util.*;

/** New screenshots can finish saving in any order; an unrelated pending photo must not block them. */
final class ScreenshotCursor {
    long baseline,lastQueued;
    final Map<Long,Long> pending=new LinkedHashMap<>();
    ScreenshotCursor(long baseline){this.baseline=baseline;}
    boolean observe(long id,boolean screenshot,boolean ready,long now){
        if(id<=baseline&&!pending.containsKey(id))return false;
        baseline=Math.max(baseline,id);
        if(!screenshot){pending.remove(id);return false;}
        if(ready){pending.remove(id);if(id<=lastQueued)return false;lastQueued=id;return true;}
        if(pending.size()<128)pending.putIfAbsent(id,now);
        return false;
    }
    List<Long> pendingIds(){return new ArrayList<>(pending.keySet());}
    int expire(long now){int before=pending.size();pending.entrySet().removeIf(entry->now-entry.getValue()>60000);return before-pending.size();}
}
