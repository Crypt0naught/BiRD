using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace BetterRemoteDesktop;

// Pure managed RFC 7748 X25519 (Curve25519) keypair generation and DPAPI custody.
public static class WireGuardKeyPair
{
    public const string KeyFileName = "wireguard-key.bin";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("BiRD.WireGuard.KeyCustody.v1");
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger A24 = 121665;
    private static readonly byte[] BasePoint = BuildBasePoint();

    private static byte[] BuildBasePoint()
    {
        byte[] u = new byte[32];
        u[0] = 9;
        return u;
    }

    public static (byte[] PrivateKey, byte[] PublicKey) Generate()
    {
        byte[] priv = RandomNumberGenerator.GetBytes(32);
        ClampPrivateKey(priv);
        byte[] pub = DerivePublicKey(priv);
        return (priv, pub);
    }

    public static void ClampPrivateKey(byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("Curve25519 private key must be 32 bytes.", nameof(key));
        key[0] &= 248;
        key[31] &= 127;
        key[31] |= 64;
    }

    public static byte[] DerivePublicKey(ReadOnlySpan<byte> privateKey) => ScalarMult(privateKey, BasePoint);

    // RFC 7748 Section 5 Montgomery ladder for X25519.
    public static byte[] ScalarMult(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoord)
    {
        if (scalar.Length != 32) throw new ArgumentException("Scalar must be 32 bytes.", nameof(scalar));
        if (uCoord.Length != 32) throw new ArgumentException("u-coordinate must be 32 bytes.", nameof(uCoord));

        byte[] kBytes = scalar.ToArray();
        ClampPrivateKey(kBytes);
        byte[] uBytes = uCoord.ToArray();
        uBytes[31] &= 127; // Mask most significant bit per RFC 7748.

        BigInteger k = DecodeLittleEndian(kBytes);
        BigInteger x1 = DecodeLittleEndian(uBytes) % P;
        BigInteger x2 = BigInteger.One;
        BigInteger z2 = BigInteger.Zero;
        BigInteger x3 = x1;
        BigInteger z3 = BigInteger.One;
        int swap = 0;

        for (int t = 254; t >= 0; t--)
        {
            int kt = (int)((k >> t) & 1);
            swap ^= kt;
            if (swap != 0)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }
            swap = kt;

            BigInteger a = Mod(x2 + z2);
            BigInteger aa = Mod(a * a);
            BigInteger b = Mod(x2 - z2);
            BigInteger bb = Mod(b * b);
            BigInteger e = Mod(aa - bb);
            BigInteger c = Mod(x3 + z3);
            BigInteger d = Mod(x3 - z3);
            BigInteger da = Mod(d * a);
            BigInteger cb = Mod(c * b);

            BigInteger x3Sum = Mod(da + cb);
            x3 = Mod(x3Sum * x3Sum);
            BigInteger z3Diff = Mod(da - cb);
            z3 = Mod(x1 * Mod(z3Diff * z3Diff));
            x2 = Mod(aa * bb);
            z2 = Mod(e * Mod(aa + Mod(A24 * e)));
        }

        if (swap != 0)
        {
            (x2, x3) = (x3, x2);
            (z2, z3) = (z3, z2);
        }

        BigInteger result = Mod(x2 * BigInteger.ModPow(z2, P - 2, P));
        CryptographicOperations.ZeroMemory(kBytes);
        return EncodeLittleEndian32(result);
    }

    public static (byte[] PrivateKey, string PublicKeyBase64) LoadOrCreateProtected(string stateDirectory, bool machineScope)
    {
        string root = Path.GetFullPath(stateDirectory);
        Directory.CreateDirectory(root);
        EmbeddedSsh.RejectReparseAncestors(root);
        string path = Path.Combine(root, KeyFileName);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("WireGuard key file must not be a reparse point.");
        var scope = machineScope ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser;

        if (File.Exists(path))
        {
            byte[] cipher = File.ReadAllBytes(path);
            if (cipher.Length is <= 0 or > 4096) throw new InvalidDataException("Invalid protected WireGuard key size.");
            byte[] priv = ProtectedData.Unprotect(cipher, Entropy, scope);
            if (priv.Length != 32)
            {
                CryptographicOperations.ZeroMemory(priv);
                throw new InvalidDataException("Invalid WireGuard private key length.");
            }
            return (priv, Convert.ToBase64String(DerivePublicKey(priv)));
        }

        var (createdPriv, createdPub) = Generate();
        byte[] encrypted = ProtectedData.Protect(createdPriv, Entropy, scope);
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = machineScope
                ? FileSystemAclExtensions.Create(new FileInfo(staged), FileMode.CreateNew,
                    System.Security.AccessControl.FileSystemRights.WriteData | System.Security.AccessControl.FileSystemRights.WriteAttributes,
                    FileShare.None, 4096, FileOptions.None, Identity.PrivateFileForCurrentContext())
                : new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            File.Move(staged, path, overwrite: false);
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
        return (createdPriv, Convert.ToBase64String(createdPub));
    }

    private static BigInteger Mod(BigInteger v)
    {
        BigInteger r = v % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger DecodeLittleEndian(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: false);

    private static byte[] EncodeLittleEndian32(BigInteger value)
    {
        byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        byte[] output = new byte[32];
        Buffer.BlockCopy(raw, 0, output, 0, Math.Min(raw.Length, 32));
        return output;
    }
}
