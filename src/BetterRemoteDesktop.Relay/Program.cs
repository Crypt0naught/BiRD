using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.HttpOverrides;

namespace BetterRemoteDesktop.Relay;

public sealed record RelayOptions(
    string Listen,
    int Port,
    int ControlPort,
    string StateFile,
    string ControlKey,
    IPAddress[] TrustedProxies,
    bool AllowInsecureRelay,
    int MaxConnections);

public sealed record EnrollHostRequest(string? HostId = null, string? Label = null, bool RotateKey = true);
public sealed record MintTicketRequest(
    string HostId,
    string Actor,
    string? ConversationId = null,
    int TtlSeconds = 300,
    int MaxSessionSeconds = 14400,
    int MaxChannels = 12,
    string Scope = "desktop",
    string? ResourceId = null);
public sealed record RevokeActorRequest(string Actor);

public static class RelayHostBuilder
{
    public static WebApplication Build(RelayOptions options)
    {
        var store = new RelayStore(options.StateFile);
        var engine = new RelayEngine(store, options.MaxConnections);
        string version = typeof(RelayHostBuilder).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(RelayHostBuilder).Assembly.GetName().Version?.ToString()
            ?? "1.0.84.0";

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders(); // Never log credentials, ticket keys, or host keys.
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Parse(options.Listen), options.Port);
            kestrel.Listen(IPAddress.Loopback, options.ControlPort);
            kestrel.Limits.MaxConcurrentConnections = Math.Clamp(options.MaxConnections, 32, 32768) + 64;
            kestrel.Limits.MaxConcurrentUpgradedConnections = Math.Clamp(options.MaxConnections, 32, 32768) + 64;
            kestrel.Limits.MaxRequestBodySize = 32_768;
        });

        var app = builder.Build();
        app.Lifetime.ApplicationStopped.Register(engine.Dispose);

        if (options.TrustedProxies.Length > 0)
        {
            var forwarded = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                ForwardLimit = 1
            };
            forwarded.KnownIPNetworks.Clear();
            forwarded.KnownProxies.Clear();
            foreach (var proxy in options.TrustedProxies) forwarded.KnownProxies.Add(proxy);
            app.UseWhen(c => c.Connection.LocalPort == options.Port && c.Request.Path == "/relay",
                branch => branch.UseForwardedHeaders(forwarded));
        }

        app.Use(async (ctx, next) =>
        {
            ctx.Response.OnStarting(() =>
            {
                if (ctx.Response.StatusCode != StatusCodes.Status101SwitchingProtocols)
                {
                    var headers = ctx.Response.Headers;
                    headers.TryAdd("X-Content-Type-Options", "nosniff");
                    headers.TryAdd("X-Frame-Options", "DENY");
                    headers.TryAdd("Referrer-Policy", "no-referrer");
                    headers.TryAdd("Content-Security-Policy", "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'");
                    headers.TryAdd("Permissions-Policy", "accelerometer=(), autoplay=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()");
                }
                return Task.CompletedTask;
            });
            await next(ctx);
        });

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(10),
            KeepAliveTimeout = TimeSpan.FromSeconds(20)
        });

        bool IsControlAuthorized(HttpContext ctx)
        {
            if (ctx.Connection.LocalPort != options.ControlPort) { ctx.Response.StatusCode = 404; return false; }
            if (ctx.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer)) { ctx.Response.StatusCode = 403; return false; }
            ctx.Response.Headers.CacheControl = "no-store";
            string auth = ctx.Request.Headers.Authorization.ToString();
            const string prefix = "Bearer ";
            if (!auth.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { ctx.Response.StatusCode = 401; return false; }
            if (!WireCompat.SecretEquals(auth[prefix.Length..].Trim(), options.ControlKey)) { ctx.Response.StatusCode = 403; return false; }
            return true;
        }

        bool IsSecureRelayRequest(HttpContext ctx)
        {
            if (options.AllowInsecureRelay || ctx.Request.IsHttps) return true;
            return ctx.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer);
        }

        // Public binary WebSocket relay endpoint (behind OPNsense Caddy /relay)
        app.Map("/relay", async ctx =>
        {
            if (ctx.Connection.LocalPort != options.Port) { ctx.Response.StatusCode = 404; return; }
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                // Keep non-WS requests minimal; host periodic Nest reports get 204/426 cleanly.
                ctx.Response.StatusCode = HttpMethods.IsPost(ctx.Request.Method) ? 404 : 426;
                return;
            }
            if (!IsSecureRelayRequest(ctx)) { ctx.Response.StatusCode = 403; return; }
            await engine.HandleWebSocketAsync(ctx, app.Lifetime.ApplicationStopping);
        });

        // Loopback-only authenticated control API (127.0.0.1:47992)
        app.MapGet("/control/health", async ctx =>
        {
            if (!IsControlAuthorized(ctx)) return;
            await ctx.Response.WriteAsJsonAsync(new
            {
                ok = true,
                service = "bird-relay",
                version,
                enrolledHosts = store.EnrolledHostCount,
                onlineHosts = engine.OnlineHostCount,
                activeTickets = engine.GetTicketStatuses().Length,
                activeTunnels = engine.ActiveTunnelCount
            }, WireCompat.Json, ctx.RequestAborted);
        });

        app.MapGet("/control/hosts", async ctx =>
        {
            if (!IsControlAuthorized(ctx)) return;
            await ctx.Response.WriteAsJsonAsync(new { ok = true, hosts = engine.GetHostStatuses() }, WireCompat.Json, ctx.RequestAborted);
        });

        app.MapGet("/control/hosts/{hostId}", async ctx =>
        {
            if (!IsControlAuthorized(ctx)) return;
            string hostId = ctx.Request.RouteValues["hostId"]?.ToString() ?? "";
            var host = engine.GetHostStatus(hostId);
            if (host is null)
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsJsonAsync(new { ok = false, error = "Host not found." }, WireCompat.Json, ctx.RequestAborted);
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new { ok = true, host }, WireCompat.Json, ctx.RequestAborted);
        });

        app.MapPost("/control/hosts/enroll", async ctx =>
        {
            if (!IsControlAuthorized(ctx)) return;
            try
            {
                var req = await ctx.Request.ReadFromJsonAsync<EnrollHostRequest>(WireCompat.Json, ctx.RequestAborted)
                    ?? new EnrollHostRequest();
                var enrolled = store.EnrollHost(req.HostId, req.Label, req.RotateKey);
                // If rotating an existing host's key, disconnect stale standby connections.
                engine.DisconnectHost(enrolled.HostId);
                await ctx.Response.WriteAsJsonAsync(new
                {
                    ok = true,
                    hostId = enrolled.HostId,
                    hostKey = enrolled.HostKey,
                    label = enrolled.Label,
                    enrolledAt = enrolled.EnrolledAt
                }, WireCompat.Json, ctx.RequestAborted);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new { ok = false, error = ex.Message }, WireCompat.Json, ctx.RequestAborted);
            }
        });

        app.MapDelete("/control/hosts/{hostId}", async ctx =>
        {
            if (!IsControlAuthorized(ctx)) return;
            string hostId = ctx.Request.RouteValues["hostId"]?.ToString() ?? "";
            bool removed = store.RemoveHost(hostId);
            int disconnected = engine.DisconnectHost(hostId);
            if (!removed)
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsJsonAsync(new { ok = false, error = "Host not found." }, WireCompat.Json, ctx.RequestAborted);
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new { ok = true, hostId, disconnectedPeers = disconnected }, WireCompat.Json, ctx.RequestAborted);
        });

        app.MapPost("/control/tickets", async ctx =>
        {
            if (!IsControlAuthorized(ctx)) return;
            try
            {
                var req = await ctx.Request.ReadFromJsonAsync<MintTicketRequest>(WireCompat.Json, ctx.RequestAborted);
                if (req is null) throw new ArgumentException("Missing ticket request body.");
                var minted = store.MintTicket(
                    req.HostId,
                    req.Actor,
                    req.ConversationId,
                    req.TtlSeconds,
                    req.MaxSessionSeconds,
                    req.MaxChannels,
                    req.Scope,
                    req.ResourceId);
                await ctx.Response.WriteAsJsonAsync(new
                {
                    ok = true,
                    ticketId = minted.TicketId,
                    hostId = minted.HostId,
                    ticketKey = minted.TicketKey,
                    scope = minted.Scope,
                    resourceId = minted.ResourceId,
                    createdAt = minted.CreatedAt,
                    expiresAt = minted.ExpiresAt,
                    sessionHardDeadline = minted.SessionHardDeadline,
                    hostOnline = engine.IsHostOnline(minted.HostId)
                }, WireCompat.Json, ctx.RequestAborted);
            }
            catch (KeyNotFoundException ex)
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsJsonAsync(new { ok = false, error = ex.Message }, WireCompat.Json, ctx.RequestAborted);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new { ok = false, error = ex.Message }, WireCompat.Json, ctx.RequestAborted);
            }
        });

        app.MapGet("/control/tickets", async ctx =>
        {
            if (!IsControlAuthorized(ctx)) return;
            await ctx.Response.WriteAsJsonAsync(new { ok = true, tickets = engine.GetTicketStatuses() }, WireCompat.Json, ctx.RequestAborted);
        });

        app.MapDelete("/control/tickets/{ticketId}", async ctx =>
        {
            if (!IsControlAuthorized(ctx)) return;
            string ticketId = ctx.Request.RouteValues["ticketId"]?.ToString() ?? "";
            bool revoked = store.RevokeTicket(ticketId);
            int disconnected = engine.DisconnectTicket(ticketId);
            if (!revoked)
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsJsonAsync(new { ok = false, error = "Ticket not found." }, WireCompat.Json, ctx.RequestAborted);
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new { ok = true, ticketId, disconnectedTunnels = disconnected }, WireCompat.Json, ctx.RequestAborted);
        });

        app.MapPost("/control/tickets/revoke-by-actor", async ctx =>
        {
            if (!IsControlAuthorized(ctx)) return;
            try
            {
                var req = await ctx.Request.ReadFromJsonAsync<RevokeActorRequest>(WireCompat.Json, ctx.RequestAborted);
                if (req is null || string.IsNullOrWhiteSpace(req.Actor)) throw new ArgumentException("Supply an actor identifier.");
                var (revokedTickets, disconnectedTunnels) = engine.RevokeActor(req.Actor);
                await ctx.Response.WriteAsJsonAsync(new
                {
                    ok = true,
                    actor = req.Actor.Trim(),
                    revokedTickets,
                    disconnectedTunnels
                }, WireCompat.Json, ctx.RequestAborted);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new { ok = false, error = ex.Message }, WireCompat.Json, ctx.RequestAborted);
            }
        });

        return app;
    }
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
#if INCLUDE_SELF_TESTS
        if (args.Contains("--selftest", StringComparer.Ordinal))
        {
            await RelaySelfTest.RunAsync();
            return 0;
        }
