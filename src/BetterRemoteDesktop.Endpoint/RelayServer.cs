using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using BetterRemoteDesktop;
using Microsoft.AspNetCore.HttpOverrides;

namespace BetterRemoteDesktop.Endpoint;

public sealed partial class RelayServer
{
    private readonly string configPath;
    private volatile EndpointConfig config;
    private readonly object gate = new();
    private readonly SemaphoreSlim capacity;
    private readonly SemaphoreSlim handshakes;
    private readonly SemaphoreSlim deploymentRequests = new(4);
    private readonly BoundedPartitionedRateLimiter deploymentRate =
        new(20, TimeSpan.FromMinutes(1));
    private readonly int sessionLimit;
    private readonly int handshakeLimit;
    private readonly Dictionary<string, int> enrolledSlots = new();
    private readonly Dictionary<string, int> hostSlots = new();
    private int viewerSlots;
    private readonly Dictionary<string, Queue<Peer>> waiting = new();
    private readonly ConcurrentDictionary<Guid, Peer> peers = new();
    private readonly ConcurrentDictionary<string, WgRelaySession> wgRelaySessions = new(StringComparer.Ordinal);
    private readonly NestDownloadBudget downloadBudget;
    private readonly NestRelayBudget relayBudget;
    private NestDiagnostics? diagnostics;
    private NestDiagnosticsSystemInfo? cachedSysInfo;
    private long cachedSysInfoTicks;
    private long lastConfigStampTicks = -1;
    private long lastConfigLength = -1;

    private sealed class WgRelaySession : IDisposable
    {
        public string HostId { get; }
        public CancellationTokenSource Stop { get; }
        public CancellationToken Token => Stop.Token;
        public Channel<byte[]> Outbound { get; } = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(WireGuardRelayProtocol.ChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        public WgRelaySession(string hostId, CancellationToken parentStop)
        {
            HostId = hostId;
            Stop = CancellationTokenSource.CreateLinkedTokenSource(parentStop);
        }

        public void Enqueue(byte[] envelope) => Outbound.Writer.TryWrite(envelope);
        public void Cancel() { try { Stop.Cancel(); } catch (ObjectDisposedException) { } }
        public void Dispose()
        {
            Outbound.Writer.TryComplete();
            Cancel();
            Stop.Dispose();
        }
    }

    public RelayServer(string configPath)
    {
        this.configPath = configPath;
        config = EndpointConfig.Load(configPath);
        sessionLimit = Math.Clamp(config.MaxConnections, 16, 32768);
        handshakeLimit = Math.Clamp(sessionLimit / 4, 4, 32);
        capacity = new(sessionLimit);
        handshakes = new(handshakeLimit);
        relayBudget = new(() => config.UploadBudgetKbps, () => config.DownloadBudgetKbps);
        downloadBudget = new(relayBudget);
    }

    private sealed class Peer(string host, string role, string address, Stream stream, CancellationToken stop, bool isQuic = false)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Host { get; } = host;
        public string Role { get; } = role;
        public string Address { get; } = address;
        public DateTimeOffset Since { get; } = DateTimeOffset.UtcNow;
        public Stream Stream { get; } = stream;
        public bool IsQuic { get; } = isQuic;
        public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(stop);
        public CancellationToken Token { get; set; }
        public Guid? SeedGrant { get; init; }
        public Task<int>? StandbyRead { get; set; }
        public TaskCompletionSource<Peer> Match { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string State { get; set; } = "Waiting";
    }

