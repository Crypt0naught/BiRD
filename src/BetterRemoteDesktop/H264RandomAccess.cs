namespace BetterRemoteDesktop;

// Parameter sets belong to one encoder generation. A catch-up packet must be an
// actual IDR access unit, with its current parameter sets, never an arbitrary P frame.
internal sealed class H264RandomAccess
{
    private byte[] vps = [], sps = [], pps = [];
    private readonly List<(int Start, int Header, int End)> scratchUnits = new(8);
    internal void Reset() { vps = []; sps = []; pps = []; }

    private static bool IsFiller(byte b, bool isHevc) => isHevc ? ((b >> 1) & 63) == 38 : (b & 31) == 12;

    // Vectorized Annex-B start-code scanner using Span.IndexOf([0, 0, 1]) (AVX2/SSE2 accelerated).
    private static bool ParseNalUnits(ReadOnlySpan<byte> packet, bool hevc, List<(int Start, int Header, int End)> units, out bool hasFiller)
    {
        units.Clear();
        hasFiller = false;
        int start = -1, header = -1;
        int pos = 0;
        while (pos + 3 <= packet.Length)
        {
            int rel = packet.Slice(pos).IndexOf("\0\0\u0001"u8);
            if (rel < 0) break;
            int match = pos + rel;
            int codeStart = match > pos && packet[match - 1] == 0 ? match - 1 : match;
            int codeHeader = match + 3;
            if (start >= 0)
            {
                if (header < packet.Length && IsFiller(packet[header], hevc)) hasFiller = true;
                units.Add((start, header, codeStart));
            }
            start = codeStart;
            header = codeHeader;
            pos = codeHeader;
        }
        if (start < 0) return false;
        if (header < packet.Length && IsFiller(packet[header], hevc)) hasFiller = true;
        units.Add((start, header, packet.Length));
        return true;
    }

    private static byte[] RebuildWithoutFillers(byte[] packet, List<(int Start, int Header, int End)> units, bool hevc)
    {
        int outLen = 0;
        for (int i = 0; i < units.Count; i++)
        {
            var u = units[i];
            if (u.Header < packet.Length && IsFiller(packet[u.Header], hevc)) continue;
            outLen += u.End - u.Start;
        }
        if (outLen <= 0) return packet;
        var stripped = new byte[outLen];
        int dst = 0;
        for (int i = 0; i < units.Count; i++)
        {
            var u = units[i];
            if (u.Header < packet.Length && IsFiller(packet[u.Header], hevc)) continue;
            int len = u.End - u.Start;
            Buffer.BlockCopy(packet, u.Start, stripped, dst, len);
            dst += len;
        }
        return stripped;
    }

    // Strips Annex-B Filler Data NAL units (H.264 type 12; HEVC type 38).
    // AMD hardware MFTs emit trailing CBR filler NALs on low-motion desktop frames,
    // which causes Windows Media Foundation decoders to return MF_E_TRANSFORM_NEED_MORE_INPUT
    // (buffering the access unit) and disconnect low-latency viewers.
    internal static byte[] StripFillerNals(byte[] packet, bool hevc = false)
    {
        if (packet.Length < 5 || packet.Length > MediaFoundationVideoCodec.MaxPacket) return packet;
        var units = new List<(int Start, int Header, int End)>(4);
        if (!ParseNalUnits(packet, hevc, units, out bool hasFiller) || !hasFiller) return packet;
        return RebuildWithoutFillers(packet, units, hevc);
    }

