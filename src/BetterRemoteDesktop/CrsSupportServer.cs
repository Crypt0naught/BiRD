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

// Background-only IT Support Server handled directly over authenticated pinned-TLS
// `CrsResourceTunnelServer` streams (itSupport=true, resourceId="__crs_it_support__").
// Exposes ZERO local listening sockets and NEVER interrupts the user's visible desktop.
internal sealed partial class CrsSupportServer
{
    public const string SupportResourceId = "__crs_it_support__";
    public const long MaxFileTransferBytes = 256L * 1024 * 1024;
    internal const int MaxHeaderBytes = 64 * 1024;
    internal const int MaxJsonBodyBytes = 256 * 1024;
    private const int MaxConcurrentRequests = 16;

    private static readonly HashSet<string> ProtectedServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "BetterRemoteDesktop", "BetterRemoteDesktopEndpoint",
        "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "SamSs",
        "WinDefend", "EventLog", "BFE", "mpssvc", "PlugPlay", "Power", "SystemEventsBroker"
    };

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CRS.ITMessenger", "brd", "brd-endpoint",
        "csrss", "lsass", "wininit", "winlogon", "services", "smss", "MsMpEng", "System", "Registry"
    };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> SecretFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "host.pfx", "host.json", "crs-resource.json", "cloud.json", "cloud-viewers.json",
        "endpoint.json", "nest.bin", "nest-session.bin", "resources-nest-session.bin",
        "smb-bridge.bin", "quic-relay.pfx", "quic-relay.pwd", "update-signing.bin",
        "backup-settings.bin", "wireguard.key", "wireguard.json"
    };

    private readonly int parentCrsPid;
    private readonly SemaphoreSlim concurrencyGate = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private readonly object cpuGate = new();
    private ulong lastIdle;
    private ulong lastKernel;
    private ulong lastUser;
    private bool hasCpuSample;

    public CrsSupportServer(int parentCrsPid = 0)
    {
        this.parentCrsPid = parentCrsPid;
        if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            lastIdle = idle;
            lastKernel = kernel;
            lastUser = user;
            hasCpuSample = true;
        }
    }

    public async Task HandleStreamAsync(Stream stream, bool readWrite, CancellationToken ct)
    {
        const int MaxRequestsPerTunnel = 10_000;
        byte[] buffered = [];

        for (int reqNum = 0; reqNum < MaxRequestsPerTunnel && !ct.IsCancellationRequested; reqNum++)
        {
            HttpHeadResult headResult;
            try
            {
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // First request on a new tunnel has a 30s header timeout; subsequent keep-alive idle wait is 4 minutes.
                headerCts.CancelAfter(reqNum == 0 ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(4));
                headResult = await ReadHttpRequestHeadAsync(stream, buffered, headerCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch { return; }

            if (!headResult.Ok)
            {
                if (headResult.ErrorStatus > 0)
                {
                    try { await WriteJsonAsync(stream, headResult.ErrorStatus, new { ok = false, error = headResult.Error ?? "Bad request." }, ct, keepAlive: false).ConfigureAwait(false); }
                    catch { }
                }
                return;
            }

            if (!await concurrencyGate.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            {
                try { await WriteJsonAsync(stream, 503, new { ok = false, error = "Support server busy." }, ct, keepAlive: false).ConfigureAwait(false); }
                catch { }
                return;
            }

            bool responseStarted = false;
            bool continueKeepAlive = false;
            try
            {
                string method = headResult.Method!;
                string rawTarget = headResult.RawTarget!;
                var headers = headResult.Headers!;
                byte[] leftover = headResult.Leftover!;
                buffered = [];

                bool clientWantsKeepAlive = headers.TryGetValue("Connection", out var connHdr) &&
                    connHdr.Contains("keep-alive", StringComparison.OrdinalIgnoreCase);

                if (headers.ContainsKey("Transfer-Encoding"))
                {
                    int code = headers.ContainsKey("Content-Length") ? 400 : 411;
                    responseStarted = true;
                    await WriteJsonAsync(stream, code, new { ok = false, error = "Transfer-Encoding is not supported; send explicit Content-Length." }, ct, keepAlive: false).ConfigureAwait(false);
                    return;
                }

                long declaredContentLength = 0;
                if (headers.TryGetValue("Content-Length", out var clRaw) && long.TryParse(clRaw, out long parsedCl))
                    declaredContentLength = parsedCl;

                SplitTarget(rawTarget, out string path, out string query);

                if (method == "POST" && !readWrite && path != "/api/support/ping")
                {
                    bool ka = clientWantsKeepAlive && declaredContentLength == 0;
                    responseStarted = true;
                    await WriteJsonAsync(stream, 403, new { ok = false, error = "Read-only IT support capability cannot perform mutating actions." }, ct, keepAlive: ka).ConfigureAwait(false);
                    continueKeepAlive = ka;
                    if (!continueKeepAlive) return;
                    continue;
                }

                // GET endpoints never expect a request body; disable keep-alive if an unexpected Content-Length was sent.
                bool getKeepAlive = clientWantsKeepAlive && declaredContentLength == 0;
                if (method == "GET" && declaredContentLength == 0 && leftover.Length > 0)
                    buffered = leftover;

                if (method == "GET" && path == "/api/support/ping")
                {
                    responseStarted = true;
                    await WriteJsonAsync(stream, 200, new { ok = true }, ct, keepAlive: getKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = getKeepAlive;
                }
                else if (method == "GET" && path == "/api/support/info")
                {
                    responseStarted = true;
                    await WriteJsonAsync(stream, 200, BuildMachineInfo(), ct, keepAlive: getKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = getKeepAlive;
                }
                else if (method == "GET" && path == "/api/support/processes")
                {
                    responseStarted = true;
                    await WriteJsonAsync(stream, 200, BuildProcesses(), ct, keepAlive: getKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = getKeepAlive;
                }
                else if (method == "POST" && path == "/api/support/processes/kill")
                {
                    var (body, trailing) = await ReadBoundedBodyAsync(stream, headers, leftover, MaxJsonBodyBytes, ct).ConfigureAwait(false);
                    buffered = trailing;
                    var (status, payload) = HandleKillProcess(body);
                    responseStarted = true;
                    await WriteJsonAsync(stream, status, payload, ct, keepAlive: clientWantsKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = clientWantsKeepAlive;
                }
                else if (method == "GET" && path == "/api/support/services")
                {
                    responseStarted = true;
                    await WriteJsonAsync(stream, 200, BuildServices(), ct, keepAlive: getKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = getKeepAlive;
                }
                else if (method == "POST" && path == "/api/support/services/action")
                {
                    var (body, trailing) = await ReadBoundedBodyAsync(stream, headers, leftover, MaxJsonBodyBytes, ct).ConfigureAwait(false);
                    buffered = trailing;
                    var (status, payload) = await HandleServiceActionAsync(body, ct).ConfigureAwait(false);
                    responseStarted = true;
                    await WriteJsonAsync(stream, status, payload, ct, keepAlive: clientWantsKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = clientWantsKeepAlive;
                }
                else if (method == "GET" && path == "/api/support/events")
                {
                    string log = ParseQueryParam(query, "log") ?? "Application";
                    string level = ParseQueryParam(query, "level") ?? "All";
                    int limit = int.TryParse(ParseQueryParam(query, "limit"), out int lim) ? Math.Clamp(lim, 1, 200) : 60;
                    var (status, payload) = BuildEvents(log, level, limit);
                    responseStarted = true;
                    await WriteJsonAsync(stream, status, payload, ct, keepAlive: getKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = getKeepAlive;
                }
                else if (method == "GET" && path == "/api/support/system-details")
                {
                    responseStarted = true;
                    await WriteJsonAsync(stream, 200, BuildSystemDetails(), ct, keepAlive: getKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = getKeepAlive;
                }
                else if (method == "GET" && path == "/api/support/files/drives")
                {
                    responseStarted = true;
                    await WriteJsonAsync(stream, 200, BuildDrivesAndShortcuts(), ct, keepAlive: getKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = getKeepAlive;
                }
                else if (method == "GET" && path == "/api/support/files/list")
                {
                    string? dirPath = ParseQueryParam(query, "path");
                    var (status, payload) = BuildDirectoryListing(dirPath);
                    responseStarted = true;
                    await WriteJsonAsync(stream, status, payload, ct, keepAlive: getKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = getKeepAlive;
                }
                else if (method == "GET" && path == "/api/support/files/download")
                {
                    string? filePath = ParseQueryParam(query, "path");
                    continueKeepAlive = await HandleFileDownloadAsync(stream, filePath, getKeepAlive, () => responseStarted = true, ct).ConfigureAwait(false);
                }
                else if (method == "POST" && path == "/api/support/files/upload")
                {
                    string? dir = ParseQueryParam(query, "dir");
                    string? name = ParseQueryParam(query, "name");
                    bool overwrite = string.Equals(ParseQueryParam(query, "overwrite"), "true", StringComparison.OrdinalIgnoreCase);
                    var (kaOk, trailing) = await HandleFileUploadAsync(stream, headers, leftover, dir, name, overwrite, clientWantsKeepAlive, () => responseStarted = true, ct).ConfigureAwait(false);
                    buffered = trailing;
                    continueKeepAlive = kaOk;
                }
                else if (method == "POST" && path == "/api/support/files/mkdir")
                {
                    var (body, trailing) = await ReadBoundedBodyAsync(stream, headers, leftover, MaxJsonBodyBytes, ct).ConfigureAwait(false);
                    buffered = trailing;
                    var (status, payload) = HandleMkdir(body);
                    responseStarted = true;
                    await WriteJsonAsync(stream, status, payload, ct, keepAlive: clientWantsKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = clientWantsKeepAlive;
                }
                else if (method == "POST" && path == "/api/support/files/rename")
                {
                    var (body, trailing) = await ReadBoundedBodyAsync(stream, headers, leftover, MaxJsonBodyBytes, ct).ConfigureAwait(false);
                    buffered = trailing;
                    var (status, payload) = HandleRename(body);
                    responseStarted = true;
                    await WriteJsonAsync(stream, status, payload, ct, keepAlive: clientWantsKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = clientWantsKeepAlive;
                }
                else if (method == "POST" && path == "/api/support/files/delete")
                {
                    var (body, trailing) = await ReadBoundedBodyAsync(stream, headers, leftover, MaxJsonBodyBytes, ct).ConfigureAwait(false);
                    buffered = trailing;
                    var (status, payload) = HandleDelete(body);
                    responseStarted = true;
                    await WriteJsonAsync(stream, status, payload, ct, keepAlive: clientWantsKeepAlive).ConfigureAwait(false);
                    continueKeepAlive = clientWantsKeepAlive;
                }
                else
                {
                    bool ka = clientWantsKeepAlive && declaredContentLength == 0;
                    responseStarted = true;
                    await WriteJsonAsync(stream, 404, new { ok = false, error = "Unknown support endpoint." }, ct, keepAlive: ka).ConfigureAwait(false);
                    continueKeepAlive = ka;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (JsonException) when (!responseStarted)
            {
                try { await WriteJsonAsync(stream, 400, new { ok = false, error = "Malformed JSON request body." }, CancellationToken.None, keepAlive: false).ConfigureAwait(false); }
                catch { }
                return;
            }
            catch (InvalidDataException ex) when (!responseStarted)
            {
                try { await WriteJsonAsync(stream, 400, new { ok = false, error = ex.Message }, CancellationToken.None, keepAlive: false).ConfigureAwait(false); }
                catch { }
                return;
            }
            catch (Exception ex) when (!responseStarted)
            {
                try { await WriteJsonAsync(stream, 500, new { ok = false, error = ex.Message }, CancellationToken.None, keepAlive: false).ConfigureAwait(false); }
                catch { }
                return;
            }
            finally
            {
                concurrencyGate.Release();
            }

            if (!continueKeepAlive)
            {
                if (stream is System.Net.Security.SslStream ssl)
                {
                    try
                    {
                        using var shutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        shutCts.CancelAfter(TimeSpan.FromSeconds(2));
                        await ssl.ShutdownAsync().WaitAsync(shutCts.Token).ConfigureAwait(false);
                    }
                    catch { }
                }
                return;
            }
        }
    }

    // --- 1. Live Background Machine Info ---
    private object BuildMachineInfo()
    {
        bool isElevated = false;
        try { isElevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); } catch { }

        string osVersion = Environment.OSVersion.VersionString;
        string osBuild = Environment.OSVersion.Version.ToString();
        try
        {
            using var cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (cv is not null)
            {
                string prod = cv.GetValue("ProductName")?.ToString() ?? "Windows";
                string disp = cv.GetValue("DisplayVersion")?.ToString() ?? cv.GetValue("ReleaseId")?.ToString() ?? "";
                string buildStr = cv.GetValue("CurrentBuildNumber")?.ToString() ?? "";
                string ubr = cv.GetValue("UBR")?.ToString() ?? "";
                if (int.TryParse(buildStr, out int buildNum) && buildNum >= 22000 && prod.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
                    prod = prod.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
                osVersion = string.IsNullOrWhiteSpace(disp) ? prod : $"{prod} {disp}";
                osBuild = string.IsNullOrWhiteSpace(ubr) ? buildStr : $"{buildStr}.{ubr}";
            }
        }
        catch { }

        string cpuName = "Unknown CPU";
        try
        {
            using var cpuKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? val = cpuKey?.GetValue("ProcessorNameString")?.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(val)) cpuName = val;
        }
        catch { }

        double cpuPercent = SampleCpuPercent();

        long ramTotalMb = 0, ramUsedMb = 0, ramFreeMb = 0;
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            ramTotalMb = (long)(mem.ullTotalPhys / (1024UL * 1024UL));
            ramFreeMb = (long)(mem.ullAvailPhys / (1024UL * 1024UL));
            ramUsedMb = Math.Max(0, ramTotalMb - ramFreeMb);
        }

        var ips = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        ips.Add(ua.Address.ToString());
                }
            }
        }
        catch { }

        var drives = new List<object>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                drives.Add(new
                {
                    name = d.Name,
                    label = d.VolumeLabel ?? "",
                    format = d.DriveFormat ?? "",
                    totalGb = Math.Round(d.TotalSize / 1073741824.0, 2),
                    freeGb = Math.Round(d.AvailableFreeSpace / 1073741824.0, 2)
                });
            }
            catch { }
        }

        string birdVersion = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(Program).Assembly.GetName().Version?.ToString()
            ?? "unknown";

        return new
        {
            ok = true,
            machineName = Environment.MachineName,
            userName = Environment.UserName,
            domainName = Environment.UserDomainName,
            isElevated,
            osVersion,
            osBuild,
            architecture = RuntimeInformation.OSArchitecture.ToString(),
            uptimeSeconds = Environment.TickCount64 / 1000L,
            cpuName,
            cpuCores = Environment.ProcessorCount,
            cpuPercent = Math.Round(cpuPercent, 1),
            ramTotalMb,
            ramUsedMb,
            ramFreeMb,
            ipAddresses = ips.Distinct(StringComparer.Ordinal).ToArray(),
            drives,
            birdVersion
        };
    }

    private double SampleCpuPercent()
    {
        lock (cpuGate)
        {
            if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
                return 0;
            if (!hasCpuSample)
            {
                lastIdle = idle; lastKernel = kernel; lastUser = user;
                hasCpuSample = true;
                return 0;
            }
            ulong dIdle = idle >= lastIdle ? idle - lastIdle : 0;
            ulong dKernel = kernel >= lastKernel ? kernel - lastKernel : 0;
            ulong dUser = user >= lastUser ? user - lastUser : 0;
            lastIdle = idle; lastKernel = kernel; lastUser = user;
            ulong total = dKernel + dUser;
            if (total == 0 || dIdle >= total) return 0;
            double busy = (double)(total - dIdle) / total * 100.0;
            return Math.Clamp(busy, 0, 100);
        }
    }

}
