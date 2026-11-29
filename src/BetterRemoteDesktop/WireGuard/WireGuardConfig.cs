using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;

namespace BetterRemoteDesktop;

public sealed record WireGuardPeerSpec(
    string Id,
    string PublicKey,
    string AllowedIpv4,
    string? EndpointHost = null,
    ushort EndpointPort = 0,
    ushort PersistentKeepaliveSeconds = 25,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PreferRelay = false);

public sealed record WireGuardInterfaceSpec(
    string AdapterName,
    ushort ListenPort,
    string PrivatePool,
    string HostIpv4,
    WireGuardPeerSpec[] Peers,
    string? AdvertisedHost = null);

public sealed record WireGuardPeerStatus(
    string PublicKey,
    string? Endpoint,
    DateTimeOffset? LastHandshakeUtc,
    ulong RxBytes,
    ulong TxBytes,
    string[] AllowedIps);

public sealed record WireGuardStatusSnapshot(
    string AdapterName,
    ushort ListenPort,
    string PublicKey,
    string HostIpv4,
    uint DriverVersion,
    WireGuardPeerStatus[] Peers);

// Strict validation for BiRD-managed WireGuard networking.
// Standard UDP 51820 is always rejected so BiRD listeners stay on explicit non-standard ports.
public static class WireGuardConfig
{
    public const ushort ForbiddenStandardPort = 51820;
    public const ushort SuggestedDefaultPort = 443;
    public const string DefaultPrivatePool = "10.214.0.0/16";
    public const string DefaultAdapterName = "BiRD-WG";

    public static ushort ValidatePort(int port, string paramName = "port")
    {
        if (port is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(paramName, "UDP port must be between 1 and 65535.");
        if (port == ForbiddenStandardPort)
            throw new ArgumentException($"Standard WireGuard UDP port {ForbiddenStandardPort} is prohibited; choose a non-standard port.", paramName);
        return (ushort)port;
    }

    public static byte[] ParseRfc1918Pool16(string privatePool, string paramName = "privatePool")
    {
        byte[] pool = ParseIpv4Prefix(privatePool, "/16", paramName);
        if (pool[2] != 0 || pool[3] != 0 ||
            !(pool[0] == 10 || (pool[0] == 172 && pool[1] is >= 16 and <= 31) ||
              (pool[0] == 192 && pool[1] == 168)))
            throw new ArgumentException("A canonical RFC 1918 /16 pool is required (e.g. 10.214.0.0/16).", paramName);
        return pool;
    }

    public static IPAddress ParseHostIpv4InPool(string hostIpv4, string privatePool, string paramName = "hostIpv4")
    {
        byte[] pool = ParseRfc1918Pool16(privatePool);
        string bare = hostIpv4.EndsWith("/32", StringComparison.Ordinal) ? hostIpv4[..^3] : hostIpv4;
        if (!IPAddress.TryParse(bare, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != bare)
            throw new ArgumentException("A canonical IPv4 host address is required.", paramName);
        byte[] bytes = ip.GetAddressBytes();
        if (bytes[0] != pool[0] || bytes[1] != pool[1] ||
            (bytes[2] == 0 && bytes[3] == 0) || (bytes[2] == 255 && bytes[3] == 255))
            throw new ArgumentException("Host IPv4 address must be a usable /32 inside the configured /16 pool.", paramName);
        return ip;
    }

    public static byte[] DecodeKey32(string base64Key, string paramName = "key")
    {
        if (string.IsNullOrWhiteSpace(base64Key) || base64Key.Length != 44)
            throw new ArgumentException("WireGuard keys must be 32-byte standard Base64 (44 characters).", paramName);
        byte[] raw = Convert.FromBase64String(base64Key);
        if (raw.Length != 32 || Convert.ToBase64String(raw) != base64Key)
            throw new ArgumentException("Invalid WireGuard key encoding.", paramName);
        if (raw.All(b => b == 0))
            throw new ArgumentException("All-zero WireGuard key is invalid.", paramName);
        return raw;
    }

    public static string ValidateEndpointHost(string host, string paramName = "host")
    {
        if (host is not { Length: > 0 and <= 253 })
            throw new ArgumentException("An explicit endpoint host is required.", paramName);
        if (host.IndexOfAny(['[', ']', '%', ':']) < 0 && IPAddress.TryParse(host, out var ipv4))
        {
            if (ipv4.Equals(IPAddress.Any) || ipv4.AddressFamily != AddressFamily.InterNetwork || ipv4.ToString() != host)
                throw new ArgumentException("Use canonical non-wildcard IPv4 notation.", paramName);
            return host;
        }
        if (host.IndexOfAny(['[', ']', '%']) < 0 && IPAddress.TryParse(host, out var ipv6) &&
            ipv6.AddressFamily == AddressFamily.InterNetworkV6 && !ipv6.Equals(IPAddress.IPv6Any))
            return ipv6.ToString();
        if (host.Split('.').All(label => label.Length is > 0 and <= 63 &&
            char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1]) &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) &&
            host.Any(char.IsAsciiLetter))
            return host.ToLowerInvariant();
        throw new ArgumentException("Use a DNS name or non-wildcard IP address without port.", paramName);
    }

    public static void ValidateInterface(WireGuardInterfaceSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(spec.AdapterName) || spec.AdapterName.Length > 64 ||
            spec.AdapterName.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Invalid WireGuard adapter name.");
        _ = ValidatePort(spec.ListenPort, nameof(spec.ListenPort));
        var localIp = ParseHostIpv4InPool(spec.HostIpv4, spec.PrivatePool, nameof(spec.HostIpv4));
        if (spec.AdvertisedHost is not null) _ = ValidateEndpointHost(spec.AdvertisedHost, nameof(spec.AdvertisedHost));
        if (spec.Peers is null || spec.Peers.Length > 256)
            throw new ArgumentException("Invalid WireGuard peer list.");

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenIps = new HashSet<IPAddress> { localIp };
        foreach (var peer in spec.Peers)
        {
            if (peer is null || string.IsNullOrWhiteSpace(peer.Id))
                throw new ArgumentException("WireGuard peer requires a non-empty ID.");
            _ = DecodeKey32(peer.PublicKey, nameof(peer.PublicKey));
            if (!seenKeys.Add(peer.PublicKey))
                throw new ArgumentException("Duplicate WireGuard peer public key.");
            var peerIp = ParseHostIpv4InPool(peer.AllowedIpv4, spec.PrivatePool, nameof(peer.AllowedIpv4));
            if (!seenIps.Add(peerIp))
                throw new ArgumentException($"Conflicting WireGuard peer IP {peerIp}.");
            if (peer.EndpointHost is not null)
            {
                _ = ValidateEndpointHost(peer.EndpointHost, nameof(peer.EndpointHost));
                _ = ValidatePort(peer.EndpointPort, nameof(peer.EndpointPort));
            }
            else if (peer.EndpointPort != 0)
            {
                throw new ArgumentException("Peer endpoint port requires an endpoint host.");
            }
        }
    }

    private static byte[] ParseIpv4Prefix(string value, string suffix, string parameter)
    {
        if (value is null || !value.EndsWith(suffix, StringComparison.Ordinal) ||
            !IPAddress.TryParse(value.AsSpan(0, value.Length - suffix.Length), out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address + suffix != value)
            throw new ArgumentException($"A canonical IPv4 {suffix} prefix is required.", parameter);
        return address.GetAddressBytes();
    }
}
