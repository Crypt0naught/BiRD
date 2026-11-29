using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

public static class AppBrand
{
    public const string Name = "BiRD";
    public const string ProductName = "BiRD: Better interactive Remote Desktop";

    public static Icon WindowIcon { get; } = LoadIcon(SystemInformation.IconSize);
    public static Icon TrayIcon { get; } = LoadIcon(SystemInformation.SmallIconSize);

    private static Icon LoadIcon(Size size)
    {
        using var stream = typeof(AppBrand).Assembly.GetManifestResourceStream("BiRD.Icon")!;
        using var icon = new Icon(stream, size);
        return (Icon)icon.Clone();
    }

    public static void AddOpenAdminCommand(ContextMenuStrip menu)
    {
        menu.Items.Add("Open Admin", null, (_, _) =>
        {
            try { ServerAccess.OpenAdministrator(); }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            { MessageBox.Show(ex.Message, Name, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        });
    }

    public static void AddShortcutCommand(ContextMenuStrip menu, string? executable = null)
    {
        menu.Items.Add("Create desktop shortcut", null, (_, _) =>
        {
            try
            {
                if (executable is not null && !File.Exists(executable))
                    throw new InvalidOperationException("Choose Nest → Install BiRD for this user before creating the desktop shortcut.");
                string target = executable ?? Environment.ProcessPath ?? throw new InvalidOperationException("BiRD's executable path is unavailable.");
                CreateShortcut(Environment.SpecialFolder.DesktopDirectory, target);
            }
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                MessageBox.Show(ex.Message, Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        });
    }

    public static void CreateStartMenuShortcut(string executable) => CreateShortcut(Environment.SpecialFolder.Programs, executable);
    public static void CreateDesktopShortcut(string executable) => CreateShortcut(Environment.SpecialFolder.DesktopDirectory, executable);

    private static void CreateShortcut(Environment.SpecialFolder folder, string executable)
    {
        string destination = Environment.GetFolderPath(folder);
        if (string.IsNullOrEmpty(destination)) throw new InvalidOperationException("The Windows shortcut folder is unavailable.");
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows shortcut support is unavailable.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic shortcut = shell.CreateShortcut(Path.Combine(destination, Name + ".lnk"));
            try
            {
                shortcut.TargetPath = executable;
                shortcut.Arguments = "";
                shortcut.WorkingDirectory = Path.GetDirectoryName(executable);
                shortcut.IconLocation = executable + ",0";
                shortcut.Description = ProductName;
                shortcut.Save();
            }
            finally { Marshal.FinalReleaseComObject(shortcut); }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }
}
