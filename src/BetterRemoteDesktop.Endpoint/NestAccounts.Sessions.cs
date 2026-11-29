using System.Security.Cryptography;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private sealed record StoredSession(string TokenHash, string Username, DateTimeOffset Expires, string CredentialStamp,
        DateTimeOffset? AbsoluteExpires = null);
    private DateTimeOffset SessionNow => sessionClock?.Invoke() ?? DateTimeOffset.UtcNow;
    private static string CredentialStamp(Account account) => Convert.ToHexString(SHA256.HashData([.. account.Salt, .. account.Hash]));

    private void LoadSessions(StoredSession[]? saved)
    {
        if (saved is null) return; // Pre-continuity versions did not persist login sessions.
        if (saved.Length > MaxAccounts * 16 || saved.Any(s => s is null || s.TokenHash is not { Length: 64 } ||
            !s.TokenHash.All(Uri.IsHexDigit) || s.CredentialStamp is not { Length: 64 } || !s.CredentialStamp.All(Uri.IsHexDigit) ||
            !ValidUsername(s.Username)) || saved.Select(s => s.TokenHash).Distinct(StringComparer.Ordinal).Count() != saved.Length)
            throw new InvalidDataException("Stored Nest login sessions are invalid.");
        foreach (var group in saved.Where(s => s.Expires > SessionNow).GroupBy(s => s.Username, StringComparer.OrdinalIgnoreCase))
        {
            var account = accounts!.FirstOrDefault(a => SameName(a.Username, group.Key));
            if (account is not { Banned: false }) continue;
            foreach (var session in group.Where(s => s.CredentialStamp == CredentialStamp(account)).OrderByDescending(s => s.Expires).Take(16))
            {
                var absolute = session.AbsoluteExpires ?? session.Expires + (MaxSessionLength - SessionLength);
                var bounded = session.Expires <= absolute ? session.Expires : absolute;
                if (bounded > SessionNow) sessions.Add(session.TokenHash, new(session.Username, bounded, session.CredentialStamp, absolute));
            }
        }
    }

    private StoredSession[] SnapshotSessions(Account[] updated) => sessions.Where(pair => pair.Value.Expires > SessionNow &&
        updated.Any(a => !a.Banned && SameName(a.Username, pair.Value.Username) && CredentialStamp(a) == pair.Value.CredentialStamp))
        .Select(pair => new StoredSession(pair.Key, pair.Value.Username, pair.Value.Expires, pair.Value.CredentialStamp, pair.Value.AbsoluteExpires)).ToArray();

    private void ChangeSessions(Action change)
    {
        var before = sessions.ToArray();
        try { change(); Save(Accounts); }
        catch { sessions.Clear(); foreach (var pair in before) sessions.Add(pair.Key, pair.Value); throw; }
    }

    private (int, NestReply) ConnectionActivity(NestCommand command, Account account, string token)
    {
        // Clients send this only after a real authenticated machine connection,
        // never for inventory polls, TLS-only discovery, video channels or heartbeats.
        var profile = account.Profiles.FirstOrDefault(p => command.Id != Guid.Empty ? p.Id == command.Id :
            command.HostId is { Length: > 0 } && p.Endpoint.Cloud.Any(e => e.HostId == command.HostId));
        if (profile is null || !AccountMayUse(account, profile)) return Error(403, "This machine is not assigned to the signed-in account.");
        string key = TokenKey(token);
        var current = sessions[key];
        var candidate = SessionNow + SessionLength;
        var expires = candidate <= current.AbsoluteExpires ? candidate : current.AbsoluteExpires;
        if (expires > current.Expires)
            ChangeSessions(() => sessions[key] = current with { Expires = expires });
        else expires = current.Expires;
        return (200, new NestReply(SessionExpires: expires));
    }
}
