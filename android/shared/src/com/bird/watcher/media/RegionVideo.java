package com.bird.watcher.media;

import android.graphics.Bitmap;
import java.io.ByteArrayInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.util.zip.InflaterInputStream;

/** Rebuilds the shared desktop image from ordered NV12 tile batches. */
public final class RegionVideo {
    private static final int TILE = 64;
    private byte[] pixels;
    private int[] colors;
    private int width, height;
    private long epoch, frame;

    public void apply(byte[] packet, int w, int h, long nextEpoch, long nextFrame, boolean reset) throws IOException {
        if (w < 48 || w > 854 || h < 48 || h > 480 || w % 16 != 0 || h % 16 != 0 ||
            nextEpoch <= 0 || nextFrame <= 0 || nextEpoch < epoch || nextFrame <= frame)
            throw new IOException("Invalid desktop region metadata");
        try (DataInputStream input = new DataInputStream(new InflaterInputStream(new ByteArrayInputStream(packet)))) {
            if (reset) {
                width = w;
                height = h;
                pixels = new byte[w * h * 3 / 2];
                colors = new int[w * h];
                input.readFully(pixels);
                convert(0, 0, w, h);
            } else {
                if (pixels == null || width != w || height != h || epoch != nextEpoch || nextFrame != frame + 1)
                    throw new IOException("Region batch is missing its base picture");
                int columns = (w + TILE - 1) / TILE;
                int limit = columns * ((h + TILE - 1) / TILE);
                int count = input.readUnsignedShort(), prior = -1;
                if (count > limit) throw new IOException("Too many changed regions");
                for (int i = 0; i < count; i++) {
                    int index = input.readUnsignedShort();
                    if (index <= prior || index >= limit) throw new IOException("Invalid region index");
                    int x = index % columns * TILE, y = index / columns * TILE;
                    int tileWidth = Math.min(TILE, w - x), tileHeight = Math.min(TILE, h - y);
                    for (int row = y; row < y + tileHeight; row++)
                        input.readFully(pixels, row * w + x, tileWidth);
                    for (int row = y / 2; row < (y + tileHeight) / 2; row++)
                        input.readFully(pixels, w * h + row * w + x, tileWidth);
                    convert(x, y, tileWidth, tileHeight);
                    prior = index;
                }
            }
            if (input.read() != -1) throw new IOException("Unexpected region data");
        }
        epoch = nextEpoch;
        frame = nextFrame;
    }

    public Bitmap bitmap() { return Bitmap.createBitmap(colors, width, height, Bitmap.Config.ARGB_8888); }

    private void convert(int left, int top, int tileWidth, int tileHeight) {
        for (int y = top; y < top + tileHeight; y++) {
            int line = y * width, uv = width * height + y / 2 * width;
            for (int x = left; x < left + tileWidth; x += 2) {
                int u = (pixels[uv + x] & 255) - 128, v = (pixels[uv + x + 1] & 255) - 128;
                colors[line + x] = rgb(pixels[line + x], u, v);
                colors[line + x + 1] = rgb(pixels[line + x + 1], u, v);
            }
        }
    }

    private static int rgb(byte luma, int u, int v) {
        int y = 298 * ((luma & 255) - 16) + 128;
        int r = clamp((y + 409 * v) >> 8), g = clamp((y - 100 * u - 208 * v) >> 8), b = clamp((y + 516 * u) >> 8);
        return 0xff000000 | r << 16 | g << 8 | b;
    }

    private static int clamp(int value) { return Math.max(0, Math.min(255, value)); }
}
