using System.Security.Cryptography;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private const int MaxTvLinkMachines = 32;
    private const int MaxTvPerAccount = 8;
    private readonly Dictionary<Guid, TvPresentation> tvPresentations = new();
    private readonly Dictionary<string, TvReceiver> tvReceivers = new(StringComparer.Ordinal);
    private sealed record TvReceiver(Guid Id, string Owner, string Name, DateTimeOffset Seen);

    private sealed class TvPresentation(string owner, string tv, string? code, DateTimeOffset now)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly string Owner = owner;
        internal readonly string Tv = tv;
        internal string? Code = code;
        internal string? JoinedCodeHash;
        internal string? Phone;
        internal readonly DateTimeOffset OfferExpires = now.AddMinutes(2);
        internal DateTimeOffset TvSeen = now, PhoneSeen = now;
        internal string[] Machines = [];
        internal string Active = "";
        internal Guid Receiver;
        internal string? CastMachine;
        internal bool CastAccepted;
        internal bool CastPaused, CastPauseReady;
    }

    // Called under the account-store lock after authenticating the existing Nest session.
    private (int, NestReply) TvLink(string op, NestTvLink? request, Account account, string session)
    {
        var now = SessionNow;
        var stamp = CredentialStamp(account);
        foreach (var stale in tvPresentations.Values.Where(link => link.CastMachine is not null
            ? now - link.TvSeen >= TimeSpan.FromSeconds(15) || now - link.PhoneSeen >= TimeSpan.FromSeconds(15) ||
                !link.CastAccepted && now >= link.OfferExpires || !TvSessionCurrent(link.Tv, link.Owner, now) ||
                !TvSessionCurrent(link.Phone!, link.Owner, now)
            : link.Phone is null
            ? link.OfferExpires <= now || now - link.TvSeen >= TimeSpan.FromSeconds(20) || !TvSessionCurrent(link.Tv, link.Owner, now)
            : now - link.TvSeen >= TimeSpan.FromSeconds(20) || now - link.PhoneSeen >= TimeSpan.FromSeconds(20) ||
                !TvSessionCurrent(link.Tv, link.Owner, now) || !TvSessionCurrent(link.Phone, link.Owner, now)).ToArray())
            tvPresentations.Remove(stale.Id);

        var own = tvPresentations.Values.FirstOrDefault(link => link.Tv == session || link.Phone == session);
        if (op.StartsWith("tv-cast-", StringComparison.Ordinal))
        {
            foreach (var entry in tvReceivers.Where(entry => now - entry.Value.Seen >= TimeSpan.FromSeconds(15) ||
                !TvSessionCurrent(entry.Key, entry.Value.Owner, now)).ToArray()) tvReceivers.Remove(entry.Key);
            if (op == "tv-cast-ready")
            {
                if (request?.Cast?.Name is not { Length: >= 1 and <= 80 } label || label.Any(char.IsControl) ||
                    string.IsNullOrWhiteSpace(label)) return Error(400, "Invalid TV name.");
                if (!tvReceivers.TryGetValue(session, out var receiver))
                {
                    if (tvReceivers.Count >= MaxAccounts ||
                        tvReceivers.Values.Count(r => SameName(r.Owner, account.Username)) >= MaxTvPerAccount)
                        return Error(429, "Too many TVs are available.");
                    receiver = new(Guid.NewGuid(), account.Username, label, now);
                }
                tvReceivers[session] = receiver with { Name = label, Seen = now };
                if (own is { CastMachine: not null } && own.Tv == session)
                {
                    own.TvSeen = now;
                    if (own.Id == request.Id && request.Cast?.Machine == own.CastMachine)
                        own.CastPauseReady = own.CastPaused && request.Cast.PauseReady;
                    return CastReply(own);
                }
                return CastReply(null);
            }
            if (op == "tv-cast-away")
            {
                tvReceivers.Remove(session);
                if (own is { CastMachine: not null } && own.Tv == session) tvPresentations.Remove(own.Id);
                return CastReply(null);
            }
            if (op == "tv-cast-list")
            {
                if (own is { CastMachine: not null } && own.Phone == session)
                {
                    own.PhoneSeen = now;
                    if (own.Id == request?.Id && request.Cast?.Machine == own.CastMachine && own.CastPaused != request.Cast.Paused)
                    {
                        own.CastPaused = request.Cast.Paused;
                        own.CastPauseReady = false;
                    }
                }
                var targets = own is null
                    ? tvReceivers.Where(entry => entry.Key != session && SameName(entry.Value.Owner, account.Username) &&
                        !tvPresentations.Values.Any(link => link.Tv == entry.Key || link.Phone == entry.Key))
                        .Select(entry => entry.Value)
                    : own is { CastMachine: not null } && own.Phone == session && tvReceivers.TryGetValue(own.Tv, out var target)
                        ? [target] : Enumerable.Empty<TvReceiver>();
                return CastReply(own?.Phone == session ? own : null, targets.OrderBy(receiver => receiver.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(receiver => receiver.Id).Take(32).Select(receiver => new NestTvReceiver(receiver.Id, receiver.Name)).ToArray());
            }
            if (op == "tv-cast-start")
            {
                if (request?.Cast is not { Receiver: var id, Machine: { Length: >= 1 and <= 128 } machine } ||
                    machine.Any(char.IsControl)) return Error(400, "Choose an available TV and desktop.");
                if (!TvLinkCanView(account, machine)) return Error(403, "This desktop cannot be cast with this Nest account.");
                if (own is { CastMachine: not null } && own.Phone == session && own.Receiver == id)
                {
                    if (!own.CastAccepted && own.CastMachine != machine) return Error(409, "Wait for the TV to answer the current request.");
                    if (own.CastMachine != machine) own.CastPauseReady = false;
                    own.CastPaused = request.Cast.Paused;
                    own.CastMachine = own.Active = machine;
                    own.Machines = [machine];
                    own.PhoneSeen = now;
                    return CastReply(own);
                }
                if (own is not null) return Error(409, "Disconnect the current TV link first.");
                var destination = tvReceivers.FirstOrDefault(entry => entry.Key != session &&
                    entry.Value.Id == id && SameName(entry.Value.Owner, account.Username));
                if (destination.Value is null || tvPresentations.Values.Any(link => link.Tv == destination.Key || link.Phone == destination.Key))
                    return Error(404, "That TV is no longer available.");
                if (tvPresentations.Count >= MaxAccounts ||
                    tvPresentations.Values.Count(l => SameName(l.Owner, account.Username)) >= MaxTvPerAccount)
                    return Error(429, "Too many TVs are linking. Try again shortly.");
                own = new(account.Username, destination.Key, null, now)
                {
                    Phone = session, Receiver = id, CastMachine = machine, Machines = [machine], Active = machine, CastPaused = request.Cast.Paused
                };
                tvPresentations.Add(own.Id, own);
                return CastReply(own);
            }
            if (own is not { CastMachine: not null } || own.Id != request?.Id) return CastReply(null);
            if (op == "tv-cast-reply")
            {
                if (own.Tv != session) return Error(403, "Only the selected TV can answer this request.");
                if (request.Cast?.Accept != true || !TvLinkCanView(account, own.CastMachine))
                {
                    tvPresentations.Remove(own.Id);
                    return CastReply(null);
                }
                own.CastAccepted = true;
                own.TvSeen = now;
                return CastReply(own);
            }
            tvPresentations.Remove(own.Id);
            return CastReply(null);
        }
        if (own is { CastMachine: not null }) return Error(409, "Disconnect the cast first.");
        if (op == "tv-link-offer")
        {
            if (own is not null)
                return own.Tv == session ? Reply(own) : Error(409, "This device is already linked as a phone.");
            if (tvPresentations.Count >= MaxAccounts ||
                tvPresentations.Values.Count(l => SameName(l.Owner, account.Username)) >= MaxTvPerAccount)
                return Error(429, "Too many TVs are linking. Try again shortly.");
            string code;
            do { code = string.Concat(Enumerable.Range(0, 8).Select(_ => NestProtocol.BirdSeedAlphabet[RandomNumberGenerator.GetInt32(NestProtocol.BirdSeedAlphabet.Length)])); }
            while (tvPresentations.Values.Any(link => link.Code == code));
            own = new(account.Username, session, code, now);
            tvPresentations.Add(own.Id, own);
            return Reply(own);
        }
        if (op == "tv-link-join")
        {
            if (request?.Code is not { Length: 8 } code || !code.All(NestProtocol.BirdSeedAlphabet.Contains))
                return Error(400, "Enter the eight characters shown on the TV.");
            if (own is not null)
                return own.Phone == session && Wire.SecretEquals(own.JoinedCodeHash, TokenKey(code)) ? Reply(own) :
                    Error(409, "This device is already linked. Disconnect it or wait for its previous link to expire.");
            var offer = tvPresentations.Values.FirstOrDefault(link => link.Phone is null && SameName(link.Owner, account.Username) &&
                link.Tv != session && Wire.SecretEquals(link.Code, code));
            if (offer is null) return Error(404, "The TV code is unavailable. Open Link a phone on the TV and use its current code.");
            offer.Code = null;
            offer.JoinedCodeHash = TokenKey(code);
            offer.Phone = session;
            offer.PhoneSeen = offer.TvSeen = now;
            return Reply(offer);
        }

        if (own is null || request is null || own.Id != request.Id)
            return (200, new NestReply(TvLink: new(State: "closed")));
        if (op == "tv-link-close")
        {
            tvPresentations.Remove(own.Id);
            return (200, new NestReply(TvLink: new(State: "closed")));
        }
        if (op == "tv-link-update")
        {
            if (own.Phone != session) return Error(403, "Only the linked phone can select desktops.");
            if (request.Machines is not { Length: <= MaxTvLinkMachines } ids ||
                ids.Any(id => id is not { Length: >= 1 and <= 128 } || id.Any(char.IsControl)) ||
                ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
                request.Active is null || (request.Active.Length > 0 && !ids.Contains(request.Active, StringComparer.Ordinal)))
                return Error(400, "Invalid TV desktop selection.");
            own.Machines = ids;
            own.Active = request.Active;
        }
        if (own.Tv == session) own.TvSeen = now;
        else own.PhoneSeen = now;
        return Reply(own);

        bool TvSessionCurrent(string key, string owner, DateTimeOffset time) =>
            sessions.TryGetValue(key, out var login) && login.Expires > time && SameName(login.Username, owner) &&
            (SameName(account.Username, owner) ? stamp : FindAccount(owner) is { Banned: false, MustChange: false } linked
                ? CredentialStamp(linked) : null) == login.CredentialStamp;

        (int, NestReply) Reply(TvPresentation link)
        {
            if (link.Phone is null) return (200, new NestReply(TvLink: new(link.Id, link.Code, "waiting")));
            string[] allowed = link.Machines.Where(id => TvLinkCanView(account, id)).ToArray();
            string active = allowed.Contains(link.Active, StringComparer.Ordinal) ? link.Active : allowed.FirstOrDefault() ?? "";
            return (200, new NestReply(TvLink: new(link.Id, State: "linked", Machines: allowed, Active: active)));
        }

        (int, NestReply) CastReply(TvPresentation? cast, NestTvReceiver[]? targets = null)
        {
            if (cast?.CastMachine is not { } machine) return (200, new NestReply(TvLink: new(State: "closed", Cast: new(Targets: targets))));
            var allowed = TvLinkCanView(account, machine);
            if (!allowed)
            {
                tvPresentations.Remove(cast.Id);
                return (200, new NestReply(TvLink: new(State: "closed", Cast: new(Targets: targets))));
            }
            var name = account.Profiles.FirstOrDefault(p => (p.Endpoint.Cloud.FirstOrDefault()?.HostId ?? p.Id.ToString()) == machine)?.Name ?? machine;
            return (200, new NestReply(TvLink: new(cast.Id, State: cast.CastAccepted ? "linked" : "pending",
                Machines: cast.CastAccepted ? [machine] : [], Active: cast.CastAccepted ? machine : "",
                Cast: new(cast.Receiver, name, machine, Targets: targets, Paused: cast.CastPaused, PauseReady: cast.CastPauseReady))));
        }
    }

    private bool TvLinkCanView(Account account, string id)
    {
        var profile = account.Profiles.FirstOrDefault(p => (p.Endpoint.Cloud.FirstOrDefault()?.HostId ?? p.Id.ToString()) == id);
        if (profile is null || !AccountMayUse(account, profile)) return false;
        if (!profile.Managed) return true;
        var host = findHost?.Invoke(id);
        return host is { PreviewUntil: null } && (account.Role == "Admin" || HasHostAssignment(account, host)) &&
            registeredHosts.Any(registered => registered.Id == id && registered.Pending is null && registered.Kind != "runner");
    }
}
