using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record HostDeploymentTicket(string Relay, string Ticket, string MachineKind);
public sealed record HostDeploymentClaim(string Name, string Proof, string? MachineKind = null);
public sealed record NestDeploymentSettings(string Name, string Relay, bool PublicEnrollment = false)
{
    public const string ClientFileName = "bird-nest.json";

    public static NestDeploymentSettings FromAddress(string? name, string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) throw new ArgumentException("Enter a public domain, IP address, or Nest relay URL.");
        address = address.Trim();
        if (IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            address = $"[{ip}]";
        if (!address.Contains("://", StringComparison.Ordinal)) address = "wss://" + address;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.HostNameType == UriHostNameType.Unknown ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Enter a public domain, IP address, or Nest relay URL.");
        string scheme = uri.Scheme switch
        {
            "wss" or "https" => "wss",
            "ws" or "http" when uri.IsLoopback => "ws",
            _ => throw new ArgumentException("Use a secure Nest relay address.")
        };
        var formatted = new UriBuilder(uri) { Scheme = scheme, Port = uri.IsDefaultPort ? -1 : uri.Port };
        if (uri.AbsolutePath == "/") formatted.Path = "/relay";
        string relay = formatted.Uri.AbsoluteUri;
        _ = NestProtocol.AccountUri(relay);
        name = name?.Trim();
        if (string.IsNullOrEmpty(name)) name = formatted.Uri.Authority;
        if (name.Length > 80 || name.Any(char.IsControl)) throw new ArgumentException("Use a Nest name of up to 80 characters.");
        return new(name, relay);
    }
}

public static class HostDeploymentProtocol
{
    public const string Scheme = "BRD-Enrollment";
    public const string RequestScheme = "BRD-Enrollment-Request";
    public const int MaxBytes = DeploymentEnvelope.MaxTicketBytes;
    public static bool ValidKey(string? key) => key is { Length: 64 } && key.All(Uri.IsHexDigit);
    public static string ProofDigest(string proof) => Convert.ToHexString(SHA256.HashData(Convert.FromHexString(proof)));
}

