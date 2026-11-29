using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record CrsResourceSecretFile(string ResourceToken);

internal sealed record CrsResourceCapability(
    int V,
    string HostId,
    string ResourceId,
    string CallerEmail,
    bool IsOwner,
    bool ReadWrite,
    string TicketId,
    long Exp,
    bool ItSupport = false);

internal sealed record CrsResourceHello(string Capability);

internal sealed record CrsPanelSession(
    string CrsUrl,
    string Token,
    string UserId,
    string Email,
    string DisplayName,
    string HostId,
    string? Theme = null,
    bool? Dark = null);

internal sealed record CrsUiThemePreference(string Theme, bool Dark);

internal sealed record CrsOrgUserDto(string UserId, string Email, string Name);

internal sealed record CrsOwnResourceDto(
    string ResourceId,
    string HostId,
    string HostName,
    bool HostOnline,
    string Kind,
    string DisplayName,
    bool ReadWrite,
    CrsOrgUserDto[]? SharedWith);

internal sealed record CrsSharedResourceDto(
    string ResourceId,
    string HostId,
    string HostName,
    bool HostOnline,
    string OwnerEmail,
    string OwnerName,
    string Kind,
    string DisplayName,
    bool ReadWrite);

internal sealed record CrsResourcesListResponse(
    bool Ok,
    CrsOwnResourceDto[]? OwnResources,
    CrsSharedResourceDto[]? SharedWithMe,
    CrsOrgUserDto[]? OrgUsers,
    string? Error = null);

internal sealed record CrsResourceConnectResponse(
    bool Ok,
    string? TicketId,
    string? ResourceId,
    bool ReadWrite,
    string? HostId,
    string? HostName,
    string? Fingerprint,
    string? Capability,
    string? RelayUrl,
    string? TicketKey,
    string? Error = null);

internal static class CrsResourceCapabilitySigner
{
    public const int MaxCapabilityLength = 4096;
    public const long ClockSkewSeconds = 30;
    public const long MaxLifetimeSeconds = 86_400;

    public static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(input) || input.Length > MaxCapabilityLength) return false;
        string s = input.Replace('-', '+').Replace('_', '/');
        int mod = s.Length % 4;
        if (mod == 1) return false;
        if (mod > 0) s += new string('=', 4 - mod);
        try
        {
            bytes = Convert.FromBase64String(s);
            return true;
        }
        catch { return false; }
    }

    public static string Sign(CrsResourceCapability cap, string resourceToken)
    {
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(cap, Wire.Json);
        string payloadB64 = Base64UrlEncode(jsonBytes);
        byte[] mac = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(resourceToken),
            Encoding.ASCII.GetBytes(payloadB64));
        return payloadB64 + "." + Convert.ToHexString(mac).ToLowerInvariant();
    }

    public static bool TryVerify(
        string? capability,
        string resourceToken,
        string? expectedHostId,
        out CrsResourceCapability? parsed,
        out string? error)
    {
        parsed = null;
        error = "Invalid resource capability.";
        if (string.IsNullOrWhiteSpace(capability) || capability.Length > MaxCapabilityLength)
            return false;

        int dot = capability.IndexOf('.');
        if (dot <= 0 || dot != capability.LastIndexOf('.'))
            return false;

        string payloadB64 = capability[..dot];
        string sigHex = capability[(dot + 1)..];
        if (sigHex.Length != 64 || !sigHex.All(Uri.IsHexDigit))
            return false;

        byte[] expectedMac = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(resourceToken),
            Encoding.ASCII.GetBytes(payloadB64));
        string expectedHex = Convert.ToHexString(expectedMac).ToLowerInvariant();
        if (!Wire.SecretEquals(expectedHex, sigHex.ToLowerInvariant()))
        {
            error = "Resource capability signature verification failed.";
            return false;
        }

        if (!TryBase64UrlDecode(payloadB64, out byte[] jsonBytes))
            return false;

        CrsResourceCapability? cap;
        try
        {
            cap = JsonSerializer.Deserialize<CrsResourceCapability>(jsonBytes, Wire.Json);
        }
        catch
        {
            return false;
        }
        if (cap is null || cap.V != 1 ||
            string.IsNullOrWhiteSpace(cap.HostId) ||
            string.IsNullOrWhiteSpace(cap.ResourceId) ||
            string.IsNullOrWhiteSpace(cap.CallerEmail) ||
            string.IsNullOrWhiteSpace(cap.TicketId))
        {
            error = "Malformed resource capability payload.";
            return false;
        }

        if (cap.ItSupport)
        {
            if (!string.Equals(cap.ResourceId, CrsSupportServer.SupportResourceId, StringComparison.Ordinal))
            {
                error = "IT support capability requires __crs_it_support__ resourceId.";
                return false;
            }
        }
        else
        {
            if (string.Equals(cap.ResourceId, CrsSupportServer.SupportResourceId, StringComparison.Ordinal) ||
                !Guid.TryParse(cap.ResourceId, out _))
            {
                error = "Invalid resourceId for resource capability.";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(expectedHostId) ||
            !string.Equals(cap.HostId, expectedHostId, StringComparison.Ordinal))
        {
            error = "Resource capability host mismatch.";
            return false;
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (cap.Exp < now - ClockSkewSeconds)
        {
            error = "Resource capability expired.";
            return false;
        }
        if (cap.Exp > now + MaxLifetimeSeconds)
        {
            error = "Resource capability lifetime invalid.";
            return false;
        }

        parsed = cap;
        error = null;
        return true;
    }
}

