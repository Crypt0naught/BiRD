using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed record NestDiagnosticEvent(
    long Sequence,
    DateTimeOffset Utc,
    string Level,
    string Category,
    string Event,
    string Summary,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceIp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Actor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Target = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? StatusCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null);

internal sealed record NestDiagnosticsCommand(
    string Op,
    string? Category = null,
    string? Level = null,
    string? Query = null,
    long SinceSequence = 0,
    int Limit = 250);

internal sealed record NestDiagnosticHostRow(
    string HostId,
    string HostName,
    bool Online,
    bool NotForCodex,
    bool Preview,
    string? WireGuardIpv4,
    string? WireGuardEndpoint,
    string[] BoundUsers,
    int SharedResourceCount,
    int RelaySlots);

internal sealed record NestDiagnosticBindingRow(
    string HostId,
    string HostName,
    string? WireGuardIpv4,
    string Username,
    DateTimeOffset ExpiresUtc);

internal sealed record NestDiagnosticResourceRow(
    Guid Id,
    string HostId,
    string HostName,
    string Name,
    string Kind,
    string Protocol,
    ushort Port,
    string[] SharedWith,
    bool Online,
    string? WireGuardIpv4,
    string? AccessUrl,
    string? PublishedBy);

internal sealed record NestDiagnosticsHealth(
    string Version,
    DateTimeOffset StartedUtc,
    long UptimeSeconds,
    double WorkingSetMb,
    double GcHeapMb,
    int ThreadCount,
    string StateDirectory,
    string LogFilePath,
    long LogFileBytes,
    int MaxConnections,
    int ActiveConnections,
    int HostSlots,
    int ViewerSlots,
    int WaitingConnections,
    long TotalRelayRejections,
    int EnrolledHosts,
    int OnlineHosts,
    int ActiveWireGuardLeases,
    int TombstonedWireGuardLeases,
    int ActiveUserBindings,
    int SharedResources,
    long TotalEvents,
    long WarnCount,
    long ErrorCount,
    string WireGuardPool,
    ushort WireGuardPort);

internal sealed record NestDiagnosticsSystemInfo(
    string MachineName,
    string OsDescription,
    string OsArchitecture,
    string DotNetRuntime,
    int CpuCores,
    double TotalRamGb,
    string[] LocalIpv4Addresses,
    string ServiceName,
    string ProcessAccount,
    string ExecutableDirectory,
    string StateDirectory,
    string ConfigFilePath,
    string AccountStorePath,
    string DownloadsDirectory,
    string UpdatesDirectory,
    string AndroidDirectory,
    string LogFilePath,
    string PublicListenEndpoint,
    string AdminListenEndpoint,
    string? TrustedReverseProxyIp,
    bool LocalOnly,
    string? PublishedRelayUrl,
    string? PublishedDownloadUrl,
    int UploadBudgetKbps,
    int? DownloadBudgetKbps,
    int MaxConnections,
    string WireGuardPool,
    ushort WireGuardPort,
    string UpdateSigningPublicKey,
    string ServiceUpdateSummary,
    string ViewerUpdateSummary,
    string DownloadArtifactsSummary,
    string DeploymentRunbook);

internal sealed record NestDiagnosticsSnapshot(
    NestDiagnosticsHealth Health,
    NestDiagnosticHostRow[] Hosts,
    NestDiagnosticBindingRow[] Bindings,
    NestDiagnosticResourceRow[] Resources,
    NestDiagnosticEvent[] Events,
    NestDiagnosticsSystemInfo? SystemInfo = null);

internal sealed class NestDiagnostics : IDisposable
{
    internal const string LevelInfo = "Info";
    internal const string LevelWarn = "Warn";
    internal const string LevelError = "Error";

    internal const string CatSystem = "System";
    internal const string CatRelay = "Relay";
    internal const string CatAuth = "Auth";
    internal const string CatWireGuard = "WireGuard";
    internal const string CatResources = "Resources";
    internal const string CatEnrollment = "Enrollment";
    internal const string CatUpdates = "Updates";
    internal const string CatAdmin = "Admin";

    internal static readonly string[] AllCategories =
        [CatSystem, CatRelay, CatAuth, CatWireGuard, CatResources, CatEnrollment, CatUpdates, CatAdmin];