internal static class HostDeployment
{
    private sealed record Pending(string Relay, string MachineKind, string Proof, string? Ticket, bool ApprovalRequired = false);
    private static readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = HostDeploymentProtocol.MaxBytes };

    private static string ModePath(string directory) => Path.Combine(directory, "host-only.json");
    internal static bool Enabled(string directory) => File.Exists(ModePath(directory));

    internal static (string Relay, string Status, string Code, string Machine) PublicStatus(string directory)
    {
        var pending = Read<Pending>(ModePath(directory));
        if (pending is null) return ("", "Unconfigured", "", "");
        if (File.Exists(CloudTransport.SettingsPath(directory)))
        {
            var relay = NestProtocol.AccountUri(pending.Relay);
            var machines = CloudTransport.ReadHostEndpoints(directory)
                .Where(endpoint => NestProtocol.AccountUri(endpoint.Url) == relay &&
                    Guid.TryParseExact(endpoint.HostId, "N", out _))
                .Select(endpoint => endpoint.HostId).Distinct(StringComparer.Ordinal).ToArray();
            return (pending.Relay, "Enrolled", "", machines is [var machine] ? machine : "");
        }
        return pending.ApprovalRequired
            ? (pending.Relay, "Waiting for Nest approval", HostDeploymentProtocol.ProofDigest(pending.Proof)[..12], "")
            : (pending.Relay, "Waiting for Nest check-in", "", "");
    }

    internal static string? Stage(string directory, string? file, string machineKind, string? publicRelay = null)
    {
        var ticket = file is null ? null : Read<HostDeploymentTicket>(file);
        if (file is not null && (ticket is null || ticket.Relay is null || !HostDeploymentProtocol.ValidKey(ticket.Ticket) ||
            ticket.MachineKind is not ("physical" or "vm")))
            throw new InvalidDataException("Use a Nest Host Only deployment ticket.");
        if (machineKind is not ("physical" or "vm")) throw new ArgumentException("Use physical or vm.");
        if (publicRelay is not null)
        {
            publicRelay = NestDeploymentSettings.FromAddress(null, publicRelay).Relay;
            if (ticket is not null) throw new ArgumentException("Use either public Nest setup or a private deployment ticket.");
        }
        using var held = Lock(directory);
        string mode = ModePath(directory);
        var pending = Read<Pending>(mode);
        if (publicRelay is not null && pending is not null && pending.Relay != publicRelay)
            throw new InvalidOperationException("This Host Only installation belongs to another Nest.");
        string relay = ticket?.Relay ?? pending?.Relay ?? publicRelay ?? throw new InvalidOperationException(
            "Choose a Host Only installer or deployment ticket issued by your Nest. A generic installer has no preselected Nest.");
        _ = NestProtocol.AccountUri(relay);
        if (File.Exists(CloudTransport.SettingsPath(directory)))
        {
            if (pending is null) throw new InvalidOperationException("This machine already has a manually configured enrollment.");
            if (ticket is not null && (pending.Relay != relay || pending.MachineKind != ticket.MachineKind))
                throw new InvalidOperationException("This Host Only installation belongs to another Nest or machine type.");
            return null;
        }
        if (ticket is not null || pending is null)
        {
            if (pending is { ApprovalRequired: false } && (pending.Relay != relay || pending.MachineKind != ticket!.MachineKind))
                throw new InvalidOperationException("This Host Only installation belongs to another Nest or machine type.");
            pending = new Pending(relay, ticket?.MachineKind ?? machineKind,
                pending?.Proof ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), ticket?.Ticket, ticket is null);
            Write(mode, pending);
        }
        return pending.ApprovalRequired ? HostDeploymentProtocol.ProofDigest(pending.Proof)[..12] : null;
    }

    internal static async Task Enroll(string directory, CancellationToken stop)
    {
        string mode = ModePath(directory);
        string endpoints = CloudTransport.SettingsPath(directory);
        int seconds = 2;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var pending = Read<Pending>(mode) ?? throw new IOException("Host Only deployment state is missing.");
                if (File.Exists(endpoints))
                {
                    if (pending.Ticket is not null)
                    {
                        using var held = Lock(directory);
                        Write(mode, pending with { Ticket = null });
                    }
                    return;
                }
                if (pending.Ticket is null && !pending.ApprovalRequired)
                    throw new IOException("Supply a new deployment ticket to restore enrollment.");
                using var request = new HttpRequestMessage(HttpMethod.Post, NestProtocol.AccountUri(pending.Relay))
                {
                    Content = JsonContent.Create(new HostDeploymentClaim(Environment.MachineName, pending.Proof, pending.MachineKind), options: Wire.Json)
                };
                request.Headers.Authorization = pending.ApprovalRequired
                    ? new AuthenticationHeaderValue(HostDeploymentProtocol.RequestScheme)
                    : new AuthenticationHeaderValue(HostDeploymentProtocol.Scheme, pending.Ticket);
                using var response = await http.SendAsync(request, stop);
                if (response.StatusCode == HttpStatusCode.Accepted && pending.ApprovalRequired)
                    throw new IOException("Awaiting Nest admin approval. Code " + HostDeploymentProtocol.ProofDigest(pending.Proof)[..12] + ".");
                if (!response.IsSuccessStatusCode)
                    throw new IOException($"Nest deployment request returned HTTP {(int)response.StatusCode}.");
                var host = await response.Content.ReadFromJsonAsync<CloudEndpoint>(Wire.Json, stop);
                if (host is null || host.Url != pending.Relay || !Guid.TryParseExact(host.HostId, "N", out _) ||
                    !HostDeploymentProtocol.ValidKey(host.Key)) throw new InvalidDataException("Nest returned an invalid host enrollment.");
                host.Validate();
                using (Lock(directory))
                {
                    if (Read<Pending>(mode) != pending) continue;
                    if (!File.Exists(endpoints)) Write(endpoints, new CloudHostSettings([host]));
                    Write(mode, pending with { Ticket = null });
                }
                WindowsHostService.Log("Host Only enrollment complete. Waiting for Nest assignment.");
                return;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or
                OperationCanceledException or ArgumentException or JsonException)
            {
                WindowsHostService.Log(ex is IOException
                    ? "Host Only enrollment pending: " + ex.Message
                    : "Host Only enrollment pending (" + ex.GetType().Name + ").");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(seconds + Random.Shared.NextDouble() * 2), stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            seconds = Math.Min(seconds * 2, 60);
        }
    }

    private static FileStream Lock(string directory)
    {
        var start = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileInfo(Path.Combine(directory, "host-only.lock")).Create(FileMode.OpenOrCreate,
                    FileSystemRights.ReadData | FileSystemRights.WriteData, FileShare.None, 4096, FileOptions.None, Identity.ServiceFile());
            }
            catch (IOException) when (start.ElapsedMilliseconds < 2000) { Thread.Sleep(25); }
        }
    }

    private static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > HostDeploymentProtocol.MaxBytes) throw new InvalidDataException("Invalid deployment file size.");
        return JsonSerializer.Deserialize<T>(file, Wire.Json);
    }

    private static void Write<T>(string path, T value)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using (var file = new FileInfo(temporary).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                4096, FileOptions.None, Identity.ServiceFile()))
            {
                JsonSerializer.Serialize(file, value, Wire.Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
