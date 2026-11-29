using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

// Fixed 32-byte WireGuard Curve25519 key value type for zero-allocation relay routing lookups.
public readonly struct WgKey32 : IEquatable<WgKey32>
{
    public readonly ulong A;
    public readonly ulong B;
    public readonly ulong C;
    public readonly ulong D;

    public WgKey32(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 32) throw new ArgumentException("WireGuard key must be exactly 32 bytes.", nameof(bytes));
        A = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(0, 8));
        B = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8, 8));
        C = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(16, 8));
        D = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(24, 8));
    }

    public static WgKey32 FromBase64(string base64Key) => new(WireGuardConfig.DecodeKey32(base64Key));

    public void CopyTo(Span<byte> destination)
    {
        if (destination.Length < 32) throw new ArgumentException("Destination buffer must be at least 32 bytes.", nameof(destination));
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(0, 8), A);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(8, 8), B);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(16, 8), C);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(24, 8), D);
    }

    public bool Equals(WgKey32 other) => A == other.A && B == other.B && C == other.C && D == other.D;
    public override bool Equals(object? obj) => obj is WgKey32 other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(A, B, C, D);
    public static bool operator ==(WgKey32 left, WgKey32 right) => left.Equals(right);
    public static bool operator !=(WgKey32 left, WgKey32 right) => !left.Equals(right);
}

// Binary framing constants for WireGuard-over-Nest WebSocket datagram relay (Role = "wg-relay").
// Each WebSocket binary message carries exactly one encrypted WireGuard UDP datagram:
//   [0..31]  32-byte raw Curve25519 peer public key (destination on upload, source on download)
//   [32..N]  Opaque kernel WireGuard UDP datagram payload
public static class WireGuardRelayProtocol
{
    public const string Role = "wg-relay";
    public const int KeySize = 32;
    public const int MinWireGuardDatagramBytes = 16;
    public const int MaxWireGuardDatagramBytes = 2048;
    public const int MinEnvelopeBytes = KeySize + MinWireGuardDatagramBytes;
    public const int MaxEnvelopeBytes = KeySize + MaxWireGuardDatagramBytes;
    public const int ChannelCapacity = 256;
}
