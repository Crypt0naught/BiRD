using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Local file readability only. No Nest requests, credential reads or writes.
internal sealed record NestSessionFileDiagnostic(bool LocalReadable, string Stage, string Outcome, int? NativeErrorCode)
{
    public string Schema => "bird.session-file-diagnostic.v1";
    public bool ServerValidated => false;
    public bool LoginAttempted => false;
    public bool CredentialRead => false;
}

internal static partial class NestCli
{
    internal static NestSessionFileDiagnostic DiagnoseSessionFile(string file, Action<NestPrivateReadStage>? beforeStage = null) =>
        !Path.IsPathFullyQualified(file) ? new(false, "preflight", "absolute-reference-required", null) :
            DiagnoseSessionFile(progress => { _ = ReadSessionCore(file, next => { progress(next); beforeStage?.Invoke(next); }); });

    // This seam allows privacy/error mapping tests without touching a file.
    internal static NestSessionFileDiagnostic DiagnoseSessionFile(Action<Action<NestPrivateReadStage>> read)
    {
        var stage = NestPrivateReadStage.Attributes;
        try
        {
            read(next => stage = next);
            return new(true, StageName(stage), "local-readable", null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string outcome = ex switch
            {
                FileNotFoundException => "file-not-found",
                DirectoryNotFoundException => "directory-not-found",
                UnauthorizedAccessException => "access-denied",
                CryptographicException => "cryptographic-failure",
                JsonException => "json-invalid",
                InvalidDataException => "data-invalid",
                NestSessionProblem { Code: "password-change-required" } => "password-change-required",
                ArgumentException => "argument-invalid",
                IOException => "io-failure",
                _ => "other-failure"
            };
            // Never emit exception messages, filenames, data, stack or arbitrary
            // exception types. Only a real Win32 HRESULT contributes an integer.
            int? native = ex is Win32Exception win32 ? win32.NativeErrorCode :
                (unchecked((uint)ex.HResult) & 0xffff0000u) == 0x80070000u ? ex.HResult & 0xffff : null;
            if (native is < 0 or > 65535) native = null;
            return new(false, StageName(stage), outcome, native);
        }
    }

    private static string StageName(NestPrivateReadStage stage) => stage switch
    {
        NestPrivateReadStage.Attributes => "attributes", NestPrivateReadStage.ReaderEntry => "reader-entry",
        NestPrivateReadStage.Exists => "exists", NestPrivateReadStage.Open => "open", NestPrivateReadStage.Length => "length",
        NestPrivateReadStage.Read => "read", NestPrivateReadStage.Decrypt => "decrypt", NestPrivateReadStage.Json => "json",
        NestPrivateReadStage.Validate => "validate", _ => "unknown"
    };
}
