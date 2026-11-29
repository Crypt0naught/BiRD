namespace BetterRemoteDesktop;

internal static partial class NestCli
{
    internal static async Task SignInHostCodex(string file, string relay, string username, string password, CancellationToken ct)
    {
        _ = NestProtocol.AccountUri(relay);
        if (username.Length is < 3 or > 32 || !char.IsAsciiLetterOrDigit(username[0]) ||
            username.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Enter an existing Nest username.");
        if (File.Exists(file))
        {
            var previous = ReadSession(file);
            if (NestProtocol.AccountUri(previous.Relay) != NestProtocol.AccountUri(relay) ||
                !previous.Login.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The saved session belongs to a different Nest account.");
        }
        var login = (await Send(relay, new NestCommand("login", username, password), null, ct)).Login
            ?? throw new IOException("Nest did not return a sign-in session.");
        if (login.MustChange) throw new InvalidOperationException("Change the account password in the BiRD Viewer before continuing.");
        Identity.ProtectDirectory(Path.GetDirectoryName(file)!);
        await WriteSession(file, new Session(relay, login), ct);
    }

    internal static async Task CheckHostCodexSession(string file, string relay, string machine, CancellationToken ct)
    {
        var session = ReadSession(file);
        if (NestProtocol.AccountUri(session.Relay) != NestProtocol.AccountUri(relay))
            throw new InvalidOperationException("This protected session belongs to another Nest.");
        var reply = await Send(session.Relay, new NestCommand("list"), session.Login.Token, ct);
        if (!Assigned(reply).Any(profile => profile.Endpoint.Cloud[0].HostId == machine) && reply.Role == "Admin")
            reply = await Send(session.Relay, new NestCommand("admin-connect", HostId: machine), session.Login.Token, ct);
        if (!Assigned(reply).Any(profile => profile.Endpoint.Cloud[0].HostId == machine))
            throw new InvalidOperationException("Ask the Nest administrator to grant this account access to this Host Only computer, then try again.");
        if (!SameSession(ReadSession(file), session))
            throw new InvalidOperationException("The Nest sign-in changed. Open setup again to use the current session.");
    }

    internal static async Task<bool> ReuseViewerHostCodexSession(string file, string relay, CancellationToken ct,
        string? viewerDirectory = null)
    {
        if (File.Exists(file)) return false;
        string directory = viewerDirectory ?? NestSavedAccount.ViewerDirectory;
        NestSavedAccount? saved;
        try { saved = NestSavedAccount.ReadCurrent(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or
            System.Text.Json.JsonException or ArgumentException) { return false; }
        if (saved?.Login is not { Username.Length: >= 3 and <= 32, Token.Length: 64 } login || !login.Token.All(Uri.IsHexDigit) ||
            NestProtocol.AccountUri(saved.Relay) != NestProtocol.AccountUri(relay) ||
            !login.Username.Equals(saved.Username, StringComparison.OrdinalIgnoreCase)) return false;

        try { await Send(saved.Relay, new NestCommand("list"), login.Token, ct); }
        catch (NestSessionProblem ex) when (ex.Code == "session-rejected") { return false; }
        var current = NestSavedAccount.ReadCurrent(directory);
        if (current?.Login is not { } active || current.Relay != saved.Relay || current.Username != saved.Username ||
            !Wire.SecretEquals(active.Token, login.Token)) return false;
        Identity.ProtectDirectory(Path.GetDirectoryName(file)!);
        using var held = await SessionWriteLock(file, ct);
        if (File.Exists(file)) return false;
        PrivateNestFile.WriteNew(file, new Session(saved.Relay, login), PrivateLimit);
        return true;
    }

    private static async Task<FileStream> SessionWriteLock(string file, CancellationToken ct)
    {
        long deadline = Environment.TickCount64 + 3000;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(Path.GetFullPath(file) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 && Environment.TickCount64 < deadline)
            { await Task.Delay(25, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new NestSessionProblem("session-storage-unavailable", "The protected session cannot be updated.", "Check the owning Windows user, private folder access and concurrent explicit sign-in. No automatic login was attempted.", ex.HResult & 0xFFFF); }
        }
    }

    private static bool SameSession(Session a, Session b) => NestProtocol.AccountUri(a.Relay) == NestProtocol.AccountUri(b.Relay) &&
        a.Login.Username.Equals(b.Login.Username, StringComparison.OrdinalIgnoreCase) && Wire.SecretEquals(a.Login.Token, b.Login.Token);

    private static async Task WriteSession(string file, Session next, CancellationToken ct)
    {
        using var held = await SessionWriteLock(file, ct);
        var previous = File.Exists(file) ? ReadSession(file) : null;
        if (previous is not null && (NestProtocol.AccountUri(previous.Relay) != NestProtocol.AccountUri(next.Relay) ||
            !previous.Login.Username.Equals(next.Login.Username, StringComparison.OrdinalIgnoreCase)))
            throw new NestSessionProblem("session-account-mismatch", "This session path belongs to a different Nest account.", "Use this account's existing private session path; do not replace another account's session.");
        PrivateNestFile.Write(file, next, PrivateLimit);
    }

    private static async Task UpdateExpiry(string file, Session used, DateTimeOffset? expiry, CancellationToken ct)
    {
        if (expiry is not { } expires || expires == used.Login.Expires) return;
        using var held = await SessionWriteLock(file, ct);
        var current = File.Exists(file) ? ReadSession(file) : null;
        // Do not resurrect a signed-out session or overwrite a newer login.
        if (current is null || !SameSession(current, used) ||
            current.Login.Expires != used.Login.Expires && expires <= current.Login.Expires) return;
        PrivateNestFile.Write(file, current with { Login = current.Login with { Expires = expires } }, PrivateLimit);
    }

    internal static Connection WithConnectionActivity(Connection connection, string file, Guid profile = default, string? machine = null)
    {
        // A separately authorized pairing with no Nest enrollment must continue
        // to work even when its optional messaging identity is unavailable.
        if (profile == Guid.Empty && connection.Cloud.Length == 0) return connection;
        var original = ReadSession(file);
        var uri = NestProtocol.AccountUri(original.Relay);
        var endpoint = connection.Cloud.FirstOrDefault(e => NestProtocol.AccountUri(e.Url) == uri && (machine is null || e.HostId == machine));
        if (profile == Guid.Empty && endpoint is null) return connection;
        return connection with { OnAuthenticated = NestSessionActivity.Once(async ct =>
        {
            var current = ReadSession(file);
            if (!SameSession(current, original)) return;
            var reply = await Send(current.Relay, new NestCommand("session-activity", Id: profile, HostId: endpoint?.HostId), current.Login.Token, ct);
            await UpdateExpiry(file, current, reply.SessionExpires, ct);
        }) };
    }
}
