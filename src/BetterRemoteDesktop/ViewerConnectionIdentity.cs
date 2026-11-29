namespace BetterRemoteDesktop;

public sealed partial class Viewer
{
    // Profile IDs and route choices can change without changing the machine.
    // These comparisons use existing identity metadata only; they open no wire.
    public bool ShowsMachine(Connection candidate)
    {
        bool commonNest = false;
        foreach (var left in connection.Cloud ?? [])
            foreach (var right in candidate.Cloud ?? [])
                if (left is not null && right is not null && SameNest(left.Url, right.Url))
                {
                    commonNest = true;
                    if (!string.IsNullOrWhiteSpace(left.HostId) && left.HostId == right.HostId) return true;
                }
        if (commonNest) return false;
        return connection.Fingerprint is { Length: 64 } fingerprint && fingerprint.All(Uri.IsHexDigit) &&
            string.Equals(fingerprint, candidate.Fingerprint, StringComparison.OrdinalIgnoreCase);
    }

    public bool ShowsNestHost(string? relay, string hostId) => relay is not null &&
        !string.IsNullOrWhiteSpace(hostId) && (connection.Cloud ?? []).Any(endpoint =>
            endpoint is not null && endpoint.HostId == hostId && SameNest(endpoint.Url, relay));

    private static bool SameNest(string left, string right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
        try { return NestProtocol.AccountUri(left) == NestProtocol.AccountUri(right); }
        catch (ArgumentException) { return false; }
    }
}
