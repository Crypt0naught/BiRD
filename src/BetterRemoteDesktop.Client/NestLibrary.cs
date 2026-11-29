using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop.Client;

internal sealed class NestRequestException(HttpStatusCode status, string message, NestReply? reply = null) : IOException(message)
{
    internal HttpStatusCode Status { get; } = status;
    internal NestReply? Reply { get; } = reply;
}

internal sealed partial class NestLibrary
{
    private const int MaxLocalBytes = NestSavedAccount.MaximumBytes;
    private readonly string directory;
    private readonly string pointer;
    private readonly string relayCatalog;
    private readonly SemaphoreSlim gate = new(1);
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(6),
        MaxResponseContentBufferSize = NestProtocol.MaxResponseBytes
    };
    private NestSavedAccount? state;
    internal string? Warning { get; private set; }
    internal string? Relay => Volatile.Read(ref state)?.Relay;
    internal NestLogin? Login => state?.Login;
    internal bool AgenticEnabled { get; private set; } = true;
    internal bool HasPending => state is { Pending.Length: > 0 };

    internal NestLibrary(string directory)
    {
        this.directory = directory;
        pointer = Path.Combine(directory, "last.bin");
        relayCatalog = Path.Combine(directory, "relays.bin");
        try
        {
            state = NestSavedAccount.ReadCurrent(directory); // Nest decides whether a cached expiry is stale.
        }
        catch (Exception ex) when (IsStorageError(ex)) { Warning = "Could not restore the saved Nest sign-in."; }
    }

    internal NestRelayEntry[] SavedRelays()
    {
        var saved = PrivateNestFile.Read<NestRelayEntry[]>(relayCatalog, 256 * 1024) ?? [];
        return saved.OfType<NestRelayEntry>().Select(entry => NestRelayEntry.FromAddress(entry.Name, entry.Url)).ToArray();
    }

    internal void SaveRelay(NestRelayEntry relay)
    {
        if (!Directory.Exists(directory)) Identity.ProtectDirectory(directory);
        using var catalogLock = File.Open(relayCatalog + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var others = SavedRelays().Where(item => item.Url != relay.Url).ToArray();
        if (others.Length >= 64) throw new InvalidOperationException("The saved relay limit has been reached.");
        PrivateNestFile.Write(relayCatalog, new[] { relay }.Concat(others).ToArray(), 256 * 1024);
    }

    internal async Task<bool> TestRelay(string relay, CancellationToken ct)
    {
        try { await Send(NestProtocol.AccountUri(relay), null, new NestCommand("list"), ct); return true; }
        catch (NestRequestException ex) when (ex.Status == HttpStatusCode.Unauthorized && ex.Message == "Sign in to Nest again.") { return true; }
        catch (Exception ex) when (IsNetworkError(ex) || ex is JsonException) { return false; }
    }

    internal NestProfile[] Profiles
    {
        get
        {
            if (state is not { Login: { MustChange: false } } current) return [];
            var result = current.Profiles;
            foreach (var command in current.Pending) result = Apply(result, command);
            return result;
        }
    }

    internal async Task SignIn(string relay, string username, string password, bool create, CancellationToken ct, string? totpCode = null)
    {
        relay = new Uri(relay.Trim(), UriKind.Absolute).AbsoluteUri;
        var uri = NestProtocol.AccountUri(relay);
        await gate.WaitAsync(ct);
        try
        {
            var reply = await Send(uri, null, new NestCommand(create ? "register" : "login", username, password, TotpCode: totpCode), ct);
            await CompleteLoginAsync(relay, reply, ct);
        }
        finally { gate.Release(); }
    }

    internal async Task<NestAuthMethodsReply?> AuthMethods(string relay, CancellationToken ct)
    {
        try
        {
            relay = new Uri(relay.Trim(), UriKind.Absolute).AbsoluteUri;
            var reply = await Send(NestProtocol.AccountUri(relay), null, new NestCommand("auth-methods"), ct);
            return reply.AuthMethods;
        }
        catch { return null; }
    }

    internal async Task<NestOidcLink> StartOidcSignIn(string relay, CancellationToken ct)
    {
        relay = new Uri(relay.Trim(), UriKind.Absolute).AbsoluteUri;
        var reply = await Send(NestProtocol.AccountUri(relay), null, new NestCommand("oidc-login-start"), ct);
        return reply.OidcLink ?? throw new IOException("Nest did not return an SSO login link.");
    }

    internal async Task<bool> PollOidcSignIn(string relay, NestOidcLink link, CancellationToken ct)
    {
        relay = new Uri(relay.Trim(), UriKind.Absolute).AbsoluteUri;
        var uri = NestProtocol.AccountUri(relay);
        var reply = await Send(uri, null, new NestCommand("oidc-login-claim", OidcLink: new NestOidcLink(Id: link.Id, Secret: link.Secret)), ct);
        if (reply.Login is null) return false;
        await gate.WaitAsync(ct);
        try { await CompleteLoginAsync(relay, reply, ct); return true; }
        finally { gate.Release(); }
    }

    internal async Task<NestMfaReply> MfaCommand(string op, CancellationToken ct, string? code = null)
    {
        await gate.WaitAsync(ct);
        try
        {
            var current = state ?? throw new InvalidOperationException("Sign in to Nest first.");
            var reply = await Send(NestProtocol.AccountUri(current.Relay), current.Login, new NestCommand(op, TotpCode: code), ct);
            return reply.Mfa ?? throw new IOException("Nest did not return MFA status.");
        }
        finally { gate.Release(); }
    }

    private async Task CompleteLoginAsync(string relay, NestReply reply, CancellationToken ct)
    {
        var login = reply.Login ?? throw new IOException("Nest did not return a sign-in session.");
        AgenticEnabled = reply.AgenticEnabled ?? true;
        await NestUpdateTrust.Bootstrap(relay, ct);
        var existing = PrivateNestFile.Read<NestSavedAccount>(StatePath(relay, login.Username), MaxLocalBytes);
        if (existing is not null && (existing.Relay != relay || !string.Equals(existing.Username, login.Username, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved Nest account does not match.");
        var next = new NestSavedAccount(relay, login.Username, login, [], existing?.Pending ?? []);
        if (!login.MustChange) Remember(next);
        state = next;
        Warning = null;
    }

    internal async Task ChangePassword(string password, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var current = state ?? throw new InvalidOperationException("Sign in to Nest first.");
            var reply = await Send(NestProtocol.AccountUri(current.Relay), current.Login,
                new NestCommand("password", Password: password), ct);
            var login = reply.Login ?? throw new IOException("Nest did not return the new session.");
            var next = current with { Login = login };
            Remember(next);
            state = next;
        }
        finally { gate.Release(); }
    }

    internal async Task SignOut(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (state is not { } current) return;
            File.Delete(pointer);
            state = null;
            Warning = null;
            if (current.Login is not { MustChange: true }) Persist(current with { Login = null, Profiles = [] });
            try { await Send(NestProtocol.AccountUri(current.Relay), current.Login, new NestCommand("logout"), ct); }
            catch (NestRequestException ex) when (ex.Status == HttpStatusCode.Unauthorized) { /* Already invalid at Nest. */ }
            catch (Exception ex) when (IsNetworkError(ex))
            { Warning = "Signed out on this PC. Nest could not confirm server-side logout while unavailable."; }
        }
        finally { gate.Release(); }
    }

    internal async Task Queue(NestCommand command, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (state is not { Login: { MustChange: false } } current) throw new InvalidOperationException("Sign in to Nest first.");
            if (current.Pending.Length >= 256) throw new InvalidOperationException("Sync the pending Nest changes before adding more.");
            if (command.Op == "add" && Profiles.Length >= NestProtocol.MaxProfiles) throw new InvalidOperationException("The saved host limit has been reached.");
            var next = current with { Pending = [.. current.Pending, command] };
            Persist(next);
            state = next;
        }
        finally { gate.Release(); }
    }

    internal async Task Update(NestProfile profile, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var current = state ?? throw new InvalidOperationException("Sign in to Nest first.");
            if (profile.Version <= 0) throw new InvalidOperationException("Sync this connection to Nest before changing it.");
            await Send(NestProtocol.AccountUri(current.Relay), current.Login, new NestCommand("update", Profile: profile), ct);
            var updated = profile with { Version = profile.Version + 1 };
            var next = current with { Profiles = current.Profiles.Select(saved => saved.Id == profile.Id ? updated : saved).ToArray() };
            Persist(next);
            state = next;
        }
        finally { gate.Release(); }
    }

    internal async Task<Guid> RedeemSeed(string code, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var current = state ?? throw new InvalidOperationException("Sign in to Nest first.");
            var reply = await Send(NestProtocol.AccountUri(current.Relay), current.Login, new NestCommand("seed-redeem", Code: code), ct);
            if (reply.Profiles is not [var profile] || !NestProtocol.ValidProfile(profile))
                throw new IOException("Nest did not return a valid pairing.");
            var next = current with { Profiles = [.. current.Profiles.Where(p => p.Id != profile.Id), profile] };
            Persist(next);
            state = next;
            return profile.Id;
        }
        finally { gate.Release(); }
    }

    internal async Task<bool> Sync(CancellationToken ct)
    {
        if (!await gate.WaitAsync(0, ct)) return false;
        try
        {
            if (state is not { Login: { MustChange: false } } current) return false;
            var uri = NestProtocol.AccountUri(current.Relay);
            while (current.Pending is [var first, ..])
            {
                await Send(uri, current.Login, first, ct);
                current = current with { Profiles = Apply(current.Profiles, first), Pending = current.Pending[1..] };
                Persist(current);
                state = current;
            }
            var reply = await Send(uri, current.Login, new NestCommand("list"), ct);
            if (reply.AgenticEnabled is { } agenticFlag) AgenticEnabled = agenticFlag;
            if (NestUpdateTrust.Read(current.Relay) is null) await NestUpdateTrust.Bootstrap(current.Relay, ct);
            if (reply.Profiles is not { Length: <= NestProtocol.MaxProfiles } incoming || incoming.Any(p => p is null || !NestProtocol.ValidProfile(p)) ||
                incoming.Select(p => p.Id).Distinct().Count() != incoming.Length)
                throw new IOException("Nest returned an invalid host list.");
            bool changed = current.Login.Role != (reply.Role ?? "User") || reply.SessionExpires is { } expiry && expiry != current.Login.Expires || !current.Profiles.SequenceEqual(incoming) &&
                !JsonSerializer.SerializeToUtf8Bytes(current.Profiles, Wire.Json).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(incoming, Wire.Json));
            if (changed)
            {
                current = current with { Profiles = incoming, Login = current.Login with { Role = reply.Role ?? "User", Expires = reply.SessionExpires ?? current.Login.Expires } };
                Persist(current);
                state = current;
            }
            Warning = null;
            return changed;
        }
        catch (NestRequestException ex) when (ex.Status == HttpStatusCode.Unauthorized)
        {
            var ended = state;
            state = null;
            Warning = "Your Nest session ended. Sign in again to use your saved hosts.";
            if (ended is not null)
                try
                {
                    File.Delete(pointer);
                    Persist(ended with { Login = null, Profiles = [] });
                }
                catch (Exception error) when (IsStorageError(error)) { }
            return true;
        }
        catch (NestRequestException ex) when (ex.Status is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
        {
            Warning = ex.Message + (HasPending ? " A local change is waiting to sync." : "");
            return false;
        }
        catch (Exception ex) when (IsNetworkError(ex) || IsStorageError(ex))
        {
            Warning = HasPending ? "Saved on this PC. Nest will retry when it can sync." : "Nest is temporarily unavailable.";
            return false;
        }
        finally { gate.Release(); }
    }

    internal async Task<NestControlProof?> ProveControlAccount(NestControlChallenge challenge, CancellationToken ct)
    {
        if (state is not { Login: { MustChange: false } login } current)
            return null;
        try
        {
            var uri = NestProtocol.AccountUri(current.Relay);
            // Use the current account's URL for the HTTP request, never a destination supplied by the desktop host.
            var enrollment = challenge.Enrollments.FirstOrDefault(endpoint =>
                endpoint is { Url.Length: > 0, HostId.Length: > 0 and <= 100 } && NestProtocol.AccountUri(endpoint.Url) == uri);
            if (enrollment is null) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            var reply = await Send(uri, login, new NestCommand("control-proof", HostId: enrollment.HostId, Challenge: challenge.Nonce),
                deadline.Token);
            // A sign-out or account switch during the request must not attribute a new lease to that login.
            return state?.Login == login ? reply.ControlProof : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is IOException or HttpRequestException or OperationCanceledException or ArgumentException or JsonException)
        { return null; }
    }

    internal async Task<NestReply> AdminRequest(NestCommand command, CancellationToken ct)
    {
        var current = state;
        if (current?.Login is not { Role: "Admin", MustChange: false } login)
            throw new InvalidOperationException("Sign in with a Nest Admin account.");
        var reply = await Send(NestProtocol.AccountUri(current.Relay), login, command, ct);
        if (state?.Login?.Token != login.Token) throw new InvalidOperationException("The Nest account changed. Reopen the machine list.");
        return reply;
    }

    internal Task<NestMessageReceipt> ReplyToMessage(Guid originalMessage, Guid recipient, Guid requestId, string text, CancellationToken ct) =>
        NestHumanReplyClient.Send(RequestHumanReply, originalMessage, recipient, requestId, text, ct);

    internal Task<NestMessageReceipt> LookupReplyReceipt(Guid requestId, CancellationToken ct) =>
        NestHumanReplyClient.Lookup(RequestHumanReply, requestId, ct);

    private async Task<NestReply> RequestHumanReply(NestCommand command, CancellationToken ct)
    {
        if (state is not { Login: { MustChange: false, Role: "User" or "Admin" } login } current)
            throw command.Op == "message-reply" ? new NestHumanReplyRejectedException("Sign in with your human Nest User or Admin account to reply.") :
                new InvalidOperationException("Sign in with the original human Nest account to check this reply.");
        NestReply reply;
        try { reply = await Send(NestProtocol.AccountUri(current.Relay), login, command, ct); }
        catch (NestRequestException ex) when (command.Op == "message-reply" && ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        { throw new NestHumanReplyRejectedException(ex.Message); }
        if (state?.Login != login) throw new InvalidOperationException("The Nest account changed. Check the reply UUID under the original account before sending anything else.");
        return reply;
    }

    internal async Task<NestRecentTrigger[]> ReadActivityFeed(CancellationToken ct)
    {
        if (state is not { Login: { MustChange: false } login } current) throw new InvalidOperationException("Sign in to Nest first.");
        var reply = await Send(NestProtocol.AccountUri(current.Relay), login, new NestCommand("activity-feed"), ct);
        if (state?.Login != login) throw new InvalidOperationException("The Nest account changed. Reopen Agentic Activity.");
        return reply.RecentCodexTriggers ?? [];
    }

    internal Func<CancellationToken, Task<NestMessageFeedEntry[]>> MessageFeedForCurrentAccount()
    {
        var expected = state?.Login ?? throw new InvalidOperationException("Sign in to Nest first.");
        return async ct =>
        {
            if (state is not { Login: { MustChange: false } login } current || login != expected)
                throw new InvalidOperationException("The Nest account changed. Reopen BirdBox.");
            var reply = await Send(NestProtocol.AccountUri(current.Relay), login, new NestCommand("message-feed"), ct);
            if (state?.Login != expected) throw new InvalidOperationException("The Nest account changed. Reopen BirdBox.");
            return reply.Collaboration?.MessageFeed ?? throw new InvalidOperationException("This Nest needs an update for BirdBox.");
        };
    }

    internal async Task<NestCollaborationReply> Collaborate(NestCollaborationCommand command, CancellationToken ct)
        => await Collaborate(command, null, ct);

    internal Func<NestCollaborationCommand, CancellationToken, Task<NestCollaborationReply>> CollaborationForCurrentAccount()
    {
        var login = state?.Login ?? throw new InvalidOperationException("Sign in to Nest first.");
        return (command, ct) => Collaborate(command, login, ct);
    }

    private async Task<NestCollaborationReply> Collaborate(NestCollaborationCommand command, NestLogin? expected, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (state is not { Login: { MustChange: false } login } current)
                throw new InvalidOperationException("Sign in to your Nest account first.");
            if (expected is not null && login != expected)
                throw new InvalidOperationException("The Nest account changed. Reopen collaboration for the current account.");
            var result = await Send(NestProtocol.AccountUri(current.Relay), login, new NestCommand("collaboration", Collaboration: command), ct);
            return result.Collaboration ?? throw new InvalidOperationException("This Nest has not been updated for the shared agent directory.");
        }
        finally { gate.Release(); }
    }

    internal void Close()
    {
        http.Dispose();
        gate.Dispose();
    }

    private async Task<NestReply> Send(Uri uri, NestLogin? login, NestCommand command, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        { Content = JsonContent.Create(command, options: Wire.Json) };
        if (login is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        if (command.Op == "collaboration") request.Headers.Add(NestCollaborationProtocol.Header, "1");
        using var response = await http.SendAsync(request, ct);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new NestRequestException(response.StatusCode, "This relay does not offer Nest accounts at that URL.");
        var reply = await response.Content.ReadFromJsonAsync<NestReply>(Wire.Json, ct) ?? throw new IOException("Nest did not reply.");
        if (!response.IsSuccessStatusCode)
            throw new NestRequestException(response.StatusCode, reply.Error is { Length: <= 200 } message ? message : "Nest rejected the request.", reply);
        return reply;
    }

    private void Remember(NestSavedAccount next)
    {
        Persist(next);
        PrivateNestFile.Write(pointer, new NestAccountReference(next.Relay, next.Username), 8192);
    }
    private void Persist(NestSavedAccount next)
    {
        if (!Directory.Exists(directory)) Identity.ProtectDirectory(directory);
        PrivateNestFile.Write(StatePath(next.Relay, next.Username), next, MaxLocalBytes);
    }
    private string StatePath(string relay, string username) => NestSavedAccount.FilePath(directory, relay, username);
    private static NestProfile[] Apply(NestProfile[] profiles, NestCommand command) => command.Op switch
    {
        "add" when command.Profile is { } p && profiles.All(item => item.Id != p.Id) => [.. profiles, p],
        "remove" => profiles.Where(p => p.Id != command.Id).ToArray(),
        _ => profiles
    };
    internal static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidDataException;
    internal static bool IsNetworkError(Exception ex) =>
        ex is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException;
}
