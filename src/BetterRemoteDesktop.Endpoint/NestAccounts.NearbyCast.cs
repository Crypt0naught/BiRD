using System.Security.Cryptography;
using System.Text;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private const int MaxNearbyCastsPerAccount = 4;
    private readonly Dictionary<Guid, NearbyCast> nearbyCasts = [];
    private sealed class NearbyCast(string phone, string username, Guid receiver, byte[] receiverKey, string receiverKeyHash, string relay,
        string? deviceSender, DateTimeOffset now)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly string Phone = phone, Username = username, Relay = relay;
        internal readonly string? DeviceSender = deviceSender;
        internal readonly Guid Receiver = receiver;
        internal readonly byte[] ReceiverKey = receiverKey;
        internal readonly string ReceiverKeyHash = receiverKeyHash;
        internal readonly DateTimeOffset OfferExpires = now.AddSeconds(45);
        internal DateTimeOffset PhoneSeen = now, ReceiverSeen = now;
        internal string Host = "", Access = "";
        internal bool Accepted, Paused, PauseReady, RelayInvitation;
    }

    private (int, NestReply) NearbyCastPhone(NestCommand command, Account account, string session)
    {
        var now = SessionNow;
        foreach (var expired in nearbyCasts.Values.Where(cast => !NearbyCastCurrent(cast, now)).ToArray())
            nearbyCasts.Remove(expired.Id);
        var request = command.TvLink;
        var cast = nearbyCasts.Values.FirstOrDefault(cast => cast.Phone == session);
        if (command.Op == "tv-nearby-cast-start")
        {
            if (request?.Cast is not { Receiver: var receiver, Machine: { Length: > 0 and <= 128 } machine } || receiver == Guid.Empty)
                return Error(400, "Select a nearby TV and a desktop.");
            if (NearbyCastTarget(account, machine) is null)
                return Error(403, "This desktop needs a current Host grant on this Nest to cast.");
            if (cast is null)
            {
                if (command.RelayUrl is not { Length: > 0 and <= 512 } relay || !ValidCastRelay(relay) ||
                    !TryCastKey(request.Cast.ReceiverKey, out var key) || request.Cast.SenderKey == Guid.Empty)
                    return Error(400, "The TV's discovery information is invalid.");
                string keyHash = Convert.ToHexString(SHA256.HashData(key));
                if (nearbyCasts.Count >= MaxAccounts ||
                    nearbyCasts.Values.Count(other => SameName(other.Username, account.Username)) >= MaxNearbyCastsPerAccount ||
                    nearbyCasts.Values.Any(other => other.Receiver == receiver && other.ReceiverKeyHash == keyHash))
                    return Error(409, "This TV is already receiving a cast request.");
                string? deviceSender = request.Cast.SenderKey is { } senderKey
                    ? CastSender($"bird-tv-cast-device-v1\n{account.Username}\n{senderKey:D}") : null;
                cast = new(session, account.Username, receiver, key, keyHash, relay, deviceSender, now);
                nearbyCasts.Add(cast.Id, cast);
            }
            else if (request.Id != cast.Id || receiver != cast.Receiver || !cast.Accepted && machine != cast.Host)
                return Error(409, "Disconnect the current cast first.");
            if (cast.Host != machine)
            {
                cast.Host = machine;
                cast.Access = NewGuestKey(NestProtocol.PresentationKeyPrefix);
                cast.PauseReady = false;
            }
            if (cast.Paused != request.Cast.Paused) cast.PauseReady = false;
            cast.Paused = request.Cast.Paused;
            cast.PhoneSeen = now;
            return NearbyCastReply(cast, account);
        }
        if (cast is null || request?.Id != cast.Id) return NearbyCastReply(null, null);
        if (command.Op == "tv-nearby-cast-close")
        {
            nearbyCasts.Remove(cast.Id);
            return NearbyCastReply(null, null);
        }
        cast.PhoneSeen = now;
        if (command.Op == "tv-nearby-cast-deliver")
        {
            if (!cast.Accepted) cast.RelayInvitation = true;
            return NearbyCastReply(cast, account);
        }
        if (request.Cast is { } state && state.Machine == cast.Host && cast.Paused != state.Paused)
        {
            cast.Paused = state.Paused;
            cast.PauseReady = false;
        }
        return NearbyCastReply(cast, account);
    }

    private (int, NestReply) NearbyCastReceiverUnlocked(NestCommand command, string? proof)
    {
        var request = command.TvLink;
        if (proof is not { Length: >= 80 and <= 112 } || request is null)
            return (200, new NestReply(TvLink: new(State: "closed", Cast: new())));
        if (command.Op == "tv-nearby-cast-receiver-inbox")
        {
            if (request.Cast is not { Receiver: var receiver } || receiver == Guid.Empty)
                return (200, new NestReply(TvLink: new(State: "closed", Cast: new())));
            (Guid Id, byte[] Key)[] candidates;
            lock (gate)
            {
                var now = SessionNow;
                candidates = nearbyCasts.Values
                    .Where(c => c.Receiver == receiver && c.RelayInvitation && !c.Accepted && NearbyCastCurrent(c, now))
                    .Take(8)
                    .Select(c => (c.Id, c.ReceiverKey))
                    .ToArray();
            }
            string challenge = $"bird-tv-cast-inbox-v1\n{receiver:D}";
            Guid verifiedId = Guid.Empty;
            foreach (var candidate in candidates)
            {
                if (ValidCastProof(candidate.Key, proof, challenge)) { verifiedId = candidate.Id; break; }
            }
            if (verifiedId == Guid.Empty) return (200, new NestReply(TvLink: new(State: "closed", Cast: new())));
            lock (gate)
            {
                var now = SessionNow;
                if (!nearbyCasts.TryGetValue(verifiedId, out var invitation) || !invitation.RelayInvitation ||
                    invitation.Accepted || !NearbyCastCurrent(invitation, now))
                    return NearbyCastReply(null, null);
                return NearbyCastReply(invitation, FindAccount(invitation.Username), inbox: true);
            }
        }
        byte[]? receiverKey = null;
        string? castRelay = null;
        lock (gate)
        {
            var now = SessionNow;
            if (nearbyCasts.TryGetValue(request.Id, out var snap) && NearbyCastCurrent(snap, now))
            {
                receiverKey = snap.ReceiverKey;
                castRelay = snap.Relay;
            }
        }
        if (receiverKey is null || castRelay is null ||
            !ValidCastProof(receiverKey, proof, $"bird-tv-cast-v1\n{request.Id:D}\n{castRelay}"))
            return (200, new NestReply(TvLink: new(State: "closed", Cast: new())));
        lock (gate)
        {
            var now = SessionNow;
            if (!nearbyCasts.TryGetValue(request.Id, out var cast) || !NearbyCastCurrent(cast, now))
                return NearbyCastReply(null, null);
            if (command.Op == "tv-nearby-cast-receiver-close" ||
                command.Op == "tv-nearby-cast-receiver-reply" && request.Cast?.Accept != true)
            {
                nearbyCasts.Remove(cast.Id);
                return NearbyCastReply(null, null);
            }
            if (command.Op == "tv-nearby-cast-receiver-reply") cast.Accepted = true;
            cast.ReceiverSeen = now;
            if (cast.Accepted && request.Cast?.Machine == cast.Host)
                cast.PauseReady = cast.Paused && request.Cast.PauseReady;
            return NearbyCastReply(cast, FindAccount(cast.Username), receiver: true);
        }
    }

    private Guid? NearbyCastGrant(string host, string? access)
    {
        var cast = nearbyCasts.Values.FirstOrDefault(cast =>
            cast.Accepted && cast.Host == host && Wire.SecretEquals(access, cast.Access));
        return cast is not null && NearbyCastCurrent(cast, SessionNow) ? cast.Id : null;
    }

    private bool NearbyCastCurrent(NearbyCast cast, DateTimeOffset now) =>
        now - cast.PhoneSeen < TimeSpan.FromSeconds(15) &&
        (cast.Accepted ? now - cast.ReceiverSeen < TimeSpan.FromSeconds(15) : now < cast.OfferExpires) &&
        sessions.TryGetValue(cast.Phone, out var session) && session.Expires > now && SameName(session.Username, cast.Username) &&
        FindAccount(cast.Username) is { Banned: false, MustChange: false } account &&
        session.CredentialStamp == CredentialStamp(account) && NearbyCastTarget(account, cast.Host) is not null;

    private (Enrollment Host, BirdSeedTarget Target)? NearbyCastTarget(Account account, string host)
    {
        if (!TvLinkCanView(account, host) || !account.Profiles.Any(p => p.Managed && p.Endpoint.Cloud.Any(c => c.HostId == host)) ||
            findHost?.Invoke(host) is not { PreviewUntil: null } enrollment ||
            registeredHosts.FirstOrDefault(r => r.Id == host && r.Pending is null && r.Kind != "runner") is not { } registration)
            return null;
        return (enrollment, registration.Target);
    }

    private (int, NestReply) NearbyCastReply(NearbyCast? cast, Account? account, bool receiver = false, bool inbox = false)
    {
        if (cast is null || account is null || NearbyCastTarget(account, cast.Host) is not { } target)
            return (200, new NestReply(TvLink: new(State: "closed", Cast: new())));
        Connection? endpoint = null;
        if (receiver && cast.Accepted)
            endpoint = GuestProfile(new GuestSeed(cast.Id, cast.Host, target.Target, SessionNow, "presentation", cast.Access), target.Host).Endpoint;
        string? sessionSender = receiver ? CastSender($"bird-tv-cast-sender-v1\n{cast.Phone}") : null;
        return (200, new NestReply(TvLink: new(cast.Id, State: cast.Accepted ? "linked" : "pending",
            Machines: cast.Accepted ? [cast.Host] : [], Active: cast.Accepted ? cast.Host : "",
            Cast: new(cast.Receiver, target.Host.Name, cast.Host, Paused: cast.Paused, PauseReady: cast.PauseReady,
                Endpoint: endpoint, Sender: receiver ? cast.DeviceSender ?? sessionSender : null,
                InviteRelay: inbox ? cast.Relay : null, SessionSender: cast.DeviceSender is null ? null : sessionSender))));
    }

    private static string CastSender(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool ValidCastRelay(string relay)
    {
        try { return relay.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) && NestProtocol.AccountUri(relay).Scheme == "https"; }
        catch (ArgumentException) { return false; }
    }

    private static bool TryCastKey(string? encoded, out byte[] key)
    {
        key = [];
        if (encoded is not { Length: >= 100 and <= 160 }) return false;
        try
        {
            using var verifier = ECDsa.Create();
            key = Convert.FromBase64String(encoded);
            verifier.ImportSubjectPublicKeyInfo(key, out int consumed);
            return consumed == key.Length && verifier.KeySize == 256;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }

    private static bool ValidCastProof(byte[] receiverKey, string? proof, string challenge)
    {
        if (proof is not { Length: >= 80 and <= 112 }) return false;
        try
        {
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(receiverKey, out _);
            byte[] message = Encoding.UTF8.GetBytes(challenge);
            return verifier.VerifyData(message, Convert.FromBase64String(proof), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }
}
