package android.graphics;

import java.awt.image.BufferedImage;
import java.io.ByteArrayInputStream;
import java.util.Iterator;
import javax.imageio.ImageIO;
import javax.imageio.ImageReader;
import javax.imageio.stream.ImageInputStream;

/** Test-only decoding interface. ImageIO examines and decodes real image bytes. */
public final class BitmapFactory {
    public static final class Options {
        public boolean inJustDecodeBounds;
        public int outWidth=-1,outHeight=-1;
        public String outMimeType;
        public Bitmap.Config inPreferredConfig;
    }
    public static Bitmap decodeByteArray(byte[] bytes,int offset,int length,Options options){
        try(ImageInputStream input=ImageIO.createImageInputStream(new ByteArrayInputStream(bytes,offset,length))){
            Iterator<ImageReader> readers=ImageIO.getImageReaders(input);
            if(!readers.hasNext())return null;
            ImageReader reader=readers.next();
            try{
                reader.setInput(input,true,true);
                options.outWidth=reader.getWidth(0);options.outHeight=reader.getHeight(0);
                options.outMimeType="image/"+reader.getFormatName().toLowerCase(java.util.Locale.ROOT);
                if(options.inJustDecodeBounds)return null;
                BufferedImage image=reader.read(0);
                return image==null?null:new Bitmap(image);
            }finally{reader.dispose();}
        }catch(Exception unavailable){return null;}
    }
}
