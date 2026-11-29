package com.bird.watcher;
import android.content.*;
import android.database.*;
import android.net.Uri;
import android.os.ParcelFileDescriptor;
import android.provider.OpenableColumns;
import java.io.*;

public final class ClipboardImageProvider extends ContentProvider {
    @Override public boolean onCreate(){return true;}
    File file(Uri uri)throws FileNotFoundException{if(!"com.bird.watcher.clipboard".equals(uri.getAuthority())||uri.getPathSegments().size()!=2||!"image".equals(uri.getPathSegments().get(0))||!uri.getLastPathSegment().matches("[0-9a-f-]{36}\\.png"))throw new FileNotFoundException();File file=new File(getContext().getCacheDir(),"clipboard/"+uri.getLastPathSegment());if(!file.isFile())throw new FileNotFoundException();return file;}
    @Override public ParcelFileDescriptor openFile(Uri uri,String mode)throws FileNotFoundException{if(!"r".equals(mode))throw new FileNotFoundException("Read-only clipboard image");return ParcelFileDescriptor.open(file(uri),ParcelFileDescriptor.MODE_READ_ONLY);}
    @Override public String getType(Uri uri){return "image/png";}
    @Override public Cursor query(Uri uri,String[] projection,String selection,String[] args,String order){try{File f=file(uri);MatrixCursor cursor=new MatrixCursor(new String[]{OpenableColumns.DISPLAY_NAME,OpenableColumns.SIZE});cursor.addRow(new Object[]{"BiRD-clipboard.png",f.length()});return cursor;}catch(Exception e){return null;}}
    @Override public Uri insert(Uri u,ContentValues v){throw new UnsupportedOperationException();}
    @Override public int update(Uri u,ContentValues v,String s,String[] a){throw new UnsupportedOperationException();}
    @Override public int delete(Uri u,String s,String[] a){throw new UnsupportedOperationException();}
}