internal static class CrsResourceSecretStore
{
    private const string FileName = "crs-resource.json";

    public static string CrsBirdRootDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CRS.ITMessenger",
        "BiRD");

    public static string CatalogPath => Path.Combine(CrsBirdRootDirectory, "workstation-resources.json");

    public static string UiThemePath => Path.Combine(CrsBirdRootDirectory, "ui-theme.json");

    public static string SharingPausedPath => Path.Combine(CrsBirdRootDirectory, "sharing-paused.flag");

    public static bool IsSharingPaused()
    {
        try { return File.Exists(SharingPausedPath); }
        catch { return false; }
    }

    public static void SetSharingPaused(bool paused)
    {
        try
        {
            Directory.CreateDirectory(CrsBirdRootDirectory);
            if (paused)
                File.WriteAllText(SharingPausedPath, "paused");
            else if (File.Exists(SharingPausedPath))
                File.Delete(SharingPausedPath);
        }
        catch { }
    }

    public static CrsUiThemePreference? TryLoadUiTheme()
    {
        try
        {
            if (!File.Exists(UiThemePath)) return null;
            return JsonSerializer.Deserialize<CrsUiThemePreference>(File.ReadAllText(UiThemePath), Wire.Json);
        }
        catch { return null; }
    }

    public static void SaveUiTheme(string? theme, bool dark)
    {
        try
        {
            string normalized = string.IsNullOrWhiteSpace(theme) ? "default" : theme.Trim().ToLowerInvariant();
            Directory.CreateDirectory(CrsBirdRootDirectory);
            string staged = UiThemePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(staged, JsonSerializer.Serialize(new CrsUiThemePreference(normalized, dark), Wire.Json));
                File.Move(staged, UiThemePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(staged)) try { File.Delete(staged); } catch { }
            }
        }
        catch { }
    }

    public static string GetOrCreateToken(string stateDir)
    {
        string path = Path.Combine(stateDir, FileName);
        if (File.Exists(path))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<CrsResourceSecretFile>(File.ReadAllText(path), Wire.Json);
                if (existing?.ResourceToken is { Length: 64 } tok && tok.All(Uri.IsHexDigit))
                    return tok;
            }
            catch { }
        }
        Identity.ProtectDirectory(stateDir, machine: false);
        string fresh = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, new CrsResourceSecretFile(fresh), Wire.Json);
                fs.Flush(flushToDisk: true);
            }
            File.Move(staged, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged)) try { File.Delete(staged); } catch { }
        }
        return fresh;
    }

    public static string ToCrsKind(string localKind) => localKind.ToLowerInvariant() switch
    {
        HostResourceProtocol.KindFileShare or "folder" => "folder",
        HostResourceProtocol.KindPrinter => "printer",
        HostResourceProtocol.KindWeb or "service" => "service",
        _ => "folder"
    };

    public static string FromCrsKind(string crsKind) => crsKind.ToLowerInvariant() switch
    {
        "printer" => HostResourceProtocol.KindPrinter,
        "service" or "web" => HostResourceProtocol.KindWeb,
        _ => HostResourceProtocol.KindFileShare
    };
}

