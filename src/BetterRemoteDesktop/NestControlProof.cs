using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record NestControlEnrollment(string Url, string HostId);
public sealed record NestControlChallenge(string Nonce, NestControlEnrollment[] Enrollments);

public sealed record NestControlProof(string HostId, string Account, long Expires, string Signature)
{
    public static bool ValidChallenge(string? challenge) =>
        challenge is { Length: 64 } && challenge.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") < 0;

    public static NestControlProof Issue(string hostId, string hostKey, string account, string challenge, DateTimeOffset now)
    {
        var proof = new NestControlProof(hostId, account, now.AddMinutes(1).ToUnixTimeSeconds(), "");
        return proof with { Signature = proof.Sign(hostKey, challenge) };
    }

    internal ControlAccount? Verify(IEnumerable<CloudEndpoint> enrollments, string challenge, DateTimeOffset now)
    {
        if (Account is not { Length: >= 3 and <= 32 } || HostId is not { Length: > 0 and <= 100 } ||
            Signature is not { Length: 64 } || Expires <= now.ToUnixTimeSeconds() ||
            Expires > now.AddMinutes(2).ToUnixTimeSeconds())
            return null;
        foreach (var enrollment in enrollments)
        {
            if (HostId == enrollment.HostId && Wire.SecretEquals(Signature, Sign(enrollment.Key, challenge)))
                return new ControlAccount(NestProtocol.AccountUri(enrollment.Url), Account);
        }
        return null;
    }

    private string Sign(string key, string challenge)
    {
        // Include the connection's nonce so a proof from another viewer or host cannot be replayed.
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { purpose = "bird-control-v1", HostId, challenge, Account, Expires });
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), payload));
    }
}

internal sealed record ControlAccount(Uri Nest, string Name);
