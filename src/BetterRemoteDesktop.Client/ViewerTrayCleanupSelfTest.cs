using Microsoft.Win32;

namespace BetterRemoteDesktop.Client;

internal static class ViewerTrayCleanupSelfTest
{
    internal static void Run()
    {
        string root = @"Software\BiRD\TrayCleanupTest-" + Guid.NewGuid().ToString("N");
        string portableFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BiRD-TrayCleanupTest-" + Guid.NewGuid().ToString("N"));
        string portable = Path.Combine(portableFolder, "brd-client.exe");
        try
        {
            Directory.CreateDirectory(portableFolder);
            File.WriteAllText(portable, "test fixture");
            using var history = Registry.CurrentUser.CreateSubKey(root + @"\History");
            string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            string active = Path.Combine(folder, "active", "brd-client.exe");
            Add("obsolete", Path.Combine(folder, "obsolete", "brd-client.exe"), "BiRD", 1);
            Add("active", active, "BiRD", 1);
            Add("installed", ViewerInstall.InstalledPath, "BiRD", 1);
            Add("service", @"{6D809377-6AF0-444B-8957-A3773F02200E}\BetterRemoteDesktop Tray\brd-client.exe", "BiRD service", 0);
            Add("old-portable", portable, "BetterRemoteDesktop", 1);
            Add("copied-viewer", portable, "BiRD: Better interactive Remote Desktop", 0);
            Add("unknown", portable, "Other product", 0);
            Add("unrelated", Path.Combine(folder, "CRS.ITMessenger.exe"), "CRS", 1);
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { active };
            try
            {
                ViewerTrayCleanup.Prune(history, running, () => throw new UnauthorizedAccessException());
                throw new InvalidOperationException("Expected the backup error.");
            }
            catch (UnauthorizedAccessException) { }
            using (var original = history.OpenSubKey("obsolete"))
                if (original is null) throw new InvalidOperationException("Tray history was removed without a backup.");
            ViewerTrayCleanup.Prune(history, running, () => Registry.CurrentUser.CreateSubKey(root + @"\Backup"));
            if (!history.GetSubKeyNames().Order().SequenceEqual(new[] { "active", "installed", "service", "unknown", "unrelated" }) || !File.Exists(portable))
                throw new InvalidOperationException("Tray cleanup did not preserve the active and unrelated entries.");
            using var saved = Registry.CurrentUser.OpenSubKey(root + @"\Backup\obsolete");
            if (saved?.GetValue("IsPromoted") is not 1 || saved.GetValueKind("IsPromoted") != RegistryValueKind.DWord)
                throw new InvalidOperationException("Tray cleanup did not preserve the original preference in its backup.");
            using var backup = Registry.CurrentUser.OpenSubKey(root + @"\Backup");
            if (backup is null || !backup.GetSubKeyNames().Order().SequenceEqual(new[] { "copied-viewer", "obsolete", "old-portable" }))
                throw new InvalidOperationException("Tray cleanup did not back up exactly the removed rows.");

            void Add(string name, string path, string tooltip, int promoted)
            {
                using var row = history.CreateSubKey(name);
                row.SetValue("ExecutablePath", path);
                row.SetValue("InitialTooltip", tooltip);
                row.SetValue("IsPromoted", promoted, RegistryValueKind.DWord);
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
            File.Delete(portable);
            if (Directory.Exists(portableFolder)) Directory.Delete(portableFolder);
        }
    }
}
