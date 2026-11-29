package com.bird.watcher;

import org.json.JSONObject;

final class TextFocusMetadataCheck {
    static int checks;
    static JSONObject rectangle(int x,int y,int w,int h){return new JSONObject().put("x",x).put("y",y).put("width",w).put("height",h);}
    static JSONObject state(long sequence){return new JSONObject().put("version",1).put("session","abc123").put("sequence",sequence).put("desktopGeneration",1)
        .put("desktop",rectangle(-1920,-200,3840,1280)).put("caret",rectangle(-800,100,1,20)).put("focusedEditable",true).put("caretValid",true).put("source","win32").put("validForMs",400);}
    static void check(boolean value,String name){if(!value)throw new AssertionError(name);checks++;System.out.println("PASS "+name);}
    public static void main(String[] args){
        AutomaticTextFocus focus=new AutomaticTextFocus();focus.connect(4);
        check(TextFocusMetadata.receive(focus,4,state(1),100,110)&&focus.available(110),"production decoder accepts the versioned host geometry contract");
        check(!TextFocusMetadata.receive(focus,4,state(0),110,120)&&focus.available(120),"reordered metadata does not clear the latest valid sample");
        check(!TextFocusMetadata.receive(focus,3,null,120,130)&&focus.available(130),"old connection malformed response cannot clear current icon");
        check(!TextFocusMetadata.receive(focus,4,null,140,150)&&!focus.available(150),"missing optional metadata clears focus availability");
        for(JSONObject invalid:new JSONObject[]{state(2).put("version",2),state(3).put("session",""),state(4).put("sequence",-1),
            state(5).put("sequence",1.5),state(6).put("validForMs","400"),state(7).put("desktop",rectangle(Integer.MAX_VALUE,0,100,100)),
            state(8).put("caret",rectangle(-800,100,-1,20)),state(9).put("caret",new JSONObject().put("x",Double.NaN)),
            state(10).put("desktopGeneration",-1)}){
            check(!TextFocusMetadata.receive(focus,4,invalid,200,210)&&!focus.available(210),"invalid metadata fails closed without moving preview");
        }
        check(TextFocusMetadata.receive(focus,4,state(20).put("caretValid",false),300,310)&&!focus.available(310),"explicit unavailable state is accepted without requiring caret geometry");
        check(TextFocusMetadata.receive(focus,4,state(21).put("focusedEditable",false),320,330)&&!focus.available(330),"located geometry alone cannot promise an editable target");
        check(TextFocusMetadata.receive(focus,4,state(22).put("validForMs",10),340,360)&&!focus.available(360),"production decoder preserves host remaining freshness budget");
        check(TextFocusMetadata.receive(focus,4,state(23),400,410)&&focus.available(410),"valid newer metadata recovers after malformed or unavailable state");
        focus.open();
        ManualPreview preview=new ManualPreview();
        preview.bounds(-1920,-200,3840,1280);
        preview.aspect(12);
        preview.restore(32);
        preview.acceptedClick(1900,100);
        ManualPreview.Box desktop=focus.desktop();
        check(focus.apply(preview,desktop,410),"confirmed native focus moves the existing preview");
        double lastX=preview.x(),lastY=preview.y(),lastHeight=preview.height();
        check(TextFocusMetadata.receive(focus,4,state(24).put("source","uia"),420,430)
            &&!focus.available(430)&&!focus.apply(preview,desktop,430)
            &&preview.x()==lastX&&preview.y()==lastY&&preview.height()==lastHeight,
            "losing verified editability keeps the current manual region and zoom");
        check(!TextFocusMetadata.receive(focus,4,state(23),420,430)&&!focus.available(430),
            "delayed native sample cannot reenable automatic focus after certainty is lost");
        check(TextFocusMetadata.receive(focus,4,state(25).put("source","win32+uia"),440,450)&&!focus.available(450),
            "mixed native geometry and UIA editability stays manual");
        check(TextFocusMetadata.receive(focus,4,state(26).put("source",null),460,470)&&!focus.available(470),
            "missing source stays manual");
        check(TextFocusMetadata.receive(focus,4,state(27).put("source","uia").put("verifiedEditableCaret",true)
                .put("caret",rectangle(600,100,1,20)),480,490)
            &&focus.available(490)&&focus.apply(preview,desktop,490),
            "Host-verified accessibility geometry resumes targeting while the keyboard remains open");
        check(TextFocusMetadata.receive(focus,4,state(28).put("verifiedEditableCaret",false),500,510)&&!focus.available(510),
            "explicit unavailable verification suppresses even a native source");
        check(TextFocusMetadata.receive(focus,4,state(29).put("source","uia").put("verifiedEditableCaret","true"),520,530)&&!focus.available(530),
            "non-Boolean verification fails closed");
        check(TextFocusMetadata.receive(focus,4,state(30).put("source","uia").put("verifiedEditableCaret",true)
                .put("focusedEditable",false),540,550)&&!focus.available(550),
            "verification does not override an explicit non-editable state");
        System.out.println("Text focus metadata checks passed: "+checks+". Production decoder over typed JSON fixture; no wire parsing or device contact claimed.");
    }
}
