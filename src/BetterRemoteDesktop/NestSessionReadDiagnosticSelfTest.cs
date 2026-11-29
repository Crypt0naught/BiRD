using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class NestSessionReadDiagnosticSelfTest
{
    internal static void DisposableFixture()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-session-read-fixture-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        int passed = 0;
        void Check(bool valid) { if (!valid) throw new InvalidOperationException("Disposable diagnostic fixture check failed."); passed++; }
        try
        {
            string file = Path.Combine(root, "synthetic-session.bin");
            PrivateNestFile.Write(file, new { relay = "wss://nest.example.invalid/relay", login = new {
                username = "fixture-user", token = new string('A', 64), expires = DateTimeOffset.UtcNow.AddDays(1), mustChange = false } }, 8192);
            Check(NestCli.DiagnoseSessionFile(file) is { LocalReadable: true, Stage: "validate", ServerValidated: false });
            foreach (var stage in Enum.GetValues<NestPrivateReadStage>())
            {
                var result = NestCli.DiagnoseSessionFile(file, next => { if (next == stage) throw new FileNotFoundException("SECRET", "SECRET"); });
                Check(!result.LocalReadable && result.Outcome == "file-not-found" && result.NativeErrorCode == 2 &&
                    !JsonSerializer.Serialize(result, Wire.Json).Contains("SECRET"));
                Check(File.Exists(file)); // The same top-level error does not prove the session file is gone.
            }
            Check(NestCli.DiagnoseSessionFile(Path.Combine(root, "missing.bin")) is { LocalReadable: false, Stage: "attributes", Outcome: "file-not-found", NativeErrorCode: 2 });
            string empty = Path.Combine(root, "empty.bin"); File.WriteAllBytes(empty, []);
            Check(NestCli.DiagnoseSessionFile(empty) is { LocalReadable: false, Stage: "length", Outcome: "data-invalid" });
            string corrupt = Path.Combine(root, "corrupt.bin"); File.WriteAllBytes(corrupt, [1, 2, 3]);
            Check(NestCli.DiagnoseSessionFile(corrupt) is { LocalReadable: false, Stage: "decrypt", Outcome: "cryptographic-failure" });
            string badJson = Path.Combine(root, "bad-json.bin");
            byte[] plaintext = System.Text.Encoding.UTF8.GetBytes("{SYNTHETIC-INVALID-JSON");
            try { File.WriteAllBytes(badJson, ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
            Check(NestCli.DiagnoseSessionFile(badJson) is { LocalReadable: false, Stage: "json", Outcome: "json-invalid" });
            string badModel = Path.Combine(root, "bad-model.bin"); PrivateNestFile.Write(badModel, new { invalid = true }, 8192);
            Check(NestCli.DiagnoseSessionFile(badModel) is { LocalReadable: false, Stage: "validate", Outcome: "data-invalid" });
            Check(NestCli.DiagnoseSessionFile(file) is { LocalReadable: true });
            Console.WriteLine($"PASS {passed} disposable session-file checks: actual shared reader, CurrentUser DPAPI, stage fault injection and safe output; no real account, vault or network.");
        }
        finally
        {
            string absolute = Path.GetFullPath(root);
            if (Path.GetDirectoryName(absolute) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
                !Path.GetFileName(absolute).StartsWith("bird-session-read-fixture-", StringComparison.Ordinal))
                throw new IOException("Unexpected fixture cleanup path.");
            Directory.Delete(absolute, recursive: true);
        }
    }

    internal static void Run()
    {
        int passed = 0;
        void Check(bool valid) { if (!valid) throw new InvalidOperationException("Diagnostic privacy/mapping check failed."); passed++; }
        Check(NestCli.DiagnoseSessionFile("relative-session.bin") is { LocalReadable: false, Stage: "preflight", Outcome: "absolute-reference-required" });
        foreach (var stage in Enum.GetValues<NestPrivateReadStage>())
        {
            var result = NestCli.DiagnoseSessionFile(report => { report(stage); throw new FileNotFoundException("SECRET-MESSAGE", "SECRET-PATH"); });
            var encoded = JsonSerializer.Serialize(result, Wire.Json);
            Check(!result.LocalReadable && result.Outcome == "file-not-found" && result.NativeErrorCode == 2 && !encoded.Contains("SECRET") &&
                !result.ServerValidated && !result.LoginAttempted && !result.CredentialRead);
        }
        foreach (var (error, expected) in new (Exception, string)[] {
            (new DirectoryNotFoundException("SECRET"), "directory-not-found"), (new UnauthorizedAccessException("SECRET"), "access-denied"),
            (new CryptographicException("SECRET"), "cryptographic-failure"), (new JsonException("SECRET"), "json-invalid"),
            (new InvalidDataException("SECRET"), "data-invalid"), (new ArgumentException("SECRET"), "argument-invalid"),
            (new IOException("SECRET"), "io-failure"), (new InvalidOperationException("SECRET"), "other-failure"),
            (new NestSessionProblem("password-change-required", "SECRET", "SECRET"), "password-change-required") })
        {
            var result = NestCli.DiagnoseSessionFile(report => { report(NestPrivateReadStage.Decrypt); throw error; });
            Check(result is { LocalReadable: false, Stage: "decrypt" } && result.Outcome == expected && !JsonSerializer.Serialize(result, Wire.Json).Contains("SECRET"));
        }
        var ready = NestCli.DiagnoseSessionFile(report => report(NestPrivateReadStage.Validate));
        Check(ready is { LocalReadable: true, Stage: "validate", Outcome: "local-readable", ServerValidated: false, LoginAttempted: false, CredentialRead: false });
        Console.WriteLine($"PASS {passed} synthetic session-file diagnostic checks; no file, DPAPI, network or credential operations.");
    }
}
