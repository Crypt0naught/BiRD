using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace BetterRemoteDesktop;

internal sealed partial class CrsSupportServer
{
    // --- 2. Background Task Manager ---
    private bool IsProtectedPidOrName(int pid, string? name) =>
        pid <= 4 ||
        pid == Environment.ProcessId ||
        (parentCrsPid > 0 && pid == parentCrsPid) ||
        (!string.IsNullOrWhiteSpace(name) && ProtectedProcessNames.Contains(name.Trim()));

    private object BuildProcesses()
    {
        var list = new List<object>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    int pid = p.Id;
                    string name = p.ProcessName;
                    string title = "";
                    try { title = p.MainWindowTitle ?? ""; } catch { }
                    double memMb = 0;
                    try { memMb = Math.Round(p.WorkingSet64 / 1048576.0, 1); } catch { }
                    double cpuSec = 0;
                    try { cpuSec = Math.Round(p.TotalProcessorTime.TotalSeconds, 1); } catch { }
                    int threads = 0;
                    try { threads = p.Threads.Count; } catch { }
                    int sessionId = 0;
                    try { sessionId = p.SessionId; } catch { }
                    string path = "";
                    bool canAccessModule = false;
                    try
                    {
                        path = p.MainModule?.FileName ?? "";
                        canAccessModule = true;
                    }
                    catch { }
                    bool responding = true;
                    try { responding = p.Responding; } catch { }

                    bool canTerminate = !IsProtectedPidOrName(pid, name) && canAccessModule;

