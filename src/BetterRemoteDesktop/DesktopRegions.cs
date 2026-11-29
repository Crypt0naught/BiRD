using System.Buffers.Binary;
using System.IO.Compression;

namespace BetterRemoteDesktop;

// A reset contains the whole NV12 picture. Other batches contain the sorted
// tile indices and their NV12 rows, compressed together in one zlib stream.
internal static class DesktopRegions
{
    internal const int TileSize = 64;
    internal static readonly VideoBackend Backend = new("Desktop regions", false);

    internal static bool Fits(int width, int height) => width is >= 48 and <= 854 && height is >= 48 and <= 480 &&
        width % 16 == 0 && height % 16 == 0;

    private static int Columns(int width) => (width + TileSize - 1) / TileSize;
    private static int Count(int width, int height) => Columns(width) * Columns(height);

    private static Rectangle Tile(int index, int width, int height)
    {
        int columns = Columns(width), x = index % columns * TileSize, y = index / columns * TileSize;
        return new(x, y, Math.Min(TileSize, width - x), Math.Min(TileSize, height - y));
    }

    private static IEnumerable<int> RowOffsets(Rectangle tile, int width, int height)
    {
        for (int y = tile.Top; y < tile.Bottom; y++) yield return y * width + tile.Left;
        for (int y = tile.Top / 2; y < tile.Bottom / 2; y++) yield return width * height + y * width + tile.Left;
    }

    internal sealed class Changes
    {
        private byte[]? previous;
        private int previousWidth;
        internal readonly List<int> Tiles = [];

        internal bool Dense(byte[] pixels, int width, int height)
        {
            Tiles.Clear();
            if (previous is null || previous.Length != pixels.Length || previousWidth != width)
            {
                previous = pixels.ToArray();
                previousWidth = width;
                return true;
            }
            int area = 0;
            for (int index = 0, count = Count(width, height); index < count; index++)
            {
                var tile = Tile(index, width, height);
                if (!RowOffsets(tile, width, height).Any(offset =>
                    !pixels.AsSpan(offset, tile.Width).SequenceEqual(previous.AsSpan(offset, tile.Width)))) continue;
                Tiles.Add(index);
                area += tile.Width * tile.Height;
            }
            pixels.CopyTo(previous, 0);
            return area * 3 > width * height;
        }

        internal void Clear() { previous = null; Tiles.Clear(); }
    }

    internal static byte[] Encode(byte[] pixels, int width, int height, bool reset, List<int> tiles)
    {
        using var bytes = new MemoryStream();
        using (var compressed = new ZLibStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
        {
            if (reset) compressed.Write(pixels);
            else
            {
                WriteIndex(compressed, tiles.Count);
                foreach (int index in tiles)
                {
                    WriteIndex(compressed, index);
                    var tile = Tile(index, width, height);
                    foreach (int offset in RowOffsets(tile, width, height)) compressed.Write(pixels.AsSpan(offset, tile.Width));
                }
            }
        }
        return bytes.ToArray();
    }

    internal sealed class Decoder
    {
        private byte[]? canvas;
        private long epoch, frame;
        private int width, height;

        internal byte[] Apply(byte[] packet, VideoFormat format)
        {
            if (!Fits(format.Width, format.Height)) throw new InvalidDataException("Invalid region dimensions.");
            using var bytes = new MemoryStream(packet, writable: false);
            using var input = new ZLibStream(bytes, CompressionMode.Decompress);
            if (format.RegionReset)
            {
                width = format.Width;
                height = format.Height;
                canvas = new byte[width * height * 3 / 2];
                input.ReadExactly(canvas);
            }
            else
            {
                if (canvas is null || width != format.Width || height != format.Height || epoch != format.Epoch || frame + 1 != format.FrameId)
                    throw new InvalidDataException("Region batch is missing its base picture.");
                int count = ReadIndex(input), prior = -1, limit = Count(width, height);
                if (count > limit) throw new InvalidDataException("Too many changed regions.");
                for (int i = 0; i < count; i++)
                {
                    int index = ReadIndex(input);
                    if (index <= prior || index >= limit) throw new InvalidDataException("Invalid region index.");
                    var tile = Tile(index, width, height);
                    foreach (int offset in RowOffsets(tile, width, height)) input.ReadExactly(canvas.AsSpan(offset, tile.Width));
                    prior = index;
                }
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("Unexpected region data.");
            epoch = format.Epoch;
            frame = format.FrameId;
            return canvas.ToArray();
        }
    }

    private static void WriteIndex(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, checked((ushort)value));
        stream.Write(bytes);
    }

    private static int ReadIndex(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[2];
        stream.ReadExactly(bytes);
        return BinaryPrimitives.ReadUInt16BigEndian(bytes);
    }
}
