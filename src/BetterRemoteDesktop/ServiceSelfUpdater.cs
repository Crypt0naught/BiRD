using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

/// <summary>
/// Native compiled C# Windows service self-updater replacing SYSTEM-context PowerShell script execution.
/// Runs from the verified staged payload binary via <c>brd.exe service-apply-update --stage &lt;dir&gt; --sequence &lt;n&gt; --supervisor &lt;pid&gt;</c>.
/// </summary>
internal static class ServiceSelfUpdater
{
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryConfigAccess = 0x0001;
    private const uint ServiceQueryStatusAccess = 0x0004;
    private const uint ServiceStartAccess = 0x0010;
    private const uint ServiceStopAccess = 0x0020;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct QUERY_SERVICE_CONFIGW
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryServiceConfigW(IntPtr service, IntPtr config, uint bufSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, IntPtr buffer, uint bufSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, out SERVICE_STATUS serviceStatus);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceW(IntPtr service, uint numServiceArgs, IntPtr serviceArgVectors);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint pid, out uint sessionId);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr tcpTable, ref uint size, bool order, uint ulAf, int tableClass, uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    internal static void Apply(string stagePayloadDirectory, long sequence, int supervisorPid)
    {
        if (!Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("BiRD service updates require 64-bit Windows.");
        WindowsHostService.RequireAdministrator();
        if ((supervisorPid > 0) != (sequence > 0))
            throw new ArgumentException("Supply both positive --sequence and --supervisor together, or both 0.");

        string root = WindowsHostService.Root;
        string hostDir = Path.Combine(root, "Host");
        string stateDir = WindowsHostService.StateDirectory;
        string hostExe = WindowsHostService.Executable;
        string trayDir = Path.GetDirectoryName(WindowsHostService.TrayExecutable)!;
        string trayExe = WindowsHostService.TrayExecutable;
        string hostTrayDir = WindowsHostService.HostOnlyTrayDirectory;

        string stage = Path.GetFullPath(stagePayloadDirectory);
        string sourceHost = Path.Combine(stage, "Host");
        string sourceTray = Path.Combine(stage, "Tray", "brd-client.exe");
        string sourceHostTray = Path.Combine(stage, "HostTray");
        bool hostOnly = File.Exists(Path.Combine(stateDir, "host-only.json"));

        AssertSafeDirectory(root);
        AssertSafeDirectory(hostDir);
        AssertSafeDirectory(stateDir);
        AssertSafeDirectory(stage);
        AssertSafeDirectory(sourceHost);
        AssertNoReparseDescendants(sourceHost);

        RepairPrivateDirectoryAcl(root);
        RepairPrivateDirectoryAcl(Path.Combine(root, "Updates"));

        bool updateTray = File.Exists(sourceTray);
        if (updateTray)
        {
            if (Directory.Exists(trayDir)) AssertSafeDirectory(trayDir);
            AssertSafeDirectory(Path.GetDirectoryName(sourceTray)!);
            if ((File.GetAttributes(sourceTray) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Unexpected reparse point in staged tray executable.");
        }
        bool updateHostTray = hostOnly && Directory.Exists(hostTrayDir) && File.Exists(Path.Combine(sourceHostTray, "Show-BRDHostOnlyTray.ps1"));

        var (stateBefore, startName, binaryPath, servicePid) = QueryService();
        if (stateBefore is not (ServiceRunning or ServiceStopped) || (sequence > 0 && stateBefore != ServiceRunning))
            throw new InvalidOperationException("The installed BiRD service is not in an updatable state.");
        if (!string.Equals(startName, "LocalSystem", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(startName, @"NT AUTHORITY\LocalSystem", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The installed BiRD service account changed unexpectedly.");
        string expectedPrefix = $"\"{hostExe}\" service-run --listen ";
        if (!binaryPath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The installed BiRD service binary path changed.");
        if (supervisorPid > 0 && servicePid != (uint)supervisorPid)
            throw new InvalidOperationException("The supervisor PID no longer matches the running BiRD service.");

        using var lockFile = new FileStream(Path.Combine(root, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        bool wasRunning = stateBefore == ServiceRunning;

        string hostJsonPath = Path.Combine(stateDir, "host.json");
        using var hostJsonDoc = JsonDocument.Parse(File.ReadAllText(hostJsonPath));
        int port = hostJsonDoc.RootElement.TryGetProperty("port", out var pEl) ? pEl.GetInt32() : 0;
        if (port is < 1 or > 65535) throw new InvalidDataException("The installed host port is invalid.");

        if (!File.Exists(Path.Combine(sourceHost, "brd.runtimeconfig.json")) || !File.Exists(Path.Combine(sourceHost, "brd.exe")))
            throw new InvalidDataException("Staged Host payload is incomplete.");

        string nonce = Guid.NewGuid().ToString("N");
        string newHost = Path.Combine(root, $"Host.stage-{nonce}");
        string oldHost = Path.Combine(root, $"Host.update-backup-{nonce}");
        string newTray = Path.Combine(trayDir, $"brd-client.stage-{nonce}.exe");
        string oldTray = Path.Combine(trayDir, $"brd-client.update-backup-{nonce}.exe");

        bool stopping = false, movedHost = false, newHostInstalled = false, movedTray = false, newTrayInstalled = false, startingNew = false, badRelease = false;
        try
        {
            CopyDirectoryRecursive(sourceHost, newHost);
            if (updateTray)
            {
                EnsureTrayDirectory(trayDir);
                if (File.Exists(trayExe) && (File.GetAttributes(trayExe) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Installed tray executable is a reparse point.");
                File.Copy(sourceTray, newTray, overwrite: true);
            }
            if (sequence > 0)
            {
                badRelease = true;
                ProbeExecutable(Path.Combine(newHost, "brd.exe"), sequence);
                if (updateTray) ProbeExecutable(newTray, sequence);
                badRelease = false;
            }

            stopping = true;
            StopServiceAndWait(hostExe, supervisorPid);
            WaitForProcessesUnder(hostDir);
            if (updateTray) StopAndWaitTrayProcesses(trayExe);

            MoveDirectoryWithRetry(hostDir, oldHost);
            movedHost = true;
            MoveDirectoryWithRetry(newHost, hostDir);
            newHostInstalled = true;

            if (updateTray)
            {
                if (File.Exists(trayExe))
                {
                    MoveFileWithRetry(trayExe, oldTray);
                    movedTray = true;
                }
                MoveFileWithRetry(newTray, trayExe);
                newTrayInstalled = true;
            }
            if (updateHostTray)
            {
                AssertSafeDirectory(hostTrayDir);
                foreach (string name in new[] { "Show-BRDHostOnlyTray.ps1", "TrayActivityDisplay.cs", "BiRD.ico", "Get-BRDCodexHandoff.ps1" })
                {
                    string src = Path.Combine(sourceHostTray, name);
                    if (!File.Exists(src)) continue;
                    if ((File.GetAttributes(src) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"Reparse point in staged host tray file: {name}");
                    string dst = Path.Combine(hostTrayDir, name);
                    if (File.Exists(dst) && (File.GetAttributes(dst) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"Reparse point in installed host tray file: {name}");
                    File.Copy(src, dst, overwrite: true);
                }
            }

            SecureAttention.ConfigureServicePolicy();

            if (wasRunning)
            {
                startingNew = true;
                StartServiceAndWait();
                if (!hostOnly || File.Exists(Path.Combine(stateDir, "cloud.json")))
                    WaitForConsoleListenerReady(hostExe, port, TimeSpan.FromSeconds(45));
                startingNew = false;
            }
            stopping = false;

            foreach (string marker in new[] { "failed.txt", "last-update-error.txt" })
            {
                string markerPath = Path.Combine(root, "Updates", marker);
                if (File.Exists(markerPath)) File.Delete(markerPath);
            }
            CleanupStaleDirectories(root, "Host.update-backup-*", oldHost);
            if (updateTray && Directory.Exists(trayDir))
                CleanupStaleFiles(trayDir, "brd-client.update-backup-*.exe", oldTray);
        }
        catch (Exception ex)
        {
            TryRecordFailure(stateDir, root, sequence, startingNew || badRelease, ex.Message);
            if (stopping)
            {
                try
                {
                    if ((movedHost || movedTray) && QueryService().State != ServiceStopped)
                        StopServiceAndWait(hostExe, 0);
                    WaitForProcessesUnder(hostDir);
                    if (newHostInstalled && Directory.Exists(hostDir)) MoveDirectoryWithRetry(hostDir, newHost);
                    if (movedHost && Directory.Exists(oldHost)) MoveDirectoryWithRetry(oldHost, hostDir);
                    if (newTrayInstalled && File.Exists(trayExe)) MoveFileWithRetry(trayExe, newTray);
                    if (movedTray && File.Exists(oldTray)) MoveFileWithRetry(oldTray, trayExe);
                    if (wasRunning && QueryService().State != ServiceRunning)
                        StartServiceAndWait();
                }
                catch (Exception rollbackEx)
                {
                    TryAppendServiceLog(stateDir, $"Rollback warning: {rollbackEx.Message}");
                }
            }
            throw;
        }
        finally
        {
            try
            {
                if (Directory.Exists(newHost) && (File.GetAttributes(newHost) & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(newHost, recursive: true);
                if (File.Exists(newTray) && (File.GetAttributes(newTray) & FileAttributes.ReparsePoint) == 0)
                    File.Delete(newTray);
            }
            catch { }
        }
    }

    internal static void AssertSafeDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists || !string.Equals(info.FullName, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
            (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Unexpected BiRD directory {path}");
    }

    internal static void AssertNoReparseDescendants(string directory)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Reparse point rejected in update tree: {entry}");
        }
    }

    internal static void RepairPrivateDirectoryAcl(string path)
    {
        if (!Directory.Exists(path)) return;
        AssertSafeDirectory(path);
        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var sysSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var info = new DirectoryInfo(path);
        var sec = info.GetAccessControl();
        string? ownerSid = sec.GetOwner(typeof(SecurityIdentifier))?.Value;
        bool bad = (ownerSid != adminSid.Value && ownerSid != sysSid.Value) || !sec.AreAccessRulesProtected ||
            sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Any(r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference.Value != adminSid.Value && r.IdentityReference.Value != sysSid.Value);
        if (bad)
        {
            var hardened = new DirectorySecurity();
            hardened.SetAccessRuleProtection(true, false);
            hardened.SetOwner(adminSid);
            hardened.AddAccessRule(new FileSystemAccessRule(sysSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            hardened.AddAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(hardened);
        }

        foreach (var child in info.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Unexpected reparse point inside private directory: {child.FullName}");
            if (child is DirectoryInfo di)
            {
                var cSec = di.GetAccessControl();
                var explicitRules = cSec.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
                string? cOwner = cSec.GetOwner(typeof(SecurityIdentifier))?.Value;
                if (cSec.AreAccessRulesProtected || (cOwner != adminSid.Value && cOwner != sysSid.Value) || explicitRules.Length > 0)
                {
                    cSec.SetAccessRuleProtection(false, false);
                    foreach (var r in explicitRules) cSec.RemoveAccessRuleSpecific(r);
                    cSec.SetOwner(adminSid);
                    di.SetAccessControl(cSec);
                }
            }
            else if (child is FileInfo fi)
            {
                var fSec = fi.GetAccessControl();
                var explicitRules = fSec.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
                string? fOwner = fSec.GetOwner(typeof(SecurityIdentifier))?.Value;
                if (fSec.AreAccessRulesProtected || (fOwner != adminSid.Value && fOwner != sysSid.Value) || explicitRules.Length > 0)
                {
                    fSec.SetAccessRuleProtection(false, false);
                    foreach (var r in explicitRules) fSec.RemoveAccessRuleSpecific(r);
                    fSec.SetOwner(adminSid);
                    fi.SetAccessControl(fSec);
                }
            }
        }
    }

    internal static int[] GetListeningProcessIds(int port)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var pids = new List<int>();
        foreach (uint family in new uint[] { 2, 23 }) // AF_INET, AF_INET6
        {
            uint size = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 3 /* TCP_TABLE_OWNER_PID_LISTENER */, 0);
            if (size == 0) continue;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                uint allocated = Math.Max(size, 64);
                IntPtr table = Marshal.AllocHGlobal((int)allocated);
                try
                {
                    size = allocated;
                    uint err = GetExtendedTcpTable(table, ref size, false, family, 3, 0);
                    if (err == 122 /* ERROR_INSUFFICIENT_BUFFER */) continue;
                    if (err != 0) break;
                    int stride = family == 2 ? 24 : 56;
                    int portOffset = family == 2 ? 8 : 20;
                    int pidOffset = family == 2 ? 20 : 52;
                    int count = Marshal.ReadInt32(table);
                    if (count < 0 || count > (allocated - 4) / stride) break;
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr row = IntPtr.Add(table, 4 + i * stride);
                        int localPort = (Marshal.ReadByte(row, portOffset) << 8) | Marshal.ReadByte(row, portOffset + 1);
                        int pid = Marshal.ReadInt32(row, pidOffset);
                        if (localPort == port && pid > 0 && !pids.Contains(pid)) pids.Add(pid);
                    }
                    break;
                }
                finally { Marshal.FreeHGlobal(table); }
            }
        }
        return [.. pids];
    }

    private static (uint State, string StartName, string BinaryPath, uint Pid) QueryService()
    {
        IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            IntPtr svc = OpenServiceW(scm, WindowsHostService.ServiceName, ServiceQueryConfigAccess | ServiceQueryStatusAccess);
            if (svc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                _ = QueryServiceConfigW(svc, IntPtr.Zero, 0, out uint cfgNeed);
                IntPtr cfgBuf = Marshal.AllocHGlobal((int)Math.Max(cfgNeed, 256));
                try
                {
                    if (!QueryServiceConfigW(svc, cfgBuf, cfgNeed, out _))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIGW>(cfgBuf);
                    string binPath = Marshal.PtrToStringUni(cfg.lpBinaryPathName) ?? "";
                    string startName = Marshal.PtrToStringUni(cfg.lpServiceStartName) ?? "";

                    int sspSize = Marshal.SizeOf<SERVICE_STATUS_PROCESS>();
                    IntPtr sspBuf = Marshal.AllocHGlobal(sspSize);
                    try
                    {
                        if (!QueryServiceStatusEx(svc, 0 /* SC_STATUS_PROCESS_INFO */, sspBuf, (uint)sspSize, out _))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                        var ssp = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(sspBuf);
                        return (ssp.dwCurrentState, startName, binPath, ssp.dwProcessId);
                    }
                    finally { Marshal.FreeHGlobal(sspBuf); }
                }
                finally { Marshal.FreeHGlobal(cfgBuf); }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static void StopServiceAndWait(string hostExe, int supervisorPid)
    {
        var current = QueryService();
        uint pidToWait = current.Pid;
        if (current.State != ServiceStopped)
        {
            IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                IntPtr svc = OpenServiceW(scm, WindowsHostService.ServiceName, ServiceStopAccess | ServiceQueryStatusAccess);
                if (svc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    if (!ControlService(svc, ServiceControlStop, out _))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != 1062 /* ERROR_SERVICE_NOT_ACTIVE */) throw new Win32Exception(err);
                    }
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }

            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                if (QueryService().State == ServiceStopped) break;
                Thread.Sleep(250);
            }
            if (QueryService().State != ServiceStopped)
                throw new TimeoutException("Timed out waiting for BiRD service to stop.");
        }
        if (pidToWait > 0) WaitForProcessExit((int)pidToWait, TimeSpan.FromSeconds(12));
        if (supervisorPid > 0 && supervisorPid != pidToWait) WaitForProcessExit(supervisorPid, TimeSpan.FromSeconds(5));
    }

    private static void StartServiceAndWait()
    {
        IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            IntPtr svc = OpenServiceW(scm, WindowsHostService.ServiceName, ServiceStartAccess | ServiceQueryStatusAccess);
            if (svc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!StartServiceW(svc, 0, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (QueryService().State == ServiceRunning) return;
            Thread.Sleep(250);
        }
        throw new TimeoutException("Timed out waiting for BiRD service to start.");
    }

    private static void WaitForConsoleListenerReady(string hostExe, int port, TimeSpan timeout)
    {
        uint consoleSession = WTSGetActiveConsoleSessionId();
        if (consoleSession is 0 or uint.MaxValue) return;
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            foreach (int pid in GetListeningProcessIds(port))
            {
                if (!ProcessIdToSessionId((uint)pid, out uint sess) || sess != consoleSession) continue;
                string? path = TryGetProcessPath((uint)pid);
                if (path is not null && string.Equals(path, hostExe, StringComparison.OrdinalIgnoreCase)) return;
            }
            Thread.Sleep(400);
        }
        throw new TimeoutException("The BiRD console listener did not return after service update.");
    }

    private static void ProbeExecutable(string exePath, long sequence)
    {
        using var proc = Process.Start(new ProcessStartInfo(exePath, ["--update-probe", sequence.ToString(CultureInfo.InvariantCulture)])
        {
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new IOException("Could not launch update verification probe.");
        if (!proc.WaitForExit(15_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("The update executable timed out during its startup probe.");
        }
        if (proc.ExitCode != 0)
            throw new InvalidOperationException("The update executable has a different signed release sequence.");
    }

    private static void WaitForProcessExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.WaitForExit((int)timeout.TotalMilliseconds))
                throw new TimeoutException($"Process {pid} did not exit cleanly before file replacement.");
        }
        catch (ArgumentException) { }
    }

    private static void WaitForProcessesUnder(string directory)
    {
        string prefix = directory.TrimEnd('\\', '/') + '\\';
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (true)
        {
            var running = new List<Process>();
            foreach (var proc in Process.GetProcesses())
            {
                string? exe = null;
                try { exe = proc.Id == Environment.ProcessId ? null : TryGetProcessPath((uint)proc.Id); } catch { }
                if (exe is not null && exe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    running.Add(proc);
                else
                    proc.Dispose();
            }
            if (running.Count == 0) return;
            if (DateTime.UtcNow >= deadline)
            {
                foreach (var p in running)
                {
                    try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                    p.Dispose();
                }
                Thread.Sleep(500);
                return;
            }
            foreach (var p in running) p.Dispose();
            Thread.Sleep(300);
        }
    }

    private static void StopAndWaitTrayProcesses(string trayExe)
    {
        foreach (var proc in Process.GetProcessesByName("brd-client"))
        {
            try
            {
                string? exe = TryGetProcessPath((uint)proc.Id);
                if (exe is not null && string.Equals(exe, trayExe, StringComparison.OrdinalIgnoreCase))
                {
                    if (!proc.WaitForExit(6000)) proc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }
    }

    private static string? TryGetProcessPath(uint pid)
    {
        IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint len = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref len) ? sb.ToString(0, (int)len) : null;
        }
        finally { CloseHandle(h); }
    }

    private static void EnsureTrayDirectory(string trayDir)
    {
        if (Directory.Exists(trayDir)) return;
        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var sysSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(adminSid);
        acl.AddAccessRule(new FileSystemAccessRule(sysSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        FileSystemAclExtensions.CreateDirectory(acl, trayDir);
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, dir)));
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destDir, Path.GetRelativePath(sourceDir, file)), overwrite: true);
    }

    private static void MoveDirectoryWithRetry(string source, string destination)
    {
        for (int attempt = 1; attempt <= 12; attempt++)
        {
            try { Directory.Move(source, destination); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 12) { Thread.Sleep(500); }
        }
    }

    private static void MoveFileWithRetry(string source, string destination)
    {
        for (int attempt = 1; attempt <= 12; attempt++)
        {
            try { File.Move(source, destination, overwrite: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 12) { Thread.Sleep(500); }
        }
    }

    private static void CleanupStaleDirectories(string parent, string pattern, string keepPath)
    {
        foreach (string dir in Directory.EnumerateDirectories(parent, pattern))
        {
            if (string.Equals(dir, keepPath, StringComparison.OrdinalIgnoreCase)) continue;
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void CleanupStaleFiles(string parent, string pattern, string keepPath)
    {
        foreach (string file in Directory.EnumerateFiles(parent, pattern))
        {
            if (string.Equals(file, keepPath, StringComparison.OrdinalIgnoreCase)) continue;
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
            try { File.Delete(file); } catch { }
        }
    }

    private static void TryRecordFailure(string stateDir, string root, long sequence, bool blockSequence, string message)
    {
        TryAppendServiceLog(stateDir, $"ServiceSelfUpdater failed: {message}");
        try
        {
            string updatesDir = Path.Combine(root, "Updates");
            if (Directory.Exists(updatesDir))
            {
                File.WriteAllText(Path.Combine(updatesDir, "last-update-error.txt"), message);
                if (sequence > 0 && blockSequence)
                    File.WriteAllText(Path.Combine(updatesDir, "failed.txt"), sequence.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch { }
    }

    private static void TryAppendServiceLog(string stateDir, string message)
    {
        try
        {
            File.AppendAllText(Path.Combine(stateDir, "service.log"),
                $"[{DateTimeOffset.UtcNow:o}] {message}{Environment.NewLine}");
        }
        catch { }
    }
}
