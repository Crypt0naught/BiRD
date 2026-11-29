using System.Net;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    // Called only while holding gate, for already authorized inventory replies.
    private LocalHostTarget? ReportedLocalTarget(string id)
    {
        if (findHost?.Invoke(id) is null || online?.Invoke(id) != true ||
            registeredHosts.FirstOrDefault(h => h.Id == id) is not { Pending: null } host || host.Kind == "runner" ||
            host.Target.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(host.Target.Host, out var ip) && IPAddress.IsLoopback(ip)) return null;
        var report = hostReports.GetValueOrDefault(id);
        if (DateTimeOffset.UtcNow - report.Seen >= TimeSpan.FromSeconds(20) || report.Report?.Networks is not { Length: > 0 } networks) return null;
        if (IPAddress.TryParse(host.Target.Host, out var bound)) networks = networks.Where(n => n.Address == bound.ToString()).ToArray();
        return networks.Length == 0 ? null : new(networks, host.Target.Port, host.Target.Fingerprint);
    }

    // Hints accompany only an already-authorized reply. They contain no grant or token.
    internal NestReply WithLocalHints(NestReply reply)
    {
        lock (gate)
        {
            return reply with
            {
                Inventory = reply.Inventory?.Select(m => m with { LocalTarget = m.Allowed && !m.ReviewRequired ? ReportedLocalTarget(m.Id) : null }).ToArray(),
                Profiles = reply.Profiles?.Select(p => p.Managed && p.Endpoint.Cloud is [var relay] && ReportedLocalTarget(relay.HostId) is { } local &&
                    Wire.SecretEquals(p.Endpoint.Fingerprint.ToUpperInvariant(), local.Fingerprint.ToUpperInvariant())
                    ? p with { Endpoint = p.Endpoint with { LocalNetworks = local.Networks } } : p).ToArray()
            };
        }
    }
}