                    list.Add(new
                    {
                        pid,
                        name,
                        title,
                        memoryMb = memMb,
                        cpuSeconds = cpuSec,
                        threads,
                        sessionId,
                        path,
                        responding,
                        canTerminate
                    });
                }
                catch { }
            }
        }
        return new { ok = true, processes = list };
    }

    private sealed record KillProcessRequest(int Pid, bool Tree = false);

    private (int Status, object Payload) HandleKillProcess(byte[] body)
    {
        var req = JsonSerializer.Deserialize<KillProcessRequest>(body, Wire.Json);
        if (req is null || req.Pid <= 0)
            return (400, new { ok = false, error = "Invalid PID." });

        if (IsProtectedPidOrName(req.Pid, null))
            return (403, new { ok = false, error = "Protected system or CRS support process cannot be terminated." });

        try
        {
            using var proc = Process.GetProcessById(req.Pid);
            if (IsProtectedPidOrName(req.Pid, proc.ProcessName))
                return (403, new { ok = false, error = "Protected system, BiRD, or CRS process cannot be terminated." });

            if (req.Tree && SubtreeContainsProtectedProcess(req.Pid))
                return (403, new { ok = false, error = "Process tree contains a protected system, BiRD, or CRS process." });

            proc.Kill(entireProcessTree: req.Tree);
            return (200, new { ok = true, pid = req.Pid, terminated = true });
        }
        catch (ArgumentException)
        {
            return (404, new { ok = false, error = $"Process {req.Pid} is not running." });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return (403, new { ok = false, error = "Access denied — administrator elevation is required to terminate this process." });
        }
        catch (Exception ex)
        {
            return (500, new { ok = false, error = ex.Message });
        }
    }

    private bool SubtreeContainsProtectedProcess(int rootPid)
    {
        var children = new Dictionary<int, List<(int Pid, string Name)>>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return true; // fail closed
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (!Process32FirstW(snap, ref entry)) return false;
            do
            {
                int pid = (int)entry.th32ProcessID;
                int ppid = (int)entry.th32ParentProcessID;
                string exe = Path.GetFileNameWithoutExtension(entry.szExeFile ?? "");
                if (!children.TryGetValue(ppid, out var list))
                    children[ppid] = list = new List<(int, string)>();
                list.Add((pid, exe));
            }
            while (Process32NextW(snap, ref entry));
        }
        finally { CloseHandle(snap); }

        var visited = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if (!children.TryGetValue(cur, out var kids)) continue;
            foreach (var (pid, name) in kids)
            {
                if (IsProtectedPidOrName(pid, name)) return true;
                if (visited.Add(pid)) queue.Enqueue(pid);
            }
        }
        return false;
    }

    // --- 3. Background Services (Win32 SCM, zero NuGet deps) ---
    private object BuildServices()
    {
        var services = new List<object>();
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero)
            return new { ok = false, error = "Could not open Windows Service Control Manager.", services };
        try
        {
            const uint MaxBuf = 16 * 1024 * 1024;
            uint bufSize = 65536;
            uint resume = 0;
            int structSize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();

            for (int iter = 0; iter < 64; iter++)
            {
                IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
                try
                {
                    bool ok = EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_STATE_ALL, buf, bufSize, out uint needed, out uint returned, ref resume, null);
                    int err = ok ? 0 : Marshal.GetLastWin32Error();
                    if (!ok && err != 234) // ERROR_MORE_DATA
                        return new { ok = false, error = $"Failed to enumerate Windows services (Win32 error {err}).", services };

                    for (int i = 0; i < returned; i++)
                    {
                        var item = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(buf + i * structSize);
                        string name = Marshal.PtrToStringUni(item.lpServiceName) ?? "";
                        string displayName = Marshal.PtrToStringUni(item.lpDisplayName) ?? name;
                        string status = MapServiceState(item.ServiceStatusProcess.dwCurrentState);
                        string startType = QueryServiceStartType(scm, name);
                        services.Add(new { name, displayName, status, startType });
                    }

                    if (ok) break;
                    if (needed > bufSize)
                        bufSize = Math.Min(MaxBuf, Math.Max(bufSize * 2, needed + 4096));
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { CloseServiceHandle(scm); }

        return new { ok = true, services };
    }

    private static string QueryServiceStartType(IntPtr scm, string serviceName)
    {
        IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_CONFIG);
        if (svc == IntPtr.Zero) return "Unknown";
        try
        {
            QueryServiceConfigW(svc, IntPtr.Zero, 0, out uint needed);
            int minSize = Marshal.SizeOf<QUERY_SERVICE_CONFIG>();
            if (needed < (uint)minSize || needed > 65536) return "Unknown";
            IntPtr buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!QueryServiceConfigW(svc, buf, needed, out _)) return "Unknown";
                var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(buf);
                return cfg.dwStartType switch
                {
                    0 => "Boot",
                    1 => "System",
                    2 => "Automatic",
                    3 => "Manual",
                    4 => "Disabled",
                    _ => "Unknown"
                };
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseServiceHandle(svc); }
    }

    private sealed record ServiceActionRequest(string Name, string Action);

    private async Task<(int Status, object Payload)> HandleServiceActionAsync(byte[] body, CancellationToken ct)
    {
        var req = JsonSerializer.Deserialize<ServiceActionRequest>(body, Wire.Json);
        if (req is null || string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 256 || req.Name.Any(char.IsControl))
            return (400, new { ok = false, error = "Invalid service name." });

        string action = (req.Action ?? "").Trim().ToLowerInvariant();
        if (action is not ("start" or "stop" or "restart"))
            return (400, new { ok = false, error = "Action must be start, stop, or restart." });

        if (action is "stop" or "restart" && ProtectedServices.Contains(req.Name.Trim()))
            return (403, new { ok = false, error = $"Service '{req.Name}' is protected and cannot be stopped remotely." });

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
            return (403, new { ok = false, error = "Access denied — administrator elevation is required to control Windows services." });
        try
        {
            uint desired = SERVICE_QUERY_STATUS | (action == "start" ? SERVICE_START : action == "stop" ? SERVICE_STOP : (SERVICE_START | SERVICE_STOP));
            IntPtr svc = OpenServiceW(scm, req.Name.Trim(), desired);
            if (svc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 5)
                    return (403, new { ok = false, error = "Access denied — administrator elevation is required to control Windows services on this PC." });
                if (err == 1060)
                    return (404, new { ok = false, error = $"Service '{req.Name}' was not found." });
                return (500, new { ok = false, error = $"OpenService failed (Win32 error {err})." });
            }
            try
            {
                if (action is "stop" or "restart")
                {
                    if (!ControlService(svc, SERVICE_CONTROL_STOP, out _))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != 1062) // ERROR_SERVICE_NOT_ACTIVE
                            return (err == 5 ? 403 : 500, new { ok = false, error = err == 5 ? "Access denied stopping service." : $"Stop failed (Win32 error {err})." });
                    }
                    await WaitForServiceStateAsync(svc, SERVICE_STOPPED, TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
                }
                if (action is "start" or "restart")
                {
                    if (!StartServiceW(svc, 0, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != 1056) // ERROR_SERVICE_ALREADY_RUNNING
                            return (err == 5 ? 403 : 500, new { ok = false, error = err == 5 ? "Access denied starting service." : $"Start failed (Win32 error {err})." });
                    }
                    await WaitForServiceStateAsync(svc, SERVICE_RUNNING, TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
                }
                string finalStatus = QueryServiceStatusEx(svc, out var ssp) ? MapServiceState(ssp.dwCurrentState) : "Unknown";
                return (200, new { ok = true, name = req.Name.Trim(), status = finalStatus });
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static async Task WaitForServiceStateAsync(IntPtr svc, uint targetState, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && !ct.IsCancellationRequested)
        {
            if (QueryServiceStatusEx(svc, out var ssp) && ssp.dwCurrentState == targetState)
                return;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private static bool QueryServiceStatusEx(IntPtr svc, out SERVICE_STATUS_PROCESS ssp)
    {
        ssp = default;
        int size = Marshal.SizeOf<SERVICE_STATUS_PROCESS>();
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryServiceStatusExNative(svc, SC_STATUS_PROCESS_INFO, buf, (uint)size, out _))
                return false;
            ssp = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(buf);
            return true;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static string MapServiceState(uint state) => state switch
    {
        1 => "Stopped",
        2 => "StartPending",
        3 => "StopPending",
        4 => "Running",
        5 => "ContinuePending",
        6 => "PausePending",
        7 => "Paused",
        _ => "Unknown"
    };

    // --- 4. Background Event Viewer (Win32 wevtapi.dll, zero NuGet deps) ---
    private (int Status, object Payload) BuildEvents(string log, string level, int limit)
    {
        string channel = string.Equals(log, "System", StringComparison.OrdinalIgnoreCase) ? "System"
            : string.Equals(log, "Application", StringComparison.OrdinalIgnoreCase) ? "Application"
            : "";
        if (channel.Length == 0)
            return (400, new { ok = false, error = "Log must be Application or System." });

        string xpath = level.Trim().ToLowerInvariant() switch
        {
            "error" => "*[System[(Level=1 or Level=2)]]",
            "warning" => "*[System[(Level=3)]]",
            "all" or "" => "*",
            _ => ""
        };
        if (xpath.Length == 0)
            return (400, new { ok = false, error = "Level must be All, Error, or Warning." });

        var events = new List<object>();
        IntPtr queryHandle = EvtQuery(IntPtr.Zero, channel, xpath, EvtQueryChannelPath | EvtQueryReverseDirection);
        if (queryHandle == IntPtr.Zero)
            return (403, new { ok = false, error = $"Could not query {channel} event log (Win32 error {Marshal.GetLastWin32Error()})." });

        try
        {
            var batch = new IntPtr[Math.Min(limit, 32)];
            while (events.Count < limit)
            {
                int want = Math.Min(batch.Length, limit - events.Count);
                if (!EvtNext(queryHandle, (uint)want, batch, 3000, 0, out uint returned) || returned == 0)
                    break;
                for (int i = 0; i < returned; i++)
                {
                    IntPtr ev = batch[i];
                    try
                    {
                        string? xml = RenderEventXml(ev);
                        if (!string.IsNullOrWhiteSpace(xml))
                            events.Add(ParseEventXml(xml));
                    }
                    catch { }
                    finally { EvtClose(ev); }
                }
            }
        }
        finally { EvtClose(queryHandle); }

        return (200, new { ok = true, log = channel, events });
    }

    private static string? RenderEventXml(IntPtr ev)
    {
        EvtRender(IntPtr.Zero, ev, EvtRenderEventXml, 0, IntPtr.Zero, out uint used, out _);
        if (used == 0 || used > 256 * 1024) return null;
        IntPtr buf = Marshal.AllocHGlobal((int)used);
        try
        {
            if (!EvtRender(IntPtr.Zero, ev, EvtRenderEventXml, used, buf, out _, out _))
                return null;
            return Marshal.PtrToStringUni(buf);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static object ParseEventXml(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 262_144
        };
        using var sr = new StringReader(xml);
        using var xr = XmlReader.Create(sr, settings);
        var doc = XDocument.Load(xr);
        XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
        var sys = doc.Root?.Element(ns + "System");
        string source = sys?.Element(ns + "Provider")?.Attribute("Name")?.Value ?? "";
        int eventId = int.TryParse(sys?.Element(ns + "EventID")?.Value, out int id) ? id : 0;
        int lvlNum = int.TryParse(sys?.Element(ns + "Level")?.Value, out int lv) ? lv : 4;
        string levelStr = lvlNum switch
        {
            1 => "Critical",
            2 => "Error",
            3 => "Warning",
            4 => "Information",
            5 => "Verbose",
            _ => "Information"
        };
        string timeUtc = sys?.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value ?? "";

        var dataParts = new List<string>();
        var evData = doc.Root?.Element(ns + "EventData");
        if (evData is not null)
        {
            foreach (var d in evData.Elements())
            {
                string val = d.Value.Trim();
                if (val.Length == 0) continue;
                string? nameAttr = d.Attribute("Name")?.Value;
                dataParts.Add(string.IsNullOrWhiteSpace(nameAttr) ? val : $"{nameAttr}: {val}");
            }
        }
        string msg = string.Join(" | ", dataParts);
        if (msg.Length > 1000) msg = msg[..1000] + "…";
        return new { timeUtc, level = levelStr, source, eventId, message = msg };
    }

    // --- 5. Background Hardware / Network / Startup Details ---
    private static object BuildSystemDetails()
    {
        string manufacturer = "", model = "", biosVersion = "";
        try
        {
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            if (bios is not null)
            {
                manufacturer = bios.GetValue("SystemManufacturer")?.ToString()?.Trim() ?? "";
                model = bios.GetValue("SystemProductName")?.ToString()?.Trim() ?? "";
                string bv = bios.GetValue("BIOSVersion")?.ToString()?.Trim() ?? "";
                string bd = bios.GetValue("BIOSReleaseDate")?.ToString()?.Trim() ?? "";
                biosVersion = string.IsNullOrWhiteSpace(bd) ? bv : $"{bv} ({bd})";
            }
        }
        catch { }

        string serialNumber = ReadSmbiosSerialNumber();

        var adapters = new List<object>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = ni.GetIPProperties();
                string mac = string.Join(":", ni.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")));
                var ipv4 = props.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.Address.ToString()).ToArray();
                var gw = props.GatewayAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.Address.ToString()).ToArray();
                var dns = props.DnsAddresses
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.ToString()).ToArray();
                adapters.Add(new
                {
                    name = ni.Name,
                    description = ni.Description,
                    status = ni.OperationalStatus.ToString(),
                    mac,
                    ipv4,
                    gateway = gw,
                    dns,
                    speedMbps = ni.Speed > 0 ? Math.Round(ni.Speed / 1_000_000.0, 0) : 0
                });
            }
        }
        catch { }

        var startup = new List<object>();
        ReadRunKey(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKCU\\Run", startup);
        ReadRunKey(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "HKLM\\Run", startup);
        ReadRunKey(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "HKLM\\WOW6432\\Run", startup);
        ReadStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "User Startup Folder", startup);
        ReadStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "Common Startup Folder", startup);

        return new
        {
            ok = true,
            manufacturer,
            model,
            serialNumber,
            biosVersion,
            networkAdapters = adapters,
            startupItems = startup
        };
    }

    private static void ReadRunKey(RegistryKey root, string subKey, string location, List<object> output)
    {
        try
        {
            using var key = root.OpenSubKey(subKey);
            if (key is null) return;
            foreach (string name in key.GetValueNames())
            {
                string cmd = key.GetValue(name)?.ToString() ?? "";
                output.Add(new { name, command = cmd, location });
            }
        }
        catch { }
    }

    private static void ReadStartupFolder(string folder, string location, List<object> output)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                string name = Path.GetFileName(file);
                if (string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                output.Add(new { name, command = file, location });
            }
        }
        catch { }
    }

    private static string ReadSmbiosSerialNumber()
    {
        try
        {
            const uint RSMB = 0x52534D42;
            uint size = GetSystemFirmwareTable(RSMB, 0, IntPtr.Zero, 0);
            if (size < 16 || size > 1024 * 1024) return "";
            byte[] raw = new byte[size];
            var handle = GCHandle.Alloc(raw, GCHandleType.Pinned);
            try
            {
                if (GetSystemFirmwareTable(RSMB, 0, handle.AddrOfPinnedObject(), size) == 0)
                    return "";
            }
            finally { handle.Free(); }

            int pos = 8;
            while (pos + 4 <= raw.Length)
            {
                byte type = raw[pos];
                byte len = raw[pos + 1];
                if (len < 4 || pos + len > raw.Length) break;

                int strStart = pos + len;
                var strings = new List<string>();
                int cur = strStart;
                while (cur < raw.Length)
                {
                    if (raw[cur] == 0)
                    {
                        cur++;
                        if (strings.Count == 0 && cur < raw.Length && raw[cur] == 0) cur++;
                        break;
                    }
                    int end = Array.IndexOf(raw, (byte)0, cur);
                    if (end < 0) { cur = raw.Length; break; }
                    strings.Add(Encoding.ASCII.GetString(raw, cur, end - cur).Trim());
                    cur = end + 1;
                    if (cur < raw.Length && raw[cur] == 0) { cur++; break; }
                }

                if (type == 1 && len >= 8)
                {
                    int idx = raw[pos + 7];
                    if (idx >= 1 && idx <= strings.Count)
                        return strings[idx - 1];
                }
                if (type == 127) break;
                pos = cur;
            }
        }
        catch { }
        return "";
    }

    // --- 6. Background File Explorer (Local Drives Only, Canonicalized Secret/Protected Path Guards, 256 MiB Streaming) ---
    private static object BuildDrivesAndShortcuts()
    {
        var drives = new List<object>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                drives.Add(new
                {
                    path = d.Name,
                    label = d.VolumeLabel ?? "",
                    format = d.DriveFormat ?? "",
                    totalGb = Math.Round(d.TotalSize / 1073741824.0, 2),
                    freeGb = Math.Round(d.AvailableFreeSpace / 1073741824.0, 2)
                });
            }
            catch { }
        }

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var shortcuts = new List<object>();
        void AddShortcut(string name, string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                shortcuts.Add(new { name, path });
        }
        AddShortcut("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddShortcut("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        AddShortcut("Downloads", Path.Combine(profile, "Downloads"));
        AddShortcut("User Profile", profile);
        string crsLogs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRS.ITMessenger");
        if (Directory.Exists(crsLogs))
            shortcuts.Add(new { name = "CRS Logs", path = crsLogs });

        return new { ok = true, drives, shortcuts };
    }

}
