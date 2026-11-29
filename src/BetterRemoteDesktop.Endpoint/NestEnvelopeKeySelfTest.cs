using System.Security.Cryptography;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestEnvelopeKeySelfTest
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool ok, string label) { if (!ok) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }

        string root = Path.Combine(Path.GetTempPath(), "bird-envelope-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        try
        {
            string keyPath = Path.Combine(root, "nest-master.key");
            string stateDir = Path.Combine(root, "state");
            Identity.ProtectDirectory(stateDir);

            // 1. Write legacy node-local DPAPI files (accounts + update signing key) before HA migration.
            string accountsPath = Path.Combine(stateDir, "nest.bin");
            string endpointPath = Path.Combine(stateDir, "endpoint.json");
            new EndpointConfig(EndpointConfig.NewKey(), [], [], []).Save(endpointPath);
            using (var accounts = new NestAccounts(accountsPath, endpointConfigPath: endpointPath))
            {
                var reg = accounts.Execute(new("register", "alice", "ha-test-password-123"), null, "fixture");
                Check(reg.Status == 200 && reg.Reply.Login is not null, "legacy DPAPI account file created");
            }
            byte[] rawBefore = File.ReadAllBytes(accountsPath);
            Check(!NestEnvelopeProtector.IsEnvelope(rawBefore), "legacy nest.bin does not carry BRDENV01 magic before migration");

            var publisher = new NestUpdatePublisher(stateDir);
            string signingPath = Path.Combine(stateDir, "update-signing.bin");
            Check(publisher.PublicKey.Length > 40 && File.Exists(signingPath), "legacy DPAPI update-signing.bin created");

            // 2. Initialize keyring and migrate legacy state directory to BRDENV01.
            NestEnvelopeProtector.InitializeKeyFile(keyPath, "k1");
            var protector = NestEnvelopeProtector.LoadFile(keyPath, allowLegacyDpapiFallback: true);
            int migrated = NestEnvelopeProtector.MigrateStateDirectory(stateDir, protector);
            Check(migrated >= 2, $"migrated legacy state blobs to BRDENV01 ({migrated} files)");
            byte[] rawAfter = File.ReadAllBytes(accountsPath);
            Check(NestEnvelopeProtector.IsEnvelope(rawAfter) && NestEnvelopeProtector.ReadKeyId(rawAfter) == "k1",
                "migrated nest.bin starts with BRDENV01 magic and active KeyId k1");

            // 3. Simulate passive HA failover node with legacy DPAPI fallback strictly disabled.
            var nodeBProtector = NestEnvelopeProtector.LoadFile(keyPath, allowLegacyDpapiFallback: false);
            var prevDefault = PrivateNestFile.DefaultProtector;
            PrivateNestFile.DefaultProtector = nodeBProtector;
            try
            {
                using var nodeBAccounts = new NestAccounts(accountsPath, endpointConfigPath: endpointPath);
                var signIn = nodeBAccounts.Execute(new("login", "alice", "ha-test-password-123"), null, "fixture");
                Check(signIn.Status == 200 && signIn.Reply.Login?.Username == "alice",
                    "secondary HA node decrypts nest.bin and signs in with DPAPI fallback disabled");

                var nodeBPublisher = new NestUpdatePublisher(stateDir);
                Check(nodeBPublisher.PublicKey == publisher.PublicKey,
                    "secondary HA node decrypts update-signing.bin without DPAPI");

                // 4. Verify AAD file-purpose binding blocks cross-file ciphertext swaps.
                string swappedPath = Path.Combine(stateDir, "reservations.bin");
                File.Copy(signingPath, swappedPath, overwrite: true);
                bool purposeRejected = false;
                try { _ = PrivateNestFile.Read<object>(swappedPath, 65536); }
                catch (CryptographicException) { purposeRejected = true; }
                Check(purposeRejected, "AAD file-purpose binding rejects swapping update-signing.bin into reservations.bin");
                File.Delete(swappedPath);

                // 5. Verify ciphertext tampering is rejected by GCM tag.
                byte[] tampered = (byte[])rawAfter.Clone();
                tampered[^1] ^= 0x5A;
                bool tagRejected = false;
                try { _ = nodeBProtector.Unprotect(tampered, "nest.bin"); }
                catch (CryptographicException) { tagRejected = true; }
                Check(tagRejected, "GCM authentication tag rejects tampered BRDENV01 ciphertext");

                // 6. Rotate key to k2 and verify re-encryption under new KeyId.
                var (newKeyId, rotatedCount) = NestEnvelopeProtector.RotateKey(stateDir, keyPath, "k2");
                Check(newKeyId == "k2" && rotatedCount >= 2, $"rotated keyring to {newKeyId} across {rotatedCount} blobs");
                Check(NestEnvelopeProtector.ReadKeyId(File.ReadAllBytes(accountsPath)) == "k2",
                    "rotated nest.bin now uses active KeyId k2");
                PrivateNestFile.DefaultProtector = NestEnvelopeProtector.LoadFile(keyPath, allowLegacyDpapiFallback: false);
                using var rotatedAccounts = new NestAccounts(accountsPath, endpointConfigPath: endpointPath);
                var postRotate = rotatedAccounts.Execute(new("login", "alice", "ha-test-password-123"), null, "fixture");
                Check(postRotate.Status == 200, "rotated nest.bin decrypts and authenticates cleanly under k2");
            }
            finally { PrivateNestFile.DefaultProtector = prevDefault; }

            Console.WriteLine($"Envelope key self-tests passed: {checks}.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
