using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed record NestUpdatePublishCommand(string Op, string Component = "viewer", string? Package = null);
internal sealed record NestUpdatePublishStatus(string PublicKey, BrdUpdateRelease? Viewer, BrdUpdateRelease? Service);

// Only local authenticated administration can select packages. The signing key is
// DPAPI protected in private Nest state, and is included only in encrypted backups.
internal sealed class NestUpdatePublisher(string state)
{
    private sealed record SigningKey(byte[] Pkcs8);
    private readonly object gate = new();
    private string KeyPath => Path.Combine(state, "update-signing.bin");
    private string Updates => Path.Combine(state, "Updates");

    private ECDsa OpenKey()
    {
        using var held = File.Open(KeyPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var saved = PrivateNestFile.Read<SigningKey>(KeyPath, 8192);
        var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (saved is null) saved = new(signer.ExportPkcs8PrivateKey());
        try
        {
            signer.ImportPkcs8PrivateKey(saved.Pkcs8, out int consumed);
            if (consumed != saved.Pkcs8.Length || signer.KeySize != 256) throw new InvalidDataException("Invalid Nest signing key.");
            if (!File.Exists(KeyPath)) PrivateNestFile.Write(KeyPath, saved, 8192);
            return signer;
        }
        catch { signer.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(saved.Pkcs8); }
    }

    internal string PublicKey { get { lock (gate) { using var key = OpenKey(); return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()); } } }
    internal byte[] BackupKey() { lock (gate) { using var key = OpenKey(); return key.ExportPkcs8PrivateKey(); } }
    internal void RestoreKey(byte[] bytes)
    {
        using var key = ECDsa.Create(); key.ImportPkcs8PrivateKey(bytes, out int consumed);
        if (consumed != bytes.Length || key.KeySize != 256) throw new InvalidDataException("Invalid backup signing key.");
        lock (gate) PrivateNestFile.Write(KeyPath, new SigningKey(bytes), 8192);
    }

    internal NestUpdatePublishStatus Status() => new(PublicKey, Published("viewer"), Published("service"));
    private BrdUpdateRelease? Published(string component)
    {
        string path = Path.Combine(Updates, component, "manifest.json");
        if (!File.Exists(path)) return null;
        return BrdUpdate.VerifyManifest(File.ReadAllBytes(path), component, PublicKey, DateTimeOffset.MinValue);
    }

    internal BrdUpdateRelease Publish(string component, string package)
    {
        if (!Path.IsPathFullyQualified(package) || package.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Choose a local update package.");
        string fullPackage = Path.GetFullPath(package);
        if (Uri.TryCreate(fullPackage, UriKind.Absolute, out var uri) && uri.IsUnc)
            throw new ArgumentException("Choose a local update package.");
        var info = new FileInfo(fullPackage);
        if (!info.Exists || info.Extension != BrdUpdate.Extension(component) || info.Length is <= 0 or > 250 * 1024 * 1024 ||
            (info.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Choose a valid BiRD update package.");
        // Copy once into private Nest state to prevent TOCTOU swaps between inspection and signing.
        string staged = Path.Combine(state, "update-stage-" + Guid.NewGuid().ToString("N") + info.Extension);
        try
        {
            CopyBounded(fullPackage, staged, 250L * 1024 * 1024);
            long sequence;
            if (component == BrdUpdate.Viewer) sequence = PackageSequence(staged, "brd-client");
            else
            {
                using var archive = ZipFile.OpenRead(staged);
                if (archive.GetEntry("Update-BRDService.ps1") is null) throw new InvalidDataException("Choose the service update ZIP containing Update-BRDService.ps1.");
                var binary = archive.GetEntry("Host/brd.dll") ?? archive.GetEntry(@"Host\brd.dll")
                    ?? throw new InvalidDataException("Choose the Windows service update ZIP.");
                if (binary.Length is <= 0 or > 64 * 1024 * 1024) throw new InvalidDataException("Invalid host assembly size.");
                string probe = Path.Combine(state, "update-version-" + Guid.NewGuid().ToString("N") + ".dll");
                try
                {
                    using (var entryStream = binary.Open())
                    using (var probeFile = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        CopyStreamBounded(entryStream, probeFile, 64L * 1024 * 1024);
                    sequence = PackageSequence(probe, "brd");
                }
                finally { if (File.Exists(probe)) File.Delete(probe); }
            }
            return PublishVerified(component, staged, sequence);
        }
        finally { if (File.Exists(staged)) File.Delete(staged); }
    }

    private static void CopyBounded(string sourcePath, string destinationPath, long maxBytes)
    {
        using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        long copied = CopyStreamBounded(input, output, maxBytes);
        if (copied <= 0) throw new ArgumentException("Choose a valid BiRD update package.");
        output.Flush(flushToDisk: true);
    }

    private static long CopyStreamBounded(Stream input, Stream output, long maxBytes)
    {
        byte[] buffer = new byte[65536];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new InvalidDataException("Update package exceeds the maximum allowed size.");
            output.Write(buffer, 0, read);
        }
        return total;
    }

    private static long PackageSequence(string path, string product)
    {
        var metadata = FileVersionInfo.GetVersionInfo(path);
        if (metadata.ProductName != product) throw new InvalidDataException("Choose the BiRD viewer executable or Windows service update ZIP, rather than a setup installer.");
        string? version = metadata.ProductVersion?.Split('+')[0];
        if (!Version.TryParse(version, out var parsed)) throw new InvalidDataException("The package has no BiRD release version.");
        return BrdUpdate.VersionSequence(parsed);
    }

    internal BrdUpdateRelease PublishVerified(string component, string package, long sequence)
    {
        if (sequence <= 0) throw new ArgumentException("Use a positive release sequence.");
        lock (gate)
        {
            string directory = Path.Combine(Updates, component); Directory.CreateDirectory(directory);
            using var held = File.Open(Path.Combine(directory, "publish.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var source = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
            string hash = Convert.ToHexString(SHA256.HashData(source));
            var prior = Published(component);
            if (prior is not null && sequence <= prior.Sequence)
            {
                if (sequence == prior.Sequence && prior.Sha256 == hash)
                {
                    if (prior.Expires > DateTimeOffset.UtcNow.AddDays(7)) return prior;
                }
                else throw new InvalidDataException("Publish a newer version; an existing release cannot be replaced with different bytes.");
            }
            var release = new BrdUpdateRelease(component, sequence, DateTimeOffset.UtcNow.AddDays(30), source.Length, hash);
            string destination = Path.Combine(directory, hash + BrdUpdate.Extension(component));
            if (!File.Exists(destination))
            {
                string pending = destination + ".pending";
                try { source.Position = 0; using (var output = File.Create(pending)) { source.CopyTo(output); output.Flush(true); } File.Move(pending, destination); }
                finally { File.Delete(pending); }
            }
            using (var stored = File.OpenRead(destination))
                if (Convert.ToHexString(SHA256.HashData(stored)) != hash) throw new InvalidDataException("The stored update package was altered.");
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(release, Wire.Json);
            using var key = OpenKey();
            byte[] envelope = JsonSerializer.SerializeToUtf8Bytes(new BrdUpdateEnvelope(payload, key.SignData(payload, HashAlgorithmName.SHA256)), Wire.Json);
            string manifest = Path.Combine(directory, "manifest.json"), staged = manifest + ".pending";
            try { File.WriteAllBytes(staged, envelope); File.Move(staged, manifest, true); }
            finally { File.Delete(staged); }
            return release;
        }
    }
}
