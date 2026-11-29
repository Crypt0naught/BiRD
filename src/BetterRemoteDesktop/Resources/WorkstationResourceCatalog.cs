using System.Drawing.Printing;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record DiscoveredSmbShare(string ShareName, string LocalPath, string Remark);

public static class WorkstationResourceCatalog
{
    private sealed record StoreFile(int Format, LocalWorkstationResource[] Resources, Guid[]? HiddenNativeIds = null);
    private const int MaxFileBytes = 512 * 1024;

    public static string DefaultStorePath =>
        Path.Combine(Identity.DefaultDirectory, "workstation-resources.json");

    public static HashSet<Guid> LoadHiddenNativeIds(string? path = null)
    {
        path ??= DefaultStorePath;
        if (!File.Exists(path)) return [];
        try
        {
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaxFileBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return [];
            var saved = JsonSerializer.Deserialize<StoreFile>(File.ReadAllBytes(path), Wire.Json);
            return saved?.HiddenNativeIds is { Length: > 0 } ids
                ? ids.Where(id => id != Guid.Empty).Take(256).ToHashSet()
                : [];
        }
        catch { return []; }
    }

    public static List<LocalWorkstationResource> Load(string? path = null)
    {
        path ??= DefaultStorePath;
        if (!File.Exists(path)) return [];
        try
        {
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaxFileBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return [];
            var saved = JsonSerializer.Deserialize<StoreFile>(File.ReadAllBytes(path), Wire.Json);
            if (saved?.Resources is null) return [];
            return saved.Resources
                .Where(r => r is not null && r.Id != Guid.Empty &&
                    HostResourceProtocol.ValidKind(r.Kind) &&
                    HostResourceProtocol.ValidName(r.Name) &&
                    HostResourceProtocol.ValidAccessMode(r.Kind, r.AccessMode) &&
                    HostResourceProtocol.ValidProtocol(r.Kind, r.Protocol))
                .Take(HostResourceProtocol.MaxResourcesPerHost)
                .ToList();
        }
        catch { return []; }
    }

