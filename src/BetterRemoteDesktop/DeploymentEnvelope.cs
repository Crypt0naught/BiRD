using System.Buffers.Binary;

namespace BetterRemoteDesktop;

public static class DeploymentEnvelope
{
    public const int MaxTicketBytes = 8192;
    private static ReadOnlySpan<byte> Marker => "BiRD deployment ticket v1"u8;

    public static byte[]? Read(Stream executable)
    {
        int footerSize = sizeof(int) + Marker.Length;
        long contentLength = ExecutableOverlay.ContentLength(executable);
        if (contentLength <= footerSize) return null;
        Span<byte> footer = stackalloc byte[footerSize];
        executable.Position = contentLength - footerSize;
        executable.ReadExactly(footer);
        if (!footer[sizeof(int)..].SequenceEqual(Marker)) return null;
        int size = BinaryPrimitives.ReadInt32LittleEndian(footer);
        if (size is < 1 or > MaxTicketBytes || contentLength <= footerSize + size)
            throw new InvalidDataException("Invalid embedded BiRD enrollment ticket.");
        executable.Position = contentLength - footerSize - size;
        var ticket = new byte[size];
        executable.ReadExactly(ticket);
        return ticket;
    }

    public static void Append(Stream executable, ReadOnlySpan<byte> ticket)
    {
        if (ticket.Length is < 1 or > MaxTicketBytes) throw new ArgumentException("Invalid deployment ticket length.");
        ExecutableOverlay.RequireUnsigned(executable);
        if (Read(executable) is not null) throw new InvalidDataException("Use the generic Host Only installer as the template.");
        executable.Seek(0, SeekOrigin.End);
        executable.Write(ticket);
        Span<byte> size = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(size, ticket.Length);
        executable.Write(size);
        executable.Write(Marker);
    }
}
