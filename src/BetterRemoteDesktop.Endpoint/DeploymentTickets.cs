using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;
using System.Net;
using System.Text;

namespace BetterRemoteDesktop.Endpoint;

public sealed record DeploymentPermit(string Id, string Digest, string Relay, string MachineKind,
    DateTimeOffset Expires, int MaxDevices, int Used = 0);
public sealed record DeploymentRequest(string Id, string Name, string MachineKind, string Digest, string Source,
    DateTimeOffset Expires, bool Rejected = false, string? PreviewHostId = null);
internal sealed record DeploymentRequestInfo(string Id, string Name, string MachineKind, string Code, DateTimeOffset Expires);
internal sealed record IssuedDeployment(string Id, DateTimeOffset Expires, HostDeploymentTicket Ticket);
internal sealed record DeploymentCommand(string Op, NestDeploymentSettings? Settings = null, string? Id = null,
    string MachineKind = "physical", int Devices = 1, int Hours = 48, int? UploadKbps = null,
    int? DownloadKbps = null, bool UseUploadForDownloads = false, bool? AgenticEnabled = null,
    bool? WireGuardEnabled = null, bool? QuicRelayEnabled = null, bool? MediaHubEnabled = null,
    bool? WebViewerEnabled = null);
internal sealed record DeploymentReply(NestDeploymentSettings? Settings = null, IssuedDeployment? Issued = null,
    DeploymentRequestInfo[]? Requests = null, int? UploadKbps = null, bool LocalOnly = false, string? EnrollmentId = null,
    int? DownloadKbps = null, bool AgenticEnabled = false, bool WireGuardEnabled = true, bool QuicRelayEnabled = true,
    bool MediaHubEnabled = false, bool WebViewerEnabled = false);
internal sealed record DeploymentProbe(string Proof);

