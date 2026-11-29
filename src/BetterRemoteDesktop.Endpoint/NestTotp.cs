using System.Security.Cryptography;
using System.Text;

namespace BetterRemoteDesktop.Endpoint;

/// <summary>
/// Pure .NET BCL RFC 6238 TOTP (6-digit, 30 s, HMAC-SHA1) and hashed single-use recovery code helper.
/// </summary>
internal static class NestTotp
{
    internal const int SecretBytes = 20;
    internal const int PeriodSeconds = 30;
    internal const int Digits = 6;
    internal const int DefaultRecoveryCodeCount = 10;
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const string RecoveryAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    internal static byte[] GenerateSecret() => RandomNumberGenerator.GetBytes(SecretBytes);

    internal static long CurrentStep(DateTimeOffset utcNow) => utcNow.ToUnixTimeSeconds() / PeriodSeconds;

    internal static string EncodeBase32(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return "";
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bitsLeft = 0;
        foreach (byte b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                sb.Append(Base32Alphabet[(buffer >> bitsLeft) & 31]);
            }
        }
        if (bitsLeft > 0) sb.Append(Base32Alphabet[(buffer << (5 - bitsLeft)) & 31]);
        return sb.ToString();
    }

    internal static byte[] DecodeBase32(string encoded)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        var clean = new List<byte>(encoded.Length);
        int buffer = 0, bitsLeft = 0;
        foreach (char raw in encoded)
        {
            if (raw is ' ' or '-' or '=') continue;
            char upper = char.ToUpperInvariant(raw);
            int idx = Base32Alphabet.IndexOf(upper);
            if (idx < 0) throw new FormatException("Invalid Base32 character.");
            buffer = (buffer << 5) | idx;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                clean.Add((byte)(buffer >> bitsLeft));
            }
        }
        return [.. clean];
    }

    internal static string BuildOtpAuthUri(string issuer, string username, string base32Secret)
    {
        string safeIssuer = Uri.EscapeDataString(string.IsNullOrWhiteSpace(issuer) ? "BiRD Nest" : issuer.Trim());
        string safeLabel = Uri.EscapeDataString($"{(string.IsNullOrWhiteSpace(issuer) ? "BiRD Nest" : issuer.Trim())}:{username}");
        return $"otpauth://totp/{safeLabel}?secret={Uri.EscapeDataString(base32Secret)}&issuer={safeIssuer}&algorithm=SHA1&digits={Digits}&period={PeriodSeconds}";
    }

    internal static string ComputeCode(byte[] secret, long timeStep)
    {
        Span<byte> counter = stackalloc byte[8];
        for (int i = 7; i >= 0; i--)
        {
            counter[i] = (byte)(timeStep & 0xff);
            timeStep >>= 8;
        }
        Span<byte> hmac = stackalloc byte[20];
        HMACSHA1.HashData(secret, counter, hmac);
        int offset = hmac[19] & 0x0f;
        int binary = ((hmac[offset] & 0x7f) << 24)
            | (hmac[offset + 1] << 16)
            | (hmac[offset + 2] << 8)
            | hmac[offset + 3];
        int otp = binary % 1_000_000;
        return otp.ToString("D6");
    }

    internal static bool Verify(byte[] secret, string? code, DateTimeOffset utcNow, long lastAcceptedStep, out long acceptedStep)
    {
        acceptedStep = 0;
        if (secret is not { Length: >= 10 } || string.IsNullOrWhiteSpace(code)) return false;
        string clean = code.Trim().Replace(" ", "").Replace("-", "");
        if (clean.Length != Digits || !clean.All(char.IsAsciiDigit)) return false;

        byte[] supplied = Encoding.ASCII.GetBytes(clean);
        long nowStep = CurrentStep(utcNow);
        for (long delta = -1; delta <= 1; delta++)
        {
            long step = nowStep + delta;
            if (step <= 0 || step <= lastAcceptedStep) continue;
            byte[] expected = Encoding.ASCII.GetBytes(ComputeCode(secret, step));
            if (CryptographicOperations.FixedTimeEquals(supplied, expected))
            {
                acceptedStep = step;
                return true;
            }
        }
        return false;
    }

    internal static string[] GenerateRecoveryCodes(int count = DefaultRecoveryCodeCount)
    {
        var codes = new string[count];
        Span<char> chars = stackalloc char[14];
        for (int i = 0; i < count; i++)
        {
            for (int j = 0; j < 14; j++)
            {
                if (j is 4 or 9) { chars[j] = '-'; continue; }
                chars[j] = RecoveryAlphabet[RandomNumberGenerator.GetInt32(RecoveryAlphabet.Length)];
            }
            codes[i] = new string(chars);
        }
        return codes;
    }

    internal static string NormalizeRecoveryCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToUpperInvariant(c));
        }
        return sb.ToString();
    }

    internal static byte[] HashRecoveryCode(byte[] salt, string rawCode)
    {
        byte[] norm = Encoding.UTF8.GetBytes(NormalizeRecoveryCode(rawCode));
        byte[] combined = new byte[salt.Length + norm.Length];
        salt.CopyTo(combined, 0);
        norm.CopyTo(combined.AsSpan(salt.Length));
        return SHA256.HashData(combined);
    }

    internal static bool TryConsumeRecoveryCode(byte[]? salt, string[]? existingHashes, string? rawCode, out string[] remainingHashes)
    {
        remainingHashes = existingHashes ?? [];
        if (salt is not { Length: >= 16 } || existingHashes is not { Length: > 0 }) return false;
        string norm = NormalizeRecoveryCode(rawCode);
        if (norm.Length != 12) return false;

        byte[] candidateHash = HashRecoveryCode(salt, norm);
        int matchedIndex = -1;
        for (int i = 0; i < existingHashes.Length; i++)
        {
            byte[] stored;
            try { stored = Convert.FromHexString(existingHashes[i]); }
            catch (FormatException) { continue; }
            if (stored.Length == candidateHash.Length &&
                CryptographicOperations.FixedTimeEquals(candidateHash, stored) &&
                matchedIndex < 0)
            {
                matchedIndex = i;
            }
        }
        if (matchedIndex < 0) return false;
        remainingHashes = existingHashes.Where((_, idx) => idx != matchedIndex).ToArray();
        return true;
    }
}
