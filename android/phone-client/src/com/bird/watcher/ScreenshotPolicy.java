package com.bird.watcher;
import java.util.Locale;

/** Only Android's screenshot folders qualify; a similarly named download does not. */
final class ScreenshotPolicy {
    static boolean accepts(String path){
        String p=path==null?"":path.replace('\\','/').toLowerCase(Locale.ROOT);
        return p.equals("pictures/screenshots/")||p.equals("dcim/screenshots/")||p.equals("screenshots/");
    }
}
