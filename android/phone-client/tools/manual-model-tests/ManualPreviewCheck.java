package com.bird.watcher;
import android.content.*;
import java.util.*;
import java.nio.file.*;

public final class ManualPreviewCheck {
    static int checks;
    static void check(boolean value,String name){if(!value)throw new AssertionError(name);checks++;System.out.println("PASS "+name);}
    static void near(double a,double b,String name){check(Math.abs(a-b)<.0001,name);}
    static final class MemoryPreferences implements SharedPreferences {
        final Map<String,Float> values=new TreeMap<>();
        public float getFloat(String key,float fallback){return values.containsKey(key)?values.get(key):fallback;}
        public Editor edit(){return new Editor(){public Editor putFloat(String key,float value){values.put(key,value);return this;}public void apply(){}};}
    }
    static final class MemoryContext extends Context {
        final MemoryPreferences prefs=new MemoryPreferences();
        public SharedPreferences getSharedPreferences(String name,int mode){if(!"manual-preview-zoom-v1".equals(name)||mode!=MODE_PRIVATE)throw new AssertionError("Unexpected preferences");return prefs;}
    }
    public static void main(String[] args)throws Exception{
        ManualPreview view=new ManualPreview();view.bounds(-1920,-200,3840,1280);view.aspect(8);
        near(view.height(),64,"First connection uses the standard 64 desktop-pixel zoom");
        view.acceptedClick(100,200);ManualPreview.Box initial=view.box();
        check(initial.x==50&&initial.y==168&&initial.width==512&&initial.height==64,"Acknowledged click leaves 50 desktop pixels before the cursor, vertically centered");
        view.zoom(1.1);double zoom=view.savedHeight();near(zoom,64/1.1,"Plus magnifies the cached view by changing local source height");
        view.acceptedClick(200,300);near(view.savedHeight(),zoom,"A new acknowledged click preserves the chosen zoom");check(view.box().x==150,"A new click preserves the same 50 desktop-pixel inset at the saved zoom");
        double x=view.x(),y=view.y();view.begin();view.pan(35,-20);near(view.x(),x+35,"Dragging pans the local horizontal view");near(view.y(),y-20,"Dragging pans the local vertical view");view.cancel();near(view.x(),x,"Cancel restores the view before the drag");near(view.y(),y,"Cancel restores its vertical position");check(!view.finish(),"Cancel prevents a later release from committing");
        view.begin();view.pan(12,8);check(view.finish(),"The first joystick release commits one selection");check(!view.finish(),"A duplicate pointer-up cannot commit a second selection");near(view.savedHeight(),zoom,"Panning never changes the saved magnification");
        view.begin();check(view.finish(),"A center tap without movement commits the desired local view");check(!view.finish(),"A center-tap duplicate release is ignored");
        view.acceptedClick(99999,99999);ManualPreview.Box edge=view.box();check(edge.x+edge.width<=1920&&edge.y+edge.height<=1080,"Right and bottom edge selections stay within the desktop");view.acceptedClick(-99999,-99999);check(view.box().x==-1920&&view.box().y==-200,"Negative global desktop origins are retained and clamped");
        ManualPreview right=new ManualPreview();right.bounds(0,0,1920,1080);right.aspect(8);right.acceptedClick(1800,400);check(right.box().x==1750&&right.box().width==170,"A right-edge click retains its 50-pixel inset and clips capture width");
        right.acceptedClick(1919,400);check(right.box().x==1869&&right.box().width==51,"The final desktop pixel still has 50 source pixels of left context");
        right.acceptedClick(20,400);check(right.box().x==0&&right.box().y==368,"Near the left desktop edge the inset clamps without changing vertical focus");
        ManualPreview negative=new ManualPreview();negative.bounds(-1920,-200,1920,1080);negative.aspect(8);negative.acceptedClick(-1900,100);check(negative.box().x==-1920,"The inset clamps correctly on a monitor with a negative origin");
        negative.acceptedClick(-1000,100);check(negative.box().x==-1050,"Negative desktop coordinates retain the exact source-pixel inset");
        ManualPreview narrow=new ManualPreview();narrow.bounds(0,0,1920,1080);narrow.restore(16);narrow.aspect(1);narrow.acceptedClick(800,400);ManualPreview.Box narrowBox=narrow.box();check(narrowBox.x<=800&&800<narrowBox.x+narrowBox.width,"An extremely narrow source region caps the inset so the clicked point remains visible");
        ManualPreview odd=new ManualPreview();odd.restore(49);odd.aspect(321d/49);odd.bounds(-1000,-100,1919,511);odd.acceptedClick(-900,100);check(odd.box().width==321&&odd.box().height==49,"Native odd ROI dimensions are not rounded to encoder alignment");
        ManualPreview restored=new ManualPreview();restored.restore(256);restored.aspect(4);restored.bounds(0,0,1920,1080);near(restored.savedHeight(),256,"Restoring before layout does not destroy a saved zoom");near(restored.height(),256,"The saved zoom becomes effective once layout permits it");
        restored.restore(512);restored.aspect(8);check(restored.box().width<=1920,"Zoom-out respects the PNG source width limit");near(restored.savedHeight(),512,"Temporary viewport clamps do not overwrite saved zoom");restored.aspect(2);near(restored.height(),512,"The desired zoom is restored when the viewport widens");
        double before=restored.savedHeight();restored.zoom(Double.NaN);restored.zoom(100);near(restored.savedHeight(),before,"Invalid zoom factors cannot change saved state");
        MemoryContext context=new MemoryContext();ManualPreviewPreferences settings=new ManualPreviewPreferences(context);
        near(settings.load("fixture-relay","fixture-user","machine-a"),64,"Unknown machine has the standard first-use zoom");
        settings.save("fixture-relay","fixture-user","machine-a",64/1.1);settings.save("fixture-relay","fixture-user","machine-b",80);
        near(settings.load("fixture-relay","fixture-user","machine-a"),64/1.1,"Saved magnification restores for the same machine");near(settings.load("fixture-relay","fixture-user","machine-b"),80,"A second machine retains its independent zoom");near(settings.load("fixture-relay","another-user","machine-a"),64,"Saved magnification does not leak across account connections");
        check(context.prefs.values.size()==2&&context.prefs.values.keySet().stream().allMatch(k->k.matches("height-[0-9a-f]{64}")),"Preferences contain only hashed connection keys and numeric crop heights");
        if(args.length>0){StringBuilder json=new StringBuilder("{\n  \"fixtureOnly\": true,\n  \"values\": {");boolean first=true;for(Map.Entry<String,Float> item:context.prefs.values.entrySet()){json.append(first?"\n":",\n").append("    \"").append(item.getKey()).append("\": ").append(item.getValue());first=false;}json.append("\n  }\n}\n");Files.write(Paths.get(args[0]),json.toString().getBytes("UTF-8"));}
        System.out.println("{\"selfTestPassed\":true,\"checks\":"+checks+",\"deviceContacted\":false,\"remoteInputSent\":false}");
    }
}
