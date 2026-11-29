using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;

namespace BetterRemoteDesktop;

internal sealed class NestRequestFailed(HttpStatusCode status, string message, NestCollaborationDiagnostic? diagnostic = null, NestReply? reply = null) : IOException(diagnostic?.Description ?? message)
{
    internal HttpStatusCode Status { get; } = status;
    internal NestCollaborationDiagnostic? Diagnostic { get; } = diagnostic;
    internal NestReply? Reply { get; } = reply;
}

internal sealed class NestMessageTextInvalid() : ArgumentException(
    "Message text must contain 1–4096 UTF-16 code units, include non-whitespace text, and contain no control characters except CR, LF or TAB. Shorten or edit the text before an explicitly authorized send. No request was sent.");

internal static partial class NestCli
{
    private sealed record Session(string Relay, NestLogin Login);
    private const int PrivateLimit = 8192;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = NestProtocol.MaxResponseBytes
    };

    internal static async Task<NestReply> Send(string relay, NestCommand command, string? token, CancellationToken ct)
    {
        if (command is { Op: "collaboration", Collaboration: { Op: "send" } message } &&
            !NestCollaborationProtocol.ValidMessageText(message.Text))
            throw new NestMessageTextInvalid();
        if (command.Op is not ("host-register" or "host-wg-register") && (token is not null || command.Op is "login" or "register"))
            command = command with { ToolActivity = command.ToolActivity ?? CodexToolScope.ForNest() };
        using var request = new HttpRequestMessage(HttpMethod.Post, NestProtocol.AccountUri(relay))
            { Content = JsonContent.Create(command, options: Wire.Json) };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (command.Op == "collaboration") request.Headers.Add(NestCollaborationProtocol.Header, "1");
        if (command.Op == "host-register" && command.HostId is { } host) request.Headers.Add(NestProtocol.HostReportHeader, host);
        using var response = await Http.SendAsync(request, ct);
        var reply = response.Content.Headers.ContentType?.MediaType == "application/json"
            ? await response.Content.ReadFromJsonAsync<NestReply>(Wire.Json, ct) : null;
        if (response.StatusCode == HttpStatusCode.Unauthorized && token is not null)
            throw new NestSessionProblem("session-rejected", "This Nest login is no longer valid.",
                "Run nest-session-status once with the existing protected session path. If rejected, explicitly sign in to the same account; do not register another identity or retry mutations.");
        if (!response.IsSuccessStatusCode) throw new NestRequestFailed(response.StatusCode, reply?.Error ?? "Nest rejected the request.",
            command.Op == "collaboration" ? NestCollaborationDiagnostic.Classify(response.StatusCode, reply?.Error) : null, reply);
        return reply ?? throw new IOException("Nest returned an invalid response.");
    }

    internal static NestReservation ReadLease(string path) => PrivateNestFile.Read<NestReservation>(path, PrivateLimit)
        ?? throw new ArgumentException("Reservation file was not found.");

    internal static async Task ReportHost(CloudEndpoint endpoint, BirdSeedTarget target, string kind, CancellationToken ct,
        Func<NestHostReport>? report = null, Action<bool>? policy = null)
    {
        var command = new NestCommand("host-register", HostId: endpoint.HostId, Target: target, HostKind: kind, RelayUrl: endpoint.Url);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        long nextTrustCheck = 0;
        bool cliActivitySupported = false;
        try
        {
            do
            {
                try
                {
                    var inventory = report?.Invoke();
                    if (inventory is not null && !cliActivitySupported)
                        inventory = inventory with { Activity = null,
                            Controller = LegacyViewer(inventory.Controller), Viewers = inventory.Viewers?.Select(v => LegacyViewer(v)!).ToArray() };
                    var reply = await Send(endpoint.Url, command with { Report = inventory }, endpoint.Key, ct);
                    cliActivitySupported = reply.CliActivity == true;
                    if (kind == "service" && Environment.TickCount64 >= nextTrustCheck)
                    {
                        nextTrustCheck = Environment.TickCount64 + (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
                        try { if (NestUpdateTrust.Read(endpoint.Url) is null) await NestUpdateTrust.Bootstrap(endpoint.Url, ct); }
                        catch (Exception ex) when (ex is IOException or HttpRequestException or CryptographicException or UnauthorizedAccessException or
                            System.Text.Json.JsonException or FormatException or OperationCanceledException)
                        { /* Update trust can be retried without interrupting inventory reporting. */ }
                    }
                    if (reply.NotForCodex is { } excluded) policy?.Invoke(excluded);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or
                    ArgumentException or System.Text.Json.JsonException) { /* Relay access can still work with older Nest builds. */ }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        static ConnectedViewer? LegacyViewer(ConnectedViewer? viewer) => viewer?.ClientKind == "cli" ? viewer with { ClientKind = "codex" } : viewer;
    }

    private static Session ReadSession(string file)
    {
        try
        {
            return ReadSessionCore(file);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { throw new NestSessionProblem("session-missing", "The protected Nest session file is missing.", "Locate this account's existing session path; a new chat must reuse it. Only sign in explicitly if no usable session remains."); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or CryptographicException)
        { throw new NestSessionProblem("session-user-context", "The protected session cannot be opened in this Windows context.", "Use the Windows account that owns the session. Protected sessions must not be copied between users or computers."); }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or ArgumentException)
        { throw new NestSessionProblem("session-invalid", "The protected session data is invalid.", "Verify the existing account/path and explicitly renew it; do not create a replacement identity or change grants."); }
    }

    private static Session ReadSessionCore(string file, Action<NestPrivateReadStage>? progress = null)
    {
        progress?.Invoke(NestPrivateReadStage.Attributes);
        _ = File.GetAttributes(file);
        progress?.Invoke(NestPrivateReadStage.ReaderEntry);
        var session = PrivateNestFile.Read<Session>(file, PrivateLimit, progress) ?? throw new InvalidDataException();
        progress?.Invoke(NestPrivateReadStage.Validate);
        if (session.Relay is not { Length: > 0 and <= 2048 } ||
            session.Login is not { Username.Length: >= 3 and <= 32, Token.Length: 64 } || !session.Login.Token.All(Uri.IsHexDigit) ||
            !char.IsAsciiLetterOrDigit(session.Login.Username[0]) || session.Login.Username.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) ||
            session.Login.Expires == default)
            throw new InvalidDataException();
        _ = NestProtocol.AccountUri(session.Relay);
        if (session.Login.MustChange) throw new NestSessionProblem("password-change-required", "This account requires a password change.", "Complete the password change in the Viewer, then explicitly renew this same account's protected session.");
        return session;
    }

    internal static async Task<NestControlProof?> ControlProof(string file, NestControlChallenge challenge, CancellationToken ct)
    {
        var session = ReadSession(file);
        if (session.Login.MustChange) return null;
        var uri = NestProtocol.AccountUri(session.Relay);
        var enrollment = challenge.Enrollments.FirstOrDefault(e => NestProtocol.AccountUri(e.Url) == uri);
        if (enrollment is null) return null;
        return (await Send(session.Relay, new NestCommand("control-proof", HostId: enrollment.HostId, Challenge: challenge.Nonce),
            session.Login.Token, ct)).ControlProof;
    }

    private static IEnumerable<NestProfile> Assigned(NestReply reply) =>
        (reply.Profiles ?? []).Where(profile => profile.Managed && profile.Endpoint.Cloud.Length == 1);

    internal static async Task<Connection> AssignedConnection(string file, string machine, CancellationToken ct)
    {
        var session = ReadSession(file);
        var reply = await Send(session.Relay, new NestCommand("list"), session.Login.Token, ct);
        var profile = Assigned(reply).SingleOrDefault(profile => profile.Endpoint.Cloud[0].HostId == machine)
            ?? throw new InvalidOperationException("Nest has not granted this account access to that machine.");
        await UpdateExpiry(file, session, reply.SessionExpires, ct);
        return WithConnectionActivity(profile.Endpoint, file, profile.Id, machine);
    }

    internal static async Task<BirdSeed> CreateSeed(string directory, string address, string? relay, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(directory, "host.json"))) throw new IOException("Initialize the BiRD host before creating a Bird Seed.");
        var hosts = CloudTransport.ReadHostEndpoints(directory);
        CloudTransport.RequireSeparateHostEnrollments(directory, hosts);
        var endpoint = (relay is null ? hosts.FirstOrDefault() : hosts.SingleOrDefault(e => e.Url == relay))
            ?? throw new ArgumentException("Install a host enrollment for this Nest first.");
        var settings = Identity.Create(directory, 47990);
        var target = new BirdSeedTarget(address, settings.Port, settings.Fingerprint);
        return await CreateSeed(endpoint, target, ct);
    }

    internal static async Task<BirdSeed> CreateServiceSeed(Connection verified, CancellationToken ct)
    {
        string directory = WindowsHostService.StateDirectory;
        if (verified.Cloud is not [var relay] || verified.Route != "cloud")
            throw new ArgumentException("Verify the Windows service through Nest before creating a Bird Seed.");
        var current = Identity.ReadHostConnection(directory, verified.Host);
        if (current.Fingerprint != verified.Fingerprint || current.Port != verified.Port ||
            !Wire.SecretEquals(current.Token, verified.Token) || !current.Cloud.Contains(relay))
            throw new InvalidOperationException("The service pairing changed. Reopen Share service via Nest and try again.");
        var hosts = CloudTransport.ReadHostEndpoints(directory);
        CloudTransport.RequireSeparateHostEnrollments(directory, hosts);
        var endpoint = hosts.SingleOrDefault(e => e.HostId == relay.HostId && e.Url == relay.Url)
            ?? throw new ArgumentException("Install the Windows service enrollment for this Nest first.");
        return await CreateSeed(endpoint, new BirdSeedTarget(verified.Host, verified.Port, verified.Fingerprint), ct);
    }

    private static async Task<BirdSeed> CreateSeed(CloudEndpoint endpoint, BirdSeedTarget target, CancellationToken ct)
    {
        return (await Send(endpoint.Url, new NestCommand("seed-create", HostId: endpoint.HostId, Target: target), endpoint.Key, ct)).Seed
            ?? throw new IOException("Nest did not return a Bird Seed.");
    }

    internal static async Task Run(string command, Options options, CancellationToken ct)
    {
        if (command == "nest-seed" && !options.Has("session"))
        {
            string output = Path.GetFullPath(options.Required("out"));
            if (Path.Exists(output)) throw new ArgumentException("Choose a new file for the protected guest connection.");
            if (!Directory.Exists(Path.GetDirectoryName(output))) throw new ArgumentException("Create the output folder before claiming the Seed.");
            string code = File.ReadAllText(options.Required("seed-file"));
            var reply = await Send(options.Get("nest-url", NestProtocol.DefaultRelay), new NestCommand("seed-claim", Code: code), null, ct);
            if (reply.Profiles is not [var guest] || !ValidGuestConnection(guest.Endpoint))
                throw new IOException("Nest did not return a guest connection.");
            PrivateNestFile.Write(output, guest.Endpoint, PrivateLimit);
            Program.Print(new { guest.Name, path = output,
                access = NestProtocol.IsPresentationKey(guest.Endpoint.Token) ? "view-only" : "desktop-control" });
            return;
        }
        if (command.StartsWith("nest-link-", StringComparison.Ordinal)) { await DeviceLogin(command, options, ct); return; }
        string file = options.Required("session");
        if (command is "nest-login" or "nest-register" or "nest-oidc-login")
        {
            string relay = options.Get("nest-url", NestProtocol.DefaultRelay);
            _ = NestProtocol.AccountUri(relay);
            if (command == "nest-oidc-login" || (command == "nest-login" && options.Flag("oidc")))
            {
                var start = await Send(relay, new NestCommand("oidc-login-start"), null, ct);
                var link = start.OidcLink ?? throw new IOException("Nest did not return an OIDC login session.");
                Program.Print(new { authorizeUrl = link.AuthorizeUrl, expires = link.Expires });
                try
                {
                    if (!string.IsNullOrWhiteSpace(link.AuthorizeUrl))
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AuthorizeUrl) { UseShellExecute = true });
                }
                catch { /* CLI prints AuthorizeUrl above for headless / SSH shells. */ }

                var deadline = DateTimeOffset.UtcNow.AddMinutes(5);
                NestLogin? oidcLogin = null;
                while (DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(1500, ct);
                    var claim = await Send(relay, new NestCommand("oidc-login-claim", OidcLink: new NestOidcLink(Id: link.Id, Secret: link.Secret)), null, ct);
                    if (claim.Login is { } ready) { oidcLogin = ready; break; }
                }
                if (oidcLogin is null) throw new TimeoutException("Timed out waiting for SSO sign-in completion.");
                await WriteSession(file, new Session(relay, oidcLogin), ct);
                Program.Print(new { oidcLogin.Username, oidcLogin.Expires });
                return;
            }
            string username = options.Required("username").Trim();
            bool vault = options.Flag("windows-credential");
            if (vault && options.Has("password-file"))
                throw new ArgumentException("Choose either --windows-credential or --password-file.");
            if (vault && (username.Length is < 3 or > 32 || username.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
                throw new ArgumentException("Use a 3–32 character Nest username.");
            string? saved = vault ? NestCredentialStore.Read(relay, username) : null;
            string password;
            if (saved is not null) password = saved;
            else if (!vault) password = File.ReadAllText(options.Required("password-file")).TrimEnd('\r', '\n');
            else if (command == "nest-login") throw new NestSessionProblem("credential-missing", "This Windows user has no saved credential for the existing Nest account.",
                "Use the account's owning Windows context or explicit device approval. Do not register a duplicate account or copy credentials from another computer.");
            else
            {
                password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                NestCredentialStore.Write(relay, username, password);
            }
            string? totp = options.Has("totp-file") ? File.ReadAllText(options.Required("totp-file")).Trim()
                : options.Has("totp-code") ? options.Required("totp-code").Trim() : null;
            NestReply response;
            try { response = await Send(relay, new NestCommand(command[5..], username, password, TotpCode: totp), null, ct); }
            catch (NestRequestFailed ex) when (saved is not null && command == "nest-register" && ex.Status == HttpStatusCode.Conflict)
            { response = await Send(relay, new NestCommand("login", username, password, TotpCode: totp), null, ct); }
            var login = response.Login
                ?? throw new IOException("Nest did not return a sign-in session.");
            if (login.MustChange) throw new InvalidOperationException("Set a new password in the BiRD viewer before continuing.");
            await WriteSession(file, new Session(relay, login), ct);
            Program.Print(new { login.Username, login.Expires });
            return;
        }
        if (command is "nest-mfa-status" or "nest-mfa-enroll" or "nest-mfa-confirm" or "nest-mfa-disable")
        {
            var mfaSession = ReadSession(file);
            var op = command switch
            {
                "nest-mfa-status" => new NestCommand("mfa-status"),
                "nest-mfa-enroll" => new NestCommand("mfa-enroll-start"),
                "nest-mfa-confirm" => new NestCommand("mfa-enroll-confirm", TotpCode: options.Required("code").Trim()),
                _ => new NestCommand("mfa-disable", TotpCode: options.Required("code").Trim())
            };
            var mfaReply = await Send(mfaSession.Relay, op, mfaSession.Login.Token, ct);
            Program.Print(mfaReply.Mfa ?? new NestMfaReply(false));
            return;
        }
        if (command == "nest-reminder")
        {
            Program.Print(await Reminder(file, NestReminderCommands.FromCli(options), ct));
            return;
        }
        var session = ReadSession(file);
        if (command == "nest-session-status")
        {
            var status = await Send(session.Relay, new NestCommand("list"), session.Login.Token, ct);
            await UpdateExpiry(file, session, status.SessionExpires, ct);
            if (!SameSession(ReadSession(file), session)) throw new NestSessionProblem("session-changed", "The protected session changed during this read-only check.", "Run session status once for the current session; no mutation or automatic sign-in was retried.");
            Program.Print(new { valid = true, session.Login.Username, relay = session.Relay, expires = status.SessionExpires ?? session.Login.Expires,
                continuitySupported = status.SessionExpires is not null,
                nextAction = "Reuse this protected session. No login or registration is needed for a new chat." });
            return;
        }
        if (command is "nest-agents" or "nest-agent" or "nest-job" or "nest-custody" or "nest-message-receipt" or "nest-agent-send-file" or "nest-agent-save-file" or "nest-agent-watch")
        {
            await CollaborationCli(command, options, session, ct);
            return;
        }
        NestCommand action = command switch
        {
            "nest-import" => new("add", Profile: new NestProfile(Guid.Parse(options.Required("id")),
                options.Required("name"), Program.LoadConnection(options.Required("connection")))),
            "nest-machines" => new("machines"),
            "nest-assigned" => new("list"),
            "nest-seed" => new("seed-redeem", Code: File.ReadAllText(options.Required("seed-file"))),
            "nest-reserve" => new("reservation-acquire", Id: Guid.Parse(options.Required("id")),
                HostId: options.Required("machine"), Minutes: options.Int("minutes", 30)),
            "nest-release" => Release(ReadLease(options.Required("lease-file"))),
            _ => throw new ArgumentException("Unknown Nest command.")
        };
        string? leaseFile = command == "nest-reserve" ? options.Required("lease-file") : null;
        string? tag = command == "nest-machines" ? options.Get("tag", "").Trim() : null;
        if (tag is { Length: > 0 } && !NestProtocol.ValidWorkerTag(tag))
            throw new ArgumentException("Use a worker tag of 1–32 letters, digits, hyphens, or underscores.");
        var result = await Send(session.Relay, action, session.Login.Token, ct);
        if (leaseFile is not null)
        {
            var lease = result.Reservation ?? throw new IOException("Nest did not return a reservation.");
            PrivateNestFile.Write(leaseFile, lease, PrivateLimit);
            Program.Print(new { lease.HostId, lease.Expires, path = Path.GetFullPath(leaseFile) });
        }
        else if (command == "nest-assigned")
            Program.Print(Assigned(result).Select(profile => new
                { Machine = profile.Endpoint.Cloud[0].HostId, profile.Name, Kind = profile.HostKind }).ToArray());
        else if (result.Machines is { } machines)
            Program.Print(tag is { Length: > 0 }
                ? machines.Where(machine => machine.WorkerTags?.Contains(tag, StringComparer.OrdinalIgnoreCase) == true).ToArray()
                : machines);
        else if (command == "nest-seed" && result.Profiles is [var profile])
        {
            Identity.ExportConnection(profile.Endpoint, options.Required("out"), requireAdministrator: false);
            Program.Print(new { profile.Id, profile.Name, path = Path.GetFullPath(options.Required("out")) });
        }
        else Program.Print(new { done = true });

        static NestCommand Release(NestReservation lease) => new("reservation-release", Id: lease.Id, HostId: lease.HostId);
    }

    internal static Connection GuestConnection(string file) =>
        PrivateNestFile.Read<Connection>(file, PrivateLimit) is { } connection && ValidGuestConnection(connection) ? connection
            : throw new ArgumentException("Choose a protected guest connection created by nest-seed.");

    internal static bool ValidGuestConnection(Connection connection) =>
        connection.Route == "cloud" && connection.Cloud is [var relay] && relay.Key == connection.Token &&
        (NestProtocol.IsPresentationKey(connection.Token) || NestProtocol.IsCodexKey(connection.Token));
}