    public static void Save(IEnumerable<LocalWorkstationResource> resources, string? path = null, IEnumerable<Guid>? hiddenNativeIds = null)
    {
        path ??= DefaultStorePath;
        string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var list = resources.Take(HostResourceProtocol.MaxResourcesPerHost).ToArray();
        Guid[]? hidden = hiddenNativeIds is not null
            ? hiddenNativeIds.Where(id => id != Guid.Empty).Distinct().Take(256).ToArray()
            : LoadHiddenNativeIds(path).ToArray();
        if (hidden is { Length: 0 }) hidden = null;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new StoreFile(1, list, hidden), new JsonSerializerOptions(Wire.Json) { WriteIndented = true });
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
        finally { if (File.Exists(staged)) File.Delete(staged); }
    }

    public static ushort PickAvailablePort(IEnumerable<LocalWorkstationResource> existing, ushort preferredStart = 52100)
    {
        var used = existing.Select(r => r.Port).Where(p => p > 0).ToHashSet();
        for (int p = preferredStart; p <= 52999; p++)
        {
            if (!used.Contains((ushort)p)) return (ushort)p;
        }
        throw new InvalidOperationException("No available local resource ports remain.");
    }

    public static bool IsPortConflict(IEnumerable<LocalWorkstationResource> existing, ushort port, Guid? excludeId = null) =>
        port > 0 && existing.Any(r => r.Protocol != HostResourceProtocol.ProtocolSmb && r.Port == port && (!excludeId.HasValue || r.Id != excludeId.Value));

    public static string[] DiscoverInstalledPrinters()
    {
        try
        {
            var list = new List<string>();
            foreach (string name in PrinterSettings.InstalledPrinters)
            {
                if (!string.IsNullOrWhiteSpace(name)) list.Add(name.Trim());
            }
            return list.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch { return []; }
    }

    public static DiscoveredSmbShare[] DiscoverLocalSmbShares()
    {
        var results = new List<DiscoveredSmbShare>();
        nint bufPtr = 0;
        try
        {
            int status = NetShareEnum(null, 2, out bufPtr, -1, out int entriesRead, out _, 0);
            if (status != 0 || bufPtr == 0)
            {
                // Non-admin fallback: level 1 does not require admin privileges and returns share names & types.
                status = NetShareEnum(null, 1, out bufPtr, -1, out entriesRead, out _, 0);
                if (status != 0 || bufPtr == 0) return [];
                int size1 = Marshal.SizeOf<SHARE_INFO_1>();
                for (int i = 0; i < entriesRead; i++)
                {
                    var s = Marshal.PtrToStructure<SHARE_INFO_1>(IntPtr.Add(bufPtr, i * size1));
                    if (IsUserDiskShare(s.shi1_type, s.shi1_netname))
                        results.Add(new DiscoveredSmbShare(s.shi1_netname!, "", s.shi1_remark ?? ""));
                }
                return results.OrderBy(r => r.ShareName, StringComparer.OrdinalIgnoreCase).ToArray();
            }

            int size2 = Marshal.SizeOf<SHARE_INFO_2>();
            for (int i = 0; i < entriesRead; i++)
            {
                var s = Marshal.PtrToStructure<SHARE_INFO_2>(IntPtr.Add(bufPtr, i * size2));
                if (IsUserDiskShare(s.shi2_type, s.shi2_netname))
                    results.Add(new DiscoveredSmbShare(s.shi2_netname!, s.shi2_path ?? "", s.shi2_remark ?? ""));
            }
            return results.OrderBy(r => r.ShareName, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch { return []; }
        finally { if (bufPtr != 0) NetApiBufferFree(bufPtr); }
    }

    private static bool IsUserDiskShare(uint type, string? name)
    {
        const uint StypeSpecial = 0x80000000;
        const uint StypeDisktree = 0;
        if ((type & StypeSpecial) != 0) return false;
        if ((type & 0x0FFFFFFF) != StypeDisktree) return false;
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith('$')) return false;
        return true;
    }

    public static NestResourceItem ToNestItem(LocalWorkstationResource r)
    {
        bool managedSmb = r.Kind == HostResourceProtocol.KindFileShare &&
                          r.Protocol == HostResourceProtocol.ProtocolSmb &&
                          (r.ManagedSmb || !r.Native);
        string path = r.Protocol switch
        {
            HostResourceProtocol.ProtocolSmb => !string.IsNullOrWhiteSpace(r.ShareName) ? r.ShareName : r.Target,
            HostResourceProtocol.ProtocolIpp => "/ipp/print",
            HostResourceProtocol.ProtocolHttp => HostResourceProtocol.ValidLocalWebTarget(r.Target, out var webUri) && webUri is not null && !string.IsNullOrEmpty(webUri.AbsolutePath) && webUri.AbsolutePath.Length <= 240
                ? webUri.AbsolutePath
                : "/",
            _ => "/"
        };
        return new NestResourceItem(
            r.Id,
            r.Kind,
            r.Name,
            r.AccessMode,
            r.Protocol,
            r.Protocol == HostResourceProtocol.ProtocolSmb ? (ushort)0 : r.Port,
            path,
            r.SharedWith,
            Environment.UserName,
            managedSmb);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHARE_INFO_1
    {
        public string? shi1_netname;
        public uint shi1_type;
        public string? shi1_remark;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHARE_INFO_2
    {
        public string? shi2_netname;
        public uint shi2_type;
        public string? shi2_remark;
        public uint shi2_permissions;
        public uint shi2_max_uses;
        public uint shi2_current_uses;
        public string? shi2_path;
        public string? shi2_passwd;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareEnum(string? serverName, int level, out nint bufPtr, int prefMaxLen,
        out int entriesRead, out int totalEntries, nint resumeHandle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(nint buffer);
}