    private const int RingCapacity = 2000;
    private const int DefaultMaxFileBytes = 5 * 1024 * 1024;
    private const int MaxRotatedFiles = 5;

    private static readonly Regex SecretBearerRegex = new(@"(?i)\b(Bearer|BRD|Deploy)\s+[A-Za-z0-9\-._~+/=]{8,}", RegexOptions.Compiled);
    private static readonly Regex SecretKeyValueRegex = new(@"(?i)\b(adminKey|hostKey|viewerKey|userToken|privateKey|authorization|password|ticket|proof|token|secret)\s*[=:]\s*[""']?[^\s,""'}\]]+", RegexOptions.Compiled);
    private static readonly Regex SecretSeedRegex = new(@"(?i)\b(seed|view|codx|admn)-[0-9A-F]{32,}\b", RegexOptions.Compiled);
    private static readonly Regex SecretHex64Regex = new(@"\b[0-9A-Fa-f]{64}\b", RegexOptions.Compiled);

    private readonly object gate = new();
    private readonly LinkedList<NestDiagnosticEvent> ring = new();
    private readonly Dictionary<string, (long LastTicks, int Suppressed)> throttleWindows = new(StringComparer.Ordinal);
    private readonly string stateDirectory;
    private readonly string logDirectory;
    private readonly string logFilePath;
    private readonly int maxFileBytes;
    private readonly DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
    private readonly System.Threading.Channels.Channel<string> diskQueue = System.Threading.Channels.Channel.CreateBounded<string>(
        new System.Threading.Channels.BoundedChannelOptions(1024)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest
        });
    private readonly ManualResetEventSlim diskIdle = new(initialState: true);
    private readonly Task diskWriterTask;
    private int pendingDiskWrites;
    private int disposed;
    private long nextSequence;
    private long totalEvents;
    private long warnCount;
    private long errorCount;
    private long relayRejections;
    private long nextRotateRetryTicks;

    public NestDiagnostics(string stateDirectory, int maxFileBytes = DefaultMaxFileBytes)
    {
        this.stateDirectory = Path.GetFullPath(stateDirectory);
        this.maxFileBytes = Math.Max(4096, maxFileBytes);
        logDirectory = Path.Combine(this.stateDirectory, "Logs");
        logFilePath = Path.Combine(logDirectory, "nest-diagnostics.jsonl");
        LoadTailFromDisk();
        diskWriterTask = Task.Run(RunDiskWriterAsync);
    }

    public void Flush(int timeoutMs = 2000)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        try { diskIdle.Wait(timeoutMs); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        diskQueue.Writer.TryComplete();
        try { diskWriterTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        diskIdle.Dispose();
    }

    public string StateDirectory => stateDirectory;
    public string LogFilePath => logFilePath;
    public DateTimeOffset StartedUtc => startedUtc;
    public long TotalRelayRejections => Interlocked.Read(ref relayRejections);

    public void IncrementRelayRejections() => Interlocked.Increment(ref relayRejections);

    public void Info(string category, string ev, string summary, string? sourceIp = null, string? actor = null,
        string? target = null, int? statusCode = null, string? detail = null) =>
        Record(LevelInfo, category, ev, summary, sourceIp, actor, target, statusCode, detail);

    public bool InfoThrottled(string throttleKey, TimeSpan window, string category, string ev, string summary,
        string? sourceIp = null, string? actor = null, string? target = null, int? statusCode = null, string? detail = null) =>
        RecordThrottled(LevelInfo, throttleKey, window, category, ev, summary, sourceIp, actor, target, statusCode, detail);

    public bool WarnThrottled(string throttleKey, TimeSpan window, string category, string ev, string summary,
        string? sourceIp = null, string? actor = null, string? target = null, int? statusCode = null, string? detail = null) =>
        RecordThrottled(LevelWarn, throttleKey, window, category, ev, summary, sourceIp, actor, target, statusCode, detail);

    private bool RecordThrottled(string level, string throttleKey, TimeSpan window, string category, string ev, string summary,
        string? sourceIp, string? actor, string? target, int? statusCode, string? detail)
    {
        long now = Environment.TickCount64;
        long windowMs = Math.Max(1000, (long)window.TotalMilliseconds);
        int suppressed = 0;
        lock (gate)
        {
            if (throttleWindows.TryGetValue(throttleKey, out var state) && (now - state.LastTicks) < windowMs)
            {
                throttleWindows[throttleKey] = (state.LastTicks, state.Suppressed + 1);
                return false;
            }
            if (throttleWindows.Count > 512) throttleWindows.Clear();
            suppressed = state.Suppressed;
            throttleWindows[throttleKey] = (now, 0);
        }
        string finalSummary = suppressed > 0 ? $"{summary} (+{suppressed} similar suppressed)" : summary;
        Record(level, category, ev, finalSummary, sourceIp, actor, target, statusCode, detail);
        return true;
    }

    public void Warn(string category, string ev, string summary, string? sourceIp = null, string? actor = null,
        string? target = null, int? statusCode = null, string? detail = null) =>
        Record(LevelWarn, category, ev, summary, sourceIp, actor, target, statusCode, detail);

    public void Error(string category, string ev, string summary, string? sourceIp = null, string? actor = null,
        string? target = null, int? statusCode = null, string? detail = null) =>
        Record(LevelError, category, ev, summary, sourceIp, actor, target, statusCode, detail);

    public NestDiagnosticEvent Record(
        string level,
        string category,
        string ev,
        string summary,
        string? sourceIp = null,
        string? actor = null,
        string? target = null,
        int? statusCode = null,
        string? detail = null)
    {
        string normLevel = level switch
        {
            LevelError => LevelError,
            LevelWarn => LevelWarn,
            _ => LevelInfo
        };
        string normCategory = string.IsNullOrWhiteSpace(category) ? CatSystem : category.Trim();
        string normEvent = string.IsNullOrWhiteSpace(ev) ? "event" : ev.Trim();
        string safeSummary = Sanitize(summary, 400) ?? "";
        string? safeSource = Sanitize(sourceIp, 64);
        string? safeActor = Sanitize(actor, 96);
        string? safeTarget = Sanitize(target, 128);
        string? safeDetail = Sanitize(detail, 800);

        NestDiagnosticEvent entry;
        lock (gate)
        {
            long seq = ++nextSequence;
            totalEvents++;
            if (normLevel == LevelWarn) warnCount++;
            else if (normLevel == LevelError) errorCount++;

            entry = new NestDiagnosticEvent(
                seq,
                DateTimeOffset.UtcNow,
                normLevel,
                normCategory,
                normEvent,
                safeSummary,
                safeSource,
                safeActor,
                safeTarget,
                statusCode,
                safeDetail);

            ring.AddLast(entry);
            while (ring.Count > RingCapacity) ring.RemoveFirst();
        }
        // Serialize and enqueue JSONL persistence outside lock(gate) so disk I/O never blocks live traffic.
        if (Volatile.Read(ref disposed) == 0)
        {
            string jsonLine = JsonSerializer.Serialize(entry, Wire.Json) + "\n";
            Interlocked.Increment(ref pendingDiskWrites);
            diskIdle.Reset();
            if (!diskQueue.Writer.TryWrite(jsonLine))
            {
                if (Interlocked.Decrement(ref pendingDiskWrites) <= 0)
                    diskIdle.Set();
            }
        }
        return entry;
    }

    public NestDiagnosticEvent[] Query(
        string? category = null,
        string? level = null,
        string? query = null,
        long sinceSequence = 0,
        int limit = 250)
    {
        int clampedLimit = Math.Clamp(limit <= 0 ? 250 : limit, 1, RingCapacity);
        string? catFilter = string.IsNullOrWhiteSpace(category) || category.Equals("All", StringComparison.OrdinalIgnoreCase)
            ? null : category.Trim();
        string? lvlFilter = string.IsNullOrWhiteSpace(level) || level.Equals("All", StringComparison.OrdinalIgnoreCase)
            ? null : level.Trim();
        string? q = string.IsNullOrWhiteSpace(query) ? null : query.Trim();

        lock (gate)
        {
            var results = new List<NestDiagnosticEvent>(Math.Min(ring.Count, clampedLimit));
            for (var node = ring.Last; node is not null && results.Count < clampedLimit; node = node.Previous)
            {
                var item = node.Value;
                if (sinceSequence > 0 && item.Sequence <= sinceSequence) break;
                if (catFilter is not null && !item.Category.Equals(catFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (lvlFilter is not null && !item.Level.Equals(lvlFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (q is not null && !MatchesQuery(item, q)) continue;
                results.Add(item);
            }
            return results.ToArray();
        }
    }

    public void ClearInMemory(string actor = "admin")
    {
        lock (gate)
        {
            ring.Clear();
        }
        Info(CatAdmin, "diagnostics.cleared", "In-memory diagnostics view cleared (persistent JSONL logs retained on disk).", actor: actor);
    }

    public (long TotalEvents, long WarnCount, long ErrorCount, long LogFileBytes) GetCounters()
    {
        lock (gate)
        {
            long bytes = 0;
            try
            {
                if (File.Exists(logFilePath)) bytes = new FileInfo(logFilePath).Length;
            }
            catch { }
            return (totalEvents, warnCount, errorCount, bytes);
        }
    }

    public static string CurrentVersion()
    {
        var asm = typeof(NestDiagnostics).Assembly;
        return asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetName().Version?.ToString()
            ?? "unknown";
    }

    public static string? Sanitize(string? input, int maxLen = 512)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        string s = input.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (s.Length == 0) return null;
        s = SecretBearerRegex.Replace(s, "$1 [REDACTED]");
        s = SecretKeyValueRegex.Replace(s, "$1=[REDACTED]");
        s = SecretSeedRegex.Replace(s, "$1-[REDACTED]");
        s = SecretHex64Regex.Replace(s, "[REDACTED-KEY]");
        if (s.Length > maxLen) s = s[..(maxLen - 1)] + "…";
        return s;
    }

    public static NestDiagnosticsSystemInfo BuildSystemInfo(
        string listenIp,
        int publicPort,
        int adminPort,
        IPAddress? trustedProxyIp,
        EndpointConfig config,
        string stateDirectory,
        string logFilePath,
        string? publishedRelayUrl,
        string wireGuardPool,
        ushort wireGuardPort,
        string updateSigningPublicKey,
        NestUpdatePublishStatus updateStatus)
    {
        string appDir = Path.GetFullPath(AppContext.BaseDirectory.TrimEnd('\\', '/'));
        string stateDir = Path.GetFullPath(stateDirectory);
        string downloadsDir = Path.Combine(appDir, "Downloads");
        string updatesDir = Path.Combine(stateDir, "Updates");
        string androidDir = Path.Combine(appDir, "Android");

        var localIps = DetectLocalIpv4Addresses();
        double totalRamGb = Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024.0 * 1024.0), 1);

        string? downloadBase = null;
        if (!string.IsNullOrWhiteSpace(publishedRelayUrl) && Uri.TryCreate(publishedRelayUrl, UriKind.Absolute, out var rUri))
        {
            string scheme = rUri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
            string portPart = rUri.IsDefaultPort ? "" : $":{rUri.Port}";
            downloadBase = $"{scheme}://{rUri.Host}{portPart}/download/";
        }

        string svcFeed = updateStatus.Service is { } s
            ? $"seq {s.Sequence} ({s.Length / (1024.0 * 1024.0):0.0} MB, sha256 {s.Sha256[..Math.Min(12, s.Sha256.Length)]}…, exp {s.Expires:yyyy-MM-dd})"
            : "Not published";
        string vwrFeed = updateStatus.Viewer is { } v
            ? $"seq {v.Sequence} ({v.Length / (1024.0 * 1024.0):0.0} MB, sha256 {v.Sha256[..Math.Min(12, v.Sha256.Length)]}…, exp {v.Expires:yyyy-MM-dd})"
            : "Not published";

        var dlParts = new List<string>();
        foreach (string name in new[] { "BiRD-Setup.exe", "brd-client.exe", "BiRD-HostOnly.exe" })
        {
            string full = Path.Combine(downloadsDir, name);
            if (File.Exists(full))
            {
                string ver = "";
                try { ver = FileVersionInfo.GetVersionInfo(full).ProductVersion ?? ""; } catch { }
                int plus = ver.IndexOf('+');
                if (plus > 0 && plus + 8 <= ver.Length) ver = ver[..(plus + 8)];
                dlParts.Add($"{name} ({(string.IsNullOrEmpty(ver) ? "present" : ver)})");
            }
            else dlParts.Add($"{name} (missing)");
        }
        string dlSummary = string.Join(", ", dlParts);

        string publicListen = $"{listenIp}:{publicPort}";
        string adminListen = $"127.0.0.1:{adminPort}";
        string runbook = BuildDeploymentRunbook(
            publicListen, adminListen, publicPort, adminPort,
            trustedProxyIp?.ToString(), publishedRelayUrl, downloadBase,
            appDir, stateDir, wireGuardPool, wireGuardPort, localIps);

        return new NestDiagnosticsSystemInfo(
            MachineName: Environment.MachineName,
            OsDescription: RuntimeInformation.OSDescription.Trim(),
            OsArchitecture: RuntimeInformation.OSArchitecture.ToString(),
            DotNetRuntime: RuntimeInformation.FrameworkDescription.Trim(),
            CpuCores: Environment.ProcessorCount,
            TotalRamGb: totalRamGb,
            LocalIpv4Addresses: localIps,
            ServiceName: "BetterRemoteDesktopEndpoint",
            ProcessAccount: $"{Environment.UserDomainName}\\{Environment.UserName}",
            ExecutableDirectory: appDir,
            StateDirectory: stateDir,
            ConfigFilePath: Path.Combine(stateDir, "endpoint.json"),
            AccountStorePath: Path.Combine(stateDir, "nest.bin"),
            DownloadsDirectory: downloadsDir,
            UpdatesDirectory: updatesDir,
            AndroidDirectory: androidDir,
            LogFilePath: logFilePath,
            PublicListenEndpoint: publicListen,
            AdminListenEndpoint: adminListen,
            TrustedReverseProxyIp: trustedProxyIp?.ToString(),
            LocalOnly: config.LocalOnly,
            PublishedRelayUrl: publishedRelayUrl,
            PublishedDownloadUrl: downloadBase,
            UploadBudgetKbps: config.UploadBudgetKbps,
            DownloadBudgetKbps: config.DownloadBudgetKbps,
            MaxConnections: config.MaxConnections,
            WireGuardPool: wireGuardPool,
            WireGuardPort: wireGuardPort,
            UpdateSigningPublicKey: updateSigningPublicKey,
            ServiceUpdateSummary: svcFeed,
            ViewerUpdateSummary: vwrFeed,
            DownloadArtifactsSummary: dlSummary,
            DeploymentRunbook: runbook);
    }

    private static string[] DetectLocalIpv4Addresses()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] b = uni.Address.GetAddressBytes();
                    if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) continue;
                    list.Add($"{nic.Name}: {uni.Address}");
                }
            }
        }
        catch { }
        return list.Count > 0 ? list.ToArray() : ["127.0.0.1"];
    }

    private static string BuildDeploymentRunbook(
        string publicListen,
        string adminListen,
        int publicPort,
        int adminPort,
        string? trustedProxyIp,
        string? relayUrl,
        string? downloadBase,
        string appDir,
        string stateDir,
        string wgPool,
        ushort wgPort,
        string[] localIps)
    {
        string sampleDomain = "nest.yourdomain.com";
        if (!string.IsNullOrWhiteSpace(relayUrl) && Uri.TryCreate(relayUrl, UriKind.Absolute, out var u))
            sampleDomain = u.Host;
        string primaryLanIp = localIps.FirstOrDefault(x => !x.StartsWith("BiRD-WG", StringComparison.OrdinalIgnoreCase))?.Split(':').Last().Trim() ?? "<SERVER_LAN_IP>";
        string proxyIp = string.IsNullOrWhiteSpace(trustedProxyIp) ? "<REVERSE_PROXY_LAN_IP>" : trustedProxyIp;

        var sb = new StringBuilder();
        sb.AppendLine("=== BiRD Nest New Deployment Reference Guide ===");
        sb.AppendLine();
        sb.AppendLine("1. SERVER PREREQUISITES & PORTS");
        sb.AppendLine($"   - OS: Windows 10/11 or Windows Server x64 (self-contained .NET binary; no separate runtime install needed).");
        sb.AppendLine($"   - Relay Listener (behind TLS reverse proxy): TCP {publicListen} (default port {publicPort}).");
        sb.AppendLine($"   - Admin API Listener (LOOPBACK ONLY):       TCP {adminListen} — NEVER expose port {adminPort} externally.");
        sb.AppendLine($"   - Public HTTPS Reverse Proxy (Caddy/OPNsense/Nginx): TCP 443 -> http://{primaryLanIp}:{publicPort}");
        sb.AppendLine($"   - WireGuard Host Overlay Pool: {wgPool} | Default UDP Port: {wgPort} (UDP 51820 is strictly prohibited).");
        sb.AppendLine();
        sb.AppendLine("2. DIRECTORY LAYOUT");
        sb.AppendLine($"   - App Binaries  : {appDir}");
        sb.AppendLine($"     - brd-endpoint.exe");
        sb.AppendLine($"     - Downloads\\   (BiRD-Setup.exe, brd-client.exe, BiRD-HostOnly.exe)");
        sb.AppendLine($"     - Android\\     (optional Phone / Perch TV APKs & manifests)");
        sb.AppendLine($"   - State Folder  : {stateDir}");
        sb.AppendLine($"     - endpoint.json (Nest config + AdminKey + enrolled hosts — keep Administrators/SYSTEM ACL only)");
        sb.AppendLine($"     - nest.bin      (DPAPI-encrypted accounts, sessions, WG IPAM leases, shared resources)");
        sb.AppendLine($"     - Updates\\     (signed Service & Viewer update packages + ECDSA P-256 signing key update-signing.bin)");
        sb.AppendLine($"     - Logs\\        (nest-diagnostics.jsonl, auto-rotated 5 MB x 5)");
        sb.AppendLine();
        sb.AppendLine("3. INITIALIZE STATE & INSTALL WINDOWS SERVICE (Run as Administrator)");
        sb.AppendLine($"   mkdir \"{appDir}\"");
        sb.AppendLine($"   mkdir \"{stateDir}\"");
        sb.AppendLine($"   \"{Path.Combine(appDir, "brd-endpoint.exe")}\" init --state \"{stateDir}\"");
        sb.AppendLine($"   sc.exe create BetterRemoteDesktopEndpoint binPath= \"\\\"{Path.Combine(appDir, "brd-endpoint.exe")}\\\" service --state \\\"{stateDir}\\\" --listen {primaryLanIp} --port {publicPort} --admin-port {adminPort} --account-proxy {proxyIp}\" start= auto");
        sb.AppendLine($"   sc.exe start BetterRemoteDesktopEndpoint");
        sb.AppendLine();
        sb.AppendLine("4. REVERSE PROXY (CADDY EXAMPLE)");
        sb.AppendLine($"   {sampleDomain} {{");
        sb.AppendLine($"       reverse_proxy {primaryLanIp}:{publicPort} {{");
        sb.AppendLine($"           header_up X-Forwarded-For {{remote_host}}");
        sb.AppendLine($"           header_up X-Forwarded-Proto {{scheme}}");
        sb.AppendLine($"       }}");
        sb.AppendLine($"   }}");
        sb.AppendLine("   Ensure WebSocket upgrade headers are preserved for /relay and forward client IP from trusted proxy IP (--account-proxy).");
        sb.AppendLine();
        sb.AppendLine("5. OPEN NEST MONITOR & CONFIGURE PUBLIC URL");
        sb.AppendLine($"   \"{Path.Combine(appDir, "brd-endpoint.exe")}\" monitor --state \"{stateDir}\" --admin-port {adminPort}");
        sb.AppendLine($"   - In Configuration: set Relay URL to wss://{sampleDomain}/relay and enable Downloads publishing.");
        sb.AppendLine($"   - In WireGuard: verify RFC1918 /16 pool ({wgPool}) and non-51820 UDP port ({wgPort}).");
        sb.AppendLine($"   - In Accounts: register first user and promote to Admin role.");
        sb.AppendLine();
        sb.AppendLine("6. ENROLL HOSTS & VERIFY HEALTH");
        sb.AppendLine($"   - Download installer from {downloadBase ?? $"https://{sampleDomain}/download/"} or generate Host-Only tickets in Nest Monitor.");
        sb.AppendLine($"   - Health Check (loopback admin): GET http://127.0.0.1:{adminPort}/admin/diagnostics/health (Bearer <adminKey>).");
        sb.AppendLine($"   - Public Check:                  HEAD https://{sampleDomain}/download/ (expect HTTP 200 + HSTS).");
        return sb.ToString();
    }

    public static string FormatPlainTextSummary(NestDiagnosticsSnapshot snapshot)
    {
        var h = snapshot.Health;
        var sb = new StringBuilder();
        sb.AppendLine($"=== BiRD Nest Diagnostics Summary ({DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC) ===");
        sb.AppendLine($"Version: {h.Version} | Uptime: {TimeSpan.FromSeconds(h.UptimeSeconds):d\\.hh\\:mm\\:ss} | Memory: {h.WorkingSetMb:0.0} MB (GC {h.GcHeapMb:0.0} MB) | Threads: {h.ThreadCount}");
        if (snapshot.SystemInfo is { } sys)
        {
            sb.AppendLine($"Server: {sys.MachineName} | OS: {sys.OsDescription} ({sys.OsArchitecture}) | Runtime: {sys.DotNetRuntime} | CPU: {sys.CpuCores} cores | RAM: {sys.TotalRamGb:0.0} GB");
            sb.AppendLine($"Network: Public={sys.PublicListenEndpoint} | Admin={sys.AdminListenEndpoint} | Proxy={sys.TrustedReverseProxyIp ?? "(none)"} | LocalOnly={sys.LocalOnly}");
            sb.AppendLine($"Public URLs: Relay={sys.PublishedRelayUrl ?? "(not configured)"} | Download={sys.PublishedDownloadUrl ?? "(not configured)"}");
            sb.AppendLine($"LAN IPs: {string.Join(", ", sys.LocalIpv4Addresses)}");
            sb.AppendLine($"Releases: Service=[{sys.ServiceUpdateSummary}] | Viewer=[{sys.ViewerUpdateSummary}]");
        }
        sb.AppendLine($"Relay: {h.ActiveConnections}/{h.MaxConnections} active (Hosts={h.HostSlots}, Viewers={h.ViewerSlots}, Waiting={h.WaitingConnections}, Rejections={h.TotalRelayRejections})");
        sb.AppendLine($"Hosts: {h.OnlineHosts}/{h.EnrolledHosts} online | WireGuard: {h.WireGuardPool} UDP {h.WireGuardPort} ({h.ActiveWireGuardLeases} active, {h.TombstonedWireGuardLeases} tombstoned)");
        sb.AppendLine($"Active User Bindings: {h.ActiveUserBindings} | Shared Resources: {h.SharedResources} | Events: {h.TotalEvents} (Warn={h.WarnCount}, Error={h.ErrorCount})");
        sb.AppendLine($"Log File: {h.LogFilePath} ({h.LogFileBytes / 1024.0:0.0} KB)");
        sb.AppendLine();

        sb.AppendLine("--- Enrolled Hosts & WireGuard Mesh ---");
        foreach (var host in snapshot.Hosts)
        {
            string users = host.BoundUsers.Length > 0 ? string.Join(", ", host.BoundUsers) : "(none)";
            sb.AppendLine($"  {host.HostName} [{(host.Online ? "ONLINE" : "offline")}] WG={host.WireGuardIpv4 ?? "none"} ({host.WireGuardEndpoint ?? "no-endpoint"}) BoundUsers={users} Resources={host.SharedResourceCount} RelaySlots={host.RelaySlots}");
        }
        sb.AppendLine();

        sb.AppendLine("--- Shared Resources ---");
        if (snapshot.Resources.Length == 0) sb.AppendLine("  (none)");
        foreach (var r in snapshot.Resources)
        {
            sb.AppendLine($"  {r.HostName} / {r.Name} ({r.Kind}, {r.Protocol}:{r.Port}) -> SharedWith=[{string.Join(", ", r.SharedWith)}] Online={r.Online} Url={r.AccessUrl ?? "none"}");
        }
        sb.AppendLine();

        int shownEvents = Math.Min(snapshot.Events.Length, 250);
        sb.AppendLine($"--- Recent Events (showing {shownEvents} of {snapshot.Events.Length}) ---");
        foreach (var ev in snapshot.Events.Take(shownEvents))
        {
            string meta = string.Join(" ", new[]
            {
                ev.Actor is not null ? $"actor={ev.Actor}" : null,
                ev.Target is not null ? $"target={ev.Target}" : null,
                ev.SourceIp is not null ? $"ip={ev.SourceIp}" : null,
                ev.StatusCode is not null ? $"http={ev.StatusCode}" : null
            }.Where(x => x is not null));
            sb.AppendLine($"  [{ev.Utc:HH:mm:ss}Z] [{ev.Level,-5}] [{ev.Category,-10}] {ev.Event}: {ev.Summary}{(meta.Length > 0 ? " (" + meta + ")" : "")}");
            if (!string.IsNullOrWhiteSpace(ev.Detail))
                sb.AppendLine($"      detail: {ev.Detail}");
        }
        return sb.ToString();
    }

    private static bool MatchesQuery(NestDiagnosticEvent e, string q) =>
        e.Event.Contains(q, StringComparison.OrdinalIgnoreCase)
        || e.Summary.Contains(q, StringComparison.OrdinalIgnoreCase)
        || e.Category.Contains(q, StringComparison.OrdinalIgnoreCase)
        || e.Level.Contains(q, StringComparison.OrdinalIgnoreCase)
        || (e.SourceIp?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
        || (e.Actor?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
        || (e.Target?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
        || (e.Detail?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
        || (e.StatusCode?.ToString().Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);

    private void LoadTailFromDisk()
    {
        try
        {
            if (!File.Exists(logFilePath)) return;
            var lines = new Queue<string>(RingCapacity);
            using (var fs = new FileStream(logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fs, Encoding.UTF8))
            {
                while (reader.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (lines.Count >= RingCapacity) lines.Dequeue();
                    lines.Enqueue(line);
                }
            }
            lock (gate)
            {
                foreach (var line in lines)
                {
                    try
                    {
                        var ev = JsonSerializer.Deserialize<NestDiagnosticEvent>(line, Wire.Json);
                        if (ev is null) continue;
                        ring.AddLast(ev);
                        if (ev.Sequence > nextSequence) nextSequence = ev.Sequence;
                        totalEvents++;
                        if (ev.Level == LevelWarn) warnCount++;
                        else if (ev.Level == LevelError) errorCount++;
                    }
                    catch { /* Skip corrupted partial line. */ }
                }
            }
        }
        catch { /* Best-effort preload; never block Nest startup. */ }
    }

    private async Task RunDiskWriterAsync()
    {
        var batch = new List<string>(32);
        try
        {
            var reader = diskQueue.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < 64 && reader.TryRead(out var line))
                    batch.Add(line);
                if (batch.Count > 0)
                {
                    WriteBatchToDisk(batch);
                    if (Interlocked.Add(ref pendingDiskWrites, -batch.Count) <= 0)
                    {
                        Interlocked.Exchange(ref pendingDiskWrites, 0);
                        diskIdle.Set();
                    }
                }
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref pendingDiskWrites, 0);
            try { diskIdle.Set(); } catch (ObjectDisposedException) { }
        }
    }

    private void WriteBatchToDisk(List<string> lines)
    {
        try
        {
            Directory.CreateDirectory(logDirectory);
            FileStream? fs = null;
            try
            {
                foreach (string line in lines)
                {
                    if (fs is not null && Environment.TickCount64 >= nextRotateRetryTicks && fs.Length >= maxFileBytes)
                    {
                        fs.Flush();
                        fs.Dispose();
                        fs = null;
                        RotateLogsLocked();
                    }
                    else if (fs is null && Environment.TickCount64 >= nextRotateRetryTicks &&
                        File.Exists(logFilePath) && new FileInfo(logFilePath).Length >= maxFileBytes)
                    {
                        RotateLogsLocked();
                    }
                    fs ??= new FileStream(logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    byte[] bytes = Encoding.UTF8.GetBytes(line);
                    fs.Write(bytes, 0, bytes.Length);
                }
                fs?.Flush();
            }
            finally { fs?.Dispose(); }
        }
        catch { /* Diagnostics persistence must never crash Nest traffic. */ }
    }

    private void RotateLogsLocked()
    {
        try
        {
            string oldest = Path.Combine(logDirectory, $"nest-diagnostics.{MaxRotatedFiles}.jsonl");
            if (File.Exists(oldest)) File.Delete(oldest);
            for (int i = MaxRotatedFiles - 1; i >= 1; i--)
            {
                string src = Path.Combine(logDirectory, $"nest-diagnostics.{i}.jsonl");
                string dst = Path.Combine(logDirectory, $"nest-diagnostics.{i + 1}.jsonl");
                if (File.Exists(src)) File.Move(src, dst, overwrite: true);
            }
            if (File.Exists(logFilePath))
                File.Move(logFilePath, Path.Combine(logDirectory, "nest-diagnostics.1.jsonl"), overwrite: true);
            nextRotateRetryTicks = 0;
        }
        catch
        {
            nextRotateRetryTicks = Environment.TickCount64 + 30_000;
        }
    }
}
