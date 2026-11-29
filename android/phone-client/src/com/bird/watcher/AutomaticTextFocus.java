package com.bird.watcher;

/** Ephemeral host-pixel geometry; independent of video scaling, Android views and input. */
final class AutomaticTextFocus {
    static final long FRESH_MS=750;
    private int connection;
    private String session="";
    private long sequence=-1,desktopGeneration=-1,sampledAt,freshFor=FRESH_MS;
    private ManualPreview.Box desktop,caret;
    private boolean keyboard,manual,centered,adjusted,anchorPending;
    private double offsetX,offsetY;

    synchronized void connect(int epoch){connection=epoch;session="";sequence=-1;desktopGeneration=-1;desktop=caret=null;keyboard=manual=centered=adjusted=anchorPending=false;}
    synchronized void clear(){desktop=caret=null;centered=false;}
    synchronized boolean connection(int epoch){return connection==epoch;}
    synchronized void open(){keyboard=true;manual=centered=adjusted=anchorPending=false;}
    synchronized void close(){keyboard=manual=centered=adjusted=anchorPending=false;}
    synchronized void manual(){manual=true;}
    synchronized void cancelManual(){manual=false;}
    synchronized void resume(ManualPreview preview,ManualPreview.Box allowed,long now){
        if(!keyboard)return;
        manual=false;adjusted=true;anchorPending=true;
        if(availableIn(allowed,now)){
            synchronized(preview){anchor(preview.x(),preview.y());}
        }
    }
    private void anchor(double x,double y){
        offsetX=x-(caret.x+caret.width/2.0);offsetY=y-(caret.y+caret.height/2.0);anchorPending=false;
    }
    synchronized boolean following(){return keyboard&&!manual;}

    synchronized boolean receive(int epoch,String scope,long next,long generation,ManualPreview.Box area,
        ManualPreview.Box target,boolean valid,long requestStarted,long now){
        return receive(epoch,scope,next,generation,area,target,valid,FRESH_MS,requestStarted,now);
    }
    synchronized boolean receive(int epoch,String scope,long next,long generation,ManualPreview.Box area,
        ManualPreview.Box target,boolean valid,long validForMs,long requestStarted,long now){
        if(epoch!=connection||scope==null||scope.isEmpty()||next<0||generation<0||
            (!session.isEmpty()&&!session.equals(scope))||next<=sequence||generation<desktopGeneration)return false;
        session=scope;sequence=next;
        if(generation!=desktopGeneration||!same(desktop,area)){centered=false;caret=null;}
        desktopGeneration=generation;desktop=area;sampledAt=requestStarted;freshFor=Math.max(0,Math.min(FRESH_MS,validForMs));
        caret=valid&&now>=requestStarted&&now-requestStarted<freshFor&&usable(area,target)?target:null;
        if(caret==null)centered=false;
        return true;
    }
    synchronized boolean available(long now){return caret!=null&&now>=sampledAt&&now-sampledAt<freshFor;}
    synchronized boolean availableIn(ManualPreview.Box allowed,long now){return available(now)&&usable(allowed,caret);}
    synchronized long remaining(long now){return available(now)?freshFor-(now-sampledAt):0;}
    synchronized ManualPreview.Box desktop(){return desktop;}
    synchronized boolean apply(ManualPreview preview,ManualPreview.Box allowed,long now){
        synchronized(preview){
            // Use the configured source width, not the old box's possibly clipped
            // right edge. Automatic placement fits the whole preview on screen.
            ManualPreview.Box current=new ManualPreview.Box((int)Math.floor(preview.x()),(int)Math.floor(preview.y()),
                (int)Math.ceil(preview.width()),(int)Math.round(preview.height()));
            ManualPreview.Box planned=plan(current,allowed,now);if(planned==null)return false;
            double dx=planned.x-preview.x(),dy=planned.y-preview.y();
            preview.begin();preview.pan(dx,dy);preview.finish();return true;
        }
    }
    synchronized ManualPreview.Box plan(ManualPreview.Box current,ManualPreview.Box allowed,long now){
        if(!following()||!available(now)||!usable(allowed,caret)||current==null||
            current.width<16||current.height<16||current.width>allowed.width||current.height>allowed.height)return null;
        double x=current.x,y=current.y;
        if(adjusted){
            // With no reliable target at gesture release, the first fresh target
            // anchors the adjusted view. Subsequent caret movement follows it.
            if(anchorPending){anchor(x,y);return null;}
            x=caret.x+caret.width/2.0+offsetX;y=caret.y+caret.height/2.0+offsetY;
        }
        else if(!centered){x=caret.x+caret.width/2.0-current.width/2.0;y=caret.y+caret.height/2.0-current.height/2.0;}
        else{
            double mx=Math.min(current.width*.15,Math.max(0,(current.width-caret.width)/2.0));
            double my=Math.min(current.height*.20,Math.max(0,(current.height-caret.height)/2.0));
            if(caret.x<x+mx)x=caret.x-mx;
            else if((long)caret.x+caret.width>x+current.width-mx)x=(long)caret.x+caret.width-current.width+mx;
            if(caret.y<y+my)y=caret.y-my;
            else if((long)caret.y+caret.height>y+current.height-my)y=(long)caret.y+caret.height-current.height+my;
        }
        centered=true;
        int left=(int)Math.floor(Math.max(allowed.x,Math.min((long)allowed.x+allowed.width-current.width,x)));
        int top=(int)Math.floor(Math.max(allowed.y,Math.min((long)allowed.y+allowed.height-current.height,y)));
        return left==current.x&&top==current.y?null:new ManualPreview.Box(left,top,current.width,current.height);
    }
    private static boolean usable(ManualPreview.Box area,ManualPreview.Box target){
        return area!=null&&target!=null&&area.width>=16&&area.height>=16&&target.width>=1&&target.width<=256&&
            target.height>=2&&target.height<=256&&target.x>=area.x&&target.y>=area.y&&
            (long)target.x+target.width<=(long)area.x+area.width&&(long)target.y+target.height<=(long)area.y+area.height;
    }
    private static boolean same(ManualPreview.Box a,ManualPreview.Box b){return a==b||a!=null&&b!=null&&a.x==b.x&&a.y==b.y&&a.width==b.width&&a.height==b.height;}
}
