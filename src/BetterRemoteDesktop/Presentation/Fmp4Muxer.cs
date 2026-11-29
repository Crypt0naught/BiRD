using System.Buffers.Binary;
using System.Text;

namespace BetterRemoteDesktop.Presentation;

// Minimal, zero-dependency ISO BMFF (fragmented MP4) muxer for browser Media Source Extensions (MSE).
// Wraps BiRD's existing H.264 Annex-B video frames and raw AAC-LC 48 kHz stereo audio frames
// into standards-compliant fMP4 init (ftyp+moov) and media (moof+mdat) segments.
internal static class Fmp4Muxer
{
    internal const uint VideoTimescale = 90_000;
    internal const uint AudioTimescale = (uint)AacAudio.Rate; // 48,000 Hz

    internal readonly record struct H264AccessUnit(
        byte[]? Sps,
        byte[]? Pps,
        byte[] AvccPayload,
        bool IsKeyFrame);

    // Parses an Annex-B H.264 access unit into SPS/PPS parameter sets and 4-byte length-prefixed AVCC NALs.
    internal static H264AccessUnit ParseH264AnnexB(ReadOnlySpan<byte> annexB)
    {
        byte[]? sps = null;
        byte[]? pps = null;
        bool isKey = false;
        using var avcc = new MemoryStream(annexB.Length + 32);

        int pos = 0;
        Span<byte> lenBuf = stackalloc byte[4];
        while (pos < annexB.Length)
        {
            int start = FindStartCode(annexB, pos, out int prefixLen);
            if (start < 0) break;
            int nalStart = start + prefixLen;
            int next = FindStartCode(annexB, nalStart, out _);
            int nalEnd = next < 0 ? annexB.Length : next;
            pos = nalEnd;

            // Trim trailing zero padding bytes inside the NAL boundary.
            while (nalEnd > nalStart && annexB[nalEnd - 1] == 0) nalEnd--;
            int len = nalEnd - nalStart;
            if (len <= 0) continue;

            var nal = annexB.Slice(nalStart, len);
            int nalType = nal[0] & 0x1F;
            if (nalType == 7) { sps = nal.ToArray(); continue; }
            if (nalType == 8) { pps = nal.ToArray(); continue; }
            // Skip Access Unit Delimiters (9) and Filler Data (12) — browsers don't need them in AVCC.
            if (nalType is 9 or 12) continue;
            if (nalType == 5) isKey = true;

            BinaryPrimitives.WriteInt32BigEndian(lenBuf, len);
            avcc.Write(lenBuf);
            avcc.Write(nal);
        }

        return new H264AccessUnit(sps, pps, avcc.ToArray(), isKey);
    }

    internal static string H264CodecString(ReadOnlySpan<byte> sps)
    {
        if (sps.Length >= 4)
            return $"avc1.{sps[1]:x2}{sps[2]:x2}{sps[3]:x2}";
        return "avc1.42e01f";
    }

    internal static byte[] BuildVideoInitSegment(int width, int height, byte[] sps, byte[] pps)
    {
        var w = new Mp4Writer();
        WriteFtyp(w);

        using (w.Box("moov"))
        {
            WriteMvhd(w, VideoTimescale, nextTrackId: 2);
            using (w.Box("trak"))
            {
                WriteTkhd(w, trackId: 1, width: (uint)width << 16, height: (uint)height << 16, isAudio: false);
                using (w.Box("mdia"))
                {
                    WriteMdhd(w, VideoTimescale);
                    WriteHdlr(w, "vide", "BiRD Video");
                    using (w.Box("minf"))
                    {
                        WriteVmhd(w);
                        WriteDinf(w);
                        using (w.Box("stbl"))
                        {
                            using (w.FullBox("stsd", 0, 0))
                            {
                                w.U32(1); // entry_count
                                using (w.Box("avc1"))
                                {
                                    w.Zeros(6);
                                    w.U16(1); // data_reference_index
                                    w.Zeros(16);
                                    w.U16((ushort)width);
                                    w.U16((ushort)height);
                                    w.U32(0x0048_0000); // horizresolution 72 dpi
                                    w.U32(0x0048_0000); // vertresolution 72 dpi
                                    w.U32(0);
                                    w.U16(1); // frame_count
                                    w.Zeros(32); // compressorname
                                    w.U16(0x0018); // depth
                                    w.I16(-1); // pre_defined
                                    using (w.Box("avcC"))
                                    {
                                        byte profile = sps.Length >= 2 ? sps[1] : (byte)0x42;
                                        byte compat = sps.Length >= 3 ? sps[2] : (byte)0xE0;
                                        byte level = sps.Length >= 4 ? sps[3] : (byte)0x1F;
                                        w.U8(1); // configurationVersion
                                        w.U8(profile);
                                        w.U8(compat);
                                        w.U8(level);
                                        w.U8(0xFF); // 4-byte NAL length prefix
                                        w.U8(0xE1); // 1 SPS
                                        w.U16((ushort)sps.Length);
                                        w.Bytes(sps);
                                        w.U8(1); // 1 PPS
                                        w.U16((ushort)pps.Length);
                                        w.Bytes(pps);
                                    }
                                }
                            }
                            WriteEmptySampleTables(w);
                        }
                    }
                }
            }
            using (w.Box("mvex"))
                WriteTrex(w, trackId: 1);
        }
        return w.ToArray();
    }

