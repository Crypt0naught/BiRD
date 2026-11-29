package android.graphics;

import java.awt.image.BufferedImage;

/** Test-only Android image interface backed by actual decoded pixels. */
public final class Bitmap {
    public enum Config { ARGB_8888 }
    private final BufferedImage image;
    private boolean recycled;
    Bitmap(BufferedImage image){this.image=image;}
    public int getWidth(){return image.getWidth();}
    public int getHeight(){return image.getHeight();}
    public int getPixel(int x,int y){return image.getRGB(x,y);}
    public void recycle(){recycled=true;}
    public boolean isRecycled(){return recycled;}
}
