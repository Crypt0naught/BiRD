using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

// Directory handles deny mutation and deletion while the caller hashes, transfers
// or publishes a file. Protected references are opened for metadata only.
internal sealed class NestLocalFileGuard : IDisposable
{
    private const string PolicyMessage = "Choose a new ordinary file path on a local drive outside protected BiRD state.";
    private const uint ReadAttributes = 0x80, ShareRead = 1, ShareAll = 7;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private readonly List<(SafeFileHandle Handle, string Path)> held = [];
    private readonly string[] protectedRoots;
    private readonly string[] protectedFiles;
    private bool outputTarget;

    internal string Path { get; private set; }
    internal FileStream? Source { get; private set; }

    private NestLocalFileGuard(string path, string? protectedSessionPath)
    {
        Path = Normalize(path);
        string identity = Normalize(Identity.DefaultDirectory);
        protectedRoots = [identity, CanonicalReference(identity)];
        protectedFiles = protectedSessionPath is null ? [] :
            [Normalize(protectedSessionPath), CanonicalReference(Normalize(protectedSessionPath))];
        RejectProtected(Path);
    }

    internal static NestLocalFileGuard ForRead(string path, string? protectedSessionPath)
    {
        var guard = new NestLocalFileGuard(path, protectedSessionPath);
        try
        {
            guard.LockParents();
            var metadata = Open(guard.Path, ShareRead);
            guard.held.Add((metadata, FinalPath(metadata)));
            var information = Information(metadata);
            if ((information.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || information.Links != 1)
                throw Rejected();
            string canonical = FinalPath(metadata);
            guard.RejectProtected(canonical);
            if (!Same(System.IO.Path.GetDirectoryName(canonical)!, System.IO.Path.GetDirectoryName(guard.Path)!))
                throw Rejected();
            guard.Path = canonical;
            guard.Source = new FileStream(canonical, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var opened = Information(guard.Source.SafeFileHandle);
            if (!SameFile(information, opened) || opened.Links != 1 ||
                (opened.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                !Same(FinalPath(guard.Source.SafeFileHandle), canonical)) throw Rejected();
            guard.Recheck();
            return guard;
        }
        catch { guard.Dispose(); throw; }
    }

    internal void Publish(string temporary, string output, long expectedLength, string expectedSha256)
    {
        if (!outputTarget || held.Count == 0 || !Same(Normalize(output), Path) || expectedLength < 0 ||
            expectedSha256 is not { Length: 64 } || !expectedSha256.All(Uri.IsHexDigit)) throw Rejected();
        string candidate = Normalize(temporary);
        if (Same(candidate, Path) || !Same(System.IO.Path.GetDirectoryName(candidate)!, System.IO.Path.GetDirectoryName(Path)!))
            throw Rejected();
        RejectProtected(candidate);
        Recheck();
        // Keep this exact verified file open through the native rename. DELETE
        // access is required for rename, without permitting another writer.
        var handle = Native.CreateFile(candidate, 0x80000000 | 0x10000, 0, 0, 3, OpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            ThrowWindows(error);
        }
        using var file = new FileStream(handle, FileAccess.Read);
        var information = Information(handle);
        if ((information.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || information.Links != 1 ||
            !Same(FinalPath(handle), candidate)) throw Rejected();
        if (file.Length != expectedLength || !string.Equals(Convert.ToHexString(SHA256.HashData(file)), expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The verified temporary file changed before publication.");
        Recheck();
        if (Information(handle).Links != 1) throw Rejected();
        byte[] name = Encoding.Unicode.GetBytes(System.IO.Path.GetFileName(Path));
        int rootOffset = IntPtr.Size == 8 ? 8 : 4;
        int lengthOffset = rootOffset + IntPtr.Size;
        int nameOffset = lengthOffset + sizeof(uint);
        int bufferSize = nameOffset + name.Length + 2 * sizeof(char);
        nint rename = Marshal.AllocHGlobal(bufferSize);
        try
        {
            Marshal.Copy(new byte[bufferSize], 0, rename, bufferSize);
            Marshal.WriteIntPtr(rename, rootOffset, 0);
            Marshal.WriteInt32(rename, lengthOffset, name.Length);
            Marshal.Copy(name, 0, rename + nameOffset, name.Length);
            // FILE_RENAME_INFORMATION documents a simple leaf and NULL root for
            // a same-directory rename. The zero replace flag never clobbers.
            // NtSetInformationFile is the documented user-mode entry point. Its
            // same-parent form avoids Win32 relative-name expansion against cwd.
            int status = Native.NtSetInformationFile(handle, out _, rename, (uint)bufferSize, 10);
            if (status < 0) ThrowWindows((int)Native.RtlNtStatusToDosError(status));
            if (status != 0 || !Same(FinalPath(handle), Path))
                throw new IOException("Local file publication was not confirmed.");
        }
        finally { Marshal.FreeHGlobal(rename); }
    }

    internal static NestLocalFileGuard ForWrite(string output, string? protectedSessionPath)
    {
        var guard = new NestLocalFileGuard(output, protectedSessionPath);
        try
        {
            guard.LockParents();
            uint attributes = Native.GetFileAttributes(guard.Path);
            if (attributes != uint.MaxValue) throw Rejected();
            int error = Marshal.GetLastWin32Error();
            if (error is not (2 or 3)) ThrowWindows(error);
            guard.Recheck();
            guard.outputTarget = true;
            return guard;
        }
        catch { guard.Dispose(); throw; }
    }

    private void LockParents()
    {
        string root = System.IO.Path.GetPathRoot(Path)!;
        string[] components = Path[root.Length..].Split('\\');
        if (components.Length == 0 || components[^1].Length == 0) throw Rejected();
        string current = root;
        for (int index = 0; index < components.Length; index++)
        {
            var handle = Open(current, ShareRead, directory: true);
            held.Add((handle, FinalPath(handle)));
            var information = Information(handle);
            if ((information.Attributes & FileAttributes.Directory) == 0 ||
                (information.Attributes & FileAttributes.ReparsePoint) != 0) throw Rejected();
            current = FinalPath(handle);
            RejectProtected(current);
            current = System.IO.Path.Combine(current, components[index]);
        }
        Path = current;
        RejectProtected(Path);
    }

    private void Recheck()
    {
        foreach (var item in held)
        {
            if ((Information(item.Handle).Attributes & FileAttributes.ReparsePoint) != 0 ||
                !Same(FinalPath(item.Handle), item.Path)) throw Rejected();
            RejectProtected(item.Path);
        }
        RejectProtected(Path);
    }

    private void RejectProtected(string candidate)
    {
        if (protectedFiles.Any(path => Same(candidate, path)) || protectedRoots.Any(root =>
            Same(candidate, root) || candidate.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            throw Rejected();
    }

    private static string Normalize(string path, bool allowRoot = false)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] is not ('\\' or '/') || path.Any(char.IsControl)) throw Rejected();
        string normalized = path.Replace('/', '\\');
        if (normalized.Length == 3 && !allowRoot || normalized[2..].Contains(':') || normalized.Length > 3 && normalized[3..].Split('\\').Any(part => part.Length == 0 ||
            part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || ReservedComponent(part)))
            throw Rejected();
        try { normalized = System.IO.Path.GetFullPath(normalized); }
        catch (ArgumentException) { throw Rejected(); }
        uint kind = Native.GetDriveType(System.IO.Path.GetPathRoot(normalized)!);
        if (kind is not (2 or 3 or 5 or 6)) throw Rejected();
        return normalized;
    }

    private static bool ReservedComponent(string component)
    {
        int dot = component.IndexOf('.');
        string stem = (dot < 0 ? component : component[..dot]).TrimEnd(' ');
        if (stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
            stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3';
    }

    private static string CanonicalReference(string reference)
    {
        string current = reference;
        var missing = new Stack<string>();
        while (true)
        {
            using var handle = Native.CreateFile(current, ReadAttributes, ShareAll, 0, 3, BackupSemantics, 0);
            if (!handle.IsInvalid)
            {
                string canonical = FinalPath(handle);
                foreach (string component in missing) canonical = System.IO.Path.Combine(canonical, component);
                return canonical;
            }
            int error = Marshal.GetLastWin32Error();
            if (error is not (2 or 3)) ThrowWindows(error);
            string? parent = System.IO.Path.GetDirectoryName(current);
            if (parent is null || Same(parent, current)) throw Rejected();
            missing.Push(System.IO.Path.GetFileName(current));
            current = parent;
        }
    }

    private static SafeFileHandle Open(string path, uint sharing, bool directory = false)
    {
        // FILE_LIST_DIRECTORY makes Windows enforce read sharing for directory
        // handles. Attribute-only opens do not prevent a parent rename.
        var handle = Native.CreateFile(path, ReadAttributes | (directory ? 1U : 0), sharing, 0, 3,
            BackupSemantics | OpenReparsePoint, 0);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        ThrowWindows(error);
        throw new IOException("Local file metadata is unavailable.");
    }

    private static FileInformation Information(SafeFileHandle handle)
    {
        if (!Native.GetFileInformationByHandle(handle, out var information)) ThrowWindows(Marshal.GetLastWin32Error());
        return information;
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        uint length = Native.GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0) ThrowWindows(Marshal.GetLastWin32Error());
        if (length >= buffer.Capacity)
        {
            if (length > 32767) throw Rejected();
            buffer.EnsureCapacity((int)length + 1);
            length = Native.GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0) ThrowWindows(Marshal.GetLastWin32Error());
            if (length >= buffer.Capacity) throw Rejected();
        }
        string final = buffer.ToString();
        if (!final.StartsWith(@"\\?\", StringComparison.Ordinal)) throw Rejected();
        return Normalize(final[4..], allowRoot: true);
    }

    private static bool Same(string left, string right) => string.Equals(
        System.IO.Path.TrimEndingDirectorySeparator(left), System.IO.Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);
    private static bool SameFile(FileInformation left, FileInformation right) => left.Volume == right.Volume &&
        left.IndexHigh == right.IndexHigh && left.IndexLow == right.IndexLow;
    private static ArgumentException Rejected() => new(PolicyMessage);
    private static void ThrowWindows(int error)
    {
        if (error == 5) throw new UnauthorizedAccessException("Local file metadata access was denied.");
        throw new IOException("Local file metadata is unavailable.", new Win32Exception(error));
    }

    public void Dispose()
    {
        Source?.Dispose();
        Source = null;
        for (int index = held.Count - 1; index >= 0; index--) held[index].Handle.Dispose();
        held.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus
    {
        public nint Status;
        public nuint Information;
    }
    private static class Native
    {
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFile(string name, uint access, uint sharing, nint security,
            uint disposition, uint attributes, nint template);
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
        [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern uint GetFileAttributes(string name);
        [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode)]
        internal static extern uint GetDriveType(string root);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("ntdll.dll")]
        internal static extern int NtSetInformationFile(SafeFileHandle file, out IoStatus io, nint information, uint size, int kind);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("ntdll.dll")]
        internal static extern uint RtlNtStatusToDosError(int status);
    }
}