    internal static byte[] BuildAudioInitSegment(int sampleRate = AacAudio.Rate, int channels = AacAudio.Channels)
    {
        var w = new Mp4Writer();
        WriteFtyp(w);

        using (w.Box("moov"))
        {
            WriteMvhd(w, (uint)sampleRate, nextTrackId: 2);
            using (w.Box("trak"))
            {
                WriteTkhd(w, trackId: 1, width: 0, height: 0, isAudio: true);
                using (w.Box("mdia"))
                {
                    WriteMdhd(w, (uint)sampleRate);
                    WriteHdlr(w, "soun", "BiRD Audio");
                    using (w.Box("minf"))
                    {
                        WriteSmhd(w);
                        WriteDinf(w);
                        using (w.Box("stbl"))
                        {
                            using (w.FullBox("stsd", 0, 0))
                            {
                                w.U32(1);
                                using (w.Box("mp4a"))
                                {
                                    w.Zeros(6);
                                    w.U16(1); // data_reference_index
                                    w.Zeros(8);
                                    w.U16((ushort)channels);
                                    w.U16(16); // sampleSize
                                    w.U16(0);
                                    w.U16(0);
                                    w.U32((uint)sampleRate << 16);
                                    WriteEsdsAacLc(w, sampleRate, channels);
                                }
                            }
                            WriteEmptySampleTables(w);
                        }
                    }
                }
            }
            using (w.Box("mvex"))
                WriteTrex(w, trackId: 1);
        }
        return w.ToArray();
    }

    internal static byte[] BuildMediaSegment(uint trackId, uint sequenceNumber, ulong decodeTime,
        uint duration, ReadOnlySpan<byte> payload, bool isSyncSample)
    {
        var w = new Mp4Writer(payload.Length + 128);
        int dataOffsetPatchPos;
        int moofStart = w.Position;
        using (w.Box("moof"))
        {
            using (w.FullBox("mfhd", 0, 0))
                w.U32(sequenceNumber);
            using (w.Box("traf"))
            {
                // default-base-is-moof (0x020000)
                using (w.FullBox("tfhd", 0, 0x020000))
                    w.U32(trackId);
                // version 1 => 64-bit baseMediaDecodeTime
                using (w.FullBox("tfdt", 1, 0))
                    w.U64(decodeTime);
                // data-offset-present (0x001) | sample-duration-present (0x100) |
                // sample-size-present (0x200) | sample-flags-present (0x400)
                using (w.FullBox("trun", 0, 0x000701))
                {
                    w.U32(1); // sample_count
                    dataOffsetPatchPos = w.Position;
                    w.I32(0); // data_offset (patched once moof size is known)
                    w.U32(duration);
                    w.U32((uint)payload.Length);
                    // Keyframe / audio sync: depends_on=2 (no), is_non_sync=0 => 0x02000000
                    // Inter-frame (P-frame): depends_on=1 (yes), is_non_sync=1 => 0x01010000
                    w.U32(isSyncSample ? 0x0200_0000u : 0x0101_0000u);
                }
            }
        }
        int moofSize = w.Position - moofStart;
        // mdat payload begins immediately after the 8-byte mdat box header.
        w.PatchI32(dataOffsetPatchPos, moofSize + 8);
        using (w.Box("mdat"))
            w.Bytes(payload);
        return w.ToArray();
    }

