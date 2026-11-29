using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestUpdateSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "BiRD-signing-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        var publisher = new NestUpdatePublisher(root);
        string publicKey = publisher.PublicKey;
        Check(new NestUpdatePublisher(root).PublicKey == publicKey, "Nest creates one persistent default signing identity");
        string fixture = Path.Combine(root, "fixture.exe"); File.WriteAllBytes(fixture, "isolated update fixture"u8.ToArray());
        long sequence = BrdUpdate.Sequence + 1;
        var release = publisher.PublishVerified(BrdUpdate.Viewer, fixture, sequence);
        string manifest = Path.Combine(root, "Updates", "viewer", "manifest.json");
        var verified = BrdUpdate.VerifyManifest(File.ReadAllBytes(manifest), BrdUpdate.Viewer, publicKey, DateTimeOffset.UtcNow);
        Check(verified == release && publisher.Status().Viewer == release, "backend publishes a correctly signed hashed package");
        var envelope = JsonSerializer.Deserialize<BrdUpdateEnvelope>(File.ReadAllBytes(manifest), Wire.Json)!;
        envelope.Signature[0] ^= 1;
        Reject(() => BrdUpdate.VerifyManifest(JsonSerializer.SerializeToUtf8Bytes(envelope, Wire.Json), BrdUpdate.Viewer, publicKey, DateTimeOffset.UtcNow),
            "altered signatures are rejected");
        Reject(() => BrdUpdate.VerifyManifest(File.ReadAllBytes(manifest), BrdUpdate.Service, publicKey, DateTimeOffset.UtcNow), "wrong components are rejected");
        Check(publisher.PublishVerified(BrdUpdate.Viewer, fixture, sequence) == release, "identical publication retries are idempotent");
        File.WriteAllText(fixture, "different bytes");
        Reject(() => publisher.PublishVerified(BrdUpdate.Viewer, fixture, sequence), "the same release cannot be replaced with different bytes");
        Check(publisher.PublishVerified(BrdUpdate.Viewer, fixture, sequence + 1).Sequence == sequence + 1, "newer signed releases can be published");
        byte[] privateKey = publisher.BackupKey();
        try
        {
            Check(!File.ReadAllBytes(Path.Combine(root, "update-signing.bin")).AsSpan().SequenceEqual(privateKey), "private signing material is protected at rest");
            string restored = Path.Combine(root, "restored"); Identity.ProtectDirectory(restored);
            var replacement = new NestUpdatePublisher(restored); replacement.RestoreKey(privateKey);
            Check(replacement.PublicKey == publicKey, "protected backup restoration preserves viewer trust");
        }
        finally { CryptographicOperations.ZeroMemory(privateKey); }
        Check(BrdUpdate.VersionSequence(new(1, 0, 11)) > BrdUpdate.VersionSequence(new(1, 0, 10)), "ordinary build versions provide increasing default update sequences");
        File.Delete(fixture);
        Console.WriteLine("Nest update signing self-test passed.");

        static void Reject(Action action, string message)
        {
            bool rejected = false;
            try { action(); } catch (Exception ex) when (ex is InvalidDataException or CryptographicException or JsonException) { rejected = true; }
            Check(rejected, message);
        }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
