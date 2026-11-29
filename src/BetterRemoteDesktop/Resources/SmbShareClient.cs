using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BetterRemoteDesktop;

// Native Windows SMB client helper using Win32 MPR (WNetAddConnection2 / WNetCancelConnection2 / WNetGetConnection).
// Connects directly over the BiRD WireGuard IP using Nest-brokered per-user BS_* credentials —
// supports both direct UNC opening in Explorer and native Windows drive-letter mounting.
public static class SmbShareClient
{
    private const uint ResourcetypeDisk = 0x00000001;
    private const uint ConnectUpdateProfile = 0x00000001;
    private const uint ConnectTemporary = 0x00000004;

    private const int NoError = 0;
    private const int ErrorAlreadyAssigned = 85;
    private const int ErrorSessionCredentialConflict = 1219;
    private const int ErrorMoreData = 234;

    public static string NormalizeUncPath(string uncPath) =>
        uncPath.Trim().TrimEnd('\\');

    public static string FormatQualifiedUsername(string targetHostOrIp, string windowsUsername)
    {
        string user = windowsUsername.Trim();
        if (user.Contains('\\') || user.Contains('@')) return user;
        string host = targetHostOrIp.Trim().TrimStart('\\');
        return string.IsNullOrEmpty(host) ? user : $"{host}\\{user}";
    }

    public static IReadOnlyList<char> GetAvailableDriveLetters() => CloudDriveMount.GetAvailableDriveLetters();

    // Detects any currently mapped Windows network drive letter pointing to the given UNC share path.
    public static char? FindMountedDriveForUnc(string? uncPath)
    {
        if (string.IsNullOrWhiteSpace(uncPath) || !uncPath.StartsWith(@"\\", StringComparison.Ordinal))
            return null;
        string target = NormalizeUncPath(uncPath);
        for (char c = 'D'; c <= 'Z'; c++)
        {
            string? mapped = GetMappedUncForDrive(c);
            if (!string.IsNullOrWhiteSpace(mapped) &&
                string.Equals(NormalizeUncPath(mapped), target, StringComparison.OrdinalIgnoreCase))
            {
                return c;
            }
        }
        return null;
    }

    public static string? GetMappedUncForDrive(char driveLetter)
    {
        string local = $"{char.ToUpperInvariant(driveLetter)}:";
        int cap = 512;
        var sb = new StringBuilder(cap);
        int status = WNetGetConnectionW(local, sb, ref cap);
        if (status == ErrorMoreData && cap > 0 && cap <= 4096)
        {
            sb = new StringBuilder(cap);
            status = WNetGetConnectionW(local, sb, ref cap);
        }
        return status == NoError ? sb.ToString() : null;
    }

    // Authenticates a session-scoped native SMB connection to \\<ip>\<share>, optionally mapping a drive letter.
    // Automatically resolves Error 1219 (stale credential conflict on the same server IP) by clearing stale
    // IPC$/UNC sessions to that WireGuard IP and retrying once.
    public static void Connect(
        string uncPath,
        string targetHostOrIp,
        string? windowsUsername,
        string? password,
        char? driveLetter = null,
        bool persistent = false)
    {
        if (string.IsNullOrWhiteSpace(uncPath) || !uncPath.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("A valid SMB UNC path (\\\\host\\share) is required.", nameof(uncPath));

        string cleanUnc = NormalizeUncPath(uncPath);
        string? localName = null;
        if (driveLetter.HasValue)
        {
            char d = char.ToUpperInvariant(driveLetter.Value);
            if (d is < 'D' or > 'Z')
                throw new ArgumentOutOfRangeException(nameof(driveLetter), "Choose a drive letter between D and Z.");
            localName = $"{d}:";
        }

        string? qualifiedUser = string.IsNullOrWhiteSpace(windowsUsername)
            ? null
            : FormatQualifiedUsername(targetHostOrIp, windowsUsername);
        string? effectivePassword = qualifiedUser is null ? null : password;
        uint flags = persistent && localName is not null ? ConnectUpdateProfile : ConnectTemporary;

        int err = TryAddConnection(localName, cleanUnc, qualifiedUser, effectivePassword, flags);
        if (err == ErrorSessionCredentialConflict)
        {
            // Clear stale session connections to this server IP (e.g. after password rotation) and retry once.
            CancelServerConnections(targetHostOrIp, cleanUnc);
            err = TryAddConnection(localName, cleanUnc, qualifiedUser, effectivePassword, flags);
        }

        if (err == ErrorAlreadyAssigned && localName is not null)
            throw new IOException($"Drive {localName} is already assigned.");

        if (err != NoError)
            throw new Win32Exception(err, $"SMB connection to {cleanUnc} failed (Windows error {err}: {new Win32Exception(err).Message}).");
    }

    public static void DisconnectDrive(char driveLetter, bool force = true)
    {
        string local = $"{char.ToUpperInvariant(driveLetter)}:";
        int err = WNetCancelConnection2W(local, ConnectUpdateProfile, force);
        if (err != NoError)
            throw new Win32Exception(err, $"Could not disconnect drive {local} (Windows error {err}).");
    }

    public static void OpenInExplorer(string pathOrUnc)
    {
        try
        {
            Process.Start(new ProcessStartInfo(pathOrUnc) { UseShellExecute = true });
        }
        catch
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(pathOrUnc);
            Process.Start(psi);
        }
    }

    private static int TryAddConnection(string? localName, string remoteName, string? username, string? password, uint flags)
    {
        var nr = new NETRESOURCEW
        {
            dwScope = 0,
            dwType = ResourcetypeDisk,
            dwDisplayType = 0,
            dwUsage = 0,
            lpLocalName = localName,
            lpRemoteName = remoteName,
            lpComment = null,
            lpProvider = null
        };
        return WNetAddConnection2W(ref nr, password, username, flags);
    }

    private static void CancelServerConnections(string targetHostOrIp, string uncPath)
    {
        string host = targetHostOrIp.Trim().TrimStart('\\');
        _ = WNetCancelConnection2W(uncPath, 0, force: true);
        if (!string.IsNullOrEmpty(host))
        {
            _ = WNetCancelConnection2W($@"\\{host}\IPC$", 0, force: true);
            string prefix = $@"\\{host}\";
            for (char c = 'D'; c <= 'Z'; c++)
            {
                string? mapped = GetMappedUncForDrive(c);
                if (!string.IsNullOrWhiteSpace(mapped) && mapped.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    _ = WNetCancelConnection2W($"{c}:", 0, force: true);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCEW
    {
        public uint dwScope;
        public uint dwType;
        public uint dwDisplayType;
        public uint dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2W(ref NETRESOURCEW netResource, string? password, string? username, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2W(string name, uint flags, [MarshalAs(UnmanagedType.Bool)] bool force);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnectionW(string localName, StringBuilder remoteName, ref int length);
}
