using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BetterRemoteDesktop.Client;

internal static class ViewerTrayCleanup
{
    private const string TrayKey = @"Control Panel\NotifyIconSettings";
    private const string BackupKey = @"Software\BiRD\TrayIconBackups";
    private const string ViewerFile = "brd-client.exe";
    private static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static string SuiteRoot => Path.Combine(ProgramFiles, "BiRD Suite");
    private static string BundleViewer => Path.Combine(SuiteRoot, "Viewer", ViewerFile);
    private static string ServiceViewer => Path.Combine(ProgramFiles, "BetterRemoteDesktop Tray", ViewerFile);

    internal static bool IsInstalledViewer(string? path) => Same(path, ViewerInstall.InstalledPath) || Same(path, BundleViewer);
    internal static bool IsBundleViewer(string? path) => Same(path, BundleViewer);

    internal static void Run()
    {
        try
        {
            using var history = Registry.CurrentUser.OpenSubKey(TrayKey, writable: true);
            if (history is null || RunningPaths() is not { } running) return;
            Prune(history, running, () => Registry.CurrentUser.CreateSubKey(BackupKey + "\\" + Guid.NewGuid().ToString("N")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or Win32Exception)
        {
            Trace.WriteLine("BiRD tray history cleanup: " + ex.Message);
        }
    }

    internal static void Prune(RegistryKey history, HashSet<string> running, Func<RegistryKey> openBackup)
    {
        RegistryKey? backup = null;
        try
        {
            foreach (string name in history.GetSubKeyNames())
            {
                using (var row = history.OpenSubKey(name))
                {
                    if (row is null || row.SubKeyCount != 0 ||
                        row.GetValue("ExecutablePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string raw ||
                        ResolvePath(raw) is not { } path || !IsOrphan(path, row.GetValue("InitialTooltip") as string, running)) continue;
                    // Explorer owns this per-user cache. Save only BiRD rows before pruning them.
                    backup ??= openBackup();
                    using var copy = backup.CreateSubKey(name);
                    foreach (string value in row.GetValueNames())
                        if (row.GetValue(value, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is { } contents)
                            copy.SetValue(value, contents, row.GetValueKind(value));
                    copy.Flush();
                }
                history.DeleteSubKey(name, throwOnMissingSubKey: false);
            }
        }
        finally { backup?.Dispose(); }
    }

    private static HashSet<string>? RunningPaths()
    {
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ViewerFile));
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (process.SessionId != current.SessionId) continue;
                    if (process.MainModule?.FileName is not { } path) return null;
                    running.Add(path);
                }
                catch (InvalidOperationException) { /* It exited during enumeration. */ }
                catch (Win32Exception) { return null; }
            }
            return running;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static bool IsOrphan(string path, string? tooltip, HashSet<string> running)
    {
        if (!Same(Path.GetFileName(path), ViewerFile) || running.Contains(path) ||
            Same(path, Environment.ProcessPath) || IsInstalledViewer(path) || Same(path, ServiceViewer)) return false;

        string relative = Path.GetRelativePath(SuiteRoot, path);
        if (File.Exists(BundleViewer) && System.Text.RegularExpressions.Regex.IsMatch(relative,
            @"\AClient-[0-9a-f]{16}\\Tray\\brd-client\.exe\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return true;
        if (Under(path, Path.GetTempPath()) ||
            Under(path, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "visualizations")))
            return true;

        // A portable copy can remain on disk after the user moves to an installed Viewer.
        // Its saved tray row is stale when that copy is no longer running.
        return tooltip?.StartsWith("BiRD", StringComparison.OrdinalIgnoreCase) == true || Same(tooltip, "BetterRemoteDesktop");
    }

    private static bool Under(string path, string root) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? ResolvePath(string raw)
    {
        string path = Environment.ExpandEnvironmentVariables(raw);
        int slash = path.IndexOf('\\');
        if (slash > 0 && Guid.TryParse(path[..slash], out var folder))
        {
            if (SHGetKnownFolderPath(ref folder, 0, IntPtr.Zero, out var pointer) != 0) return null;
            try
            {
                if (Marshal.PtrToStringUni(pointer) is not { } prefix) return null;
                path = Path.Combine(prefix, path[(slash + 1)..]);
            }
            finally { Marshal.FreeCoTaskMem(pointer); }
        }
        try { return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null; }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return null; }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);
}
