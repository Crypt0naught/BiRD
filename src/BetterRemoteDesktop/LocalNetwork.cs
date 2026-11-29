using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace BetterRemoteDesktop;

public sealed record LocalSubnet(IPAddress Address, int PrefixLength);
public sealed record LocalNetworkAddress(string Address, int PrefixLength);

// Interface inspection is local. Discovery never enumerates remote addresses.
public static class LocalNetwork
{
    private static readonly object Gate = new();
    private static LocalSubnet[]? current;
    private static long generation;
    public static long Generation => Interlocked.Read(ref generation);
    static LocalNetwork()
    {
        void Changed() { lock (Gate) { current = null; Interlocked.Increment(ref generation); } }
        NetworkChange.NetworkAddressChanged += (_, _) => Changed();
        NetworkChange.NetworkAvailabilityChanged += (_, _) => Changed();
    }

    public static LocalSubnet[] Subnets()
    {
        lock (Gate)
        {
            if (current is not null) return current;
            try
            {
                return current = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                        n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) &&
                        !IsVirtualOverlayAdapter(n))
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Where(a => Usable(a.Address) && a.PrefixLength > 0)
                    .Select(a => new LocalSubnet(a.Address, a.PrefixLength)).ToArray();
            }
            catch (NetworkInformationException) { return []; }
        }
    }

    private static bool IsVirtualOverlayAdapter(NetworkInterface nic)
    {
        // Wintun / WireGuard adapters report IF_TYPE_PROP_VIRTUAL (53) rather than Tunnel (131).
        // Excluding overlay adapters keeps physical LAN subnets prioritized for direct local handoff.
        if ((int)nic.NetworkInterfaceType == 53) return true;
        string name = nic.Name ?? "";
        string desc = nic.Description ?? "";
        return name.Equals("BiRD-WG", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("Wintun", StringComparison.OrdinalIgnoreCase);
    }

    public static bool Usable(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        byte[] bytes = address.GetAddressBytes();
        return !IPAddress.IsLoopback(address) && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any) &&
            (address.AddressFamily == AddressFamily.InterNetwork
                ? bytes[0] is > 0 and < 224 && !(bytes[0] == 169 && bytes[1] == 254) && !bytes.All(b => b == 255)
                : address.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal && !address.IsIPv6Multicast);
    }

    public static bool Contains(LocalSubnet subnet, IPAddress candidate)
    {
        if (candidate.IsIPv4MappedToIPv6) candidate = candidate.MapToIPv4();
        var local = subnet.Address;
        if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
        if (!Usable(candidate) || local.AddressFamily != candidate.AddressFamily) return false;
        var a = local.GetAddressBytes(); var b = candidate.GetAddressBytes();
        int prefix = subnet.PrefixLength;
        if (prefix <= 0 || prefix > a.Length * 8) return false;
        int whole = prefix / 8, remainder = prefix % 8;
        if (!a.AsSpan(0, whole).SequenceEqual(b.AsSpan(0, whole))) return false;
        if (remainder != 0 && (a[whole] & (255 << (8 - remainder))) != (b[whole] & (255 << (8 - remainder)))) return false;
        // IPv4 subnet and broadcast addresses cannot identify a host (/31 and /32 are valid point-to-point routes).
        if (a.Length == 4 && prefix < 31)
        {
            uint hostMask = uint.MaxValue >> prefix;
            uint value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b) & hostMask;
            if (value == 0 || value == hostMask) return false;
        }
        return true;
    }

    public static IPAddress[] Candidates(IEnumerable<string> advertised, LocalSubnet[]? subnets = null)
    {
        var networks = subnets ?? Subnets();
        return advertised.Take(32).Select(s => IPAddress.TryParse(s, out var ip) ? ip : null)
            .OfType<IPAddress>().Where(ip => networks.Any(n => Contains(n, ip)))
            .Distinct().Take(4).ToArray();
    }

    public static LocalNetworkAddress[] Advertisements() => Subnets().Take(32)
        .Select(n => new LocalNetworkAddress(n.Address.ToString(), n.PrefixLength)).ToArray();

    public static IPAddress[] MutualCandidates(IEnumerable<LocalNetworkAddress> advertised, LocalSubnet[]? subnets = null)
    {
        var networks = subnets ?? Subnets();
        return advertised.Take(32).OfType<LocalNetworkAddress>().Where(n => IPAddress.TryParse(n.Address, out var ip) && networks.Any(local =>
            Contains(local, ip) && Contains(new LocalSubnet(ip, n.PrefixLength), local.Address)))
            .Select(n => IPAddress.Parse(n.Address)).Distinct().Take(4).ToArray();
    }

    public static bool IsLocalPeer(IPAddress? peer, LocalSubnet[]? subnets = null) => peer is not null &&
        (IPAddress.IsLoopback(peer) || Candidates([peer.ToString()], subnets).Length != 0);
}
