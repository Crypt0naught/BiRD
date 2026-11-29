using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class ClipboardFingerprint
{
    // Excludes machine-specific sequence numbers and staging paths. Equal content is not a new copy.
    internal static string Compute(ClipboardBundle bundle)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { bundle.Offer.Kind, bundle.Offer.Parts }));
        byte[] buffer = new byte[65536];
        foreach (var stream in bundle.Streams)
        {
            long position = stream.Position;
            try
            {
                stream.Position = 0;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) != 0) digest.AppendData(buffer, 0, read);
            }
            finally { stream.Position = position; }
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }
}
