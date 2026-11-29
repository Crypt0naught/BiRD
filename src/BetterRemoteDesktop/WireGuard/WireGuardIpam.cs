using System.Net;

namespace BetterRemoteDesktop;

public sealed record WireGuardLeaseRecord(
    string OwnerId,
    string Ipv4,
    string PublicKey,
    string? EndpointHost,
    ushort EndpointPort,
    DateTimeOffset UpdatedUtc,
    bool Tombstoned = false);

public sealed record WireGuardIpamState(
    string PrivatePool,
    ushort DefaultUdpPort,
    WireGuardLeaseRecord[] Leases);

// Durable /16 -> /32 IPAM allocator keyed by stable Enrollment.Id (or account:device).
// Never automatically reuses revoked/tombstoned addresses without explicit release.
public sealed class WireGuardIpam
{
    private readonly byte[] poolBytes;
    private readonly string privatePool;
    private readonly ushort defaultPort;
    private readonly Dictionary<string, WireGuardLeaseRecord> activeByOwner = new(StringComparer.Ordinal);
    private readonly HashSet<string> usedOrTombstonedIps = new(StringComparer.Ordinal);
    private readonly List<WireGuardLeaseRecord> tombstones = [];

    public string PrivatePool => privatePool;
    public ushort DefaultUdpPort => defaultPort;

    public WireGuardIpam(string privatePool, ushort defaultUdpPort, IEnumerable<WireGuardLeaseRecord>? existing = null)
    {
        poolBytes = WireGuardConfig.ParseRfc1918Pool16(privatePool);
        this.privatePool = privatePool;
        defaultPort = WireGuardConfig.ValidatePort(defaultUdpPort, nameof(defaultUdpPort));

        if (existing is not null)
        {
            foreach (var lease in existing)
            {
                _ = WireGuardConfig.ParseHostIpv4InPool(lease.Ipv4, privatePool);
                usedOrTombstonedIps.Add(lease.Ipv4);
                if (lease.Tombstoned) tombstones.Add(lease);
                else activeByOwner[lease.OwnerId] = lease;
            }
        }
    }

    public WireGuardLeaseRecord RegisterOrUpdate(string ownerId, string publicKey, string? endpointHost, ushort endpointPort, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(ownerId)) throw new ArgumentException("Owner ID is required.", nameof(ownerId));
        _ = WireGuardConfig.DecodeKey32(publicKey, nameof(publicKey));
        if (endpointHost is not null)
        {
            endpointHost = WireGuardConfig.ValidateEndpointHost(endpointHost, nameof(endpointHost));
            _ = WireGuardConfig.ValidatePort(endpointPort, nameof(endpointPort));
        }
        else if (endpointPort != 0)
        {
            throw new ArgumentException("Endpoint port requires an endpoint host.", nameof(endpointPort));
        }

        if (activeByOwner.Values.Any(l => !string.Equals(l.OwnerId, ownerId, StringComparison.Ordinal) &&
            string.Equals(l.PublicKey, publicKey, StringComparison.Ordinal)))
            throw new InvalidOperationException("WireGuard public key is already registered to another owner.");

        if (activeByOwner.TryGetValue(ownerId, out var existing))
        {
            var updated = existing with { PublicKey = publicKey, EndpointHost = endpointHost, EndpointPort = endpointPort, UpdatedUtc = nowUtc };
            activeByOwner[ownerId] = updated;
            return updated;
        }

        string allocated = AllocateNextUnusedIp();
        var created = new WireGuardLeaseRecord(ownerId, allocated, publicKey, endpointHost, endpointPort, nowUtc, Tombstoned: false);
        activeByOwner[ownerId] = created;
        usedOrTombstonedIps.Add(allocated);
        return created;
    }

    public bool RevokeToTombstone(string ownerId, DateTimeOffset nowUtc)
    {
        if (!activeByOwner.Remove(ownerId, out var removed)) return false;
        tombstones.Add(removed with { Tombstoned = true, UpdatedUtc = nowUtc });
        return true;
    }

    public bool ReleaseTombstone(string ipv4)
    {
        int removed = tombstones.RemoveAll(t => string.Equals(t.Ipv4, ipv4, StringComparison.Ordinal));
        if (removed == 0) return false;
        if (!activeByOwner.Values.Any(l => string.Equals(l.Ipv4, ipv4, StringComparison.Ordinal)))
            usedOrTombstonedIps.Remove(ipv4);
        return true;
    }

    public WireGuardLeaseRecord? FindActive(string ownerId) => activeByOwner.GetValueOrDefault(ownerId);

    public int TotalRecordCount => activeByOwner.Count + tombstones.Count;
    public int CountActiveByPrefix(string prefix) => activeByOwner.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal));
    public int CountTombstonesByPrefix(string prefix) => tombstones.Count(t => t.OwnerId.StartsWith(prefix, StringComparison.Ordinal));

    public WireGuardLeaseRecord[] ActiveLeases() => activeByOwner.Values.OrderBy(l => l.OwnerId, StringComparer.Ordinal).ToArray();

    public WireGuardIpamState ExportState() => new(privatePool, defaultPort, activeByOwner.Values.Concat(tombstones).ToArray());

    private string AllocateNextUnusedIp()
    {
        // Reserve .0.0 (network), .0.1 (gateway/Nest), and .255.255 (broadcast).
        for (int host = 2; host <= 65534; host++)
        {
            byte third = (byte)(host >> 8);
            byte fourth = (byte)(host & 0xFF);
            string candidate = new IPAddress([poolBytes[0], poolBytes[1], third, fourth]).ToString();
            if (!usedOrTombstonedIps.Contains(candidate)) return candidate;
        }
        throw new InvalidOperationException($"WireGuard pool {privatePool} is exhausted.");
    }
}
