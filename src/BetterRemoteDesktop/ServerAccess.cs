using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

public enum BrdServiceState { Unavailable, NotInstalled, Stopped, Starting, Stopping, Running, Paused }

public static class ServerAccess
{
    private const string ServiceRegistryKey = @"SYSTEM\CurrentControlSet\Services\" + WindowsHostService.ServiceName;
    private const string ShareFilesValue = "ShareFiles";
    private const string LocalInputLockValue = "LockLocalInput";
    private const string AllowMediaHubValue = "AllowMediaHub";
    private const string DesktopRegistryKey = @"Software\BiRD\Host";

    internal static bool DesktopLocalInputLockEnabled => ReadLocalInputLock(Registry.CurrentUser, DesktopRegistryKey);
    internal static bool ServiceLocalInputLockEnabled => ReadLocalInputLock(Registry.LocalMachine, ServiceRegistryKey);
    internal static bool ServiceLocalInputPauseAllowed => ReadLocalInputLock(Registry.LocalMachine, ServiceRegistryKey, requireOptIn: true);

    internal static bool DesktopMediaHubAllowed => ReadLocalInputLock(Registry.CurrentUser, DesktopRegistryKey, requireOptIn: true, AllowMediaHubValue);
    internal static bool ServiceMediaHubAllowed => ReadLocalInputLock(Registry.LocalMachine, ServiceRegistryKey, requireOptIn: true, AllowMediaHubValue);

    internal static bool LocalInputLockSetting(object? value, bool requireOptIn = true) => value is null ? !requireOptIn : value is int setting && setting == 1;