// Isolated pinned-TLS resource tunnel server running inside `brd.exe crs-host`.
// Verifies short-lived HMAC-SHA256 capabilities signed with the host's `resourceToken`
// (never accepts desktop `hostToken` or raw unsigned tokens), enforces owner/grantee ACLs,
// routes read-only grants to an isolated read-only WorkstationResourceServer, and cancels
// live tunnels immediately when a share is unshared, removed, or paused.
internal sealed class CrsResourceTunnelServer : IDisposable
{
    private sealed record ActiveTunnel(Guid ResourceId, string CallerEmail, bool IsOwner, bool ReadWrite, bool ItSupport, CancellationTokenSource Cts);

    private readonly string stateDir;
    private readonly string resourceToken;
    private readonly string catalogPath;
    private readonly string? expectedHostId;
    private readonly WorkstationResourceServer resourceServer = new();
    private readonly CrsSupportServer supportServer;
    private readonly ConcurrentDictionary<Guid, ActiveTunnel> activeTunnels = new();
    private readonly object catalogGate = new();
    private Dictionary<Guid, LocalWorkstationResource> activeResources = new();
    private DateTime lastCatalogWriteUtc = DateTime.MinValue;
    private bool lastPausedState;
    private bool disposed;

    public CrsResourceTunnelServer(string stateDir, string resourceToken, string? catalogPath = null, string? expectedHostId = null, int parentCrsPid = 0)
    {
        this.stateDir = Path.GetFullPath(stateDir);
        this.resourceToken = resourceToken;
        this.catalogPath = catalogPath ?? CrsResourceSecretStore.CatalogPath;
        this.expectedHostId = !string.IsNullOrWhiteSpace(expectedHostId)
            ? expectedHostId.Trim()
            : CloudTransport.ReadHostEndpoints(this.stateDir).FirstOrDefault()?.HostId;
        this.supportServer = new CrsSupportServer(parentCrsPid);
    }

    public int BoundPort { get; private set; }

    public async Task RunAsync(CancellationToken ct, Action<string>? log = null, bool connectRelay = true)
    {
        var settings = Identity.Create(stateDir, 47990, machine: false);
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            Path.Combine(stateDir, "host.pfx"), settings.Password, X509KeyStorageFlags.UserKeySet);

        // Resources are served in-memory directly on each authenticated SslStream via
        // WorkstationResourceServer.HandleDirectStreamAsync (zero unauthenticated 127.0.0.1 HTTP listeners).
        ReloadCatalog(force: true);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(16);
        BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stopReg = ct.Register(() => { try { listener.Stop(); } catch { } });
        log?.Invoke($"CRS resource tunnel listening on 127.0.0.1:{BoundPort}");