    public WebApplication Create(string listen, int port, int adminPort, IPAddress? accountProxy = null,
        string? viewerDownloadPath = null, string? hostDownloadPath = null, string? setupDownloadPath = null,
        Action? signViewer = null, string? androidPayloadPath = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders(); // Never log enrollment payloads or admin credentials.
        builder.WebHost.ConfigureKestrel(o =>
        {
            int wgRelayHeadroom = Math.Max(64, config.Hosts.Length + 32);
            o.Listen(IPAddress.Parse(listen), port);
            o.Listen(IPAddress.Loopback, adminPort);
            o.Limits.MaxConcurrentConnections = sessionLimit + 32 + wgRelayHeadroom;
            o.Limits.MaxConcurrentUpgradedConnections = sessionLimit + handshakeLimit + wgRelayHeadroom;
            o.Limits.MaxRequestBodySize = 32768;
        });
        var app = builder.Build();
        string state = Path.GetDirectoryName(configPath)!;
        var diag = new NestDiagnostics(state);
        diagnostics = diag;
        var reservations = new NestReservations(Path.Combine(state, "reservations.bin"), ReservableMachines, IsOnline);
        NestAccounts? accountsRef = null;
        bool IsAgenticEnabled() => config.AgenticEnabled ?? (accountsRef?.HasLegacyAgenticState() ?? false);
        bool IsWireGuardEnabled() => config.WireGuardEnabled ?? true;
        bool IsQuicRelayEnabled() => config.QuicRelayEnabled ?? true;
        bool IsMediaHubEnabled() => config.MediaHubEnabled ?? false;
        bool IsWebViewerEnabled() => config.WebViewerEnabled ?? false;
        var mediaHub = new MediaHubServer(diag, IsMediaHubEnabled);
        var accounts = new NestAccounts(Path.Combine(state, "nest.bin"), reservations, FindPermittedHost, () => config.Hosts, IsOnline,
            endpointConfigPath: configPath, diagnostics: diag, agenticEnabled: IsAgenticEnabled, wireGuardEnabled: IsWireGuardEnabled);
        accountsRef = accounts;
        var webViewer = new NestWebViewerServer(accounts, diag, IsWebViewerEnabled, () => port, id => FindPermittedHost(id) is not null);
        var oidc = new NestOidcAuth(Path.Combine(state, "oidc-config.bin"));
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            accounts.StartReminderScheduler();
            ConfigureQuicRelayHost(listen, port, state, accounts, diag, app.Lifetime.ApplicationStopping);
            if (IsQuicRelayEnabled() && IsWireGuardEnabled()) StartQuicRelay();
            diag.Info(NestDiagnostics.CatSystem, "system.started",
                $"Nest {NestDiagnostics.CurrentVersion()} started on {listen}:{port} (admin 127.0.0.1:{adminPort}, maxConn={sessionLimit}, localOnly={config.LocalOnly}, agentic={IsAgenticEnabled()}, wireguard={IsWireGuardEnabled()}, quicRelay={IsQuicRelayEnabled()}, mediaHub={IsMediaHubEnabled()}, webViewer={IsWebViewerEnabled()}).");
        });
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            diag.Info(NestDiagnostics.CatSystem, "system.stopping", "Nest service stopping.");
            accounts.StopReminderScheduler();
            StopQuicRelay();
            webViewer.Dispose();
            mediaHub.Dispose();
            oidc.Dispose();
        });
        app.Lifetime.ApplicationStopped.Register(diag.Dispose);
        app.MapGet(MediaHubProtocol.InfoRoute, async context =>
        {
            if (context.Connection.LocalPort != port) { context.Response.StatusCode = 404; return; }
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(mediaHub.GetInfo(), Wire.Json, context.RequestAborted);
        });
        app.Map(MediaHubProtocol.IngestRoute, async context =>
        {
            if (context.Connection.LocalPort != port || !context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 503; return; }
            if (!NestHttp.SecureRequest(context) || !IsMediaHubEnabled()) { context.Response.StatusCode = 403; return; }
            var hello = ReadUpgradeHello(context.Request.Headers.Authorization.ToString());
            bool ok;
            lock (gate)
            {
                ok = hello is { Role: "host", Traffic: MediaHubProtocol.IngestTraffic } &&
                    FindPermittedHost(hello.HostId) is { } enr && Wire.SecretEquals(hello.Key, enr.HostKey);
            }
            if (!ok) { context.Response.StatusCode = 403; return; }
            string sourceIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            await mediaHub.HandleIngestAsync(context, hello!, sourceIp, app.Lifetime.ApplicationStopping);
        });
        app.Map(MediaHubProtocol.ViewerRoute, async context =>
        {
            if (context.Connection.LocalPort != port || !context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 503; return; }
            if (!NestHttp.SecureRequest(context) || !IsMediaHubEnabled()) { context.Response.StatusCode = 403; return; }
            var hello = ReadUpgradeHello(context.Request.Headers.Authorization.ToString());
            bool ok;
            Guid? seedGrant = null;
            lock (gate)
            {
                ok = hello is { Role: "viewer", Traffic: MediaHubProtocol.ViewerTraffic } &&
                    Authorized(hello with { Traffic = null }, accounts, out seedGrant);
            }
            if (!ok) { context.Response.StatusCode = 403; return; }
            string sourceIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            await mediaHub.HandleViewerAsync(context, hello!, sourceIp, app.Lifetime.ApplicationStopping, seedGrant);
        });
        app.Map(MediaHubProtocol.MosaicRoute, async context =>
        {
            if (context.Connection.LocalPort != port || !context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 503; return; }
            if (!NestHttp.SecureRequest(context) || !IsMediaHubEnabled()) { context.Response.StatusCode = 403; return; }
            var hello = ReadUpgradeHello(context.Request.Headers.Authorization.ToString());
            bool ok;
            Guid? primaryGrant = null;
            lock (gate)
            {
                ok = hello is { Role: "viewer", Traffic: MediaHubProtocol.MosaicTraffic } &&
                    Authorized(hello with { Traffic = null }, accounts, out primaryGrant);
            }
            if (!ok) { context.Response.StatusCode = 403; return; }
            string sourceIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            bool AuthorizeSlot(string hostId, string key, out Guid? slotGrant)
            {
                lock (gate)
                {
                    return Authorized(new CloudHello("viewer", hostId, key), accounts, out slotGrant);
                }
            }
            await mediaHub.HandleMosaicAsync(context, sourceIp, AuthorizeSlot, primaryGrant, app.Lifetime.ApplicationStopping);
        });
        app.MapGet("/relay/quic-info", async context =>
        {
            if (context.Connection.LocalPort != port) { context.Response.StatusCode = 404; return; }
            context.Response.Headers.CacheControl = "no-store";
            int advertisedPort = config.QuicRelayPort is >= 1 and <= 65535 ? config.QuicRelayPort.Value : port;
            string? advertisedHost = ResolveAdvertisedQuicRelayHost(listen, accounts.CurrentWireGuardPool());
            bool enabled = IsQuicRelayEnabled() && IsWireGuardEnabled() &&
                quicRelayListener is not null && !string.IsNullOrEmpty(quicRelayFingerprint) &&
                !string.IsNullOrEmpty(advertisedHost);
            await context.Response.WriteAsJsonAsync(new QuicRelayInfo(
                Enabled: enabled,
                Alpn: QuicTransport.RelayProtocol.ToString(),
                Port: advertisedPort,
                Fingerprint: enabled ? quicRelayFingerprint! : "",
                Host: enabled ? advertisedHost : null), Wire.Json, context.RequestAborted);
        });
        var backup = new NestBackup(configPath, accounts);
        var backupSchedule = new NestBackupSchedule(state, backup.Export);
        app.Lifetime.ApplicationStarted.Register(backupSchedule.Start);
        app.Lifetime.ApplicationStopping.Register(backupSchedule.Dispose);
        var publisher = new NestUpdatePublisher(state);
        _ = publisher.PublicKey;
        string bundledViewer = viewerDownloadPath ?? Path.Combine(AppContext.BaseDirectory, "Downloads", "brd-client.exe");
        var downloads = new NestDownloads(Path.Combine(state, "viewer-download.bin"),
            bundledViewer,
            setupDownloadPath ?? Path.Combine(AppContext.BaseDirectory, "Downloads", "BiRD-Setup.exe"),
            () => config.DeploymentSettings?.Relay, signViewer ?? (() => publisher.Publish(BrdUpdate.Viewer, bundledViewer)));
        string androidDirectory = androidPayloadPath ?? Path.Combine(AppContext.BaseDirectory, "Android");
        var androidDownloads = new NestAndroidDownloads(androidDirectory, state, () => downloads.PublishedRelay);
        var androidTvDownloads = new NestAndroidDownloads(androidDirectory, state, () => downloads.PublishedRelay, television: true);
        var androidTvInstall = new NestAndroidTvInstall(
            (address, code, authorized, ct) => AndroidClientStore.Open(androidDirectory, state).InstallTvOverWireless(address, code, authorized, ct),
            app.Lifetime.ApplicationStopping);
        const string hostFile = "BiRD-HostOnly.exe";
        string hostPath = hostDownloadPath ?? Path.Combine(AppContext.BaseDirectory, "Downloads", hostFile);
        var updates = new NestUpdateFeed(Path.Combine(state, "Updates"), downloads, FindPermittedHost);
        app.MapGet("/download/updates/key", async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context)) { context.Response.StatusCode = 403; return; }
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(new NestUpdateKey(publisher.PublicKey), Wire.Json, context.RequestAborted);
        });
        app.MapPost("/admin/updates", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                var command = await context.Request.ReadFromJsonAsync<NestUpdatePublishCommand>(Wire.Json, context.RequestAborted);
                if (command?.Op == "publish" && command.Package is { } package)
                {
                    publisher.Publish(command.Component, package);
                    var st = publisher.Status();
                    var pub = command.Component == BrdUpdate.Viewer ? st.Viewer : st.Service;
                    diag.Info(NestDiagnostics.CatUpdates, "updates.published",
                        $"Published signed {command.Component} update (seq {pub?.Sequence}, {pub?.Length ?? 0} bytes).",
                        actor: "admin", target: command.Component, statusCode: 200,
                        detail: pub is not null ? $"sha256={pub.Sha256[..Math.Min(16, pub.Sha256.Length)]}…" : null);
                }
                else if (command?.Op != "status") throw new ArgumentException("Choose an update package to publish.");
                await context.Response.WriteAsJsonAsync(publisher.Status(), Wire.Json, context.RequestAborted);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or CryptographicException or JsonException or UnauthorizedAccessException)
            { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new NestReply(Error: ex.Message), Wire.Json); }
        });
        app.Lifetime.ApplicationStopped.Register(() => { accounts.Dispose(); deploymentRate.Dispose(); });
        if (accountProxy is not null)
        {
            var forwarded = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                ForwardLimit = 1
            };
            forwarded.KnownIPNetworks.Clear();
            forwarded.KnownProxies.Clear();
            forwarded.KnownProxies.Add(accountProxy);
            app.UseWhen(c => c.Request.Path.StartsWithSegments("/relay") ||
                c.Request.Path.StartsWithSegments("/media-hub") ||
                c.Request.Path.StartsWithSegments(NestDownloads.DirectoryRoute) ||
                c.Request.Path.StartsWithSegments(NestDownloads.ViewerDirectoryRoute) || c.Request.Path.StartsWithSegments("/deploy"),
                branch => branch.UseForwardedHeaders(forwarded));
        }
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                if (context.Response.StatusCode != StatusCodes.Status101SwitchingProtocols)
                {
                    var headers = context.Response.Headers;
                    headers.TryAdd("X-Content-Type-Options", "nosniff");
                    headers.TryAdd("X-Frame-Options", "DENY");
                    headers.TryAdd("Referrer-Policy", "no-referrer");
                    headers.TryAdd("Content-Security-Policy", "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'");
                    headers.TryAdd("Permissions-Policy", "accelerometer=(), autoplay=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()");
                }
                return Task.CompletedTask;
            });
            if (config.LocalOnly && context.Connection.LocalPort == port && !NestHttp.LocalRequest(context))
            {
                context.Response.StatusCode = 403;
                return;
            }
            await next(context);
        });
        app.UseWhen(c => (HttpMethods.IsGet(c.Request.Method) || HttpMethods.IsHead(c.Request.Method)) &&
            (c.Request.Path.StartsWithSegments(NestDownloads.DirectoryRoute) ||
             c.Request.Path.StartsWithSegments(NestDownloads.ViewerDirectoryRoute) || c.Request.Path.StartsWithSegments("/deploy")),
            branch => branch.Use(next => context => downloadBudget.Run(context, next)));
        app.MapGet(NestLocalHttp.Route, async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context)) { context.Response.StatusCode = 404; return; }
            bool authorized = NestDownloadBudget.IsLocal(context);
            if (!authorized)
            {
                string auth = context.Request.Headers.Authorization.ToString();
                if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    string token = auth[7..];
                    if (accounts.HasActiveSession(token))
                        authorized = true;
                    else if (context.Request.Headers.TryGetValue("X-BiRD-Host", out var hostHeader) &&
                        FindPermittedHost(hostHeader.ToString()) is { } enrolledHost &&
                        Wire.SecretEquals(token, enrolledHost.HostKey))
                        authorized = true;
                }
            }
            if (!authorized) { context.Response.StatusCode = 404; return; }
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(new NestDownloadRoutes(LocalNetwork.Advertisements()), Wire.Json, context.RequestAborted);
        });
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(10),
            KeepAliveTimeout = TimeSpan.FromSeconds(20)
        });
        app.Map("/relay", async context =>
        {
            if (context.Connection.LocalPort != port) { context.Response.StatusCode = 503; return; }
            if (HttpMethods.IsPost(context.Request.Method))
            {
                string authorization = context.Request.Headers.Authorization.ToString();
                string enrollmentPrefix = HostDeploymentProtocol.Scheme + " ";
                if (authorization.Equals(HostDeploymentProtocol.RequestScheme, StringComparison.OrdinalIgnoreCase))
                    await RedeemDeployment(context, null);
                else if (authorization.StartsWith(enrollmentPrefix, StringComparison.OrdinalIgnoreCase))
                    await RedeemDeployment(context, authorization[enrollmentPrefix.Length..]);
                else await NestHttp.Viewer(context, accounts, challenge => DeploymentTickets.Prove(ReloadConfig().AdminKey, challenge), androidTvInstall, management =>
                {
                    if (!management.ConfigurationChanged && management.RevokedGrants.Length == 0) return;
                    lock (gate)
                    {
                        if (management.ConfigurationChanged) config = EndpointConfig.Load(configPath);
                        foreach (var peer in peers.Values.Where(peer => FindPermittedHost(peer.Host) is null ||
                            peer.SeedGrant is { } grant && management.RevokedGrants.Contains(grant)))
                            try { peer.Stop.Cancel(); } catch (ObjectDisposedException) { }
                        DisconnectUnpermittedWgRelays();
                        mediaHub.DisconnectUnpermittedHosts(id => FindPermittedHost(id) is not null);
                        webViewer.DisconnectUnpermittedHosts(id => FindPermittedHost(id) is not null);
                    }
                    if (management.RevokedGrants.Length > 0)
                    {
                        mediaHub.DisconnectGrants(management.RevokedGrants);
                        webViewer.DisconnectGrants(management.RevokedGrants);
                    }
                }, oidc, ResolvePublicBaseUrl);
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 503; return; }
            if (!NestHttp.SecureRequest(context)) { context.Response.StatusCode = 403; return; }
            await Relay(context, accounts, app.Lifetime.ApplicationStopping);
        });
        webViewer.MapRoutes(app, port, app.Lifetime.ApplicationStopping);
        app.MapGet("/relay/auth/oidc/start", async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context)) { context.Response.StatusCode = 403; return; }
            context.Response.Headers.CacheControl = "no-store";
            string id = context.Request.Query["id"].ToString();
            if (string.IsNullOrWhiteSpace(id)) { context.Response.StatusCode = 400; return; }
            try
            {
                string redirect = await oidc.BuildRedirectUrlAsync(id, context.RequestAborted);
                context.Response.Redirect(redirect, permanent: false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or HttpRequestException or JsonException)
            {
                context.Response.StatusCode = 400;
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync("Sign-in request expired or identity provider is unavailable.", context.RequestAborted);
            }
        });
        app.MapGet("/relay/auth/oidc/callback", async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context)) { context.Response.StatusCode = 403; return; }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentType = "text/html; charset=utf-8";
            string stateParam = context.Request.Query["state"].ToString();
            string codeParam = context.Request.Query["code"].ToString();
            string errParam = context.Request.Query["error"].ToString();
            try
            {
                await oidc.HandleCallbackAsync(stateParam, codeParam, errParam, accounts, context.RequestAborted);
                context.Response.StatusCode = 200;
                await context.Response.WriteAsync(
                    "<!doctype html><html><head><meta charset=\"utf-8\"><title>BiRD Single Sign-On</title></head>" +
                    "<body><h1>Sign-in complete</h1><p>You may close this browser window and return to BiRD.</p></body></html>",
                    context.RequestAborted);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or HttpRequestException or JsonException)
            {
                string msg = System.Net.WebUtility.HtmlEncode(ex is UnauthorizedAccessException ? ex.Message : "Single Sign-On could not be completed.");
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync(
                    $"<!doctype html><html><head><meta charset=\"utf-8\"><title>BiRD Single Sign-On</title></head>" +
                    $"<body><h1>Sign-in declined</h1><p>{msg}</p></body></html>",
                    context.RequestAborted);
            }
        });
        app.MapMethods("/admin/identity", [HttpMethods.Get, HttpMethods.Post], async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            await NestHttp.IdentityAdmin(context, accounts, oidc);
        });
        app.MapMethods(NestDownloads.Route, [HttpMethods.Get, HttpMethods.Head], ServeViewerDownload);
        app.MapMethods(NestDownloads.DirectoryRoute, [HttpMethods.Get, HttpMethods.Head], ServeViewerDownload);
        app.MapMethods(NestDownloads.SetupRoute, [HttpMethods.Get, HttpMethods.Head], ServeViewerDownload);
        app.MapMethods(NestDownloads.ViewerDirectoryRoute, [HttpMethods.Get, HttpMethods.Head], ServeViewerDownload);
        app.MapMethods(NestDownloads.ViewerFileRoute, [HttpMethods.Get, HttpMethods.Head], ServeViewerDownload);
        app.MapMethods(NestDownloads.PreviewRoute + "/{file}", [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context))
            { context.Response.StatusCode = 404; return; }
            string? file = context.Request.RouteValues["file"]?.ToString();
            if (!IsAgenticEnabled() && file is not null && file.StartsWith("BiRD-MCP-", StringComparison.OrdinalIgnoreCase))
            { context.Response.StatusCode = 404; return; }
            await downloads.ServePreview(context);
        });
        app.MapMethods(NestDownloads.McpRoute, [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context) || !IsAgenticEnabled())
            { context.Response.StatusCode = 404; return; }
            await downloads.ServeMcp(context);
        });
        app.MapMethods("/download/get/{package}", [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context)) { context.Response.StatusCode = 404; return; }
            if (!IsAgenticEnabled() && string.Equals(context.Request.RouteValues["package"]?.ToString(), "mcp", StringComparison.OrdinalIgnoreCase))
            { context.Response.StatusCode = 404; return; }
            await downloads.ServeDownloader(context);
        });
        app.MapMethods(NestAndroidDownloads.Route, [HttpMethods.Get, HttpMethods.Head], context => ServeAndroidSetup(context, androidDownloads));
        app.MapMethods(NestAndroidDownloads.TvRoute, [HttpMethods.Get, HttpMethods.Head], context => ServeAndroidSetup(context, androidTvDownloads));
        async Task ServeAndroidSetup(HttpContext context, NestAndroidDownloads channel)
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context)) { context.Response.StatusCode = 404; return; }
            await channel.Setup(context);
        }
        app.MapMethods(NestAndroidDownloads.Route + "/manifest.json", [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context)) { context.Response.StatusCode = 404; return; }
            await androidDownloads.Manifest(context);
        });
        app.MapMethods(NestAndroidDownloads.Route + "/{sha256}/BiRD-Watcher.apk", [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context)) { context.Response.StatusCode = 404; return; }
            await androidDownloads.Apk(context);
        });
        app.MapMethods(NestAndroidDownloads.TvRoute + "/manifest.json", [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context)) { context.Response.StatusCode = 404; return; }
            await androidTvDownloads.Manifest(context);
        });
        app.MapMethods(NestAndroidDownloads.TvRoute + "/{sha256}/BiRD-Watcher-TV.apk", [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context)) { context.Response.StatusCode = 404; return; }
            await androidTvDownloads.Apk(context);
        });
        app.MapMethods("/deploy", [HttpMethods.Get, HttpMethods.Head], ServeHostDownload);
        app.MapMethods("/deploy/" + hostFile, [HttpMethods.Get, HttpMethods.Head], ServeHostDownload);
        async Task ServeHostDownload(HttpContext context)
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context) || !File.Exists(hostPath))
            { context.Response.StatusCode = 404; return; }
            try
            {
                await downloads.ServeHost(context, hostPath, hostFile);
            }
            catch (IOException) when (!context.Response.HasStarted) { context.Response.StatusCode = 503; }
        }
        app.MapMethods(NestUpdateFeed.Route, [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            if (context.Connection.LocalPort != port) { context.Response.StatusCode = 404; return; }
            await updates.Serve(context);
        });
        async Task ServeViewerDownload(HttpContext context)
        {
            if (context.Connection.LocalPort != port || !NestHttp.SecureRequest(context))
            {
                context.Response.StatusCode = 404;
                return;
            }
            await downloads.Serve(context);
        }
        app.MapPost("/admin/downloads", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            await downloads.Admin(context, listen, port);
        });
        app.MapPost("/admin/deployments", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            bool prevAgentic = IsAgenticEnabled();
            bool prevWireGuard = IsWireGuardEnabled();
            bool prevQuic = IsQuicRelayEnabled();
            bool prevMediaHub = IsMediaHubEnabled();
            bool prevWebViewer = IsWebViewerEnabled();
            await DeploymentTickets.Admin(context, configPath, IsAgenticEnabled);
            bool nowAgentic, nowWireGuard, nowQuic, nowMediaHub, nowWebViewer;
            lock (gate)
            {
                config = EndpointConfig.Load(configPath);
                nowAgentic = IsAgenticEnabled();
                nowWireGuard = IsWireGuardEnabled();
                nowQuic = IsQuicRelayEnabled();
                nowMediaHub = IsMediaHubEnabled();
                nowWebViewer = IsWebViewerEnabled();
                foreach (var peer in peers.Values.Where(p => FindPermittedHost(p.Host) is null))
                    try { peer.Stop.Cancel(); } catch (ObjectDisposedException) { }
                DisconnectUnpermittedWgRelays();
                mediaHub.DisconnectUnpermittedHosts(id => FindPermittedHost(id) is not null);
                webViewer.DisconnectUnpermittedHosts(id => FindPermittedHost(id) is not null);
            }
            if (prevWebViewer != nowWebViewer)
            {
                if (!nowWebViewer) webViewer.StopAll("disabled via Nest admin / Kill Switch");
                diag.Warn(NestDiagnostics.CatRelay, nowWebViewer ? "webviewer.enabled" : "emergency.webviewer.killed",
                    nowWebViewer
                        ? "Interactive Web Viewer (/relay/web/) enabled on this Nest."
                        : "EMERGENCY KILL SWITCH: Web Viewer disabled; all active browser sessions disconnected.",
                    actor: "admin", target: "web-viewer", statusCode: 200);
            }
            if (prevMediaHub != nowMediaHub)
            {
                if (!nowMediaHub) mediaHub.StopAll("disabled via Nest admin / Kill Switch");
                diag.Warn(NestDiagnostics.CatRelay, nowMediaHub ? "mediahub.enabled" : "emergency.mediahub.killed",
                    nowMediaHub
                        ? "Nest GPU Media Hub (opt-in passthrough & transcode) enabled."
                        : "Nest GPU Media Hub disabled; all active hub streams dropped (viewers fall back to E2E).",
                    actor: "admin", target: "media-hub", statusCode: 200);
            }
            if (prevWireGuard != nowWireGuard)
            {
                accounts.InvalidateWireGuardRelayAuthCache();
                diag.Warn(NestDiagnostics.CatWireGuard, nowWireGuard ? "emergency.wireguard.restored" : "emergency.wireguard.killed",
                    nowWireGuard
                        ? "WireGuardNT restored via Nest emergency controls."
                        : "EMERGENCY KILL SWITCH: WireGuardNT disabled globally; all WireGuard relays dropped and hosts instructed to tear down adapters.",
                    actor: "admin", target: "wireguard", statusCode: 200);
            }
            if (prevAgentic != nowAgentic)
            {
                if (!nowAgentic)
                    DisconnectGrants(accounts.RevokeActiveAgenticAccess());
                diag.Warn(NestDiagnostics.CatSystem, nowAgentic ? "emergency.agentic.restored" : "emergency.agentic.killed",
                    nowAgentic
                        ? "Agentic features restored via Nest emergency controls."
                        : "EMERGENCY KILL SWITCH: Agentic features disabled globally; active Agentic sessions and grants disconnected.",
                    actor: "admin", target: "agentic", statusCode: 200);
            }
            bool shouldRunQuic = nowQuic && nowWireGuard;
            bool wasRunningQuic = prevQuic && prevWireGuard;
            if (wasRunningQuic != shouldRunQuic)
            {
                if (shouldRunQuic) StartQuicRelay();
                else StopQuicRelay();
                diag.Warn(NestDiagnostics.CatRelay, shouldRunQuic ? "emergency.quic.restored" : "emergency.quic.killed",
                    shouldRunQuic
                        ? "QUIC Relay listener (WireGuard mesh) restored via Nest emergency controls."
                        : "EMERGENCY KILL SWITCH: QUIC Relay listener stopped and all active QUIC connections dropped (Caddy WebSocket TCP 443 remains online).",
                    actor: "admin", target: "quic-relay", statusCode: 200);
            }
        });
        app.MapPost("/admin/backup/{operation}", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            var operation = context.Request.RouteValues["operation"] as string;
            if (operation is "settings" or "run-now") { await backupSchedule.Handle(context, operation == "run-now"); return; }
            if (operation is not ("export" or "import")) { context.Response.StatusCode = 404; return; }
            await backup.Run(context, import: operation == "import");
        });
        app.MapPost("/admin/accounts", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            await NestHttp.Admin(context, accounts, DisconnectGrants);
        });
        app.MapPost("/admin/wireguard", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            await NestHttp.WireGuardAdmin(context, accounts);
        });
        app.MapGet("/admin/diagnostics/health", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(BuildDiagnosticsSnapshot(diag, accounts, new NestDiagnosticsCommand("snapshot", Limit: 1), includeSystemInfo: false).Health, Wire.Json, context.RequestAborted);
        });
        app.MapPost("/admin/diagnostics", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                var command = await context.Request.ReadFromJsonAsync<NestDiagnosticsCommand>(Wire.Json, context.RequestAborted)
                    ?? new NestDiagnosticsCommand("snapshot");
                if (command.Op == "clear")
                {
                    diag.ClearInMemory();
                    await context.Response.WriteAsJsonAsync(BuildDiagnosticsSnapshot(diag, accounts, command), Wire.Json, context.RequestAborted);
                    return;
                }
                if (command.Op == "events")
                {
                    var events = diag.Query(command.Category, command.Level, command.Query, command.SinceSequence, command.Limit);
                    await context.Response.WriteAsJsonAsync(new { events }, Wire.Json, context.RequestAborted);
                    return;
                }
                if (command.Op == "export")
                {
                    var exportSnap = BuildDiagnosticsSnapshot(diag, accounts, command with { Limit = 500 });
                    await context.Response.WriteAsJsonAsync(new
                    {
                        snapshot = exportSnap,
                        summaryText = NestDiagnostics.FormatPlainTextSummary(exportSnap)
                    }, Wire.Json, context.RequestAborted);
                    return;
                }
                await context.Response.WriteAsJsonAsync(BuildDiagnosticsSnapshot(diag, accounts, command), Wire.Json, context.RequestAborted);
            }
            catch (JsonException) { context.Response.StatusCode = 400; }
        });
        app.MapPost("/admin/enrollments", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            await NestHttp.Enrollments(context, accounts, command =>
            {
                lock (gate)
                {
                    if (command.Op == "remove")
                    {
                        if (string.IsNullOrWhiteSpace(command.HostId)) throw new ArgumentException("Select a machine to remove.");
                        config = EndpointConfig.Update(configPath, current =>
                        {
                            command.RemovedEnrollment = current.Hosts.FirstOrDefault(h => h.Id == command.HostId);
                            return current with
                            {
                                Hosts = current.Hosts.Where(h => h.Id != command.HostId).ToArray(),
                                Allow = current.Allow.Except([command.HostId]).ToArray(),
                                Deny = current.Deny.Except([command.HostId]).ToArray()
                            };
                        });
                        foreach (var peer in peers.Values.Where(p => p.Host == command.HostId)) peer.Stop.Cancel();
                        if (wgRelaySessions.TryGetValue(command.HostId, out var removedWg)) removedWg.Cancel();
                        mediaHub.DisconnectHost(command.HostId);
                        webViewer.DisconnectHost(command.HostId);
                        return config;
                    }
                    if (command.Op == "settings")
                    {
                        if (command.MachineKind is not (null or "physical" or "vm") || command.NotForCodex is null)
                            throw new ArgumentException("Choose a machine type and Agentic access setting.");
                        if (command.Name is not null && !ValidMachineName(command.Name.Trim()))
                            throw new ArgumentException("Use a machine name of 1–80 characters.");
                        NestAccounts.ValidateWorkerTags(command.Tags);
                        return config = EndpointConfig.Update(configPath, current =>
                        {
                            if (!current.Hosts.Any(host => host.Id == command.HostId)) throw new ArgumentException("Enrollment was not found.");
                            return current with { Hosts = current.Hosts.Select(host => host.Id == command.HostId
                                ? host with { Name = command.Name?.Trim() ?? host.Name, MachineKind = command.MachineKind,
                                    NotForCodex = command.NotForCodex.Value } : host).ToArray() };
                        });
                    }
                    if (command.Op != "rename") return config = EndpointConfig.Load(configPath);
                    string? name = command.Name?.Trim();
                    if (!ValidMachineName(name)) throw new ArgumentException("Use a machine name of 1–80 characters.");
                    return config = EndpointConfig.Update(configPath, current =>
                    {
                        if (!current.Hosts.Any(host => host.Id == command.HostId)) throw new ArgumentException("Enrollment was not found.");
                        return current with { Hosts = current.Hosts.Select(host => host.Id == command.HostId ? host with { Name = name! } : host).ToArray() };
                    });
                }
            }, IsOnline, id => peers.Values.Where(p => p.Host == id && p.Role == "host").Select(p => p.Address).Distinct().Take(16).ToArray(), DisconnectGrants);
        });
        app.MapPost("/admin/reservations", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            await NestHttp.Reservations(context, reservations);
        });
        app.MapPost("/admin/seeds", async context =>
        {
            if (!IsAdministrator(context)) { context.Response.StatusCode = 403; return; }
            await NestHttp.Seeds(context, accounts, id =>
            {
                lock (gate)
                    foreach (var peer in peers.Values.Where(p => p.SeedGrant == id))
                        try { peer.Stop.Cancel(); } catch (ObjectDisposedException) { }
                mediaHub.DisconnectGrants([id]);
                webViewer.DisconnectGrants([id]);
            });
        });
        app.MapPost("/admin", async context =>
        {
            // Dedicated loopback port, never served through the public relay listener.
            if (!IsAdministrator(context))
            { context.Response.StatusCode = 403; return; }
            var command = await context.Request.ReadFromJsonAsync<AdminCommand>(Wire.Json, context.RequestAborted);
            EndpointConfig snapshot;
            object responsePayload;
            lock (gate)
            {
                snapshot = config;
                if (command?.Op == "disconnect" && Guid.TryParse(command.Value, out var id) && peers.TryGetValue(id, out var peer)) peer.Stop.Cancel();
                else if (command?.Op is "ban" or "unban" or "allow" or "unallow" or "allow-only")
                {
                    string value = command.Value ?? "";
                    config = snapshot = EndpointConfig.Update(configPath, current => command.Op switch
                    {
                        "ban" => current with { Deny = current.Deny.Append(value).Distinct().ToArray() },
                        "unban" => current with { Deny = current.Deny.Except([value]).ToArray() },
                        "allow" => current with { Allow = current.Allow.Append(value).Distinct().ToArray() },
                        "unallow" => current with { Allow = current.Allow.Except([value]).ToArray() },
                        _ => current with { AllowOnly = value == "true" }
                    });
                    foreach (var p in peers.Values) if (!Permitted(p.Host)) p.Stop.Cancel();
                    DisconnectUnpermittedWgRelays();
                    mediaHub.DisconnectUnpermittedHosts(Permitted);
                    webViewer.DisconnectUnpermittedHosts(Permitted);
                }
                responsePayload = new
                {
                    connections = peers.Values.Select(p => new { p.Id, p.Host, p.Role, p.Address, p.State, p.Since }).ToArray(),
                    hosts = snapshot.Hosts.Select(h => new { h.Id, h.Name, h.NotForCodex }).ToArray(),
                    snapshot.Allow,
                    snapshot.Deny,
                    snapshot.AllowOnly,
                    snapshot.MaxConnections
                };
            }
            await context.Response.WriteAsJsonAsync(responsePayload, Wire.Json, context.RequestAborted);
        });
        return app;

        EndpointConfig ReloadConfig()
        {
            // Perform file metadata check and JSON load outside lock(gate) so disk I/O never stalls relay matching.
            var info = new FileInfo(configPath);
            long stamp = info.Exists ? info.LastWriteTimeUtc.Ticks : -1;
            long len = info.Exists ? info.Length : -1;
            lock (gate)
            {
                if (stamp >= 0 && stamp == lastConfigStampTicks && len == lastConfigLength)
                    return config;
            }
            var loaded = EndpointConfig.Load(configPath);
            lock (gate)
            {
                config = loaded;
                lastConfigStampTicks = stamp;
                lastConfigLength = len;
                return loaded;
            }
        }

        bool IsAdministrator(HttpContext context)
        {
            if (context.Connection.LocalPort != adminPort ||
                context.Connection.RemoteIpAddress is not { } peer ||
                !IPAddress.IsLoopback(peer))
                return false;
            EndpointConfig current;
            try { current = ReloadConfig(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                return false;
            }
            return !string.IsNullOrWhiteSpace(current.AdminKey) &&
                Wire.SecretEquals(context.Request.Headers.Authorization.ToString(), "Bearer " + current.AdminKey);
        }

        string? ResolvePublicBaseUrl(HttpContext context)
        {
            if (ReloadConfig().DeploymentSettings?.Relay is { Length: > 0 } configuredRelay &&
                Uri.TryCreate(configuredRelay, UriKind.Absolute, out var configuredUri) &&
                configuredUri.Scheme is "wss" or "ws")
            {
                return new UriBuilder(configuredUri)
                {
                    Scheme = configuredUri.Scheme == "wss" ? "https" : "http",
                    Path = "",
                    Query = "",
                    Fragment = ""
                }.Uri.GetLeftPart(UriPartial.Authority);
            }
            if (Uri.TryCreate($"{context.Request.Scheme}://{context.Request.Host}", UriKind.Absolute, out var reqUri) &&
                (reqUri.Scheme == Uri.UriSchemeHttps || (reqUri.Scheme == Uri.UriSchemeHttp && reqUri.IsLoopback)))
            {
                return reqUri.GetLeftPart(UriPartial.Authority);
            }
            return null;
        }

        bool IsOnline(string id) => peers.Values.Any(p => p.Host == id && p.Role == "host" && !p.Token.IsCancellationRequested);

        void DisconnectGrants(Guid[] ids)
        {
            if (ids.Length == 0) return;
            var revoked = ids.ToHashSet();
            lock (gate)
                foreach (var peer in peers.Values.Where(p => p.SeedGrant is { } grant && revoked.Contains(grant)))
                    try { peer.Stop.Cancel(); } catch (ObjectDisposedException) { }
            mediaHub.DisconnectGrants(revoked);
            webViewer.DisconnectGrants(revoked);
        }

        NestDiagnosticsSnapshot BuildDiagnosticsSnapshot(NestDiagnostics d, NestAccounts accts, NestDiagnosticsCommand cmd, bool includeSystemInfo = true)
        {
            int activeConns, hostSlotTotal, viewerSlotTotal, waitingTotal;
            Dictionary<string, int> slotsByHost;
            lock (gate)
            {
                activeConns = peers.Count;
                hostSlotTotal = hostSlots.Values.Sum();
                viewerSlotTotal = viewerSlots;
                waitingTotal = waiting.Values.Sum(q => q.Count);
                slotsByHost = new Dictionary<string, int>(enrolledSlots, StringComparer.Ordinal);
            }
            var mesh = accts.SnapshotDiagnostics(hostId => slotsByHost.GetValueOrDefault(hostId));
            var counters = d.GetCounters();
            using var proc = Process.GetCurrentProcess();
            var health = new NestDiagnosticsHealth(
                Version: NestDiagnostics.CurrentVersion(),
                StartedUtc: d.StartedUtc,
                UptimeSeconds: Math.Max(0, (long)(DateTimeOffset.UtcNow - d.StartedUtc).TotalSeconds),
                WorkingSetMb: Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
                GcHeapMb: Math.Round(GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0), 1),
                ThreadCount: proc.Threads.Count,
                StateDirectory: d.StateDirectory,
                LogFilePath: d.LogFilePath,
                LogFileBytes: counters.LogFileBytes,
                MaxConnections: sessionLimit,
                ActiveConnections: activeConns,
                HostSlots: hostSlotTotal,
                ViewerSlots: viewerSlotTotal,
                WaitingConnections: waitingTotal,
                TotalRelayRejections: d.TotalRelayRejections,
                EnrolledHosts: mesh.Hosts.Length,
                OnlineHosts: mesh.Hosts.Count(h => h.Online),
                ActiveWireGuardLeases: mesh.ActiveLeases,
                TombstonedWireGuardLeases: mesh.TombstonedLeases,
                ActiveUserBindings: mesh.Bindings.Length,
                SharedResources: mesh.Resources.Length,
                TotalEvents: counters.TotalEvents,
                WarnCount: counters.WarnCount,
                ErrorCount: counters.ErrorCount,
                WireGuardPool: mesh.Pool,
                WireGuardPort: mesh.Port);
            var events = includeSystemInfo ? d.Query(cmd.Category, cmd.Level, cmd.Query, cmd.SinceSequence, cmd.Limit) : [];
            NestDiagnosticsSystemInfo? sysInfo = null;
            if (includeSystemInfo)
            {
                long nowTicks = Environment.TickCount64;
                if (cachedSysInfo is null || (nowTicks - cachedSysInfoTicks) >= 30_000 || cmd.Op == "export")
                {
                    cachedSysInfo = NestDiagnostics.BuildSystemInfo(
                        listenIp: listen,
                        publicPort: port,
                        adminPort: adminPort,
                        trustedProxyIp: accountProxy,
                        config: config,
                        stateDirectory: state,
                        logFilePath: d.LogFilePath,
                        publishedRelayUrl: config.DeploymentSettings?.Relay ?? downloads.PublishedRelay,
                        wireGuardPool: mesh.Pool,
                        wireGuardPort: mesh.Port,
                        updateSigningPublicKey: publisher.PublicKey,
                        updateStatus: publisher.Status());
                    cachedSysInfoTicks = nowTicks;
                }
                sysInfo = cachedSysInfo;
            }
            return new NestDiagnosticsSnapshot(health, mesh.Hosts, mesh.Bindings, mesh.Resources, events, sysInfo);
        }
    }

    private async Task RedeemDeployment(HttpContext context, string? ticket)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!NestHttp.SecureRequest(context) || (ticket is not null && !HostDeploymentProtocol.ValidKey(ticket)))
        { context.Response.StatusCode = 403; return; }
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }
        string sourceKey = DeploymentTickets.NormalizeSource(context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        using var rateLease = deploymentRate.AttemptAcquire(sourceKey);
        if (!rateLease.IsAcquired) { context.Response.StatusCode = 429; return; }
        if (!deploymentRequests.Wait(0)) { context.Response.StatusCode = 429; return; }
        try
        {
            var claim = await context.Request.ReadFromJsonAsync<HostDeploymentClaim>(Wire.Json, context.RequestAborted);
            if (claim is null || !HostDeploymentProtocol.ValidKey(claim.Proof) || !ValidMachineName(claim.Name))
            { context.Response.StatusCode = 400; return; }
            CloudEndpoint? endpoint = null;
            int status = 403;
            lock (gate)
                config = EndpointConfig.Update(configPath, current =>
                {
                    if (ticket is null)
                    {
                        var request = DeploymentTickets.Request(current, claim, sourceKey, DateTimeOffset.UtcNow);
                        endpoint = request.Endpoint;
                        status = request.Status;
                        return request.Config;
                    }
                    var redemption = DeploymentTickets.Claim(current, ticket, claim, DateTimeOffset.UtcNow);
                    endpoint = redemption.Endpoint;
                    return redemption.Config;
                });
            if (endpoint is null) { context.Response.StatusCode = status; return; }
            await context.Response.WriteAsJsonAsync(endpoint, Wire.Json, context.RequestAborted);
        }
        catch (JsonException) { context.Response.StatusCode = 400; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { context.Response.StatusCode = 503; }
        finally { deploymentRequests.Release(); }
    }

}
