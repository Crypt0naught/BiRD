using System.Buffers.Binary;

namespace BetterRemoteDesktop;

// Locates application metadata before an Authenticode certificate table. This
// parses layout only; Windows must still verify the signature before trusting it.
public static class ExecutableOverlay
{
    public static long ContentLength(Stream executable)
    {
        long saved = executable.Position;
        try
        {
            long length = executable.Length;
            if (length < 64) return length;
            Span<byte> dos = stackalloc byte[64];
            executable.Position = 0; executable.ReadExactly(dos);
            if (!dos[..2].SequenceEqual("MZ"u8)) return length;
            int pe = BinaryPrimitives.ReadInt32LittleEndian(dos[60..]);
            if (pe < 64 || pe > length - 24) return length;
            executable.Position = pe;
            Span<byte> header = stackalloc byte[24]; executable.ReadExactly(header);
            if (!header[..4].SequenceEqual("PE\0\0"u8)) return length;
            int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(header[20..]);
            if (optionalSize < 2 || pe + 24L + optionalSize > length) return length;
            byte[] optional = new byte[optionalSize]; executable.ReadExactly(optional);
            int directories = BinaryPrimitives.ReadUInt16LittleEndian(optional) switch { 0x10b => 96, 0x20b => 112, _ => 0 };
            if (directories == 0 || optionalSize < directories + 40 ||
                BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(directories - 4)) < 5) return length;
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(directories + 32));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(directories + 36));
            if (offset == 0 && size == 0) return length;
            if (size < 8 || offset < pe + 24L + optionalSize || (offset & 7) != 0 || offset + (long)size != length)
                throw new InvalidDataException("Invalid executable certificate table. Configure the installer before signing it.");
            // SignTool aligns WIN_CERTIFICATE to eight bytes. Footer markers end
            // in nonzero bytes, so remove at most that alignment padding.
            long end = offset;
            for (int i = 0; i < 7 && end > 0; i++)
            {
                executable.Position = end - 1;
                if (executable.ReadByte() != 0) break;
                end--;
            }
            return end;
        }
        finally { executable.Position = saved; }
    }

    public static bool IsSigned(Stream executable) => ContentLength(executable) != executable.Length;

    public static void RequireUnsigned(Stream executable)
    {
        if (IsSigned(executable))
            throw new InvalidDataException("This executable is already signed. Configure an unsigned template, then sign the final file.");
    }
}
