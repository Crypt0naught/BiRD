using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace BetterRemoteDesktop;

public sealed record LocalHostTarget(LocalNetworkAddress[] Networks, int Port, string Fingerprint);
public sealed record LocalHostStatus(string State, string? Address = null, long? Milliseconds = null)
{
    public bool Verified => State == "verified";
    public string Description => State switch
    {
        "verified" => $"LAN identity verified at {Address} · {Milliseconds} ms ping. Desktop connection has not been opened.",
        "reachable" => "LAN address answered ping; BiRD identity could not be verified.",
        "mismatch" => "LAN address answered, but its certificate does not match this machine. Local connection refused.",
        "unanswered" => "LAN ping unanswered. This does not prove the computer is offline; its firewall may block ping.",
        "proxy" => "Local probing is disabled while a proxy is configured.",
        "deferred" => "Local check queued behind the shared probe rate limit.",
        _ => "No advertised address on an active local subnet."
    };
}

public sealed class QuietLocalProbe
{
    public static QuietLocalProbe Shared { get; } = new();
    private sealed record Entry(LocalHostStatus Status, DateTimeOffset Until, int Failures);
    private readonly Dictionary<string, Entry> cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1);
    private readonly Func<IPAddress, CancellationToken, Task<long?>> ping;
    private readonly Func<IPAddress, int, string, CancellationToken, Task<bool>> identity;
    private readonly Func<DateTimeOffset> now;
    private readonly Func<LocalSubnet[]> networks;
    private readonly Func<bool> proxy;
    private string networkKey = "";
    private DateTimeOffset nextProbeAt;
    public QuietLocalProbe() : this(Ping, Identity, () => DateTimeOffset.UtcNow, LocalNetwork.Subnets,
        () => ProxyTransport.EnvironmentProxy() is not null) { }
    internal QuietLocalProbe(Func<IPAddress, CancellationToken, Task<long?>> ping,
        Func<IPAddress, int, string, CancellationToken, Task<bool>> identity, Func<DateTimeOffset> now,
        Func<LocalSubnet[]> networks, Func<bool> proxy)
    { this.ping = ping; this.identity = identity; this.now = now; this.networks = networks; this.proxy = proxy; }

    public async Task<LocalHostStatus> Check(LocalHostTarget? target, CancellationToken ct)
    {
        if (proxy()) return new("proxy");
        if (target is null || target.Networks is not { Length: > 0 and <= 32 } || target.Port is < 1 or > 65535 || !BrdUpdate.IsHash(target.Fingerprint)) return new("unavailable");
        await gate.WaitAsync(ct);
        try
        {
            var subnets = networks();
            string changed = string.Join(';', subnets.Select(n => n.Address + "/" + n.PrefixLength));
            if (changed != networkKey) { cache.Clear(); networkKey = changed; }
            var candidates = LocalNetwork.MutualCandidates(target.Networks, subnets);
            if (candidates.Length == 0) return new("unavailable");
            var entries = candidates.Select(ip => (Ip: ip, Key: $"{ip}|{target.Port}|{target.Fingerprint.ToUpperInvariant()}" )).ToArray();
            foreach (var item in entries)
                if (cache.TryGetValue(item.Key, out var found) && found.Until > now() && found.Status.Verified) return found.Status;
            // At most one advertised address per pass. Cached failures cause no packets.
            var selected = entries.FirstOrDefault(e => !cache.TryGetValue(e.Key, out var old) || old.Until <= now());
            if (selected.Ip is null) return entries.Select(e => cache[e.Key].Status).First();
            if (now() < nextProbeAt) return new("deferred");
            nextProbeAt = now().AddSeconds(1);
            cache.TryGetValue(selected.Key, out var previous);
            LocalHostStatus status;
            bool answered = false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                long? elapsed = await ping(selected.Ip, deadline.Token);
                answered = elapsed is not null;
                if (elapsed is null) status = new("unanswered", selected.Ip.ToString());
                else status = new(await identity(selected.Ip, target.Port, target.Fingerprint, deadline.Token) ? "verified" : "mismatch", selected.Ip.ToString(), elapsed);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or SocketException or AuthenticationException or OperationCanceledException or PingException)
            { status = new(answered ? "reachable" : "unanswered", selected.Ip.ToString()); }
            int failures = status.Verified ? 0 : Math.Min(6, (previous?.Failures ?? 0) + 1);
            var age = status.Verified ? TimeSpan.FromMinutes(5) : status.State == "mismatch" ? TimeSpan.FromMinutes(30) :
                TimeSpan.FromSeconds(Math.Min(60, 30 * Math.Pow(2, failures - 1)));
            if (cache.Count >= 512 && !cache.ContainsKey(selected.Key)) cache.Clear();
            cache[selected.Key] = new(status, now() + age, failures);
            return status;
        }
        finally { gate.Release(); }
    }

    // Active connection / route-migration probe: tries each mutual LAN candidate directly
    // over TLS (without letting Windows Firewall ICMP blocks abort direct LAN handoff).
    public async Task<LocalHostStatus> ProbeDirect(LocalHostTarget? target, CancellationToken ct)
    {
        if (proxy()) return new("proxy");
        if (target is null || target.Networks is not { Length: > 0 and <= 32 } || target.Port is < 1 or > 65535 || !BrdUpdate.IsHash(target.Fingerprint)) return new("unavailable");
        IPAddress[] candidates;
        string fp = target.Fingerprint.ToUpperInvariant();
        await gate.WaitAsync(ct);
        try
        {
            var subnets = networks();
            string changed = string.Join(';', subnets.Select(n => n.Address + "/" + n.PrefixLength));
            if (changed != networkKey) { cache.Clear(); networkKey = changed; }
            candidates = LocalNetwork.MutualCandidates(target.Networks, subnets);
            if (candidates.Length == 0) return new("unavailable");
            foreach (var ip in candidates)
            {
                string key = $"{ip}|{target.Port}|{fp}";
                if (cache.TryGetValue(key, out var found) && found.Until > now() && found.Status.Verified)
                    return found.Status;
            }
        }
        finally { gate.Release(); }

        LocalHostStatus last = new("unanswered");
        foreach (var ip in candidates)
        {
            ct.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(1500));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            LocalHostStatus status;
            try
            {
                bool matched = await identity(ip, target.Port, target.Fingerprint, deadline.Token);
                status = new(matched ? "verified" : "mismatch", ip.ToString(), sw.ElapsedMilliseconds);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or SocketException or AuthenticationException or OperationCanceledException)
            { status = new("unanswered", ip.ToString()); }

            string key = $"{ip}|{target.Port}|{fp}";
            await gate.WaitAsync(ct);
            try
            {
                var age = status.Verified ? TimeSpan.FromMinutes(5) : status.State == "mismatch" ? TimeSpan.FromMinutes(30) : TimeSpan.FromSeconds(15);
                if (cache.Count >= 512 && !cache.ContainsKey(key)) cache.Clear();
                cache[key] = new(status, now() + age, status.Verified ? 0 : 1);
            }
            finally { gate.Release(); }

            if (status.Verified) return status;
            last = status;
        }
        return last;
    }

    private static async Task<long?> Ping(IPAddress ip, CancellationToken ct)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(ip, TimeSpan.FromMilliseconds(350), new byte[8], cancellationToken: ct);
        return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
    }

    internal static async Task<bool> Identity(IPAddress ip, int port, string fingerprint, CancellationToken ct)
    {
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(ip, port, ct);
        bool mismatch = false;
        using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
        {
            mismatch = cert is null || !Wire.SecretEquals(cert.GetCertHashString(HashAlgorithmName.SHA256), fingerprint.ToUpperInvariant());
            return !mismatch;
        });
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            { TargetHost = "BetterRemoteDesktop", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, ct);
            return true;
        }
        catch (AuthenticationException) when (mismatch) { return false; }
        // No auth token, status request, viewer registration, capture or input is sent.
    }
}
