package com.bird.watcher.tv;

/** Map Windows desktop coordinates onto the displayed video rectangle. */
final class CastPointer {
    static boolean inside(int x,int y,int left,int top,int width,int height){
        long dx=(long)x-left,dy=(long)y-top;
        return x!=Integer.MIN_VALUE&&y!=Integer.MIN_VALUE&&dx>=0&&dx<width&&dy>=0&&dy<height;
    }
    static float project(int position,int origin,int sourceExtent,int displayExtent){
        return (float)(((long)position-origin)*(double)displayExtent/sourceExtent);
    }
}
