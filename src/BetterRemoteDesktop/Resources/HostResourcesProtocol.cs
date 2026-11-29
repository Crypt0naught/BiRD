using System.Net;
using System.Text.Json.Serialization;

namespace BetterRemoteDesktop;

public sealed record NestSmbCredential(
    string TargetUsername,
    string WindowsUsername,
    string Password);

public sealed record NestSmbConnectReply(
    Guid ResourceId,
    string HostId,
    string HostName,
    string WireGuardIpv4,
    string ShareName,
    string AccessUrl,
    string AccessMode,
    string WindowsUsername,
    string Password);

public sealed record NestResourceItem(
    Guid Id,
    string Kind,
    string Name,
    string AccessMode,
    string Protocol,
    ushort Port,
    string Path,
    string[] SharedWith,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublishedBy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ManagedSmb = false);

public sealed record NestResourceDescriptor(
    Guid Id,
    string HostId,
    string HostName,
    string Kind,
    string Name,
    string AccessMode,
    string Protocol,
    ushort Port,
    string Path,
    string[] SharedWith,
    bool Online,
    DateTimeOffset UpdatedUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WireGuardIpv4 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccessUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublishedBy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ManagedSmb = false);

public sealed record NestResourceCommand(
    string Op,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestResourceItem[]? Resources = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestSmbCredential[]? SmbCredentials = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid ResourceId = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetHostId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserToken = null);

public sealed record NestResourceReply(
    NestResourceDescriptor[] Resources,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ShareableUsers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WireGuardIpv4 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HostId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HostName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestSmbConnectReply? SmbConnect = null);

public sealed record LocalWorkstationResource(
    Guid Id,
    string Kind,
    string Name,
    string Target,
    string AccessMode,
    string Protocol,
    ushort Port,
    string[] SharedWith,
    bool Native = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ShareName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ManagedSmb = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TlsCertSha256 = null);

public static class HostResourceProtocol
{
    public const string KindFileShare = "file-share";
    public const string KindPrinter = "printer";
    public const string KindWeb = "web";

    public const string ProtocolSmb = "smb";
    public const string ProtocolWebDav = "webdav";
    public const string ProtocolIpp = "ipp";
    public const string ProtocolHttp = "http";

    public const string AccessReadOnly = "read-only";
    public const string AccessReadWrite = "read-write";
    public const string AccessPrint = "print";
    public const string AccessWeb = "web";

    public const int MaxResourcesPerHost = 64;
    public const int MaxSharedUsersPerResource = 32;
    public const int MaxTotalResources = 2048;

    public static bool ValidKind(string? kind) =>
        kind is KindFileShare or KindPrinter or KindWeb;

    public static bool ValidProtocol(string? kind, string? protocol) => (kind, protocol) switch
    {
        (KindFileShare, ProtocolSmb or ProtocolWebDav) => true,
        (KindPrinter, ProtocolIpp or ProtocolSmb) => true,
        (KindWeb, ProtocolHttp) => true,
        _ => false
    };

    public static bool ValidAccessMode(string? kind, string? mode) => (kind, mode) switch
    {
        (KindFileShare, AccessReadOnly or AccessReadWrite) => true,
        (KindPrinter, AccessPrint) => true,
        (KindWeb, AccessWeb) => true,
        _ => false
    };

    public static string? NormalizeTlsCertSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string clean = value.Trim().Replace(":", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
        if (clean.Length != 64 || !clean.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')))
            throw new ArgumentException("TLS certificate pin must be a 64-character SHA-256 hexadecimal fingerprint.");
        return clean;
    }

    public static bool ValidName(string? name) =>
        name is { Length: >= 1 and <= 80 } && !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);

    public static bool ValidPath(string? path) =>
        path is { Length: >= 1 and <= 240 } && !path.Any(char.IsControl);

    public static bool ValidPublishedBy(string? user) =>
        user is null || (user.Length is >= 1 and <= 80 && !user.Any(char.IsControl));

    public static bool ValidLocalWebTarget(string? target, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(target) || target.Length > 512) return false;
        if (!Uri.TryCreate(target.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme is not ("http" or "https")) return false;
        if (string.IsNullOrWhiteSpace(parsed.Host)) return false;
        if (parsed.Port is <= 0 or > 65535) return false;
        uri = parsed;
        return true;
    }