    private static void WriteFtyp(Mp4Writer w)
    {
        using (w.Box("ftyp"))
        {
            w.FourCc("isom");
            w.U32(0x00000200);
            w.FourCc("isom");
            w.FourCc("iso6");
            w.FourCc("avc1");
            w.FourCc("mp41");
        }
    }

    private static void WriteMvhd(Mp4Writer w, uint timescale, uint nextTrackId)
    {
        using (w.FullBox("mvhd", 0, 0))
        {
            w.U32(0); // creation_time
            w.U32(0); // modification_time
            w.U32(timescale);
            w.U32(0); // duration (fragmented/live)
            w.U32(0x0001_0000); // rate 1.0
            w.U16(0x0100); // volume 1.0
            w.Zeros(10);
            WriteUnityMatrix(w);
            w.Zeros(24);
            w.U32(nextTrackId);
        }
    }

    private static void WriteTkhd(Mp4Writer w, uint trackId, uint width, uint height, bool isAudio)
    {
        // flags: track_enabled (1) | track_in_movie (2) | track_in_preview (4) = 0x07
        using (w.FullBox("tkhd", 0, 0x07))
        {
            w.U32(0); // creation_time
            w.U32(0); // modification_time
            w.U32(trackId);
            w.U32(0);
            w.U32(0); // duration
            w.Zeros(8);
            w.U16(0); // layer
            w.U16(0); // alternate_group
            w.U16(isAudio ? (ushort)0x0100 : (ushort)0); // volume
            w.U16(0);
            WriteUnityMatrix(w);
            w.U32(width);
            w.U32(height);
        }
    }

    private static void WriteMdhd(Mp4Writer w, uint timescale)
    {
        using (w.FullBox("mdhd", 0, 0))
        {
            w.U32(0);
            w.U32(0);
            w.U32(timescale);
            w.U32(0);
            w.U16(0x55C4); // "und"
            w.U16(0);
        }
    }

    private static void WriteHdlr(Mp4Writer w, string type, string name)
    {
        using (w.FullBox("hdlr", 0, 0))
        {
            w.U32(0);
            w.FourCc(type);
            w.Zeros(12);
            w.Bytes(Encoding.UTF8.GetBytes(name));
            w.U8(0);
        }
    }

    private static void WriteVmhd(Mp4Writer w)
    {
        using (w.FullBox("vmhd", 0, 1))
            w.Zeros(8);
    }

    private static void WriteSmhd(Mp4Writer w)
    {
        using (w.FullBox("smhd", 0, 0))
            w.Zeros(4);
    }

    private static void WriteDinf(Mp4Writer w)
    {
        using (w.Box("dinf"))
        using (w.FullBox("dref", 0, 0))
        {
            w.U32(1);
            using (w.FullBox("url ", 0, 1)) { }
        }
    }

    private static void WriteEmptySampleTables(Mp4Writer w)
    {
        using (w.FullBox("stts", 0, 0)) w.U32(0);
        using (w.FullBox("stsc", 0, 0)) w.U32(0);
        using (w.FullBox("stsz", 0, 0)) { w.U32(0); w.U32(0); }
        using (w.FullBox("stco", 0, 0)) w.U32(0);
    }

    private static void WriteTrex(Mp4Writer w, uint trackId)
    {
        using (w.FullBox("trex", 0, 0))
        {
            w.U32(trackId);
            w.U32(1); // default_sample_description_index
            w.U32(0); // default_sample_duration
            w.U32(0); // default_sample_size
            w.U32(0); // default_sample_flags
        }
    }