    internal (byte[] Data, bool RandomAccess) Prepare(byte[] packet, bool hevc = false)
    {
        if (packet.Length > MediaFoundationVideoCodec.MaxPacket) { Reset(); return (packet, false); }
        if (!ParseNalUnits(packet, hevc, scratchUnits, out bool hasFiller)) { Reset(); return (packet, false); }
        if (hasFiller && packet.Length >= 5)
        {
            packet = RebuildWithoutFillers(packet, scratchUnits, hevc);
            if (!ParseNalUnits(packet, hevc, scratchUnits, out _)) { Reset(); return (packet, false); }
        }
        int minHeaderLen = hevc ? 2 : 1;
        if (scratchUnits[0].Start != 0) { Reset(); return (packet, false); }
        for (int i = 0; i < scratchUnits.Count; i++)
        {
            var n = scratchUnits[i];
            if (n.Header + minHeaderLen >= n.End || (packet[n.Header] & 0x80) != 0)
            { Reset(); return (packet, false); }
        }
        if (hevc) return PrepareHevc(packet, scratchUnits);
        bool idr = false;
        MemoryStream? nextSps = null;
        MemoryStream? nextPps = null;
        try
        {
            for (int i = 0; i < scratchUnits.Count; i++)
            {
                var unit = scratchUnits[i];
                int type = packet[unit.Header] & 31;
                if (type is 7 or 8)
                {
                    long nextLen = (nextSps?.Length ?? 0) + (nextPps?.Length ?? 0) + (unit.End - unit.Start);
                    if (nextLen > 64 * 1024)
                    {
                        Reset(); // A rejected update must not leave stale parameter sets usable by a later IDR.
                        return (packet, false);
                    }
                    if (type == 7) (nextSps ??= new MemoryStream(64)).Write(packet, unit.Start, unit.End - unit.Start);
                    else (nextPps ??= new MemoryStream(32)).Write(packet, unit.Start, unit.End - unit.Start);
                }
                else if (type == 5)
                {
                    idr = true;
                }
            }
            if ((nextSps?.Length ?? sps.Length) + (nextPps?.Length ?? pps.Length) > 64 * 1024)
            { Reset(); return (packet, false); }
            if (nextSps is not null) sps = nextSps.ToArray();
            if (nextPps is not null) pps = nextPps.ToArray();
            if (!idr || sps.Length == 0 || pps.Length == 0) return (packet, false);
            if (nextSps is not null && nextPps is not null) return (packet, true);
            if ((long)sps.Length + pps.Length + packet.Length > MediaFoundationVideoCodec.MaxPacket) return (packet, false);
            var complete = new byte[sps.Length + pps.Length + packet.Length];
            sps.CopyTo(complete, 0); pps.CopyTo(complete, sps.Length); packet.CopyTo(complete, sps.Length + pps.Length);
            return (complete, true);
        }
        finally
        {
            nextSps?.Dispose();
            nextPps?.Dispose();
        }
    }

    private (byte[] Data, bool RandomAccess) PrepareHevc(byte[] packet, List<(int Start, int Header, int End)> units)
    {
        bool irap = false;
        MemoryStream? nextVps = null;
        MemoryStream? nextSps = null;
        MemoryStream? nextPps = null;
        try
        {
            for (int i = 0; i < units.Count; i++)
            {
                var unit = units[i];
                int type = (packet[unit.Header] >> 1) & 63;
                if (type is >= 32 and <= 34)
                {
                    long nextLen = (nextVps?.Length ?? 0) + (nextSps?.Length ?? 0) + (nextPps?.Length ?? 0) + (unit.End - unit.Start);
                    if (nextLen > 64 * 1024)
                    {
                        Reset();
                        return (packet, false);
                    }
                    if (type == 32) (nextVps ??= new MemoryStream(64)).Write(packet, unit.Start, unit.End - unit.Start);
                    else if (type == 33) (nextSps ??= new MemoryStream(64)).Write(packet, unit.Start, unit.End - unit.Start);
                    else (nextPps ??= new MemoryStream(32)).Write(packet, unit.Start, unit.End - unit.Start);
                }
                else if (type is >= 16 and <= 21)
                {
                    irap = true; // BLA / IDR_W_RADL / IDR_N_LP / CRA
                }
            }
            long totalParam = (nextVps?.Length ?? vps.Length) + (nextSps?.Length ?? sps.Length) + (nextPps?.Length ?? pps.Length);
            if (totalParam > 64 * 1024) { Reset(); return (packet, false); }
            if (nextVps is not null) vps = nextVps.ToArray();
            if (nextSps is not null) sps = nextSps.ToArray();
            if (nextPps is not null) pps = nextPps.ToArray();
            if (!irap || vps.Length == 0 || sps.Length == 0 || pps.Length == 0) return (packet, false);
            if (nextVps is not null && nextSps is not null && nextPps is not null) return (packet, true);
            if ((long)vps.Length + sps.Length + pps.Length + packet.Length > MediaFoundationVideoCodec.MaxPacket) return (packet, false);
            var complete = new byte[vps.Length + sps.Length + pps.Length + packet.Length];
            int off = 0;
            vps.CopyTo(complete, off); off += vps.Length;
            sps.CopyTo(complete, off); off += sps.Length;
            pps.CopyTo(complete, off); off += pps.Length;
            packet.CopyTo(complete, off);
            return (complete, true);
        }
        finally
        {
            nextVps?.Dispose();
            nextSps?.Dispose();
            nextPps?.Dispose();
        }
    }
}
