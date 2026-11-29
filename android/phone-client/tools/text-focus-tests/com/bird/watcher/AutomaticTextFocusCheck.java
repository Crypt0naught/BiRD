package com.bird.watcher;

final class AutomaticTextFocusCheck {
    static int checks;
    static void check(boolean value,String name){if(!value)throw new AssertionError(name);checks++;System.out.println("PASS "+name);}
    static ManualPreview.Box box(int x,int y,int w,int h){return new ManualPreview.Box(x,y,w,h);}
    public static void main(String[] args){
        AutomaticTextFocus f=new AutomaticTextFocus();f.connect(4);
        ManualPreview.Box desktop=box(-1920,-200,3840,1280),caret=box(-800,100,1,20),view=box(-1000,0,600,100);
        check(!f.available(100),"new connection has no focus availability");
        check(f.receive(4,"session-A",1,2,desktop,caret,true,100,150)&&f.available(150),"fresh verified host coordinates light availability");
        check(f.plan(view,desktop,150)==null,"focus alone never opens keyboard or moves preview");
        f.open();ManualPreview.Box initial=f.plan(view,desktop,150);
        check(initial!=null&&initial.x==-1100&&initial.y==60,"keyboard opening centers physical caret with negative monitor origin");
        check(f.plan(initial,desktop,160)==null,"stationary caret does not oscillate");
        check(f.receive(4,"session-A",2,2,desktop,box(-790,100,1,20),true,160,170)&&f.plan(initial,desktop,170)==null,"normal typing within safe region does not recenter");
        f.receive(4,"session-A",3,2,desktop,box(-500,140,1,20),true,180,190);
        ManualPreview.Box followed=f.plan(initial,desktop,190);
        check(followed!=null&&followed.x>initial.x&&followed.y>initial.y,"wrapping and movement outside safe region move minimally");
        f.manual();f.receive(4,"session-A",4,2,desktop,box(500,500,1,20),true,200,210);
        check(f.plan(followed,desktop,210)==null&&!f.following(),"manual pan or zoom suspends following");
        f.close();f.open();check(f.plan(followed,desktop,210)!=null,"explicit keyboard reopen resumes automatic focus");
        check(!f.receive(4,"session-A",3,2,desktop,caret,true,220,230),"out-of-order sequence is ignored");
        check(!f.receive(3,"session-A",99,2,desktop,caret,true,220,230),"obsolete connection cannot reposition current preview");
        check(!f.receive(4,"session-B",99,2,desktop,caret,true,220,230),"unexpected server scope cannot replace current scope");
        check(!f.receive(4,"session-A",99,1,desktop,caret,true,220,230),"older desktop generation is ignored");
        f.receive(4,"session-A",5,2,desktop,caret,true,230,1000);
        check(!f.available(1000),"network delay consumes freshness budget");
        f.receive(4,"session-A",6,2,desktop,caret,true,1100,1101);
        check(f.available(1849)&&!f.available(1850),"silent connection stalls expire indicator locally");
        f.receive(4,"session-A",7,2,desktop,null,false,1900,1901);
        check(!f.available(1901)&&f.plan(view,desktop,1901)==null,"focus loss retains last manual region without fabricated precision");
        f.receive(4,"session-A",8,3,desktop,box(-1900,-150,1,20),true,2000,2001);
        ManualPreview.Box edge=f.plan(view,desktop,2001);
        check(edge!=null&&edge.x==-1920&&edge.y==-190,"first target after desktop change clamps to actual bounds");
        check(f.plan(view,box(0,0,1920,1080),2001)==null,"caret outside selected monitor never moves that preview");
        check(!f.availableIn(box(0,0,1920,1080),2001)&&f.availableIn(desktop,2001),"availability promises caret targeting only within the selected capture bounds");
        f.receive(4,"session-A",9,3,desktop,box(Integer.MAX_VALUE,100,10,20),true,2100,2101);
        check(!f.available(2101),"overflowing or off-desktop geometry is rejected");
        f.connect(5);check(!f.available(2101)&&!f.following(),"reconnect clears focus and automatic motion");
        check(f.receive(5,"session-B",1,0,desktop,caret,true,2200,2201),"new connection accepts its own fresh scope");
        f.receive(5,"session-B",2,0,desktop,caret,true,100,2300,2350);
        check(f.available(2399)&&!f.available(2400),"host remaining cache age is not renewed by network receipt");
        f.clear();check(!f.available(2201),"background or control boundary can clear ephemeral state");
        ManualPreview preview=new ManualPreview();preview.bounds(-1920,-200,3840,1280);preview.aspect(12);preview.restore(32);preview.acceptedClick(1900,100);
        f.receive(5,"session-B",3,0,desktop,caret,true,2500,2501);f.open();
        check(f.apply(preview,desktop,2501)&&preview.box().x<=caret.x&&preview.box().x+preview.box().width>=caret.x+caret.width,
            "production manual preview adapter moves to caret from a clipped last-click region");
        check(preview.height()==32&&preview.box().width==384,"automatic focus preserves the saved manual zoom and full preview width");
        check(!f.apply(preview,desktop,2502)&&f.remaining(2502)==748,"stable preview remains still with an expiring UI freshness budget");
        double lastX=preview.x(),lastY=preview.y();f.manual();f.receive(5,"session-B",4,0,desktop,box(1000,600,1,20),true,2600,2601);
        check(!f.apply(preview,desktop,2601)&&preview.x()==lastX&&preview.y()==lastY,"manual adapter respects user authority after new metadata");
        adjustedTracking();
        System.out.println("Automatic text focus checks passed: "+checks+". Pure production policy; no phone, network, account or remote input.");
    }
    static void adjustedTracking(){
        AutomaticTextFocus f=new AutomaticTextFocus();f.connect(1);f.open();
        ManualPreview.Box area=box(0,0,1920,1080);
        ManualPreview preview=new ManualPreview();preview.bounds(0,0,1920,1080);preview.aspect(6);preview.restore(100);
        f.receive(1,"adjusted",1,0,area,box(500,500,1,20),true,100,101);
        check(f.apply(preview,area,101),"adjustment fixture starts with verified caret tracking");
        f.manual();preview.begin();preview.pan(70,-15);
        double x=preview.x(),y=preview.y();
        check(!f.apply(preview,area,102)&&!f.following(),"tracking pauses while the manual gesture is active");
        preview.finish();f.resume(preview,area,102);
        check(f.following()&&!f.apply(preview,area,103)&&preview.x()==x&&preview.y()==y,
            "releasing a pan resumes tracking without undoing the adjustment");
        f.receive(1,"adjusted",2,0,area,box(530,512,1,20),true,110,111);
        check(f.apply(preview,area,111)&&preview.x()==x+30&&preview.y()==y+12,
            "caret movement preserves the manually chosen horizontal and vertical offset");
        f.manual();preview.zoom(2);f.resume(preview,area,112);x=preview.x();y=preview.y();
        check(f.following()&&!f.apply(preview,area,113)&&preview.height()==50,
            "zoom adjustment resumes tracking at the new magnification without a jump");
        f.receive(1,"adjusted",3,0,area,box(550,522,1,20),true,120,121);
        check(f.apply(preview,area,121)&&preview.x()==x+20&&preview.y()==y+10&&preview.height()==50,
            "tracking retains the adjusted zoom while following subsequent caret movement");
        x=preview.x();y=preview.y();f.manual();preview.begin();preview.pan(-50,20);preview.cancel();f.cancelManual();
        check(f.following()&&!f.apply(preview,area,122)&&preview.x()==x&&preview.y()==y,
            "canceling a gesture restores the previous tracking adjustment");
        f.receive(1,"adjusted",4,0,area,null,false,130,131);
        check(!f.apply(preview,area,131)&&preview.x()==x&&preview.y()==y,
            "uncertain editability keeps the adjusted region still");
        f.manual();preview.begin();preview.pan(40,10);preview.finish();f.resume(preview,area,132);
        x=preview.x();y=preview.y();
        f.receive(1,"adjusted",5,0,area,box(1000,700,1,20),true,140,141);
        check(!f.apply(preview,area,141)&&preview.x()==x&&preview.y()==y,
            "an adjustment made without reliable metadata anchors on the next verified target without jumping");
        f.receive(1,"adjusted",6,0,area,box(1020,715,1,20),true,150,151);
        check(f.apply(preview,area,151)&&preview.x()==x+20&&preview.y()==y+15,
            "fresh caret movement resumes after the manual fallback anchor");
        f.receive(1,"adjusted",7,0,area,box(1900,1050,1,20),true,160,161);f.apply(preview,area,161);
        check(preview.x()>=0&&preview.x()+preview.width()<=1920&&preview.y()+preview.height()<=1080,
            "adjusted tracking stays inside the selected capture bounds");
        f.receive(1,"adjusted",8,0,area,box(1020,715,1,20),true,170,171);f.apply(preview,area,171);
        check(preview.x()==x+20&&preview.y()==y+15,"moving away from a screen edge restores the preferred offset");
        f.close();f.resume(preview,area,172);check(!f.following(),"gesture completion cannot restart a closed keyboard");
    }
}
