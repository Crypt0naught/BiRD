using System.Security.Cryptography;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private sealed record GuestSeed(Guid Id, string HostId, BirdSeedTarget Target, DateTimeOffset Since, string Mode,
        string Access, string? ClaimHash = null, DateTimeOffset? Expires = null);
    private GuestSeed[] guestSeeds = [];

    private static string? SeedCodeHash(string? value)
    {
        var code = value?.Trim().ToUpperInvariant();
        return code is { Length: 12 } && code.All(NestProtocol.BirdSeedAlphabet.Contains) ? TokenKey(code) : null;
    }

    private string NewSeedCode()
    {
        _ = Accounts;
        while (true)
        {
            var code = RandomNumberGenerator.GetString(NestProtocol.BirdSeedAlphabet, 12);
            string hash = TokenKey(code);
            if (!seeds.ContainsKey(hash) && FindPresentation(hash) is null) return code;
        }
    }

    private GuestSeed? FindPresentation(string hash)
    {
        _ = Accounts;
        return guestSeeds.FirstOrDefault(s => s.ClaimHash is not null && Wire.SecretEquals(s.ClaimHash, hash));
    }

    private (int, NestReply) IssuePresentation(Enrollment host, BirdSeedTarget? target)
    {
        if (target is null || !NestProtocol.ValidSeedTarget(target))
            return Error(400, "Supply the host address, port and certificate fingerprint.");
        if (!CanIssueGuestSeed(host)) return Error(409, "Guest Seeds require a desktop or Windows service host.");
        var now = DateTimeOffset.UtcNow;
        var active = ActiveGuestSeeds(now);
        if (active.Length >= 1024) return Error(409, "Nest has reached its guest access limit.");
        string code = NewSeedCode();
        var presentation = new GuestSeed(Guid.NewGuid(), host.Id, target, now, "presentation",
            NewGuestKey(NestProtocol.PresentationKeyPrefix), ClaimHash: TokenKey(code));
        if (!NestProtocol.ValidProfile(GuestProfile(presentation, host)))
            return Error(400, "The host's Nest connection details are invalid.");
        Save(Accounts, updatedGuestSeeds: [.. active, presentation]);
        return (200, new NestReply(Seed: new BirdSeed(code, null, "presentation")));
    }

    private (int, NestReply) IssueCodexSeed(Enrollment host, BirdSeedTarget? target) =>
        !IsAgenticEnabled ? Error(403, AgenticDisabledMessage) :
        host.NotForCodex ? Error(403, "This machine is marked Not For Agentic.") :
        CanIssueGuestSeed(host) ? CreateSeed(host, target, codex: true)
            : Error(409, "Guest Seeds require a desktop or Windows service host.");

    private bool CanIssueGuestSeed(Enrollment host)
    {
        _ = Accounts;
        return !registeredHosts.Any(r => r.Id == host.Id && r.Kind == "runner");
    }

    private GuestSeed[] ActiveGuestSeeds(DateTimeOffset now) =>
        guestSeeds.Where(s => s.Expires is null || s.Expires > now).ToArray();

    private (int, NestReply) RedeemGuest(string? code)
    {
        if (SeedCodeHash(code) is not { } hash) return Error(400, "Enter the 12-character Bird Seed code.");
        if (FindPresentation(hash) is { } presentation && findHost?.Invoke(presentation.HostId) is { } presenter)
            return GuestReply(GuestProfile(presentation, presenter));

        var now = DateTimeOffset.UtcNow;
        if (!IsAgenticEnabled || !seeds.TryGetValue(hash, out var seed) || !seed.Codex || seed.Expires <= now ||
            findHost?.Invoke(seed.HostId) is not { NotForCodex: false } host || !CanIssueGuestSeed(host))
            return Error(404, "This Agentic or Presentation Seed is invalid, expired, or already used.");
        var active = ActiveGuestSeeds(now);
        if (active.Length >= 1024) return Error(409, "Nest has reached its guest access limit.");
        var guest = new GuestSeed(seed.Id, seed.HostId, seed.Target, now, "codex", NewGuestKey(NestProtocol.CodexKeyPrefix),
            Expires: now.AddMinutes(NestProtocol.CodexAccessMinutes));
        var profile = GuestProfile(guest, host);
        if (!NestProtocol.ValidProfile(profile)) return Error(400, "The host's Nest connection details are invalid.");
        Save(Accounts, updatedGuestSeeds: [.. active, guest]);
        seeds.Remove(hash);
        return GuestReply(profile);
    }

    private (int, NestReply) SavePresentation(Account account, GuestSeed seed, Enrollment host)
    {
        if (NestProtocol.IsAgenticRole(account.Role) && host.NotForCodex) return Error(403, "This machine is marked Not For Agentic.");
        var profile = GuestProfile(seed, host);
        if (account.Profiles.FirstOrDefault(p => p.Id == seed.Id) is { } existing)
            return existing.Endpoint.Token == seed.Access ? GuestReply(existing)
                : Error(409, "A saved connection already uses this identifier.");
        if (account.Profiles.Length >= NestProtocol.MaxProfiles) return Error(409, "Nest has reached its saved host limit.");
        if (!NestProtocol.ValidProfile(profile)) return Error(400, "The host's Nest connection details are invalid.");
        Replace(account, account with { Profiles = [.. account.Profiles, profile] });
        return GuestReply(profile);
    }

    private NestProfile GuestProfile(GuestSeed seed, Enrollment host)
    {
        var target = seed.Target;
        return new NestProfile(seed.Id, host.Name, new Connection(target.Host, target.Port, target.Fingerprint, seed.Access)
        {
            Cloud = [new CloudEndpoint("Nest", GuestRelay(host), host.Id, seed.Access)], Route = "cloud"
        }, Version: 1, Managed: true);
    }

    private string GuestRelay(Enrollment host) =>
        host.RelayUrl ?? registeredHosts.FirstOrDefault(r => r.Id == host.Id)?.RelayUrl ?? NestProtocol.DefaultRelay;

    private static (int, NestReply) GuestReply(NestProfile profile) => (200, new NestReply(Profiles: [profile]));
    private static string NewGuestKey(string prefix) => prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