    public static bool TryBuildLocalWebTarget(string? scheme, string? hostOrUrl, int port, string? path, out Uri? uri, out string? error)
    {
        uri = null;
        error = null;
        string cleanScheme = string.Equals(scheme?.Trim(), "https", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
        string rawHost = (hostOrUrl ?? "").Trim();
        if (rawHost.Length == 0)
        {
            error = "Enter a host name, IP address, or local URL.";
            return false;
        }
        if (port is < 1 or > 65535)
        {
            error = "Port must be between 1 and 65535.";
            return false;
        }

        string host = rawHost;
        string cleanPath = (path ?? "").Trim();
        if (rawHost.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(rawHost, UriKind.Absolute, out var pasted))
        {
            if (pasted.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(pasted.Host))
            {
                error = "Only http:// and https:// local web URLs are supported.";
                return false;
            }
            cleanScheme = pasted.Scheme.ToLowerInvariant();
            host = pasted.Host;
            if (cleanPath.Length == 0 && !string.IsNullOrEmpty(pasted.PathAndQuery) && pasted.PathAndQuery != "/")
                cleanPath = pasted.PathAndQuery;
        }
        else
        {
            // Strip any accidental leading slashes or embedded path/port if user typed "localhost:8080/ui"
            int slashIdx = host.IndexOf('/');
            if (slashIdx >= 0)
            {
                if (cleanPath.Length == 0) cleanPath = host[slashIdx..];
                host = host[..slashIdx];
            }
            if (!host.StartsWith('[') && host.Count(c => c == ':') == 1)
            {
                int colon = host.IndexOf(':');
                host = host[..colon];
            }
        }

        if (string.IsNullOrWhiteSpace(host) || host.Any(char.IsWhiteSpace) || host.Any(char.IsControl))
        {
            error = "Enter a valid host name or IP address.";
            return false;
        }
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            host = $"[{ip}]";

        if (cleanPath.Length == 0) cleanPath = "/";
        else if (!cleanPath.StartsWith('/')) cleanPath = "/" + cleanPath;

        string built = $"{cleanScheme}://{host}:{port}{cleanPath}";
        if (!ValidLocalWebTarget(built, out uri))
        {
            error = "Could not construct a valid local web URL.";
            return false;
        }
        return true;
    }

    public static (string Scheme, string Host, int Port, string Path) ParseLocalWebParts(string? target)
    {
        if (ValidLocalWebTarget(target, out var uri) && uri is not null)
        {
            return (uri.Scheme.ToLowerInvariant(), uri.Host, uri.Port, string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery);
        }
        return ("http", "", 80, "/");
    }

    public static bool ValidItem(NestResourceItem? item)
    {
        if (item is null || item.Id == Guid.Empty) return false;
        if (!ValidKind(item.Kind) || !ValidName(item.Name) ||
            !ValidAccessMode(item.Kind, item.AccessMode) ||
            !ValidProtocol(item.Kind, item.Protocol) ||
            !ValidPath(item.Path) || !ValidPublishedBy(item.PublishedBy))
            return false;
        if (item.Protocol == ProtocolSmb)
        {
            if (item.Port != 0) return false;
        }
        else if (item.Port == 0)
        {
            return false;
        }
        if (item.SharedWith is null || item.SharedWith.Length > MaxSharedUsersPerResource) return false;
        return true;
    }

    public static string? FormatAccessUrl(string? wireGuardIpv4, string protocol, ushort port, string path)
    {
        if (string.IsNullOrWhiteSpace(wireGuardIpv4) || !IPAddress.TryParse(wireGuardIpv4, out var ip))
            return null;
        string host = ip.ToString();
        string cleanPath = path.Trim();
        return protocol switch
        {
            ProtocolSmb => $@"\\{host}\{cleanPath.TrimStart('\\', '/')}",
            ProtocolWebDav => port > 0 ? $"http://{host}:{port}/" : null,
            ProtocolIpp => port > 0 ? $"http://{host}:{port}/ipp/print" : null,
            ProtocolHttp => port > 0 ? $"http://{host}:{port}{(cleanPath.StartsWith('/') ? cleanPath : "/" + cleanPath)}" : null,
            _ => null
        };
    }

    public static string? FormatExplorerWebDavPath(string? wireGuardIpv4, ushort port)
    {
        if (string.IsNullOrWhiteSpace(wireGuardIpv4) || port == 0 || !IPAddress.TryParse(wireGuardIpv4, out var ip))
            return null;
        return $@"\\{ip}@{port}\DavWWWRoot";
    }
}
