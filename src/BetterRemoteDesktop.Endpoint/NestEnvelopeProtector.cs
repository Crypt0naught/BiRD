using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

/// <summary>
/// Portable AES-256-GCM envelope protector (<c>BRDENV01</c>) allowing Nest state blobs to fail over
/// across multiple HA nodes using a shared keyring instead of node-locked CurrentUser DPAPI.
/// </summary>
internal sealed class NestEnvelopeProtector : INestBlobProtector
{
    internal static readonly byte[] Magic = "BRDENV01"u8.ToArray();
    internal const byte CurrentVersion = 1;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int KeyBytes = 32;
    private const int MaxKeyIdBytes = 64;

    internal static readonly string[] KnownStateBlobFiles =
    [
        "nest.bin",
        "reservations.bin",
        "update-signing.bin",
        "backup-settings.bin",
        "viewer-download.bin",
        "oidc-config.bin",
        "restore-pending.bin"
    ];

    private sealed record KeyringFile(string ActiveKeyId, Dictionary<string, string> Keys);

    private readonly string activeKeyId;
    private readonly byte[] activeKeyIdBytes;
    private readonly Dictionary<string, byte[]> keys;
    private readonly bool allowLegacyDpapiFallback;

    private NestEnvelopeProtector(string activeKeyId, Dictionary<string, byte[]> keys, bool allowLegacyDpapiFallback)
    {
        this.activeKeyId = ValidKeyId(activeKeyId);
        this.activeKeyIdBytes = Encoding.UTF8.GetBytes(this.activeKeyId);
        this.keys = keys;
        if (!keys.ContainsKey(this.activeKeyId))
            throw new InvalidDataException($"Active key ID '{this.activeKeyId}' is missing from keyring.");
        this.allowLegacyDpapiFallback = allowLegacyDpapiFallback;
    }

    internal string ActiveKeyId => activeKeyId;

    internal static bool IsEnvelope(ReadOnlySpan<byte> data) =>
        data.Length >= Magic.Length && data[..Magic.Length].SequenceEqual(Magic);

    internal static string ReadKeyId(ReadOnlySpan<byte> data)
    {
        if (!IsEnvelope(data) || data.Length < Magic.Length + 2)
            throw new CryptographicException("Data is not a BRDENV01 envelope.");
        if (data[Magic.Length] != CurrentVersion)
            throw new CryptographicException("Unsupported BRDENV01 envelope version.");
        int keyIdLen = data[Magic.Length + 1];
        if (keyIdLen is < 1 or > MaxKeyIdBytes || data.Length < Magic.Length + 2 + keyIdLen + NonceBytes + TagBytes)
            throw new CryptographicException("Invalid BRDENV01 header.");
        return Encoding.UTF8.GetString(data.Slice(Magic.Length + 2, keyIdLen));
    }

    internal static NestEnvelopeProtector? TryLoadForState(string stateDirectory, bool allowLegacyDpapiFallback = true)
    {
        string? inline = Environment.GetEnvironmentVariable("BIRD_NEST_MASTER_KEY");
        if (!string.IsNullOrWhiteSpace(inline))
            return Parse(inline.Trim(), allowLegacyDpapiFallback);

        string? envFile = Environment.GetEnvironmentVariable("BIRD_NEST_MASTER_KEY_FILE");
        if (!string.IsNullOrWhiteSpace(envFile))
        {
            string resolved = Path.GetFullPath(envFile.Trim());
            if (!File.Exists(resolved)) throw new FileNotFoundException("Configured BIRD_NEST_MASTER_KEY_FILE was not found.", resolved);
            return LoadFile(resolved, allowLegacyDpapiFallback);
        }

        string defaultKeyFile = Path.Combine(stateDirectory, "nest-master.key");
        return File.Exists(defaultKeyFile) ? LoadFile(defaultKeyFile, allowLegacyDpapiFallback) : null;
    }