    private static bool ReadLocalInputLock(RegistryKey hive, string path, bool requireOptIn = true, string valueName = LocalInputLockValue)
    {
        try
        {
            using var key = hive.OpenSubKey(path);
            // Keep automatic pausing opt-in while native mouse acceptance is
            // being completed. An explicit local opt-out also vetoes test calls.
            return LocalInputLockSetting(key?.GetValue(valueName), requireOptIn);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static void SetDesktopLocalInputLock(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(DesktopRegistryKey);
        key.SetValue(LocalInputLockValue, enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    internal static void SetServiceLocalInputLock(bool enabled)
    {
        WindowsHostService.RequireAdministrator();
        using var service = Registry.LocalMachine.OpenSubKey(ServiceRegistryKey, writable: true)
            ?? throw new InvalidOperationException("Install the Windows host service first.");
        service.SetValue(LocalInputLockValue, enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    internal static void SetDesktopMediaHubAllowed(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(DesktopRegistryKey);
        key.SetValue(AllowMediaHubValue, enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    internal static void SetServiceMediaHubAllowed(bool enabled)
    {
        WindowsHostService.RequireAdministrator();
        using var service = Registry.LocalMachine.OpenSubKey(ServiceRegistryKey, writable: true)
            ?? throw new InvalidOperationException("Install the Windows host service first.");
        service.SetValue(AllowMediaHubValue, enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    internal static void PublishHostTrayStatus()
    {
        using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryKey, writable: true);
        if (key is null) return;
        var (relay, status, code, machine) = HostDeployment.PublicStatus(WindowsHostService.StateDirectory);
        string version = FileVersionInfo.GetVersionInfo(WindowsHostService.Executable).ProductVersion ?? "";
        key.SetValue("HostVersion", version, RegistryValueKind.String);
        key.SetValue("NestRelay", relay, RegistryValueKind.String);
        key.SetValue("HostEnrollment", status, RegistryValueKind.String);
        key.SetValue("HostApprovalCode", code, RegistryValueKind.String);
        key.SetValue("NestMachine", machine, RegistryValueKind.String);
    }

    internal static (string Relay, string Machine)? HostOnlyCodexTarget()
    {
        using var service = Registry.LocalMachine.OpenSubKey(ServiceRegistryKey);
        return service?.GetValue("HostEnrollment") is "Enrolled" &&
            service.GetValue("NestRelay") is string relay && service.GetValue("NestMachine") is string machine &&
            Guid.TryParseExact(machine, "N", out _) ? (relay, machine) : null;
    }

    internal static bool ServiceFileSharingEnabled => ServiceFileSharingStatus == true;

    internal static bool? ServiceFileSharingStatus
    {
        get
        {
            try
            {
                using var service = Registry.LocalMachine.OpenSubKey(ServiceRegistryKey);
                return service?.GetValue(ShareFilesValue) is 1;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return null;
            }
        }
    }

    internal static void SetServiceFileSharing(bool enabled)
    {
        WindowsHostService.RequireAdministrator();
        using var service = Registry.LocalMachine.OpenSubKey(ServiceRegistryKey, writable: true)
            ?? throw new InvalidOperationException("Install the Windows host service first.");
        if (enabled)
        {
            var state = WindowsHostService.StateDirectory;
            if (!File.Exists(Path.Combine(state, "host.json")))
                throw new InvalidOperationException("The installed service identity is missing.");
            FileTransfer.PrepareFolder(Path.Combine(state, "Transfers"), machine: true);
        }
        service.SetValue(ShareFilesValue, enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    public static void OpenAdministrator()
    {
        string executable = File.Exists(WindowsHostService.TrayExecutable) ? WindowsHostService.TrayExecutable : Environment.ProcessPath!;
        using var process = Process.Start(new ProcessStartInfo(executable, "--server-admin")
        {
            UseShellExecute = true,
            Verb = IsAdministrator ? "" : "runas"
        });
    }

    public static bool IsAdministrator
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static BrdServiceState ServiceStatus
    {
        get
        {
            using var manager = OpenSCManager(null, null, 1);
            if (manager.IsInvalid) return BrdServiceState.Unavailable;
            using var service = OpenService(manager, WindowsHostService.ServiceName, 4);
            if (service.IsInvalid) return Marshal.GetLastWin32Error() == 1060 ? BrdServiceState.NotInstalled : BrdServiceState.Unavailable;
            if (!QueryServiceStatus(service, out var status)) return BrdServiceState.Unavailable;
            return status.State switch
            {
                1 => BrdServiceState.Stopped,
                2 => BrdServiceState.Starting,
                3 => BrdServiceState.Stopping,
                4 => BrdServiceState.Running,
                _ => BrdServiceState.Paused
            };
        }
    }

    public static string? InstalledHostVersion
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryKey);
                if (key?.GetValue("HostVersion") is string regVersion && !string.IsNullOrWhiteSpace(regVersion))
                    return regVersion;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }

            try { return ReadHostFileVersion(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or BadImageFormatException) { return null; }
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string? ReadHostFileVersion() =>
        FileVersionInfo.GetVersionInfo(WindowsHostService.Executable).ProductVersion;

    public static void SetServiceRunning(bool running)
    {
        WindowsHostService.RequireAdministrator();
        using var manager = OpenSCManager(null, null, 1);
        if (manager.IsInvalid) throw new Win32Exception();
        using var service = OpenService(manager, WindowsHostService.ServiceName, running ? 0x10u : 0x20u);
        if (service.IsInvalid) throw new Win32Exception();
        if (!(running ? StartService(service, 0, IntPtr.Zero) : ControlService(service, 1, out _)))
            throw new Win32Exception();
    }

    internal static bool IsServicePackage(string directory) =>
        File.Exists(Path.Combine(directory, "Host", "brd.exe")) &&
        File.Exists(Path.Combine(directory, "Host", "brd.runtimeconfig.json")) &&
        File.Exists(Path.Combine(directory, "Tray", "brd-client.exe"));

    internal static Task<string> InstallService(string package, IPAddress listen) =>
        RunServiceInstaller("-PackageDirectory", Path.GetFullPath(package), "-ListenAddress", listen.ToString());

    internal static Task<string> RemoveService() => RunServiceInstaller("-Remove");

    private static async Task<string> RunServiceInstaller(params string[] options)
    {
        WindowsHostService.RequireAdministrator();
        string directory = Path.Combine(Path.GetTempPath(), "brd-service-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(directory);
        string path = Path.Combine(directory, "Install-BRDService.ps1");
        try
        {
            using (var script = typeof(ServerAccess).Assembly.GetManifestResourceStream("Install-BRDService.ps1")!)
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) script.CopyTo(file);
            var launch = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-File", path })
                launch.ArgumentList.Add(argument);
            foreach (var option in options) launch.ArgumentList.Add(option);
            using var installer = Process.Start(launch) ?? throw new IOException("Could not start the BiRD service installer.");
            var output = installer.StandardOutput.ReadToEndAsync();
            var error = installer.StandardError.ReadToEndAsync();
            await installer.WaitForExitAsync();
            string message = (await output).Trim();
            if (installer.ExitCode != 0)
            {
                string failure = (await error).Trim();
                throw new IOException(failure.Length != 0 ? failure : "The BiRD service installer failed.");
            }
            return message;
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(directory);
        }
    }

    public static bool IsActiveConsoleSession(uint session) => ConsoleWorker.ActiveSession == session;

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Type, State, Controls, Win32Error, ServiceError, Checkpoint, WaitHint;
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? computer, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool QueryServiceStatus(ServiceHandle service, out Status status);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartService(ServiceHandle service, uint count, IntPtr arguments);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(ServiceHandle service, uint control, out Status status);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(IntPtr service);
}