internal static class DeploymentTickets
{
    internal static string Prove(string adminKey, string challenge) => Convert.ToHexString(HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(adminKey), Encoding.UTF8.GetBytes("BiRD deployment address " + challenge)));
    internal static void Issue(string configPath, string output, string relay, string kind, int devices, int hours, int? capacity)
    {
        string path = Path.GetFullPath(output);
        using var file = FileSystemAclExtensions.Create(new FileInfo(path), FileMode.CreateNew,
            System.Security.AccessControl.FileSystemRights.WriteData | System.Security.AccessControl.FileSystemRights.WriteAttributes,
            FileShare.None, 4096, FileOptions.None, Identity.PrivateFileForCurrentContext());
        IssuedDeployment? issued = null;
        try
        {
            issued = Create(configPath, relay, kind, devices, hours, capacity);
            JsonSerializer.Serialize(file, issued.Ticket, Wire.Json);
            file.Flush(flushToDisk: true);
            var config = EndpointConfig.Load(configPath);
            Console.WriteLine($"Host Only ticket {issued.Id} expires {issued.Expires:u} and allows {devices} machines.");
            int baseline = 2 * (config.Hosts.Length + devices) + 64;
            if (config.MaxConnections < baseline)
                Console.Error.WriteLine($"Plan relay capacity for the rollout. Current configuration is {config.MaxConnections}; initial budget is {baseline} channels including headroom.");
            if (capacity is not null) Console.WriteLine("Restart Nest to apply the configured relay capacity.");
        }
        catch
        {
            file.Dispose();
            File.Delete(path);
            if (issued is not null) Revoke(configPath, issued.Id);
            throw;
        }
    }

    private static IssuedDeployment Create(string path, string relay, string kind, int devices, int hours, int? capacity = null)
    {
        relay = NestDeploymentSettings.FromAddress(null, relay).Relay;
        if (kind is not ("physical" or "vm") || devices is < 1 or > 500 || hours is < 1 or > 168 ||
            capacity is < 16 or > 32768)
            throw new ArgumentException("Use physical or vm, 1–500 devices, 1–168 hours, and an optional relay capacity of 16–32768.");
        string secret = EndpointConfig.NewKey();
        var now = DateTimeOffset.UtcNow;
        var permit = new DeploymentPermit(Guid.NewGuid().ToString("N"), Digest(secret), relay, kind, now.AddHours(hours), devices);
        EndpointConfig.Update(path, current =>
        {
            var active = (current.DeploymentPermits ?? []).Where(p => p.Expires > now).ToArray();
            if (active.Length >= 16) throw new ArgumentException("Revoke an existing deployment ticket first.");
            return current with { DeploymentPermits = [.. active, permit], MaxConnections = capacity ?? current.MaxConnections };
        });
        return new(permit.Id, permit.Expires, new HostDeploymentTicket(relay, secret, kind));
    }

    internal static NestDeploymentSettings Configure(string path, string? name, string? domain, bool? publicEnrollment = null)
    {
        var settings = NestDeploymentSettings.FromAddress(name, domain);
        return EndpointConfig.Update(path, current => current with
        {
            DeploymentSettings = settings with { PublicEnrollment = publicEnrollment ?? current.DeploymentSettings?.PublicEnrollment ?? false },
            LocalOnly = false
        }).DeploymentSettings!;
    }

    internal static async Task Admin(HttpContext context, string path, Func<bool>? resolveAgentic = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }
        try
        {
            var command = await context.Request.ReadFromJsonAsync<DeploymentCommand>(Wire.Json, context.RequestAborted);
            var current = EndpointConfig.Load(path);
            var settings = current.DeploymentSettings;
            bool agentic = current.AgenticEnabled ?? resolveAgentic?.Invoke() ?? false;
            bool wireGuard = current.WireGuardEnabled ?? true;
            bool quicRelay = current.QuicRelayEnabled ?? true;
            bool mediaHub = current.MediaHubEnabled ?? false;
            bool webViewer = current.WebViewerEnabled ?? false;
            var reply = command?.Op switch
            {
                "status" => new DeploymentReply(settings, UploadKbps: current.UploadBudgetKbps, LocalOnly: current.LocalOnly,
                    DownloadKbps: current.DownloadBudgetKbps, AgenticEnabled: agentic, WireGuardEnabled: wireGuard, QuicRelayEnabled: quicRelay, MediaHubEnabled: mediaHub, WebViewerEnabled: webViewer),
                "local-only" => new DeploymentReply(EndpointConfig.Update(path, config => config with { LocalOnly = true }).DeploymentSettings,
                    LocalOnly: true, AgenticEnabled: agentic, WireGuardEnabled: wireGuard, QuicRelayEnabled: quicRelay, MediaHubEnabled: mediaHub, WebViewerEnabled: webViewer),
                "agentic" when command.AgenticEnabled is { } enableAgentic => ConfigureEmergencyControls(path, enableAgentic, wireGuard, quicRelay, mediaHub, webViewer),
                "wireguard" when command.WireGuardEnabled is { } enableWireGuard => ConfigureEmergencyControls(path, agentic, enableWireGuard, quicRelay, mediaHub, webViewer),
                "quic-relay" when command.QuicRelayEnabled is { } enableQuic => ConfigureEmergencyControls(path, agentic, wireGuard, enableQuic, mediaHub, webViewer),
                "media-hub" when command.MediaHubEnabled is { } enableMediaHub => ConfigureEmergencyControls(path, agentic, wireGuard, quicRelay, enableMediaHub, webViewer),
                "web-viewer" when command.WebViewerEnabled is { } enableWebViewer => ConfigureEmergencyControls(path, agentic, wireGuard, quicRelay, mediaHub, enableWebViewer),
                "emergency-kill" => ConfigureEmergencyControls(
                    path,
                    command.AgenticEnabled ?? agentic,
                    command.WireGuardEnabled ?? wireGuard,
                    command.QuicRelayEnabled ?? quicRelay,
                    command.MediaHubEnabled ?? mediaHub,
                    command.WebViewerEnabled ?? webViewer),
                "configure" when command.Settings is { } supplied =>
                    new DeploymentReply(Configure(path, supplied.Name, supplied.Relay, supplied.PublicEnrollment), AgenticEnabled: agentic, WireGuardEnabled: wireGuard, QuicRelayEnabled: quicRelay, MediaHubEnabled: mediaHub, WebViewerEnabled: webViewer),
                "issue" when settings is not null && !current.LocalOnly => new DeploymentReply(settings,
                    Create(path, settings.Relay, command.MachineKind, command.Devices, command.Hours), AgenticEnabled: agentic, WireGuardEnabled: wireGuard, QuicRelayEnabled: quicRelay, MediaHubEnabled: mediaHub, WebViewerEnabled: webViewer),
                "revoke" when command.Id is not null => RevokeReply(command.Id),
                "requests" => Requests(EndpointConfig.Load(path)),
                "approve" or "reject" when command.Id is not null => Review(path, command.Id, command.Op == "approve"),
                "preview" when command.Id is not null => Preview(path, command.Id),
                "bandwidth" => ConfigureBandwidth(path, command, agentic, wireGuard, quicRelay, mediaHub, webViewer),
                _ => throw new ArgumentException("Configure the Nest public address before creating a deployment.")
            };
            await context.Response.WriteAsJsonAsync(reply, Wire.Json, context.RequestAborted);

            DeploymentReply RevokeReply(string id) { Revoke(path, id); return new(settings, AgenticEnabled: agentic, WireGuardEnabled: wireGuard, QuicRelayEnabled: quicRelay, MediaHubEnabled: mediaHub, WebViewerEnabled: webViewer); }
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            await context.Response.WriteAsJsonAsync(new NestReply(Error: ex.Message), Wire.Json, context.RequestAborted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { context.Response.StatusCode = 503; }
    }

    private static DeploymentReply ConfigureEmergencyControls(string path, bool agenticEnabled, bool wireGuardEnabled, bool quicRelayEnabled, bool mediaHubEnabled, bool webViewerEnabled)
    {
        var updated = EndpointConfig.Update(path, current => current with
        {
            AgenticEnabled = agenticEnabled,
            WireGuardEnabled = wireGuardEnabled,
            QuicRelayEnabled = quicRelayEnabled,
            MediaHubEnabled = mediaHubEnabled,
            WebViewerEnabled = webViewerEnabled
        });
        return new(updated.DeploymentSettings, UploadKbps: updated.UploadBudgetKbps, LocalOnly: updated.LocalOnly,
            DownloadKbps: updated.DownloadBudgetKbps, AgenticEnabled: agenticEnabled, WireGuardEnabled: wireGuardEnabled,
            QuicRelayEnabled: quicRelayEnabled, MediaHubEnabled: mediaHubEnabled, WebViewerEnabled: webViewerEnabled);
    }

    private static DeploymentReply ConfigureBandwidth(string path, DeploymentCommand command, bool agentic, bool wireGuard, bool quicRelay, bool mediaHub, bool webViewer)
    {
        if (command.UploadKbps is not (>= 128 and <= 10_000_000) ||
            command.DownloadKbps is not (null or >= 128 and <= 10_000_000) ||
            command.UseUploadForDownloads && command.DownloadKbps is not null)
            throw new ArgumentException("Use upload and download limits from 0.128 to 10000 Mbps. Choose a separate download limit or use the upload limit.");
        var updated = EndpointConfig.Update(path, current => current with
        {
            UploadBudgetKbps = command.UploadKbps.Value,
            // Older clients send only UploadKbps; preserve their separate limit.
            DownloadBudgetKbps = command.UseUploadForDownloads ? null : command.DownloadKbps ?? current.DownloadBudgetKbps
        });
        return new(updated.DeploymentSettings, UploadKbps: updated.UploadBudgetKbps, LocalOnly: updated.LocalOnly,
            DownloadKbps: updated.DownloadBudgetKbps, AgenticEnabled: updated.AgenticEnabled ?? agentic,
            WireGuardEnabled: updated.WireGuardEnabled ?? wireGuard,
            QuicRelayEnabled: updated.QuicRelayEnabled ?? quicRelay,
            MediaHubEnabled: updated.MediaHubEnabled ?? mediaHub,
            WebViewerEnabled: updated.WebViewerEnabled ?? webViewer);
    }

    private static DeploymentReply Requests(EndpointConfig config) => new(config.DeploymentSettings, Requests:
        (config.DeploymentRequests ?? []).Where(r => !r.Rejected && r.Expires > DateTimeOffset.UtcNow)
            .Select(r => new DeploymentRequestInfo(r.Id, r.Name, r.MachineKind, r.Digest[..12], r.Expires)).ToArray());

    internal static string ManagementRevision(EndpointConfig config, DeploymentRequest request) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(config.AdminKey),
            JsonSerializer.SerializeToUtf8Bytes(new { request, config.DeploymentSettings, config.LocalOnly,
                Preview = config.Hosts.FirstOrDefault(host => host.Id == request.PreviewHostId) }, Wire.Json)));

    internal static DeploymentReply Review(string path, string id, bool approve, string? expectedRevision = null)
    {
        var now = DateTimeOffset.UtcNow;
        string? enrollmentId = null;
        var updated = EndpointConfig.Update(path, current =>
        {
            var active = (current.DeploymentRequests ?? []).Where(r => r.Expires > now).ToArray();
            var request = active.FirstOrDefault(r => r.Id == id && !r.Rejected);
            if (request is null)
            {
                if (expectedRevision is not null) throw new MachineManagementRejected(409, "This enrollment request is no longer pending. Refresh machine management.");
                throw new ArgumentException("This enrollment request is no longer pending.");
            }
            if (expectedRevision is not null && !Wire.SecretEquals(expectedRevision, ManagementRevision(current, request)))
                throw new MachineManagementRejected(409, "This enrollment request changed. Refresh it before reviewing.");
            if (!approve) return current with
            { DeploymentRequests = active.Select(r => r.Id == id ? r with { Rejected = true } : r).ToArray(),
                Hosts = current.Hosts.Where(h => h.Id != request.PreviewHostId).ToArray() };
            if (current.DeploymentSettings is not { PublicEnrollment: true } settings)
                throw new ArgumentException("Enable public enrollment requests in Deployment settings first.");
            var host = current.Hosts.FirstOrDefault(h => h.Id == request.PreviewHostId) is { } preview
                ? preview with { PreviewUntil = null }
                : NewHost(request.Name, request.MachineKind, settings.Relay, now, request.Digest) with { PublicDeployment = true };
            enrollmentId = host.Id;
            return current with
            {
                Hosts = [.. current.Hosts.Where(h => h.Id != host.Id), host], Allow = current.Allow.Append(host.Id).Distinct().ToArray(),
                DeploymentRequests = active.Where(r => r.Id != id).ToArray()
            };
        });
        return Requests(updated) with { EnrollmentId = enrollmentId };
    }

    private static DeploymentReply Preview(string path, string id)
    {
        string? hostId = null;
        var updated = EndpointConfig.Update(path, current =>
        {
            var now = DateTimeOffset.UtcNow;
            var request = current.DeploymentRequests?.FirstOrDefault(r => r.Id == id && !r.Rejected && r.Expires > now)
                ?? throw new ArgumentException("This enrollment request is no longer pending.");
            var settings = current.DeploymentSettings ?? throw new ArgumentException("Configure this Nest first.");
            var host = current.Hosts.FirstOrDefault(h => h.Id == request.PreviewHostId)
                ?? NewHost(request.Name, request.MachineKind, settings.Relay, now, request.Digest) with { PublicDeployment = true };
            host = host with { PreviewUntil = now.AddMinutes(10) }; hostId = host.Id;
            return current with
            {
                Hosts = [.. current.Hosts.Where(h => h.Id != host.Id), host], Allow = current.Allow.Append(host.Id).Distinct().ToArray(),
                DeploymentRequests = current.DeploymentRequests!.Select(r => r.Id == id ? r with { PreviewHostId = host.Id } : r).ToArray()
            };
        });
        return Requests(updated) with { EnrollmentId = hostId };
    }

    internal static string NormalizeSource(string source)
    {
        if (!System.Net.IPAddress.TryParse(source, out var ip)) return source;
        if (ip.IsIPv4MappedToIPv6) return ip.MapToIPv4().ToString();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            byte[] bytes = ip.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return new System.Net.IPAddress(bytes) + "/64";
        }
        return ip.ToString();
    }

    internal static (EndpointConfig Config, CloudEndpoint? Endpoint, int Status) Request(
        EndpointConfig current, HostDeploymentClaim claim, string source, DateTimeOffset now)
    {
        source = NormalizeSource(source);
        if (current.DeploymentSettings is not { } settings || !HostDeploymentProtocol.ValidKey(claim.Proof) ||
            !RelayServer.ValidMachineName(claim.Name) || claim.MachineKind is not ("physical" or "vm"))
            return (current, null, 403);
        string digest = Digest(claim.Proof);
        var previous = current.Hosts.FirstOrDefault(h => Wire.SecretEquals(h.DeploymentProof, digest));
        if (previous is not null)
            return previous.PublicDeployment && previous.RelayUrl == settings.Relay && RelayServer.Permitted(current, previous.Id) &&
                (previous.PreviewUntil is null || previous.PreviewUntil > now)
                ? (current, Endpoint(previous, settings.Relay), 200) : (current, null, 403);
        if (!settings.PublicEnrollment) return (current, null, 403);
        var active = (current.DeploymentRequests ?? []).Where(r => r.Expires > now).ToArray();
        var existing = active.FirstOrDefault(r => Wire.SecretEquals(r.Digest, digest));
        if (existing is not null) return (current, null, existing.Rejected ? 403 : 202);
        var pending = active.Where(r => !r.Rejected).ToArray();
        if (pending.Length >= 64 || pending.Count(r => r.Source == source) >= 8) return (current, null, 429);
        var rejected = active.Where(r => r.Rejected).OrderByDescending(r => r.Expires).Take(256).ToArray();
        var request = new DeploymentRequest(Guid.NewGuid().ToString("N"), claim.Name, claim.MachineKind, digest, source, now.AddHours(24));
        return (current with { DeploymentRequests = [.. pending, .. rejected, request] }, null, 202);
    }

    internal static void Revoke(string configPath, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Supply the deployment ticket ID.");
        EndpointConfig.Update(configPath, current => current with
        { DeploymentPermits = (current.DeploymentPermits ?? []).Where(permit => permit.Id != id).ToArray() });
    }

    internal static (EndpointConfig Config, CloudEndpoint? Endpoint) Claim(
        EndpointConfig current, string ticket, HostDeploymentClaim claim, DateTimeOffset now)
    {
        if (!HostDeploymentProtocol.ValidKey(ticket) || !HostDeploymentProtocol.ValidKey(claim.Proof) ||
            !RelayServer.ValidMachineName(claim.Name)) return (current, null);
        string ticketDigest = Digest(ticket), proofDigest = Digest(claim.Proof);
        var permit = (current.DeploymentPermits ?? []).FirstOrDefault(p => p.Expires > now && Wire.SecretEquals(p.Digest, ticketDigest));
        if (permit is null) return (current, null);

        var previous = current.Hosts.FirstOrDefault(h => Wire.SecretEquals(h.DeploymentProof, proofDigest));
        if (previous is not null)
        {
            if (previous.RelayUrl != permit.Relay || previous.MachineKind != permit.MachineKind || !RelayServer.Permitted(current, previous.Id))
                return (current, null);
            return (current, Endpoint(previous, permit.Relay));
        }
        if (permit.Used >= permit.MaxDevices) return (current, null);
        var host = NewHost(claim.Name, permit.MachineKind, permit.Relay, now, proofDigest);
        return (current with
        {
            Hosts = [.. current.Hosts, host],
            Allow = [.. current.Allow, host.Id],
            DeploymentPermits = current.DeploymentPermits!.Select(p => p.Id == permit.Id ? p with { Used = p.Used + 1 } : p).ToArray(),
            DeploymentRequests = current.DeploymentRequests?.Where(r => r.Digest != proofDigest).ToArray()
        }, Endpoint(host, permit.Relay));
    }

    private static CloudEndpoint Endpoint(Enrollment host, string relay) => new(host.Name, relay, host.Id, host.HostKey);
    internal static string Digest(string secret) => HostDeploymentProtocol.ProofDigest(secret);
    private static Enrollment NewHost(string name, string kind, string relay, DateTimeOffset now, string proof) =>
        new(Guid.NewGuid().ToString("N"), name, EndpointConfig.NewKey(), EndpointConfig.NewKey(), kind, relay, now)
        { DeploymentProof = proof };
}
