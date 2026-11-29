using System.Security.Cryptography;
using System.Text;

namespace BetterRemoteDesktop;

public sealed record NestAccountReference(string Relay, string Username);

public sealed record NestSavedAccount(string Relay, string Username, NestLogin? Login, NestProfile[] Profiles, NestCommand[] Pending)
{
    public const int MaximumBytes = 4 * 1024 * 1024;
    public static string ViewerDirectory => Path.Combine(Identity.DefaultDirectory, "ClientConnections") + ".nest";

    public static string FilePath(string directory, string relay, string username) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relay + "\n" + username.ToUpperInvariant()))) + ".bin");

    public static NestSavedAccount? ReadCurrent(string directory)
    {
        var reference = PrivateNestFile.Read<NestAccountReference>(Path.Combine(directory, "last.bin"), 8192);
        if (reference is not { Relay.Length: > 0 and <= 2048, Username.Length: >= 3 and <= 32 }) return null;
        var saved = PrivateNestFile.Read<NestSavedAccount>(FilePath(directory, reference.Relay, reference.Username), MaximumBytes);
        return saved is { Login.MustChange: false } && saved.Relay == reference.Relay && saved.Username == reference.Username
            ? saved : null;
    }
}
