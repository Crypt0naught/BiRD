using System.Net;
using System.Security.Cryptography;

namespace BetterRemoteDesktop;

// Clean Host/Client WireGuard tunnel lifecycle over official signed WireGuardNT (wireguard.dll).
internal sealed class WireGuardTunnel : IDisposable
{
    private readonly WireGuardNtInterop interop;
    private readonly IntPtr adapter;
    private readonly ulong luid;
    private readonly string adapterName;
    private readonly ushort listenPort;
    private readonly string privatePool;
    private readonly IPAddress hostIp;
    private readonly byte[] privateKey;
    private readonly object gate = new();
    private Dictionary<string, WireGuardPeerSpec> appliedPeers;
    private bool disposed;

    private WireGuardTunnel(WireGuardNtInterop interop, IntPtr adapter, ulong luid,
        WireGuardInterfaceSpec spec, IPAddress hostIp, byte[] privateKey)
    {
        this.interop = interop;
        this.adapter = adapter;
        this.luid = luid;
        adapterName = spec.AdapterName;
        listenPort = spec.ListenPort;
        privatePool = spec.PrivatePool;
        this.hostIp = hostIp;
        this.privateKey = (byte[])privateKey.Clone();
        appliedPeers = spec.Peers.ToDictionary(p => p.PublicKey, StringComparer.Ordinal);
    }

    internal static WireGuardTunnel Start(WireGuardInterfaceSpec spec, ReadOnlySpan<byte> privateKey, string wireGuardDllPath)
    {
        WireGuardConfig.ValidateInterface(spec);
        var hostIp = WireGuardConfig.ParseHostIpv4InPool(spec.HostIpv4, spec.PrivatePool);
        var interop = new WireGuardNtInterop(wireGuardDllPath);
        IntPtr adapter = IntPtr.Zero;
        try
        {
            adapter = interop.OpenOrCreateAdapter(spec.AdapterName);
            ulong luid = interop.GetAdapterLuid(adapter);
            byte[] payload = WireGuardNtInterop.BuildConfigurationPayload(spec.ListenPort, privateKey, spec.Peers, replacePeers: true);
            try { interop.ApplyConfiguration(adapter, payload); }
            finally { CryptographicOperations.ZeroMemory(payload); }
            WireGuardNtInterop.AssignIpv4Address(luid, hostIp, prefixLength: 16);
            interop.SetAdapterUp(adapter, true);
            return new WireGuardTunnel(interop, adapter, luid, spec, hostIp, privateKey.ToArray());
        }
        catch
        {
            if (adapter != IntPtr.Zero)
            {
                try { interop.SetAdapterUp(adapter, false); } catch { }
                try { interop.CloseAdapter(adapter); } catch { }
            }
            interop.Dispose();
            throw;
        }
    }

    internal static bool SameKernelPeer(WireGuardPeerSpec a, WireGuardPeerSpec b) =>
        string.Equals(a.PublicKey, b.PublicKey, StringComparison.Ordinal) &&
        string.Equals(a.AllowedIpv4, b.AllowedIpv4, StringComparison.Ordinal) &&
        string.Equals(a.EndpointHost, b.EndpointHost, StringComparison.OrdinalIgnoreCase) &&
        a.EndpointPort == b.EndpointPort &&
        a.PersistentKeepaliveSeconds == b.PersistentKeepaliveSeconds &&
        a.PreferRelay == b.PreferRelay;

    internal static ((WireGuardPeerSpec Peer, bool IncludeEndpoint)[] Upserts, string[] Removals) DiffKernelPeers(
        IReadOnlyDictionary<string, WireGuardPeerSpec> current,
        WireGuardPeerSpec[] desired)
    {
        var desiredKeys = new HashSet<string>(desired.Length, StringComparer.Ordinal);
        var upserts = new List<(WireGuardPeerSpec Peer, bool IncludeEndpoint)>();
        foreach (var peer in desired)
        {
            desiredKeys.Add(peer.PublicKey);
            if (!current.TryGetValue(peer.PublicKey, out var existing))
            {
                upserts.Add((peer, IncludeEndpoint: peer.EndpointHost is not null));
            }
            else if (!SameKernelPeer(existing, peer))
            {
                bool endpointChanged = !string.Equals(existing.EndpointHost, peer.EndpointHost, StringComparison.OrdinalIgnoreCase) ||
                    existing.EndpointPort != peer.EndpointPort;
                upserts.Add((peer, IncludeEndpoint: endpointChanged && peer.EndpointHost is not null));
            }
        }
        var removals = current.Keys.Where(k => !desiredKeys.Contains(k)).ToArray();
        return (upserts.ToArray(), removals);
    }

    internal bool UpdatePeers(WireGuardPeerSpec[] peers)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var spec = new WireGuardInterfaceSpec(adapterName, listenPort, privatePool, hostIp.ToString(), peers);
            WireGuardConfig.ValidateInterface(spec);
            var (upserts, removals) = DiffKernelPeers(appliedPeers, peers);
            if (upserts.Length == 0 && removals.Length == 0)
                return false;
            byte[] payload = WireGuardNtInterop.BuildIncrementalPeersPayload(upserts, removals);
            try { interop.ApplyConfiguration(adapter, payload); }
            finally { CryptographicOperations.ZeroMemory(payload); }
            appliedPeers = peers.ToDictionary(p => p.PublicKey, StringComparer.Ordinal);
            return true;
        }
    }

    internal WireGuardStatusSnapshot ReadStatus()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            byte[] raw = interop.ReadConfiguration(adapter);
            var (port, pubKey, peers) = WireGuardNtInterop.ParseConfigurationPayload(raw);
            return new WireGuardStatusSnapshot(adapterName, port, pubKey, hostIp.ToString(), interop.GetRunningDriverVersion(), peers);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            CryptographicOperations.ZeroMemory(privateKey);
            try { interop.SetAdapterUp(adapter, false); } catch { }
            try { WireGuardNtInterop.RemoveIpv4Address(luid, hostIp); } catch { }
            try { interop.CloseAdapter(adapter); } catch { }
            interop.Dispose();
        }
    }
}