    internal static NestEnvelopeProtector LoadFile(string keyPath, bool allowLegacyDpapiFallback = true) =>
        Parse(File.ReadAllText(keyPath, Encoding.UTF8).Trim(), allowLegacyDpapiFallback);

    internal static NestEnvelopeProtector Parse(string content, bool allowLegacyDpapiFallback = true)
    {
        if (content.StartsWith('{'))
        {
            var ring = JsonSerializer.Deserialize<KeyringFile>(content, Wire.Json)
                ?? throw new InvalidDataException("Invalid Nest keyring JSON.");
            if (ring.Keys is null || ring.Keys.Count == 0)
                throw new InvalidDataException("Nest keyring contains no keys.");
            var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var (id, b64) in ring.Keys)
            {
                string validId = ValidKeyId(id);
                byte[] decoded = DecodeKey(b64);
                map[validId] = decoded;
            }
            return new NestEnvelopeProtector(ring.ActiveKeyId, map, allowLegacyDpapiFallback);
        }

        byte[] single = DecodeKey(content);
        return new NestEnvelopeProtector("k1", new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k1"] = single }, allowLegacyDpapiFallback);
    }

    public byte[] Protect(byte[] plaintext, string purpose)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        string normPurpose = NormalizePurpose(purpose);
        byte[] key = keys[activeKeyId];
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceBytes);

        int headerLen = Magic.Length + 2 + activeKeyIdBytes.Length;
        byte[] output = new byte[headerLen + NonceBytes + TagBytes + plaintext.Length];
        Magic.CopyTo(output, 0);
        output[Magic.Length] = CurrentVersion;
        output[Magic.Length + 1] = checked((byte)activeKeyIdBytes.Length);
        activeKeyIdBytes.CopyTo(output, Magic.Length + 2);
        nonce.CopyTo(output, headerLen);

        byte[] aad = BuildAad(output.AsSpan(0, headerLen), normPurpose);
        var tagSpan = output.AsSpan(headerLen + NonceBytes, TagBytes);
        var cipherSpan = output.AsSpan(headerLen + NonceBytes + TagBytes);
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plaintext, cipherSpan, tagSpan, aad);
        return output;
    }

    public byte[] Unprotect(byte[] ciphertext, string purpose)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        if (!IsEnvelope(ciphertext))
        {
            if (!allowLegacyDpapiFallback)
                throw new CryptographicException("Encrypted Nest file uses node-local DPAPI and legacy fallback is disabled.");
            return LegacyDpapiUnprotect(ciphertext);
        }

        string normPurpose = NormalizePurpose(purpose);
        if (ciphertext.Length < Magic.Length + 2)
            throw new CryptographicException("Truncated BRDENV01 envelope.");
        if (ciphertext[Magic.Length] != CurrentVersion)
            throw new CryptographicException("Unsupported BRDENV01 envelope version.");
        int keyIdLen = ciphertext[Magic.Length + 1];
        int headerLen = Magic.Length + 2 + keyIdLen;
        int minLen = headerLen + NonceBytes + TagBytes;
        if (keyIdLen is < 1 or > MaxKeyIdBytes || ciphertext.Length < minLen)
            throw new CryptographicException("Malformed BRDENV01 header.");

        string keyId = Encoding.UTF8.GetString(ciphertext, Magic.Length + 2, keyIdLen);
        if (!keys.TryGetValue(keyId, out var key))
            throw new CryptographicException($"Envelope references unknown key ID '{keyId}'.");

        ReadOnlySpan<byte> nonce = ciphertext.AsSpan(headerLen, NonceBytes);
        ReadOnlySpan<byte> tag = ciphertext.AsSpan(headerLen + NonceBytes, TagBytes);
        ReadOnlySpan<byte> cipherSpan = ciphertext.AsSpan(minLen);
        byte[] aad = BuildAad(ciphertext.AsSpan(0, headerLen), normPurpose);
        byte[] plaintext = new byte[cipherSpan.Length];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, cipherSpan, tag, plaintext, aad);
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    internal static void InitializeKeyFile(string keyPath, string keyId = "k1")
    {
        string fullPath = Path.GetFullPath(keyPath);
        if (File.Exists(fullPath))
            throw new IOException("Master key file already exists.");
        string dir = Path.GetDirectoryName(fullPath)!;
        Identity.ProtectDirectory(dir);
        string validId = ValidKeyId(keyId);
        byte[] key = RandomNumberGenerator.GetBytes(KeyBytes);
        try
        {
            var ring = new KeyringFile(validId, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [validId] = Convert.ToBase64String(key)
            });
            WriteKeyFileAtomic(fullPath, ring);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static int MigrateStateDirectory(string stateDirectory, NestEnvelopeProtector protector)
    {
        string dir = Path.GetFullPath(stateDirectory);
        int count = 0;
        foreach (string name in KnownStateBlobFiles)
        {
            string file = Path.Combine(dir, name);
            if (!File.Exists(file)) continue;
            byte[] current = File.ReadAllBytes(file);
            if (IsEnvelope(current) && string.Equals(ReadKeyId(current), protector.ActiveKeyId, StringComparison.Ordinal))
                continue;
            byte[] plain = protector.Unprotect(current, name);
            try
            {
                byte[] updated = protector.Protect(plain, name);
                WriteAtomic(file, updated);
                count++;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        return count;
    }

    internal static (string NewKeyId, int ReencryptedCount) RotateKey(string stateDirectory, string keyPath, string? newKeyId = null)
    {
        string fullKeyPath = Path.GetFullPath(keyPath);
        var current = LoadFile(fullKeyPath, allowLegacyDpapiFallback: true);
        string nextId = ValidKeyId(newKeyId ?? $"k-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(2))}");
        if (current.keys.ContainsKey(nextId))
            throw new IOException($"Key ID '{nextId}' already exists in keyring.");

        byte[] nextKey = RandomNumberGenerator.GetBytes(KeyBytes);
        var merged = new Dictionary<string, byte[]>(current.keys, StringComparer.Ordinal) { [nextId] = nextKey };
        var encoded = merged.ToDictionary(k => k.Key, k => Convert.ToBase64String(k.Value), StringComparer.Ordinal);
        WriteKeyFileAtomic(fullKeyPath, new KeyringFile(nextId, encoded));

        var rotated = new NestEnvelopeProtector(nextId, merged, allowLegacyDpapiFallback: true);
        int migrated = MigrateStateDirectory(stateDirectory, rotated);
        return (nextId, migrated);
    }

    private static void WriteKeyFileAtomic(string keyPath, KeyringFile ring)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(ring, Wire.Json);
        try { WriteAtomic(keyPath, json); }
        finally { CryptographicOperations.ZeroMemory(json); }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(staged, path, overwrite: true);
        }
        finally { File.Delete(staged); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] LegacyDpapiUnprotect(byte[] encrypted) =>
        ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);

    private static byte[] BuildAad(ReadOnlySpan<byte> header, string purpose)
    {
        byte[] pBytes = Encoding.UTF8.GetBytes(purpose);
        byte[] aad = new byte[header.Length + pBytes.Length];
        header.CopyTo(aad);
        pBytes.CopyTo(aad.AsSpan(header.Length));
        return aad;
    }

    private static string ValidKeyId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || Encoding.UTF8.GetByteCount(id) is < 1 or > MaxKeyIdBytes ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Use a 1–64 character ASCII key identifier ([A-Za-z0-9._-]).");
        return id;
    }

    private static string NormalizePurpose(string purpose) =>
        string.IsNullOrWhiteSpace(purpose) ? "nest.bin" : purpose.Trim().ToLowerInvariant();

    private static byte[] DecodeKey(string base64)
    {
        byte[] raw = Convert.FromBase64String(base64.Trim());
        if (raw.Length != KeyBytes)
        {
            CryptographicOperations.ZeroMemory(raw);
            throw new InvalidDataException($"Master key must decode to {KeyBytes} bytes.");
        }
        return raw;
    }
}
