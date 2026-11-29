using System.Security.Cryptography;
using System.Text;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed class DeviceLoginRejected(int status, string message) : Exception(message)
{ internal int Status => status; }

// Only an existing authenticated account can approve. Passwords and source-session
// tokens never leave the approving computer. Pending requests expire on restart.
internal sealed class NestDeviceLogins(Func<DateTimeOffset>? clock = null)
{
    private const int MaxPendingPerSource = 4;
    sealed record Pending(string Id, byte[] SecretHash, string Code, string Name, DateTimeOffset Expires, string? Source, string? Owner = null);
    readonly Dictionary<string, Pending> pending = [];
    DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;
    void Prune() { foreach (var id in pending.Where(p => p.Value.Expires <= Now).Select(p => p.Key).ToArray()) pending.Remove(id); }
    internal NestDeviceLink Start(string? name, string? source = null)
    {
        Prune();
        if (!string.IsNullOrWhiteSpace(source))
            source = DeploymentTickets.NormalizeSource(source);
        if (name is null || name.Length is < 1 or > 80 || name.Any(char.IsControl)) throw new DeviceLoginRejected(400, "Supply a device display name.");
        if ((source is not null && pending.Values.Count(p => string.Equals(p.Source, source, StringComparison.OrdinalIgnoreCase)) >= MaxPendingPerSource) ||
            pending.Count >= 64)
            throw new DeviceLoginRejected(429, "Too many pending device sign-ins.");
        string id = Guid.NewGuid().ToString("N"), secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string code;
        do { code = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)); } while (pending.Values.Any(p => p.Code == code));
        var request = new Pending(id, SHA256.HashData(Encoding.UTF8.GetBytes(secret)), code, name, Now.AddMinutes(5), source);
        pending.Add(id, request);
        return new(id, secret, code, name, request.Expires, "pending");
    }
    internal NestDeviceLink Approve(string? code, string owner, string? expectedName)
    {
        Prune();
        Pending? request = null;
        if (!string.IsNullOrEmpty(code))
            foreach (var candidate in pending.Values)
                if (Wire.SecretEquals(candidate.Code, code)) request = candidate;
        if (request is null) throw new DeviceLoginRejected(404, "Device sign-in expired or code is invalid.");
        if (request.Name != expectedName) throw new DeviceLoginRejected(409, "Device name does not match the selected sign-in request.");
        if (request.Owner is not null && request.Owner != owner) throw new DeviceLoginRejected(409, "Device sign-in already approved by another account.");
        pending[request.Id] = request with { Owner = owner };
        return new(Code: request.Code, Name: request.Name, Expires: request.Expires, State: "approved");
    }
    internal string Claim(string? id, string? secret)
    {
        Prune();
        if (id is null || secret is null || secret.Length != 64 || !pending.TryGetValue(id, out var request) ||
            !CryptographicOperations.FixedTimeEquals(request.SecretHash, SHA256.HashData(Encoding.UTF8.GetBytes(secret))))
            throw new DeviceLoginRejected(401, "Device sign-in proof was not accepted.");
        if (request.Owner is null) throw new DeviceLoginRejected(409, "Device sign-in is awaiting approval.");
        pending.Remove(id); // Single-use, including uncertain response loss. Never retry into another account.
        CryptographicOperations.ZeroMemory(request.SecretHash);
        return request.Owner;
    }
    internal void Revoke(string owner)
    {
        foreach (var id in pending.Where(p => string.Equals(p.Value.Owner, owner, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToArray())
        {
            CryptographicOperations.ZeroMemory(pending[id].SecretHash);
            pending.Remove(id);
        }
    }
}
