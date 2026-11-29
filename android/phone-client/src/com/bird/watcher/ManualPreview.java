package com.bird.watcher;

/** Manual source-desktop view. No caret detection and no remote input. */
final class ManualPreview {
    static final int DEFAULT_HEIGHT=64,MIN_HEIGHT=16,MAX_HEIGHT=512,MAX_WIDTH=1920,CLICK_INSET=50;
    static final class Box {final int x,y,width,height;Box(int x,int y,int w,int h){this.x=x;this.y=y;width=w;height=h;}}
    static final class View {final double x,y,height;View(double x,double y,double h){this.x=x;this.y=y;height=h;}}
    private int left,top,desktopWidth=1920,desktopHeight=1080;
    private double aspect=12,height=DEFAULT_HEIGHT,x,y,startX,startY;
    private boolean anchored,dragging;
    synchronized void restore(double savedHeight){height=boundedHeight(savedHeight);clamp();}
    synchronized double savedHeight(){return height;}
    synchronized double height(){return effectiveHeight();}
    synchronized double x(){return x;}
    synchronized double y(){return y;}
    synchronized View view(){return new View(x,y,effectiveHeight());}
    synchronized double width(){return Math.min(MAX_WIDTH,Math.min(desktopWidth,effectiveHeight()*aspect));}
    synchronized void bounds(int x,int y,int width,int height){
        if(width<16||height<16)return;
        left=x;top=y;desktopWidth=width;desktopHeight=height;
        if(!anchored){this.x=left;this.y=top+(desktopHeight-effectiveHeight())/2;}
        clamp();
    }
    synchronized void aspect(double value){if(Double.isFinite(value)&&value>=1&&value<=128){aspect=value;clamp();}}
    synchronized void acceptedClick(int clickX,int clickY){anchored=true;dragging=false;x=(double)clickX-Math.min(CLICK_INSET,Math.max(0,width()-1));y=clickY-effectiveHeight()/2;clamp();}
    synchronized void zoom(double factor){
        if(!Double.isFinite(factor)||factor<.5||factor>2)return;
        double center=y+effectiveHeight()/2;height=boundedHeight(effectiveHeight()/factor);y=center-effectiveHeight()/2;dragging=false;clamp();
    }
    synchronized void begin(){startX=x;startY=y;dragging=true;anchored=true;}
    synchronized void pan(double dx,double dy){if(!dragging||!Double.isFinite(dx)||!Double.isFinite(dy))return;x=startX+dx;y=startY+dy;clamp();}
    synchronized boolean finish(){boolean changed=dragging;dragging=false;return changed;}
    synchronized void cancel(){if(dragging){x=startX;y=startY;dragging=false;clamp();}}
    synchronized Box box(){
        int h=Math.max(16,(int)Math.round(effectiveHeight())),sourceX=(int)Math.max(left,Math.min(left+desktopWidth-MIN_HEIGHT,Math.floor(x)));
        int w=Math.max(16,Math.min((int)Math.ceil(width()),left+desktopWidth-sourceX));
        return new Box(sourceX,(int)Math.max(top,Math.min(top+desktopHeight-h,Math.floor(y))),w,h);
    }
    private double boundedHeight(double value){return Math.max(MIN_HEIGHT,Math.min(MAX_HEIGHT,Double.isFinite(value)?value:DEFAULT_HEIGHT));}
    private double effectiveHeight(){return Math.max(MIN_HEIGHT,Math.min(height,Math.min(desktopHeight,Math.min(MAX_WIDTH,desktopWidth)/aspect)));}
    private void clamp(){x=Math.max(left,Math.min(left+desktopWidth-MIN_HEIGHT,x));y=Math.max(top,Math.min(top+desktopHeight-effectiveHeight(),y));}
}