#endif
        if (args.Contains("--help", StringComparer.Ordinal) || args.Contains("-h", StringComparer.Ordinal))
        {
            Console.WriteLine("""
                bird-relay — Headless BiRD WebSocket relay sidecar (no Agentic/Codex components)
                Usage:
                  bird-relay --control-key-file PATH [options]
                  bird-relay --init-key PATH
                  bird-relay --selftest

                Options:
                  --listen IP              Public relay bind IP (default: 0.0.0.0)
                  --port PORT              Public relay port (default: 47991)
                  --control-port PORT      Loopback control API port on 127.0.0.1 (default: 47992)
                  --state-file PATH        Persistent enrolled-host JSON store (default: /var/lib/bird-relay/hosts.json)
                  --control-key-file PATH  Bearer secret file for loopback control API (required; >=32 chars)
                  --trusted-proxy IPS      Comma-separated reverse-proxy IPs trusted for X-Forwarded-Proto/For
                  --allow-insecure-relay   Allow non-HTTPS relay upgrades from non-loopback peers (testing only)
                  --max-connections N      Max concurrent relay connections (default: 512)
                """);
            return 0;
        }

        var map = ParseArgs(args);
        if (map.TryGetValue("init-key", out string? initKeyPath))
        {
            if (string.IsNullOrWhiteSpace(initKeyPath))
            {
                Console.Error.WriteLine("--init-key requires a target file path.");
                return 2;
            }
            string full = Path.GetFullPath(initKeyPath);
            if (File.Exists(full))
            {
                Console.Error.WriteLine($"Control key file already exists: {full}");
                return 0;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            byte[] keyBytes = System.Text.Encoding.UTF8.GetBytes(WireCompat.NewHexKey(32) + "\n");
            var fso = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                fso.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var fs = new FileStream(full, fso))
            {
                await fs.WriteAsync(keyBytes);
                await fs.FlushAsync();
            }
            Console.WriteLine($"Generated control key at {full}");
            return 0;
        }

        if (!map.TryGetValue("control-key-file", out string? keyFile) || string.IsNullOrWhiteSpace(keyFile))
        {
            Console.Error.WriteLine("Missing required --control-key-file PATH.");
            return 2;
        }
        if (!File.Exists(keyFile))
        {
            Console.Error.WriteLine($"Control key file not found: {keyFile}");
            return 2;
        }
        string controlKey = (await File.ReadAllTextAsync(keyFile)).Trim();
        if (controlKey.Length < 32)
        {
            Console.Error.WriteLine("Control key must be at least 32 characters.");
            return 2;
        }

        string listen = map.GetValueOrDefault("listen") ?? "0.0.0.0";
        int port = int.Parse(map.GetValueOrDefault("port") ?? "47991");
        int controlPort = int.Parse(map.GetValueOrDefault("control-port") ?? "47992");
        string stateFile = map.GetValueOrDefault("state-file")
            ?? (OperatingSystem.IsWindows() ? Path.Combine(AppContext.BaseDirectory, "hosts.json") : "/var/lib/bird-relay/hosts.json");
        int maxConn = int.Parse(map.GetValueOrDefault("max-connections") ?? "512");
        bool allowInsecure = map.ContainsKey("allow-insecure-relay");
        var proxies = (map.GetValueOrDefault("trusted-proxy") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(IPAddress.Parse).ToArray();

        using var app = RelayHostBuilder.Build(new RelayOptions(
            listen, port, controlPort, stateFile, controlKey, proxies, allowInsecure, maxConn));
        Console.WriteLine($"bird-relay listening on {listen}:{port} (control 127.0.0.1:{controlPort}, trustedProxies={proxies.Length})");
        await app.RunAsync();
        return 0;
    }

    private static Dictionary<string, string?> ParseArgs(string[] args)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            string name = args[i][2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                result[name] = args[++i];
            else
                result[name] = "";
        }
        return result;
    }
}
