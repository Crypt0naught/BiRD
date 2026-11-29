using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal static class NestCredentialStore
{
    private const int Generic = 1, LocalMachine = 2, NotFound = 1168;

    private static string Target(string relay, string username) =>
        "BiRD Nest/" + new Uri(relay).AbsoluteUri + "/" + username.ToLowerInvariant();

    internal static string? Read(string relay, string username)
    {
        if (!CredRead(Target(relay, username), Generic, 0, out var pointer))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == NotFound) return null;
            throw new NestSessionProblem("credential-user-context", "Windows Credential Manager could not open this Nest credential.",
                "Run explicit sign-in under the Windows user that saved it. If it exists only on another computer, use explicit nest-link device approval; do not export credentials or register a duplicate account.", error);
        }
        try
        {
            var entry = Marshal.PtrToStructure<Credential>(pointer);
            if (entry.UserName is null || !entry.UserName.Equals(username, StringComparison.OrdinalIgnoreCase) ||
                entry.BlobSize is < 24 or > 256 || (entry.BlobSize & 1) != 0 || entry.Blob == IntPtr.Zero)
                throw new NestSessionProblem("credential-invalid", "The saved Nest credential is invalid.",
                    "Verify this Windows user's existing Nest credential or use explicit device approval. No registration or credential repair was attempted.");
            return Marshal.PtrToStringUni(entry.Blob, entry.BlobSize / sizeof(char));
        }
        finally { CredFree(pointer); }
    }

    internal static void Write(string relay, string username, string password)
    {
        IntPtr blob = Marshal.StringToCoTaskMemUni(password);
        try
        {
            var entry = new Credential
            {
                Type = Generic, Target = Target(relay, username), UserName = username,
                BlobSize = password.Length * sizeof(char), Blob = blob, Persist = LocalMachine
            };
            if (!CredWrite(ref entry, 0))
                throw new IOException("Could not store this Nest account in Windows Credential Manager.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        internal int Flags, Type;
        internal string? Target, Comment;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        internal int BlobSize;
        internal IntPtr Blob;
        internal int Persist, AttributeCount;
        internal IntPtr Attributes;
        internal string? TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr entry);
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential entry, int flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr entry);
}