        var bgTasks = new List<Task>();
        bgTasks.Add(WatchCatalogLoopAsync(ct));
        if (connectRelay && File.Exists(CloudTransport.SettingsPath(stateDir)))
        {
            bgTasks.Add(CloudTransport.RunHostTraffic(stateDir, IPAddress.Loopback, BoundPort, "resource", workerCount: 4, ct, log));
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (SocketException) when (ct.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; }

                client.NoDelay = true;
                bgTasks.RemoveAll(t => t.IsCompleted);
                bgTasks.Add(ServeClientAsync(client, certificate, ct));
            }
        }
        finally
        {
            try { listener.Stop(); } catch { }
            CancelAllTunnels();
            try { await Task.WhenAll(bgTasks).ConfigureAwait(false); } catch { }
        }
    }

    private async Task WatchCatalogLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                ReloadCatalog(force: false);
        }
        catch (OperationCanceledException) { }
    }

    public void ReloadCatalog(bool force = false)
    {
        try
        {
            bool paused = CrsResourceSecretStore.IsSharingPaused();
            DateTime writeUtc = File.Exists(catalogPath) ? File.GetLastWriteTimeUtc(catalogPath) : DateTime.MinValue;
            if (!force && writeUtc == lastCatalogWriteUtc && paused == lastPausedState) return;
            lastCatalogWriteUtc = writeUtc;
            lastPausedState = paused;

            if (paused)
            {
                lock (catalogGate) activeResources = new();
                CancelResourceTunnels();
                return;
            }

            var loaded = WorkstationResourceCatalog.Load(catalogPath);
            var map = new Dictionary<Guid, LocalWorkstationResource>();
            foreach (var orig in loaded.Where(r => r.Protocol != HostResourceProtocol.ProtocolSmb))
                map[orig.Id] = orig;
            lock (catalogGate) activeResources = map;

            // Cancel any live resource tunnel whose share was removed, unshared, or downgraded from RW to RO.
            foreach (var (tunnelKey, tunnel) in activeTunnels.ToArray())
            {
                if (tunnel.ItSupport) continue;
                if (!map.TryGetValue(tunnel.ResourceId, out var res) ||
                    !IsCallerAuthorized(res, tunnel.CallerEmail, tunnel.IsOwner) ||
                    (res.Kind == HostResourceProtocol.KindFileShare && tunnel.ReadWrite &&
                     !string.Equals(res.AccessMode, HostResourceProtocol.AccessReadWrite, StringComparison.OrdinalIgnoreCase)))
                {
                    try { tunnel.Cts.Cancel(); } catch { }
                    activeTunnels.TryRemove(tunnelKey, out _);
                }
            }
        }
        catch { }
    }

    internal static bool IsCallerAuthorized(LocalWorkstationResource resource, string callerEmail, bool isOwner)
    {
        if (isOwner) return true;
        if (string.IsNullOrWhiteSpace(callerEmail) || resource.SharedWith.Length == 0)
            return false;
        string trimmed = callerEmail.Trim();
        return resource.SharedWith.Any(u =>
            !string.IsNullOrWhiteSpace(u) &&
            !string.Equals(u, "*", StringComparison.Ordinal) &&
            !string.Equals(u, "crs-tunnel", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(u.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private void CancelResourceTunnels()
    {
        foreach (var (key, tunnel) in activeTunnels.ToArray())
        {
            if (tunnel.ItSupport) continue;
            try { tunnel.Cts.Cancel(); } catch { }
            activeTunnels.TryRemove(key, out _);
        }
    }

    private void CancelAllTunnels()
    {
        foreach (var (key, tunnel) in activeTunnels.ToArray())
        {
            try { tunnel.Cts.Cancel(); } catch { }
            activeTunnels.TryRemove(key, out _);
        }
    }

    private async Task ServeClientAsync(TcpClient client, X509Certificate2 certificate, CancellationToken ct)
    {
        using (client)
        {
            Guid tunnelKey = Guid.NewGuid();
            CancellationTokenSource? tunnelCts = null;
            try
            {
                using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshakeCts.CancelAfter(TimeSpan.FromSeconds(10));

                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, handshakeCts.Token).ConfigureAwait(false);

                var hello = await Wire.Read<CrsResourceHello>(ssl, CrsResourceCapabilitySigner.MaxCapabilityLength + 512, handshakeCts.Token).ConfigureAwait(false);
                string? verifyErr = null;
                if (hello is null ||
                    !CrsResourceCapabilitySigner.TryVerify(hello.Capability, resourceToken, expectedHostId, out var cap, out verifyErr) ||
                    cap is null)
                {
                    await Wire.Write(ssl, new Reply(false, verifyErr ?? "Unauthorized resource tunnel."), handshakeCts.Token).ConfigureAwait(false);
                    return;
                }

                long remainingSeconds = cap.Exp - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (remainingSeconds <= 0)
                {
                    await Wire.Write(ssl, new Reply(false, "Capability expired."), handshakeCts.Token).ConfigureAwait(false);
                    return;
                }
                tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tunnelCts.CancelAfter(TimeSpan.FromSeconds(Math.Min(remainingSeconds, 86_400)));

                // Dedicated IT Support Tools channel (itSupport=true && resourceId=="__crs_it_support__").
                // Never routed to WorkstationResourceServer; served in-memory directly by CrsSupportServer
                // and bounded by the capability's Exp deadline and tracked in activeTunnels.
                if (cap.ItSupport)
                {
                    if (!string.Equals(cap.ResourceId, CrsSupportServer.SupportResourceId, StringComparison.Ordinal))
                    {
                        await Wire.Write(ssl, new Reply(false, "Invalid IT support capability."), handshakeCts.Token).ConfigureAwait(false);
                        return;
                    }
                    activeTunnels[tunnelKey] = new ActiveTunnel(Guid.Empty, cap.CallerEmail.Trim(), cap.IsOwner, cap.ReadWrite, ItSupport: true, tunnelCts);
                    await Wire.Write(ssl, new Reply(true), handshakeCts.Token).ConfigureAwait(false);
                    await supportServer.HandleStreamAsync(ssl, cap.ReadWrite, tunnelCts.Token).ConfigureAwait(false);
                    return;
                }

                if (!Guid.TryParse(cap.ResourceId, out Guid resId))
                {
                    await Wire.Write(ssl, new Reply(false, "Invalid resource identifier."), handshakeCts.Token).ConfigureAwait(false);
                    return;
                }

                // Refresh catalog on demand in case sharing was just updated or paused.
                ReloadCatalog(force: false);
                LocalWorkstationResource? target;
                lock (catalogGate)
                {
                    activeResources.TryGetValue(resId, out target);
                }
                if (target is null)
                {
                    await Wire.Write(ssl, new Reply(false, "Resource not available."), handshakeCts.Token).ConfigureAwait(false);
                    return;
                }

                if (!IsCallerAuthorized(target, cap.CallerEmail, cap.IsOwner))
                {
                    await Wire.Write(ssl, new Reply(false, "Access denied for this Google account."), handshakeCts.Token).ConfigureAwait(false);
                    return;
                }

                bool localRw = string.Equals(target.AccessMode, HostResourceProtocol.AccessReadWrite, StringComparison.OrdinalIgnoreCase);
                if (target.Kind == HostResourceProtocol.KindFileShare && cap.ReadWrite && !localRw)
                {
                    await Wire.Write(ssl, new Reply(false, "Share is read-only."), handshakeCts.Token).ConfigureAwait(false);
                    return;
                }

                // Force read-only mode on the effective resource descriptor for RO file-share grants
                // so a locally-RW folder can never be mutated over a read-only capability.
                LocalWorkstationResource effectiveResource = target.Kind == HostResourceProtocol.KindFileShare && !cap.ReadWrite
                    ? target with { AccessMode = HostResourceProtocol.AccessReadOnly }
                    : target;

                activeTunnels[tunnelKey] = new ActiveTunnel(resId, cap.CallerEmail.Trim(), cap.IsOwner, cap.ReadWrite, ItSupport: false, tunnelCts);
                await Wire.Write(ssl, new Reply(true), handshakeCts.Token).ConfigureAwait(false);
                await resourceServer.HandleDirectStreamAsync(effectiveResource, ssl, tunnelCts.Token).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                activeTunnels.TryRemove(tunnelKey, out _);
                tunnelCts?.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CancelAllTunnels();
        resourceServer.Dispose();
    }
}

// Local loopback HTTP proxy that tunnels each HTTP/WebDAV/IPP TCP connection over `bird-relay`
// (`traffic: "resource"`) + pinned TLS + signed HMAC capability to a remote CRS host's `CrsResourceTunnelServer`.
// Transparently refreshes short-lived CRS resource tickets/capabilities when nearing expiry or exhausted.
internal sealed class CrsResourceTunnelClient : IDisposable
{
    private readonly Func<CancellationToken, Task<CrsResourceConnectResponse>>? refreshConnector;
    private readonly object stateGate = new();
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private CloudEndpoint relayEndpoint;
    private string fingerprint;
    private string capability;
    private string? ticketId;
    private long capabilityExpUnix;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource cts = new();
    private bool disposed;

    public string LocalBaseUrl { get; }
    public string? TicketId { get { lock (stateGate) return ticketId; } }

    public CrsResourceTunnelClient(
        string relayUrl,
        string hostId,
        string ticketKey,
        string fingerprint,
        string capability,
        string? ticketId = null,
        Func<CancellationToken, Task<CrsResourceConnectResponse>>? refreshConnector = null)
    {
        relayEndpoint = new CloudEndpoint("CRS", relayUrl, hostId, ticketKey);
        relayEndpoint.Validate();
        this.fingerprint = fingerprint.Trim().ToUpperInvariant();
        this.capability = capability;
        this.ticketId = ticketId;
        this.capabilityExpUnix = TryExtractExpUnix(capability);
        this.refreshConnector = refreshConnector;

        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(32);
        localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        LocalBaseUrl = $"http://127.0.0.1:{localPort}/";
        _ = AcceptLoopAsync(cts.Token);
    }

    private readonly int localPort;

    private static long TryExtractExpUnix(string cap)
    {
        try
        {
            int dot = cap.IndexOf('.');
            if (dot <= 0) return 0;
            if (!CrsResourceCapabilitySigner.TryBase64UrlDecode(cap[..dot], out byte[] bytes)) return 0;
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("exp", out var expProp) &&
                expProp.TryGetInt64(out long exp))
                return exp;
        }
        catch { }
        return 0;
    }

    private (CloudEndpoint Endpoint, string Fingerprint, string Capability, long ExpUnix) SnapshotState()
    {
        lock (stateGate)
            return (relayEndpoint, fingerprint, capability, capabilityExpUnix);
    }

    private async Task<bool> TryRefreshAsync(string staleCapability, CancellationToken ct)
    {
        if (refreshConnector is null || disposed) return false;
        await refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (stateGate)
            {
                if (!string.Equals(capability, staleCapability, StringComparison.Ordinal))
                    return true; // Another concurrent connection already refreshed it.
            }
            using var refreshCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            refreshCts.CancelAfter(TimeSpan.FromSeconds(12));
            var next = await refreshConnector(refreshCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(next.RelayUrl) || string.IsNullOrWhiteSpace(next.HostId) ||
                string.IsNullOrWhiteSpace(next.TicketKey) || string.IsNullOrWhiteSpace(next.Fingerprint) ||
                string.IsNullOrWhiteSpace(next.Capability))
                return false;

            var nextEp = new CloudEndpoint("CRS", next.RelayUrl, next.HostId, next.TicketKey);
            nextEp.Validate();
            lock (stateGate)
            {
                relayEndpoint = nextEp;
                fingerprint = next.Fingerprint.Trim().ToUpperInvariant();
                capability = next.Capability;
                ticketId = next.TicketId;
                capabilityExpUnix = TryExtractExpUnix(next.Capability);
            }
            return true;
        }
        catch { return false; }
        finally { refreshGate.Release(); }
    }

    private static async Task<(IAsyncDisposable RelayStream, SslStream Ssl)?> TryOpenUpstreamAsync(
        CloudEndpoint ep,
        string fp,
        string cap,
        CancellationToken ct)
    {
        using var setupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setupCts.CancelAfter(TimeSpan.FromSeconds(12));

        IAsyncDisposable? relay = null;
        SslStream? ssl = null;
        try
        {
            var relayStream = await CloudTransport.Connect(ep, "viewer", setupCts.Token, "resource").ConfigureAwait(false);
            relay = relayStream;
            ssl = new SslStream(relayStream, leaveInnerStreamOpen: false, (_, cert, _, _) =>
                cert is not null && Wire.SecretEquals(cert.GetCertHashString(HashAlgorithmName.SHA256), fp));

            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "BetterRemoteDesktop",
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, setupCts.Token).ConfigureAwait(false);

            await Wire.Write(ssl, new CrsResourceHello(cap), setupCts.Token).ConfigureAwait(false);
            var reply = await Wire.Read<Reply>(ssl, 4096, setupCts.Token).ConfigureAwait(false);
            if (!reply.Ok)
            {
                ssl.Dispose();
                await relay.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            return (relay, ssl);
        }
        catch
        {
            try { ssl?.Dispose(); } catch { }
            if (relay is not null) try { await relay.DisposeAsync().ConfigureAwait(false); } catch { }
            return null;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                _ = HandleConnectionAsync(client, ct);
            }
        }
        catch { }
    }

    private async Task HandleConnectionAsync(TcpClient localClient, CancellationToken ct)
    {
        using (localClient)
        {
            try
            {
                var localStream = localClient.GetStream();
                // Inspect the initial HTTP header block before dialing upstream to reject
                // browser cross-origin CSRF and DNS-rebinding requests on 127.0.0.1.
                var peeked = await PeekAndValidateLoopbackHttpAsync(localStream, localPort, ct).ConfigureAwait(false);
                if (peeked is null) return;

                var state = SnapshotState();
                if (refreshConnector is not null && state.ExpUnix > 0 &&
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= state.ExpUnix - 30)
                {
                    if (await TryRefreshAsync(state.Capability, ct).ConfigureAwait(false))
                        state = SnapshotState();
                }

                var opened = await TryOpenUpstreamAsync(state.Endpoint, state.Fingerprint, state.Capability, ct).ConfigureAwait(false);
                if (opened is null && refreshConnector is not null &&
                    await TryRefreshAsync(state.Capability, ct).ConfigureAwait(false))
                {
                    state = SnapshotState();
                    opened = await TryOpenUpstreamAsync(state.Endpoint, state.Fingerprint, state.Capability, ct).ConfigureAwait(false);
                }
                if (opened is null) return;

                await using (opened.Value.RelayStream)
                using (opened.Value.Ssl)
                {
                    if (peeked.Length > 0)
                    {
                        await opened.Value.Ssl.WriteAsync(peeked, ct).ConfigureAwait(false);
                        await opened.Value.Ssl.FlushAsync(ct).ConfigureAwait(false);
                    }
                    await CloudTransport.Bridge(localStream, opened.Value.Ssl, ct).ConfigureAwait(false);
                }
            }
            catch { }
        }
    }

    private static async Task<byte[]?> PeekAndValidateLoopbackHttpAsync(NetworkStream stream, int port, CancellationToken ct)
    {
        const int MaxHeaderBytes = 16 * 1024;
        byte[] buffer = new byte[MaxHeaderBytes];
        int total = 0;
        int headerEnd = -1;
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(TimeSpan.FromSeconds(5));
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), headerCts.Token).ConfigureAwait(false);
            if (n <= 0) return null;
            total += n;
            headerEnd = IndexOfHeaderTerminator(buffer.AsSpan(0, total));
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0)
        {
            await WriteLoopbackRejectAsync(stream, "431 Request Header Fields Too Large", ct).ConfigureAwait(false);
            return null;
        }
        string headerBlock = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        string[] lines = headerBlock.Split("\r\n", StringSplitOptions.None);
        string expectedIpHost = $"127.0.0.1:{port}";
        string expectedLocalHost = $"localhost:{port}";
        string expectedIpOrigin = $"http://127.0.0.1:{port}";
        string expectedLocalOrigin = $"http://localhost:{port}";
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                if (!value.Equals(expectedIpHost, StringComparison.OrdinalIgnoreCase) &&
                    !value.Equals(expectedLocalHost, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteLoopbackRejectAsync(stream, "403 Forbidden", ct).ConfigureAwait(false);
                    return null;
                }
            }
            else if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase))
            {
                if (!value.Equals(expectedIpOrigin, StringComparison.OrdinalIgnoreCase) &&
                    !value.Equals(expectedLocalOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteLoopbackRejectAsync(stream, "403 Forbidden", ct).ConfigureAwait(false);
                    return null;
                }
            }
            else if (name.Equals("Sec-Fetch-Site", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Equals("cross-site", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteLoopbackRejectAsync(stream, "403 Forbidden", ct).ConfigureAwait(false);
                    return null;
                }
            }
        }
        byte[] result = new byte[total];
        Buffer.BlockCopy(buffer, 0, result, 0, total);
        return result;
    }

    private static int IndexOfHeaderTerminator(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == (byte)'\r' && data[i + 1] == (byte)'\n' &&
                data[i + 2] == (byte)'\r' && data[i + 3] == (byte)'\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteLoopbackRejectAsync(NetworkStream stream, string status, CancellationToken ct)
    {
        try
        {
            byte[] resp = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(resp, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { cts.Cancel(); } catch { }
        try { listener.Stop(); } catch { }
        cts.Dispose();
        refreshGate.Dispose();
    }
}

internal sealed class CrsResourceApiClient : IDisposable
{
    private readonly HttpClient http;
    private readonly Uri baseUri;
    private CrsPanelSession session;

    public CrsPanelSession Session => session;

    public CrsResourceApiClient(CrsPanelSession session)
    {
        this.session = session;
        baseUri = new Uri(session.CrsUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute);
        http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
    }

    public void UpdateSession(CrsPanelSession next)
    {
        session = next;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", next.Token);
    }

    public async Task<CrsResourcesListResponse> ListAsync(CancellationToken ct)
    {
        using var resp = await http.GetAsync(new Uri(baseUri, "api/bird/resources"), ct).ConfigureAwait(false);
        string raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new IOException($"CRS resources request failed (HTTP {(int)resp.StatusCode}).");
        return JsonSerializer.Deserialize<CrsResourcesListResponse>(raw, Wire.Json)
            ?? throw new InvalidDataException("Empty CRS resources response.");
    }

    public async Task PublishAsync(IEnumerable<LocalWorkstationResource> localResources, IReadOnlyDictionary<string, string> emailToUserId, CancellationToken ct)
    {
        var items = localResources
            .Where(r => r.Protocol != HostResourceProtocol.ProtocolSmb)
            .Select(r =>
            {
                var emails = r.SharedWith
                    .Where(u => !string.IsNullOrWhiteSpace(u) &&
                                !string.Equals(u, "*", StringComparison.Ordinal) &&
                                !string.Equals(u, "crs-tunnel", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var userIds = emails
                    .Select(e => emailToUserId.TryGetValue(e, out var id) ? id : null)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Cast<string>()
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                return new
                {
                    resourceId = r.Id.ToString("D"),
                    kind = CrsResourceSecretStore.ToCrsKind(r.Kind),
                    displayName = r.Name,
                    readWrite = string.Equals(r.AccessMode, HostResourceProtocol.AccessReadWrite, StringComparison.OrdinalIgnoreCase),
                    sharedWithUserIds = userIds,
                    sharedWithEmails = emails
                };
            })
            .ToArray();

        using var resp = await http.PostAsJsonAsync(
            new Uri(baseUri, "api/bird/resources/publish"),
            new { hostId = session.HostId, resources = items },
            Wire.Json,
            ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new IOException($"CRS publish failed (HTTP {(int)resp.StatusCode}).");
    }

    public async Task<CrsResourceConnectResponse> ConnectAsync(string resourceId, CancellationToken ct)
    {
        using var resp = await http.PostAsync(
            new Uri(baseUri, $"api/bird/resources/{Uri.EscapeDataString(resourceId)}/connect"),
            new StringContent("{}", Encoding.UTF8, "application/json"),
            ct).ConfigureAwait(false);
        string raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new IOException($"CRS resource connect failed (HTTP {(int)resp.StatusCode}).");
        var parsed = JsonSerializer.Deserialize<CrsResourceConnectResponse>(raw, Wire.Json)
            ?? throw new InvalidDataException("Empty CRS resource connect response.");
        if (!parsed.Ok) throw new IOException(parsed.Error ?? "CRS refused resource connection.");
        return parsed;
    }

    public async Task DisconnectAsync(string? ticketId)
    {
        if (string.IsNullOrWhiteSpace(ticketId)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var resp = await http.PostAsJsonAsync(
                new Uri(baseUri, "api/bird/resources/disconnect"),
                new { ticketId },
                Wire.Json,
                cts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    public void Dispose() => http.Dispose();
}