    private static void WriteEsdsAacLc(Mp4Writer w, int sampleRate, int channels)
    {
        int freqIndex = sampleRate switch
        {
            96000 => 0, 88200 => 1, 64000 => 2, 48000 => 3,
            44100 => 4, 32000 => 5, 24000 => 6, 22050 => 7,
            16000 => 8, 12000 => 9, 11025 => 10, 8000 => 11,
            _ => 4
        };
        // AudioSpecificConfig (2 bytes): objectType=2 (AAC-LC, 5b) | freqIndex (4b) | channels (4b) | 000 (3b)
        ushort asc = (ushort)((2 << 11) | (freqIndex << 7) | ((channels & 0xF) << 3));
        byte ascHi = (byte)(asc >> 8);
        byte ascLo = (byte)(asc & 0xFF);

        using (w.FullBox("esds", 0, 0))
        {
            // ES_Descriptor (tag 0x03), length 25
            w.U8(0x03); w.U8(25);
            w.U16(1); // ES_ID
            w.U8(0x00); // flags
            // DecoderConfigDescriptor (tag 0x04), length 17
            w.U8(0x04); w.U8(17);
            w.U8(0x40); // objectTypeIndication: MPEG-4 Audio (AAC)
            w.U8(0x15); // streamType: audio (5 << 2) | 1
            w.U8(0); w.U16(0); // bufferSizeDB
            w.U32(AacAudio.Bitrate); // maxBitrate
            w.U32(AacAudio.Bitrate); // avgBitrate
            // DecoderSpecificInfo (tag 0x05), length 2
            w.U8(0x05); w.U8(2);
            w.U8(ascHi); w.U8(ascLo);
            // SLConfigDescriptor (tag 0x06), length 1
            w.U8(0x06); w.U8(1); w.U8(0x02);
        }
    }

    private static void WriteUnityMatrix(Mp4Writer w)
    {
        w.U32(0x0001_0000); w.U32(0); w.U32(0);
        w.U32(0); w.U32(0x0001_0000); w.U32(0);
        w.U32(0); w.U32(0); w.U32(0x4000_0000);
    }

    private static int FindStartCode(ReadOnlySpan<byte> data, int offset, out int prefixLength)
    {
        for (int i = offset; i <= data.Length - 3; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1) { prefixLength = 3; return i; }
                if (i + 3 < data.Length && data[i + 2] == 0 && data[i + 3] == 1) { prefixLength = 4; return i; }
            }
        }
        prefixLength = 0;
        return -1;
    }

    private sealed class Mp4Writer(int capacity = 512)
    {
        private readonly MemoryStream stream = new(capacity);
        internal int Position => (int)stream.Position;

        internal BoxScope Box(string fourCc)
        {
            int start = Position;
            U32(0);
            FourCc(fourCc);
            return new BoxScope(this, start);
        }

        internal BoxScope FullBox(string fourCc, byte version, uint flags)
        {
            var scope = Box(fourCc);
            U32(((uint)version << 24) | (flags & 0x00FF_FFFF));
            return scope;
        }

        internal void FourCc(string s)
        {
            Span<byte> b = stackalloc byte[4];
            for (int i = 0; i < 4; i++) b[i] = (byte)s[i];
            stream.Write(b);
        }

        internal void U8(byte v) => stream.WriteByte(v);
        internal void U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); stream.Write(b); }
        internal void I16(short v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16BigEndian(b, v); stream.Write(b); }
        internal void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); stream.Write(b); }
        internal void I32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); stream.Write(b); }
        internal void U64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, v); stream.Write(b); }
        internal void Bytes(ReadOnlySpan<byte> data) => stream.Write(data);
        internal void Zeros(int count) { Span<byte> z = stackalloc byte[Math.Min(count, 64)]; z.Clear(); while (count > 0) { int n = Math.Min(count, z.Length); stream.Write(z[..n]); count -= n; } }

        internal void PatchI32(int offset, int value)
        {
            long saved = stream.Position;
            stream.Position = offset;
            I32(value);
            stream.Position = saved;
        }

        internal void PatchSize(int start)
        {
            int size = Position - start;
            PatchI32(start, size);
        }

        internal byte[] ToArray() => stream.ToArray();

        internal readonly struct BoxScope(Mp4Writer writer, int start) : IDisposable
        {
            public void Dispose() => writer.PatchSize(start);
        }
    }
}
