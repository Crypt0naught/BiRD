using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts(string path, NestReservations? reservations = null,
    Func<string?, Enrollment?>? findHost = null, Func<Enrollment[]>? inventory = null, Func<string, bool>? online = null,
    Func<DateTimeOffset>? sessionClock = null, string? endpointConfigPath = null, NestDiagnostics? diagnostics = null,
    Func<bool>? agenticEnabled = null, Func<bool>? wireGuardEnabled = null) : IDisposable
{
    private const string AgenticDisabledMessage = "Agentic features are disabled on this Nest.";
    private const string WireGuardDisabledMessage = "WireGuard is disabled by the Nest emergency kill switch.";
    private bool IsAgenticEnabled => agenticEnabled?.Invoke() ?? true;
    private bool IsWireGuardEnabled => wireGuardEnabled?.Invoke() ?? true;
    internal bool HasLegacyAgenticState()
    {
        lock (gate) return Accounts.Any(a => NestProtocol.IsAgenticRole(a.Role) || a.Collaboration);
    }
    private const int MaxStoreBytes = 128 * 1024 * 1024;
    private const int MaxAccounts = 4096;
    private const int ReservedAdminAccounts = 256;
    private const int MaxPublicAccounts = MaxAccounts - ReservedAdminAccounts;
    private const int MaxRemoved = 8192;
    private const int Iterations = 600_000;
    private static readonly TimeSpan SessionLength = TimeSpan.FromDays(7);
    private static readonly TimeSpan MaxSessionLength = TimeSpan.FromDays(30);
    private sealed record Account(string Username, byte[] Salt, byte[] Hash, bool Banned, bool MustChange,
        NestProfile[] Profiles, Guid[] Removed, string Role = "User", bool Collaboration = false, bool SelfRegistered = false,
        byte[]? TotpSecret = null, byte[]? PendingTotpSecret = null, long LastTotpStep = 0,
        byte[]? RecoverySalt = null, string[]? RecoveryCodeHashes = null,
        bool PasswordDisabled = false, string? OidcIssuer = null, string? OidcSubject = null, string? OidcProviderName = null);
    private sealed record Store(int Format, Account[] Accounts, Grant[]? Grants = null,
        Dictionary<string, string[]>? WorkerTags = null, RegisteredHost[]? RegisteredHosts = null, GuestSeed[]? GuestSeeds = null,
        int RoutingDefaultsVersion = 0, StoredSession[]? LoginSessions = null, RecentMachineActivity[]? RecentActivity = null,
        RecentAccountActivity[]? RecentCodexActivity = null, WireGuardIpamState? WireGuard = null,
        StoredHostResource[]? HostResources = null, StoredHostUserBinding[]? HostUserBindings = null,
        StoredHostSmbCredential[]? HostSmbCredentials = null, string MfaPolicy = "optional");
    private sealed record Session(string Username, DateTimeOffset Expires, string CredentialStamp, DateTimeOffset AbsoluteExpires);
    private sealed record Seed(Guid Id, string HostId, BirdSeedTarget Target, DateTimeOffset Since, DateTimeOffset Expires, bool Codex = false);
    private sealed record Grant(Guid Id, string HostId, string Owner, string KeyHash, DateTimeOffset Since, bool AdminOnly = false);
    private sealed record AccountLockoutState(int ConsecutiveFailures, DateTimeOffset LockedUntil, DateTimeOffset LastFailureUtc);
    private readonly object gate = new();
    private readonly Dictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AccountLockoutState> accountLockouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly NestDeviceLogins deviceLogins = new();
    private readonly Dictionary<string, Seed> seeds = new(StringComparer.Ordinal);
    private readonly byte[] dummySalt = RandomNumberGenerator.GetBytes(32);
    private readonly SemaphoreSlim passwordWorkers = new(Math.Clamp(Environment.ProcessorCount, 4, 16));
    private readonly TokenBucketRateLimiter passwordRate = new(Bucket(2400));
    private readonly BoundedPartitionedRateLimiter sourceRate = new(12, TimeSpan.FromMinutes(1));
    private readonly TokenBucketRateLimiter registerRate = new(HourlyBucket(512));
    private readonly BoundedPartitionedRateLimiter registerSourceRate = new(4, TimeSpan.FromHours(1));
    private readonly TokenBucketRateLimiter seedRate = new(Bucket(2400));
    private readonly BoundedPartitionedRateLimiter seedSourceRate = new(20, TimeSpan.FromMinutes(1));
    private readonly BoundedPartitionedRateLimiter castReceiverRate = new(60, TimeSpan.FromMinutes(1));
    private readonly BoundedPartitionedRateLimiter sessionActivityRate = new(12, TimeSpan.FromMinutes(1));
    private readonly BoundedPartitionedRateLimiter accountWriteRate = new(60, TimeSpan.FromMinutes(1), maxEntries: 8192);
    private Account[]? accounts;
    private Grant[] grants = [];

    private static TokenBucketRateLimiterOptions Bucket(int attempts) => new()
    {
        TokenLimit = attempts, TokensPerPeriod = attempts, ReplenishmentPeriod = TimeSpan.FromMinutes(1),
        AutoReplenishment = true, QueueLimit = 0
    };

    private static TokenBucketRateLimiterOptions HourlyBucket(int attempts) => new()
    {
        TokenLimit = attempts, TokensPerPeriod = attempts, ReplenishmentPeriod = TimeSpan.FromHours(1),
        AutoReplenishment = true, QueueLimit = 0
    };

    private static bool IsLocalRegistrationSource(string? source) =>
        string.IsNullOrWhiteSpace(source) ||
        string.Equals(source, "fixture", StringComparison.OrdinalIgnoreCase) ||
        (System.Net.IPAddress.TryParse(source, out var ip) && System.Net.IPAddress.IsLoopback(ip));

    internal (int Status, NestReply Reply) Execute(NestCommand command, string? token, string source,
        Action<NestMachineManagementReply>? managementCommitted = null)
    {
        if (!string.IsNullOrWhiteSpace(source))
            source = DeploymentTickets.NormalizeSource(source);
        NestMachineManagementReply? committed = null;
        try
        {
            var result = ExecuteCore(command, token, source, effects => committed = effects);
            LogNestCommandOutcome(command, result.Status, result.Reply, source);
            return result;
        }
        finally
        {
            // ExecuteCore has left the account gate before relay connection cleanup.
            if (committed is not null) managementCommitted?.Invoke(committed);
        }
    }

    private void LogNestCommandOutcome(NestCommand command, int status, NestReply reply, string source)
    {
        if (diagnostics is null) return;
        string op = command.Op ?? "";
        if (status >= 400)
        {
            // Never log credentials or tokens — only op, status, actor/hostId, source IP, and error text.
            string cat = op switch
            {
                "login" or "register" or "password" or "logout" or "device-login-start" or "device-login-claim" or "device-login-approve" => NestDiagnostics.CatAuth,
                "host-wg-register" or "host-wg-user-bind" or "host-wg-user-unbind" or "wireguard" => NestDiagnostics.CatWireGuard,
                "host-resource-sync" or "host-resource-list" or "host-resource-smb-sync" or "resources-shared-to-me" or "resource-smb-connect" => NestDiagnostics.CatResources,
                _ => NestDiagnostics.CatSystem
            };
            string? actor = !string.IsNullOrWhiteSpace(command.Username)
                ? command.Username
                : !string.IsNullOrWhiteSpace(command.HostId) ? DescribeHostActor(command.HostId) : null;
            string level = status >= 500 ? NestDiagnostics.LevelError : NestDiagnostics.LevelWarn;
            diagnostics.Record(level, cat, $"api.{op}.rejected",
                $"{op} rejected ({status}): {reply.Error ?? "request denied"}",
                sourceIp: source, actor: actor, target: command.HostId, statusCode: status);
            return;
        }

        if (op == "login" && reply.Login is { } loggedIn)
            diagnostics.Info(NestDiagnostics.CatAuth, "auth.login", $"Account '{loggedIn.Username}' signed in ({loggedIn.Role}).",
                sourceIp: source, actor: loggedIn.Username, statusCode: status);
        else if (op == "register" && reply.Login is { } reg)
            diagnostics.Info(NestDiagnostics.CatAuth, "auth.register", $"New account '{reg.Username}' registered.",
                sourceIp: source, actor: reg.Username, statusCode: status);
        else if (op == "logout")
            diagnostics.Info(NestDiagnostics.CatAuth, "auth.logout", "Account signed out.", sourceIp: source, statusCode: status);
    }

    private string DescribeHostActor(string? hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return "unknown-host";
        var h = findHost?.Invoke(hostId);
        return h is not null ? $"{h.Name} ({h.Id[..Math.Min(8, h.Id.Length)]})" : hostId;
    }

    internal (string Pool, ushort Port, int ActiveLeases, int TombstonedLeases, NestDiagnosticHostRow[] Hosts,
        NestDiagnosticBindingRow[] Bindings, NestDiagnosticResourceRow[] Resources) SnapshotDiagnostics(
            Func<string, int> relaySlotsForHost)
    {
        lock (gate)
        {
            _ = Accounts;
            var ipam = EnsureWireGuard();
            PruneExpiredHostUserBindings();
            var wgSnapshot = ipam.ExportState();
            int activeLeases = wgSnapshot.Leases.Count(l => !l.Tombstoned);
            int tombstonedLeases = wgSnapshot.Leases.Count(l => l.Tombstoned);

            var allHosts = inventory?.Invoke() ?? [];
            var hostRows = new List<NestDiagnosticHostRow>(allHosts.Length);
            var bindingRows = new List<NestDiagnosticBindingRow>();
            var now = SessionNow;

            foreach (var h in allHosts.OrderByDescending(x => online?.Invoke(x.Id) == true).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                bool isOnline = online?.Invoke(h.Id) == true;
                var lease = ipam.FindActive(HostOwnerPrefix + h.Id);
                string? wgEndpoint = lease?.EndpointHost is not null ? $"{lease.EndpointHost}:{lease.EndpointPort}" : null;

                var boundForHost = new List<string>();
                foreach (var ((boundHostId, _), (username, expiresUtc)) in hostUserBindings)
                {
                    if (boundHostId != h.Id || expiresUtc <= now) continue;
                    boundForHost.Add(username);
                    bindingRows.Add(new NestDiagnosticBindingRow(h.Id, h.Name, lease?.Ipv4, username, expiresUtc));
                }
                boundForHost.Sort(StringComparer.OrdinalIgnoreCase);

                int resCount = hostResources.Count(r => r.HostId == h.Id);
                hostRows.Add(new NestDiagnosticHostRow(
                    h.Id,
                    h.Name,
                    isOnline,
                    h.NotForCodex,
                    h.PreviewUntil is not null,
                    lease?.Ipv4,
                    wgEndpoint,
                    boundForHost.ToArray(),
                    resCount,
                    relaySlotsForHost(h.Id)));
            }

            var resRows = new List<NestDiagnosticResourceRow>(hostResources.Length);
            foreach (var r in hostResources.OrderBy(x => x.HostId).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                var h = findHost?.Invoke(r.HostId);
                string hostName = h?.Name ?? r.HostId;
                bool isOnline = online?.Invoke(r.HostId) == true;
                string? hostWgIp = ipam.FindActive(HostOwnerPrefix + r.HostId)?.Ipv4;
                string? accessUrl = HostResourceProtocol.FormatAccessUrl(hostWgIp, r.Protocol, r.Port, r.Path);
                resRows.Add(new NestDiagnosticResourceRow(
                    r.Id, r.HostId, hostName, r.Name, r.Kind, r.Protocol, r.Port,
                    r.SharedWith, isOnline, hostWgIp, accessUrl, r.PublishedBy));
            }

            return (wgSnapshot.PrivatePool, wgSnapshot.DefaultUdpPort, activeLeases, tombstonedLeases,
                hostRows.ToArray(),
                bindingRows.OrderBy(b => b.HostName, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.Username, StringComparer.OrdinalIgnoreCase).ToArray(),
                resRows.ToArray());
        }
    }

    private (int Status, NestReply Reply) ExecuteCore(NestCommand command, string? token, string source,
        Action<NestMachineManagementReply> managementCommitted)
    {
        if (command.Op == "host-register")
        {
            lock (gate) return RegisterHost(command, token);
        }
        if (command.Op == "host-wg-register")
        {
            lock (gate) return RegisterHostWireGuard(command, token, source);
        }
        if (command.Op is "host-wg-user-bind" or "host-wg-user-unbind")
        {
            lock (gate) return BindHostWireGuardUser(command, token, source);
        }
        if (command.Op is "host-resource-sync" or "host-resource-list" or "host-resource-smb-sync")
        {
            lock (gate) return ExecuteHostResource(command, token);
        }
        if (command.Op is "seed-create" or "codex-seed-create" or "codex-seed-status")
        {
            if (command.Op != "seed-create" && !IsAgenticEnabled) return Error(403, AgenticDisabledMessage);
            lock (gate) return CreateSeed(command, token);
        }
        if (command.Op == "seed-check")
        {
            var host = findHost?.Invoke(command.HostId);
            return host is not null && Wire.SecretEquals(token, host.HostKey) && SeedGrant(host.Id, command.Code) is not null
                ? Ok() : Error(403, "Bird Seed access was not accepted.");
        }
        if (command.Op == "reservation-check" && reservations is not null)
        {
            if (!IsAgenticEnabled) return Error(403, AgenticDisabledMessage);
            lock (gate)
            {
                var lease = reservations.Verify(command, token, (owner, host) =>
                    FindAccount(owner) is { Banned: false, MustChange: false } account && CanReserve(account, host) &&
                    (command.Code is null || FindGrant(host.Id, command.Code) is { } grant && SameName(grant.Owner, owner)));
                return lease is null ? Error(403, "The reservation is no longer active for this machine.")
                    : (200, new NestReply(Reservation: lease));
            }
        }
        if (command.Op is "login" or "register" or "password")
        {
            using var perSource = sourceRate.AttemptAcquire(source);
            if (!perSource.IsAcquired) return Error(429, "Too many account attempts. Try again in a minute.");
            using var total = passwordRate.AttemptAcquire();
            if (!total.IsAcquired || !passwordWorkers.Wait(500))
                return Error(429, "Too many account attempts. Try again in a minute.");
            try
            {
                if (command.ToolActivity is { } invalid && !invalid.Valid()) return Error(400, "Invalid tool activity.");
                var result = command.Op == "password" ? ChangePassword(token, command.Password) : SignIn(command, source);
                if (result.Item1 == 200 && result.Item2.Login is { } login && command.ToolActivity is { } tool)
                    lock (gate)
                        if (FindAccount(login.Username) is { } account) RecordAccountTool(account, tool);
                return result;
            }
            finally { passwordWorkers.Release(); }
        }
        if (command.Op is "tv-nearby-cast-receiver-state" or "tv-nearby-cast-receiver-reply" or "tv-nearby-cast-receiver-close" or "tv-nearby-cast-receiver-inbox")
        {
            using var perSource = castReceiverRate.AttemptAcquire(source);
            if (!perSource.IsAcquired) return Error(429, "Too many TV cast attempts.");
            return NearbyCastReceiverUnlocked(command, token);
        }
        lock (gate)
        {
            if (command.Op is "device-login-start" or "device-login-claim")
            {
                using var perSource = sourceRate.AttemptAcquire(source);
                if (!perSource.IsAcquired) return Error(429, "Too many device sign-in attempts.");
                try
                {
                    if (command.Op == "device-login-start") return (200, new NestReply(DeviceLink: deviceLogins.Start(command.DeviceLink?.Name, source)));
                    string owner = deviceLogins.Claim(command.DeviceLink?.Id, command.DeviceLink?.Secret);
                    return FindAccount(owner) is { Banned: false, MustChange: false } linked ? SignedIn(linked) : Error(403, "The approving account is unavailable.");
                }
                catch (DeviceLoginRejected ex) { return Error(ex.Status, ex.Message); }
            }
            if (command.Op == "seed-claim") return RateLimitedSeed(() => RedeemGuest(command.Code));
            if (FindSession(token) is not { } account) return Error(401, "Sign in to Nest again.");
            if (command.ToolActivity is { } tool)
            {
                if (!tool.Valid()) return Error(400, "Invalid tool activity.");
                if (command.Op != "collaboration") RecordAccountTool(account, tool, ToolMachineName(account, command));
            }
            if (command.Op == "logout")
            {
                ChangeSessions(() => sessions.Remove(TokenKey(token!)));
                return Ok();
            }
            if (!IsAgenticEnabled && NestProtocol.IsAgenticRole(account.Role))
                return Error(403, AgenticDisabledMessage);
            if (account.MustChange) return Error(403, "Set a new password before using your saved hosts.");
            if (command.Op is "mfa-status" or "mfa-enroll-start" or "mfa-enroll-confirm" or "mfa-disable" or "mfa-recovery-regenerate")
                return ExecuteMfa(command, account);
            if (RequiresMfaEnrollment(account))
                return Error(403, "Two-factor authentication enrollment is required before accessing Nest resources.");
            if (command.Op == "machine-management") return ManageMachines(command.MachineManagement, account, managementCommitted);
            if (command.Op is "tv-nearby-cast-start" or "tv-nearby-cast-state" or "tv-nearby-cast-close" or "tv-nearby-cast-deliver")
                return NearbyCastPhone(command, account, TokenKey(token!));
            if (command.Op is "tv-link-offer" or "tv-link-join" or "tv-link-state" or "tv-link-update" or "tv-link-close" or
                "tv-cast-ready" or "tv-cast-away" or "tv-cast-list" or "tv-cast-start" or "tv-cast-reply" or "tv-cast-close")
                return TvLink(command.Op, command.TvLink, account, TokenKey(token!));
            if (command.Op == "device-login-approve")
            {
                using var perSource = sourceRate.AttemptAcquire(source);
                if (!perSource.IsAcquired) return Error(429, "Too many device sign-in attempts.");
                try { return (200, new NestReply(DeviceLink: deviceLogins.Approve(command.DeviceLink?.Code, account.Username, command.DeviceLink?.Name))); }
                catch (DeviceLoginRejected ex) { return Error(ex.Status, ex.Message); }
            }
            if (command.Op is "admin-panel-open" or "admin-panel-proof")
                return IsAgenticEnabled ? AgentPanel(command, account) : Error(403, AgenticDisabledMessage);
            if (command.Op == "admin-machines")
            {
                if (account.Role != "Admin") return Error(403, "A Nest Admin role is required.");
                ObserveOfflineRecentActivity();
                bool agenticOn = IsAgenticEnabled;
                var names = ActivitySessionNames(account);
                return (200, new NestReply(Role: account.Role, Inventory: (inventory?.Invoke() ?? []).Where(h => h.PreviewUntil is null).Select(host =>
                {
                    var report = hostReports.GetValueOrDefault(host.Id);
                    bool connected = online?.Invoke(host.Id) == true;
                    return new NestAdminMachine(host.Id, host.Name, findHost?.Invoke(host.Id) is not null, connected, host.NotForCodex,
                        FreshReport(report.Seen, connected) ? report.Report?.Controller : null,
                        report.Report is not null ? report.Seen : null, registeredHosts.Any(r => r.Id == host.Id),
                        FreshReport(report.Seen, connected) ? report.Report?.Viewers : null,
                        FreshReport(report.Seen, connected) ? report.Report?.Activity : null,
                        ReviewRequired: registeredHosts.Any(r => r.Id == host.Id && r.Pending is not null),
                        HostVersion: report.Report?.Version, HostBuild: report.Report?.Build,
                        RecentActivityAt: RecentActivity(host.Id)?.At,
                        RecentTriggers: WithActivitySessionNames(RecentActivity(host.Id)?.Triggers, names),
                        RecentCodexTriggers: agenticOn ? WithActivitySessionNames(RecentActivity(host.Id)?.CodexTriggers, names) : null, VideoCapacity: report.Report?.VideoCapacity,
                        VideoTiming: FreshReport(report.Seen, connected) ? report.Report?.VideoTiming : null);
                }).OrderByDescending(h => h.RecentActivityAt).ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.Id, StringComparer.Ordinal).ToArray(),
                    RecentCodexTriggers: agenticOn ? AccountToolHistory(account, names) : null,
                    AgenticEnabled: agenticOn));
            }
            if (command.Op is "admin-routing-read" or "admin-routing-save") return AdminRouting(command, account);
            if (command.Op == "admin-connect")
            {
                if (account.Role != "Admin") return Error(403, "A Nest Admin role is required.");
                var host = findHost?.Invoke(command.HostId);
                var registered = registeredHosts.FirstOrDefault(h => h.Id == command.HostId);
                if (host is null) return Error(403, "This machine is blocked or no longer enrolled.");
                if (host.PreviewUntil is not null) return Error(403, "Use the pending request's administrator preview until enrollment is approved.");
                if (registered is null || registered.Pending is not null) return Error(409, "This host needs an approved check-in before connecting.");
                if (registered.Kind == "runner") return Error(409, "This enrollment is a job runner, not a desktop host.");
                var existing = account.Profiles.FirstOrDefault(p => IsManagedHost(p, host.Id));
                return existing is not null ? (200, new NestReply(Profiles: [WithProfileInventory(account, existing)])) :
                    AddGrant(account, host, registered.Target, registered.RelayUrl, Guid.NewGuid(), registered.Kind, adminOnly: true);
            }
            if (command.Op is "message-reply" or "message-reply-receipt")
                return IsAgenticEnabled ? HumanReply(command, account) : Error(403, AgenticDisabledMessage);
            if (command.Op == "activity-feed")
                return IsAgenticEnabled ? (200, new NestReply(RecentCodexTriggers: WorkspaceActivity(account))) : Error(403, AgenticDisabledMessage);
            if (command.Op == "message-feed")
                return IsAgenticEnabled
                    ? (200, new NestReply(Collaboration: HasCollaborationStore ? Collaboration.MessageFeed(account.Username, account.Role == "Admin") : new NestCollaborationReply("", MessageFeed: [])))
                    : Error(403, AgenticDisabledMessage);
            if (command.Op == "collaboration")
            {
                if (!IsAgenticEnabled) return Error(403, AgenticDisabledMessage);
                if (!account.Collaboration) return Error(403, "A Nest administrator must enable collaboration for this user.");
                if (command.Collaboration is null) return Error(400, "Supply a collaboration request.");
                try
                {
                    var collaborationReply = Collaboration.Execute(account.Username, command.Collaboration,
                        name => FindAccount(name) is { Banned: false, MustChange: false, Collaboration: true },
                        hostId => findHost?.Invoke(hostId) is { } host && CanReserve(account, host),
                        hostId => findHost?.Invoke(hostId) is { } host && (!NestProtocol.IsAgenticRole(account.Role) || !host.NotForCodex) &&
                            (account.Role == "Admin" || HasHostAssignment(account, host)), account.Role == "Admin", ActiveHumanSender);
                    if (command.ToolActivity is { } collaborationTool)
                    {
                        string? thread = Collaboration.OwnedThread(account.Username, command.Collaboration.Agent);
                        string? machine = command.Collaboration.Op is "custody-status" or "custody-checkout" or "custody-checkin"
                            ? findHost?.Invoke(command.Collaboration.HostId)?.Name : null;
                        RecordAccountTool(account, thread is null ? collaborationTool : collaborationTool with { Thread = thread }, machine);
                    }
                    return (200, new NestReply(Collaboration: collaborationReply));
                }
                catch (CollaborationRejected ex) { return Error(ex.Status, ex.Message); }
            }
            if (command.Op == "control-proof")
            {
                if (!NestControlProof.ValidChallenge(command.Challenge)) return Error(400, "Invalid control challenge.");
                var host = findHost?.Invoke(command.HostId);
                if (host is null || host.PreviewUntil is not null) return Error(403, "This host is not enrolled.");
                if (NestProtocol.IsAgenticRole(account.Role) && host.NotForCodex) return Error(403, "This machine is marked Not For Agentic.");
                // The host independently authenticates access to the desktop. This proof only establishes account identity.
                return (200, new NestReply(ControlProof: NestControlProof.Issue(host.Id, host.HostKey,
                    account.Username, command.Challenge!, DateTimeOffset.UtcNow)));
            }
            if (command.Op == "wireguard")
            {
                if (command.WireGuard?.Op is "register" or "revoke")
                {
                    using var writePermit = accountWriteRate.AttemptAcquire(account.Username.ToLowerInvariant());
                    if (!writePermit.IsAcquired) return Error(429, "Too many WireGuard configuration changes.");
                }
                return ExecuteWireGuard(command.WireGuard, account);
            }
            if (command.Op == "resources-shared-to-me") return ListResourcesSharedToAccount(account);
            if (command.Op == "resource-smb-connect") return BrokerSmbConnect(command, account, source);
            if (command.Op == "seed-redeem") return RateLimitedSeed(() => RedeemSeed(command.Code, account));
            if (reservations is not null && command.Op is "machines" or "reservation-acquire" or "reservation-release")
                return IsAgenticEnabled
                    ? reservations.Viewer(command, account.Username, host => CanReserve(account, host), TagsFor)
                    : Error(403, AgenticDisabledMessage);
            if (command.Op == "session-activity")
            {
                using var perSource = sessionActivityRate.AttemptAcquire(source);
                if (!perSource.IsAcquired) return Error(429, "Too many session activity updates.");
                return ConnectionActivity(command, account, token!);
            }
            if (command.Op == "list")
            {
                ObserveOfflineRecentActivity();
                bool agenticOn = IsAgenticEnabled;
                var names = ActivitySessionNames(account);
                var profiles = account.Profiles.Where(p => AccountMayUse(account, p)).Select(p => WithProfileInventory(account, p, names))
                    .OrderByDescending(p => p.RecentActivityAt).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id).ToArray();
                return (200, new NestReply(Profiles: profiles, Role: account.Role, SessionExpires: sessions[TokenKey(token!)].Expires,
                    RecentCodexTriggers: agenticOn ? AccountToolHistory(account, names) : null,
                    AgenticEnabled: agenticOn));
            }
            if (command.Op == "remove")
            {
                using var writePermit = accountWriteRate.AttemptAcquire(account.Username.ToLowerInvariant());
                if (!writePermit.IsAcquired) return Error(429, "Too many profile changes.");
                return Remove(account, command.Id);
            }
            if (command.Op is "add" or "update")
            {
                using var writePermit = accountWriteRate.AttemptAcquire(account.Username.ToLowerInvariant());
                if (!writePermit.IsAcquired) return Error(429, "Too many profile changes.");
                if (command.Profile is not { } profile || !NestProtocol.ValidProfile(profile))
                    return Error(400, "This pairing cannot be saved to Nest.");
                return SaveProfile(account, profile, command.Op == "add");
            }
            return Error(400, "Unknown Nest operation.");
        }

        (int, NestReply) RateLimitedSeed(Func<(int, NestReply)> redeem)
        {
            using var perSource = seedSourceRate.AttemptAcquire(source);
            if (!perSource.IsAcquired) return Error(429, "Too many Bird Seed attempts. Try again in a minute.");
            using var total = seedRate.AttemptAcquire();
            return total.IsAcquired ? redeem()
                : Error(429, "Too many Bird Seed attempts. Try again in a minute.");
        }
    }

    private (int, NestReply) CreateSeed(NestCommand command, string? token)
    {
        var host = findHost?.Invoke(command.HostId);
        if (host is null || !Wire.SecretEquals(token, host.HostKey)) return Error(403, "Host enrollment was not accepted.");
        if (host.NotForCodex && command.Op is "codex-seed-create" or "codex-seed-status")
            return Error(403, "This machine is marked Not For Codex.");
        if (command.Op == "codex-seed-status")
            return SeedCodeHash(command.Code) is { } hash && seeds.TryGetValue(hash, out var pending) &&
                pending.Codex && pending.HostId == host.Id && pending.Expires > DateTimeOffset.UtcNow
                ? Ok() : Error(404, "There is no unclaimed Codex Seed.");
        if (command.Op == "codex-seed-create")
        {
            _ = Accounts;
            return registeredHosts.FirstOrDefault(r => r.Id == host.Id) is { Kind: "service", Pending: null } registered
                ? IssueCodexSeed(host, registered.Target)
                : Error(409, "Wait for the Windows service to check in with an approved certificate.");
        }
        return CreateSeed(host, command.Target);
    }

    internal (int, NestReply) IssueSeed(NestCommand command)
    {
        lock (gate)
        {
            var host = findHost?.Invoke(command.HostId);
            if (host is null) return Error(403, "This machine is not an allowed enrollment.");
            if (host.PreviewUntil is not null) return Error(403, "Approve enrollment before issuing access to this machine.");
            return command.Op switch
            {
                "presentation-create" => IssuePresentation(host, command.Target),
                "codex-seed-create" => IssueCodexSeed(host, command.Target),
                _ => CreateSeed(host, command.Target)
            };
        }
    }

    private (int, NestReply) CreateSeed(Enrollment host, BirdSeedTarget? target, bool codex = false)
    {
        if (target is null || !NestProtocol.ValidSeedTarget(target))
            return Error(400, "Supply the host address, port and certificate fingerprint.");
        var now = DateTimeOffset.UtcNow;
        var replaced = seeds.Where(s => s.Value.Expires <= now || (s.Value.HostId == host.Id && s.Value.Codex == codex))
            .Select(s => s.Key).ToArray();
        if (seeds.Count - replaced.Length >= 8192) return Error(409, "Nest has reached its Bird Seed limit.");
        string code = NewSeedCode();
        var expires = now.AddMinutes(10);
        if (codex && guestSeeds.Any(s => s.HostId == host.Id && s.Mode == "codex"))
            Save(Accounts, updatedGuestSeeds: guestSeeds.Where(s => s.HostId != host.Id || s.Mode != "codex").ToArray());
        foreach (var key in replaced) seeds.Remove(key);
        seeds.Add(TokenKey(code), new Seed(Guid.NewGuid(), host.Id, target, now, expires, codex));
        return (200, new NestReply(Seed: codex ? new BirdSeed(code, expires, "codex", GuestRelay(host)) : new BirdSeed(code, expires)));
    }

    private (int, NestReply) RedeemSeed(string? value, Account account)
    {
        if (SeedCodeHash(value) is not { } key)
            return Error(400, "Enter the 12-character Bird Seed code.");
        if (FindPresentation(key) is { } presentation && findHost?.Invoke(presentation.HostId) is { } presenter)
            return SavePresentation(account, presentation, presenter);
        if (!seeds.TryGetValue(key, out var seed) || seed.Codex || seed.Expires <= DateTimeOffset.UtcNow ||
            findHost?.Invoke(seed.HostId) is not { } host)
            return Error(404, "This Bird Seed has expired, was used, or is invalid.");
        var result = AddGrant(account, host, seed.Target, GuestRelay(host), seed.Id);
        if (result.Status == 200) seeds.Remove(key);
        return result;
    }

    private (int Status, NestReply Reply) AddGrant(Account account, Enrollment host, BirdSeedTarget target,
        string relayUrl, Guid id, string? managedKind = null, bool adminOnly = false)
    {
        if (account.Role == "Codex" && host.NotForCodex) return Error(403, "This machine is marked Not For Codex.");
        if (account.Profiles.Length >= NestProtocol.MaxProfiles || grants.Length >= 32768)
            return Error(409, "Nest has reached its saved host or access grant limit.");
        string access = NestProtocol.BirdSeedKeyPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var endpoint = new CloudEndpoint("BiRD Nest", relayUrl, host.Id, access);
        bool deployedLan = managedKind is not null && !new UriBuilder("http", target.Host).Uri.IsLoopback;
        var connection = new Connection(target.Host, target.Port, target.Fingerprint, access)
            { Cloud = [endpoint], Route = deployedLan ? "local-first" : "cloud" };
        var profile = new NestProfile(id, host.Name, connection, 1, Managed: managedKind is not null, HostKind: managedKind);
        if (!NestProtocol.ValidProfile(profile)) return Error(400, "The host's Nest connection details are invalid.");
        var grant = new Grant(id, host.Id, account.Username, TokenKey(access), DateTimeOffset.UtcNow, adminOnly);
        Save(Accounts.Select(a => ReferenceEquals(a, account) ? a with { Profiles = [.. a.Profiles, profile] } : a).ToArray(),
            [.. grants, grant]);
        return (200, new NestReply(Profiles: [WithProfileInventory(account, profile)]));
    }

    internal Guid? SeedGrant(string hostId, string? key)
    {
        lock (gate)
        {
            if (NestProtocol.IsAdminPanelKey(key)) return IsAgenticEnabled ? PanelGrantId(hostId, key) : null;
            if (LocalViewerGrantId(hostId, key) is { } localViewer) return localViewer;
            if (NestProtocol.IsCodexKey(key) && (!IsAgenticEnabled || findHost?.Invoke(hostId) is not { NotForCodex: false })) return null;
            if (NestProtocol.IsPresentationKey(key) || NestProtocol.IsCodexKey(key))
            {
                _ = Accounts;
                if (NestProtocol.IsPresentationKey(key) && NearbyCastGrant(hostId, key) is { } cast) return cast;
                var now = DateTimeOffset.UtcNow;
                return guestSeeds.FirstOrDefault(s => s.HostId == hostId && (s.Expires is null || s.Expires > now) &&
                    Wire.SecretEquals(key, s.Access))?.Id;
            }
            return FindGrant(hostId, key)?.Id;
        }
    }

    private Grant? FindGrant(string hostId, string? key)
    {
        if (!NestProtocol.IsBirdSeedKey(key)) return null;
        _ = Accounts;
        string hash = TokenKey(key!);
        var grant = grants.FirstOrDefault(g => g.HostId == hostId && Wire.SecretEquals(hash, g.KeyHash));
        return grant is not null && FindAccount(grant.Owner) is { Banned: false, MustChange: false } account &&
            (!grant.AdminOnly || account.Role == "Admin") &&
            (!NestProtocol.IsAgenticRole(account.Role) || (IsAgenticEnabled && findHost?.Invoke(hostId) is { NotForCodex: false })) &&
            account.Profiles.Any(p => p.Id == grant.Id) ? grant : null;
    }

    private bool AccountMayUse(Account account, NestProfile profile) => !NestProtocol.IsAgenticRole(account.Role) ||
        (IsAgenticEnabled && !profile.Endpoint.Cloud.Any(e => findHost?.Invoke(e.HostId) is { NotForCodex: true }));

    internal Guid[] RevokeActiveAgenticAccess()
    {
        lock (gate)
        {
            _ = Accounts;
            var ids = new HashSet<Guid>();
            var agenticUsers = Accounts.Where(a => NestProtocol.IsAgenticRole(a.Role))
                .Select(a => a.Username)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var g in grants)
            {
                if (agenticUsers.Contains(g.Owner))
                    ids.Add(g.Id);
            }
            foreach (var s in guestSeeds)
            {
                if (NestProtocol.IsCodexKey(s.Access))
                    ids.Add(s.Id);
            }
            foreach (var p in panelGrants.Values)
                ids.Add(p.Id);
            panelGrants.Clear();

            foreach (var key in seeds.Where(kv => kv.Value.Codex).Select(kv => kv.Key).ToArray())
                seeds.Remove(key);

            if (agenticUsers.Count > 0)
            {
                foreach (var username in agenticUsers)
                    deviceLogins.Revoke(username);
                ChangeSessions(() =>
                {
                    foreach (var key in sessions.Where(kv => agenticUsers.Contains(kv.Value.Username)).Select(kv => kv.Key).ToArray())
                        sessions.Remove(key);
                });
            }
            return ids.ToArray();
        }
    }

    private bool CanReserve(Account account, Enrollment host) => host.WorkerEligible && HasHostAssignment(account, host);
    private bool HasHostAssignment(Account account, Enrollment host) => NestReservations.HasPairing(host, account.Profiles) ||
        account.Profiles.Any(profile => profile.Endpoint.Cloud.Any(cloud => cloud.HostId == host.Id &&
            NestProtocol.IsBirdSeedKey(cloud.Key) && grants.Any(g => g.Id == profile.Id && g.HostId == host.Id &&
                g.Owner == account.Username && Wire.SecretEquals(TokenKey(cloud.Key), g.KeyHash))));

    internal BirdSeedAdminReply AdminSeeds(NestCommand command)
    {
        lock (gate)
        {
            var current = Accounts;
            var now = DateTimeOffset.UtcNow;
            if (command.Op == "seed-revoke" && command.Id != Guid.Empty)
            {
                if (guestSeeds.FirstOrDefault(s => s.Id == command.Id) is { } guest)
                {
                    var updated = current.Select(a => a.Profiles.Any(p => p.Id == guest.Id && p.Endpoint.Token == guest.Access)
                        ? a with { Profiles = a.Profiles.Where(p => p.Id != guest.Id || p.Endpoint.Token != guest.Access).ToArray() } : a).ToArray();
                    Save(updated, updatedGuestSeeds: guestSeeds.Where(s => s.Id != guest.Id).ToArray());
                    current = Accounts;
                }
                else if (grants.FirstOrDefault(g => g.Id == command.Id) is { } grant)
                    Save(current.Select(a => a.Username == grant.Owner ? a with { Profiles = a.Profiles.Where(p => p.Id != grant.Id).ToArray() } : a)
                        .ToArray(), grants.Where(g => g.Id != grant.Id).ToArray());
                foreach (var key in seeds.Where(pair => pair.Value.Id == command.Id).Select(pair => pair.Key).ToArray()) seeds.Remove(key);
            }
            else if (command.Op != "seeds") throw new ArgumentException("Unknown Bird Seed action.");
            string Name(string hostId) => findHost?.Invoke(hostId)?.Name ?? hostId;
            var managed = current.SelectMany(a => a.Profiles).Where(p => p.Managed).Select(p => p.Id).ToHashSet();
            return new BirdSeedAdminReply(grants.Select(g => new BirdSeedAccess(g.Id, g.HostId, Name(g.HostId), g.Owner, g.Since, null,
                    Managed: managed.Contains(g.Id)))
                .Concat(seeds.Values.Where(s => s.Expires > now).Select(s =>
                    new BirdSeedAccess(s.Id, s.HostId, Name(s.HostId), null, s.Since, s.Expires, Mode: s.Codex ? "codex-pending" : null)))
                .Concat(guestSeeds.Where(s => s.Expires is null || s.Expires > now).Select(s =>
                    new BirdSeedAccess(s.Id, s.HostId, Name(s.HostId), null, s.Since, s.Expires, Mode: s.Mode)))
                .OrderByDescending(s => s.Since).ToArray());
        }
    }

    private (int, NestReply) SignIn(NestCommand command, string source)
    {
        var name = command.Username?.Trim();
        if (!ValidUsername(name) || !ValidPassword(command.Password))
            return Error(400, "Use a 3–32 character username and a 12–128 character password.");
        if (command.Op == "register")
        {
            lock (gate)
            {
                if (FindAccount(name!) is not null) return Error(409, "That username is already in use.");
                if (Accounts.Length >= MaxPublicAccounts || Accounts.Count(a => a.SelfRegistered) >= MaxPublicAccounts)
                    return Error(409, "Public registration capacity has been reached. Ask a Nest administrator to create your account.");
            }
            byte[] salt = RandomNumberGenerator.GetBytes(32);
            var created = new Account(name!, salt, Hash(command.Password!, salt), false, false, [], [], SelfRegistered: true);
            lock (gate)
            {
                if (FindAccount(name!) is not null) return Error(409, "That username is already in use.");
                if (Accounts.Length >= MaxPublicAccounts || Accounts.Count(a => a.SelfRegistered) >= MaxPublicAccounts)
                    return Error(409, "Public registration capacity has been reached. Ask a Nest administrator to create your account.");
                if (!IsLocalRegistrationSource(source))
                {
                    using var perSourceReg = registerSourceRate.AttemptAcquire(source);
                    if (!perSourceReg.IsAcquired) return Error(429, "Too many public registrations from this address. Try again later.");
                    using var globalReg = registerRate.AttemptAcquire();
                    if (!globalReg.IsAcquired) return Error(429, "Too many public registrations right now. Try again later.");
                }
                Save([.. Accounts, created]);
                return SignedIn(created);
            }
        }

        Account? account;
        lock (gate)
        {
            account = FindAccount(name!);
            if (account is not null && IsAccountLockedLocked(account.Username))
                return Error(429, "Too many failed sign-in attempts. Try again later.");
        }
        byte[] digest = Hash(command.Password!, account?.Salt ?? dummySalt);
        try
        {
            if (account is null || !CryptographicOperations.FixedTimeEquals(digest, account.Hash))
            {
                if (account is not null)
                {
                    lock (gate) RecordFailedLoginLocked(account.Username);
                }
                return Error(401, "Username or password was not accepted.");
            }
            lock (gate)
            {
                var current = FindAccount(name!);
                if (current is not { Banned: false } || !ReferenceEquals(current.Hash, account.Hash))
                {
                    if (current is not null && !current.Banned) RecordFailedLoginLocked(current.Username);
                    return Error(401, "Username or password was not accepted.");
                }
                if (current.PasswordDisabled)
                    return Error(403, "This account signs in through SSO.");
                if (IsAccountLockedLocked(current.Username))
                    return Error(429, "Too many failed sign-in attempts. Try again later.");
                if (!IsAgenticEnabled && NestProtocol.IsAgenticRole(current.Role))
                    return Error(403, AgenticDisabledMessage);
                if (current.TotpSecret is { Length: >= NestTotp.SecretBytes } secret)
                {
                    if (string.IsNullOrWhiteSpace(command.TotpCode))
                        return (401, new NestReply(Error: "Enter your 6-digit authenticator code or a recovery code.", MfaRequired: true));
                    if (NestTotp.Verify(secret, command.TotpCode, SessionNow, current.LastTotpStep, out long acceptedStep))
                    {
                        var updated = current with { LastTotpStep = acceptedStep };
                        Replace(current, updated);
                        current = updated;
                    }
                    else if (NestTotp.TryConsumeRecoveryCode(current.RecoverySalt, current.RecoveryCodeHashes, command.TotpCode, out var remaining))
                    {
                        var updated = current with { RecoveryCodeHashes = remaining };
                        Replace(current, updated);
                        current = updated;
                    }
                    else
                    {
                        RecordFailedLoginLocked(current.Username);
                        return Error(401, "Authenticator code was not accepted.");
                    }
                }
                accountLockouts.Remove(current.Username);
                return SignedIn(current);
            }
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    private bool IsAccountLockedLocked(string username)
    {
        if (!accountLockouts.TryGetValue(username, out var state)) return false;
        var now = SessionNow;
        if (now < state.LockedUntil) return true;
        if ((now - state.LastFailureUtc) > TimeSpan.FromMinutes(30))
            accountLockouts.Remove(username);
        return false;
    }

    private void RecordFailedLoginLocked(string username)
    {
        var now = SessionNow;
        if (accountLockouts.Count >= MaxAccounts * 2)
        {
            foreach (var key in accountLockouts
                .Where(kv => now >= kv.Value.LockedUntil && (now - kv.Value.LastFailureUtc) > TimeSpan.FromMinutes(30))
                .Select(kv => kv.Key)
                .ToArray())
            {
                accountLockouts.Remove(key);
            }
        }
        int prior = accountLockouts.TryGetValue(username, out var existing) &&
            (now - existing.LastFailureUtc) <= TimeSpan.FromMinutes(30)
            ? existing.ConsecutiveFailures
            : 0;
        int next = prior + 1;
        TimeSpan lockDuration = next switch
        {
            >= 12 => TimeSpan.FromMinutes(15),
            >= 8 => TimeSpan.FromMinutes(5),
            >= 5 => TimeSpan.FromMinutes(1),
            _ => TimeSpan.Zero
        };
        accountLockouts[username] = new AccountLockoutState(
            next,
            lockDuration > TimeSpan.Zero ? now.Add(lockDuration) : DateTimeOffset.MinValue,
            now);
    }

    private (int, NestReply) ChangePassword(string? token, string? password)
    {
        if (!ValidPassword(password)) return Error(400, "Use a password between 12 and 128 characters.");
        lock (gate)
        {
            if (FindSession(token) is not { MustChange: true } acct || acct.PasswordDisabled)
                return Error(401, "Sign in with your temporary password.");
        }
        byte[] salt = RandomNumberGenerator.GetBytes(32);
        byte[] hash = Hash(password!, salt);
        lock (gate)
        {
            if (FindSession(token) is not { MustChange: true } account || account.PasswordDisabled)
                return Error(401, "Sign in with your temporary password.");
            var updated = account with { Salt = salt, Hash = hash, MustChange = false };
            Replace(account, updated);
            accountLockouts.Remove(account.Username);
            Revoke(account.Username);
            return SignedIn(updated);
        }
    }

    private (int, NestReply) SaveProfile(Account account, NestProfile profile, bool add)
    {
        // Interface hints are current reply metadata, never saved connection settings.
        profile = ClearProfileInventory(profile) with { Endpoint = profile.Endpoint with { LocalNetworks = null } };
        if (!AccountMayUse(account, profile)) return Error(403, "This machine is marked Not For Codex.");
        var existing = account.Profiles.FirstOrDefault(p => p.Id == profile.Id);
        if (add)
        {
            // Retries cannot overwrite a newer edit or resurrect a deleted import.
            if (existing is not null || account.Removed.Contains(profile.Id)) return Ok();
            if (account.Profiles.Length >= NestProtocol.MaxProfiles) return Error(409, "Nest has reached its saved host limit.");
            Replace(account, account with { Profiles = [.. account.Profiles, profile with { Version = 1, Managed = false, HostKind = null }] });
        }
        else
        {
            if (existing is null || profile.Version != existing.Version) return Error(409, "This host changed on another viewer. Refresh and try again.");
            bool protectedGrant = existing.Managed || grants.Any(g => g.Id == existing.Id && SameName(g.Owner, account.Username));
            if (protectedGrant && ((profile.Endpoint with { Cloud = existing.Endpoint.Cloud, Route = existing.Endpoint.Route }) != existing.Endpoint ||
                !profile.Endpoint.Cloud.SequenceEqual(existing.Endpoint.Cloud)))
                return Error(400, "Nest manages the connection settings for this host.");
            var updated = profile with { Version = existing.Version + 1, Managed = existing.Managed, HostKind = existing.HostKind };
            Replace(account, account with { Profiles = account.Profiles.Select(p => p.Id == updated.Id ? updated : p).ToArray() });
        }
        return Ok();
    }

    private (int, NestReply) Remove(Account account, Guid id)
    {
        if (id == Guid.Empty) return Error(400, "Select a saved host.");
        if (account.Profiles.FirstOrDefault(p => p.Id == id) is not { } profile) return Ok();
        if (account.Removed.Length >= MaxRemoved) return Error(409, "Nest has reached its host removal limit.");
        var updated = account with { Profiles = account.Profiles.Where(p => p.Id != id).ToArray(), Removed = [.. account.Removed, id] };
        if (profile.Managed || grants.Any(g => g.Id == id && SameName(g.Owner, account.Username)))
            Save(Accounts.Select(a => ReferenceEquals(a, account) ? updated : a).ToArray(),
                grants.Where(g => g.Id != id || !SameName(g.Owner, account.Username)).ToArray());
        else Replace(account, updated);
        return Ok();
    }

    internal NestAdminReply Admin(NestAdminCommand command, Action<Guid[]>? disconnect = null)
    {
        // Compute PBKDF2 outside lock(gate) so admin account creation/resets never stall live relay sessions.
        string? preTemporary = null;
        byte[]? preSalt = null;
        byte[]? preHash = null;
        if (command.Op is "create" or "reset" or "oidc-unlink")
        {
            preTemporary = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            preSalt = RandomNumberGenerator.GetBytes(32);
            preHash = Hash(preTemporary, preSalt);
        }

        Guid[] revokedIds = [];
        NestAdminReply reply;
        lock (gate)
        {
            string? temporary = null;
            if (command.Op == "mfa-policy")
            {
                mfaPolicy = ValidMfaPolicy(command.MfaPolicy, strict: true);
                Save(Accounts);
            }
            else if (command.Op == "create")
            {
                string? name = command.Username?.Trim();
                if (!ValidUsername(name)) throw new ArgumentException("Use a 3–32 character username.");
                if (FindAccount(name!) is not null) throw new ArgumentException("That username is already in use.");
                if (Accounts.Length >= MaxAccounts) throw new ArgumentException("Nest has reached its account limit.");
                string role = string.IsNullOrWhiteSpace(command.Role) ? "User" : command.Role;
                if (role is not ("User" or "Admin" or "Codex" or "Agentic")) throw new ArgumentException("Unknown account role.");
                string canonicalRole = NestProtocol.IsAgenticRole(role) ? "Codex" : role;
                if (canonicalRole == "Codex" && !IsAgenticEnabled)
                    throw new ArgumentException("Agentic features are disabled on this Nest. Enable Agentic in Nest Configuration first.");
                temporary = preTemporary!;
                var created = new Account(name!, preSalt!, preHash!, false, true, [], [], canonicalRole, Collaboration: false, SelfRegistered: false);
                Save([.. Accounts, created]);
            }
            else if (command.Op != "list")
            {
                var account = FindAccount(command.Username ?? "") ?? throw new ArgumentException("Account was not found.");
                if (command.Op == "reset")
                {
                    temporary = preTemporary!;
                    Replace(account, account with { Salt = preSalt!, Hash = preHash!, MustChange = true });
                    accountLockouts.Remove(account.Username);
                    Revoke(account.Username);
                    revokedIds = CollectAndClearAccountActiveGrants(account.Username, adminOnly: false);
                }
                else if (command.Op is "ban" or "unban")
                {
                    Replace(account, account with { Banned = command.Op == "ban" });
                    if (command.Op == "unban") accountLockouts.Remove(account.Username);
                    Revoke(account.Username);
                    if (command.Op == "ban")
                    {
                        reservations?.RemoveOwner(account.Username);
                        revokedIds = CollectAndClearAccountActiveGrants(account.Username, adminOnly: false);
                    }
                }
                else if (command.Op == "role" && command.Role is "User" or "Admin" or "Codex" or "Agentic")
                {
                    string canonicalRole = NestProtocol.IsAgenticRole(command.Role) ? "Codex" : command.Role;
                    if (canonicalRole == "Codex" && !IsAgenticEnabled)
                        throw new ArgumentException("Agentic features are disabled on this Nest. Enable Agentic in Nest Configuration first.");
                    var revoke = grants.Where(g => g.AdminOnly && SameName(g.Owner, account.Username) && canonicalRole != "Admin").Select(g => g.Id).ToHashSet();
                    var changed = account with { Role = canonicalRole, Profiles = account.Profiles.Where(p => !revoke.Contains(p.Id)).ToArray() };
                    Save(Accounts.Select(a => ReferenceEquals(a, account) ? changed : a).ToArray(), grants.Where(g => !revoke.Contains(g.Id)).ToArray());
                    if (canonicalRole != "Admin")
                    {
                        var panelIds = CollectAndClearAccountActiveGrants(account.Username, adminOnly: true);
                        revokedIds = revoke.Concat(panelIds).Distinct().ToArray();
                    }
                }
                else if (command.Op is "collaboration-enable" or "collaboration-disable")
                {
                    if (command.Op == "collaboration-enable" && !IsAgenticEnabled)
                        throw new ArgumentException("Agentic features are disabled on this Nest. Enable Agentic in Nest Configuration first.");
                    Replace(account, account with { Collaboration = command.Op == "collaboration-enable" });
                }
                else if (command.Op == "mfa-reset")
                {
                    Replace(account, account with
                    {
                        TotpSecret = null,
                        PendingTotpSecret = null,
                        LastTotpStep = 0,
                        RecoverySalt = null,
                        RecoveryCodeHashes = null
                    });
                    accountLockouts.Remove(account.Username);
                    Revoke(account.Username);
                }
                else if (command.Op == "oidc-unlink")
                {
                    temporary = preTemporary!;
                    Replace(account, account with
                    {
                        Salt = preSalt!,
                        Hash = preHash!,
                        MustChange = true,
                        PasswordDisabled = false,
                        OidcIssuer = null,
                        OidcSubject = null,
                        OidcProviderName = null
                    });
                    accountLockouts.Remove(account.Username);
                    Revoke(account.Username);
                }
                else throw new ArgumentException("Unknown account action.");
            }
            reply = new NestAdminReply(Accounts.OrderBy(a => a.Username, StringComparer.OrdinalIgnoreCase)
                .Select(a => new NestAccountInfo(a.Username, a.Banned, a.MustChange, a.Profiles.Length, a.Role, a.Collaboration,
                    a.TotpSecret is { Length: >= NestTotp.SecretBytes }, a.OidcProviderName)).ToArray(), temporary);
        }
        if (revokedIds.Length > 0) disconnect?.Invoke(revokedIds);
        return reply;
    }

    private Guid[] CollectAndClearAccountActiveGrants(string username, bool adminOnly)
    {
        var ids = new List<Guid>();
        if (!adminOnly)
        {
            ids.AddRange(grants.Where(g => SameName(g.Owner, username)).Select(g => g.Id));
            foreach (var cast in nearbyCasts.Values.Where(c => SameName(c.Username, username)).ToArray())
            {
                ids.Add(cast.Id);
                nearbyCasts.Remove(cast.Id);
            }
        }
        foreach (var pair in panelGrants.Where(p => p.Value.Owner is not null && SameName(p.Value.Owner, username)).ToArray())
        {
            ids.Add(pair.Value.Id);
            panelGrants.Remove(pair.Key);
        }
        return ids.Distinct().ToArray();
    }

    private Account[] Accounts
    {
        get
        {
            if (accounts is not null) return accounts;
            var store = PrivateNestFile.Read<Store>(path, MaxStoreBytes);
            if (store is not null && store.Format is not (1 or 2)) throw new InvalidDataException("Unsupported Nest storage format.");
            grants = store?.Grants ?? [];
            workerTags = store?.WorkerTags ?? new(StringComparer.Ordinal);
            registeredHosts = store?.RegisteredHosts ?? [];
            guestSeeds = store?.GuestSeeds ?? [];
            accounts = store?.Accounts ?? [];
            mfaPolicy = ValidMfaPolicy(store?.MfaPolicy);
            LoadSessions(store?.LoginSessions);
            LoadRecentActivity(store?.RecentActivity);
            LoadAccountToolHistory(store?.RecentCodexActivity);
            LoadWireGuard(store?.WireGuard);
            LoadHostResources(store?.HostResources);
            LoadHostSmbCredentials(store?.HostSmbCredentials);
            LoadHostUserBindings(store?.HostUserBindings);
            // Older managed grants (or hosts that moved from loopback to LAN before
            // SaveRegistration auto-upgraded them) were locked to Cloud only. Upgrade
            // that imposed default once for RoutingDefaultsVersion < 2; subsequent user
            // routing choices persist.
            if (store is { RoutingDefaultsVersion: < 2 })
                Save(accounts.Select(a => a with { Profiles = a.Profiles.Select(p =>
                    p.Managed && p.Endpoint.Route == "cloud" &&
                    !new UriBuilder("http", p.Endpoint.Host).Uri.IsLoopback
                        ? p with { Endpoint = p.Endpoint with { Route = "local-first" }, Version = p.Version + 1 }
                        : p).ToArray() }).ToArray());
            return accounts;
        }
    }
    private Account? FindAccount(string username) => Accounts.FirstOrDefault(a => SameName(a.Username, username));
    internal bool HasAccounts { get { lock (gate) return Accounts.Length != 0; } }
    internal JsonElement Backup()
    {
        lock (gate)
            return JsonSerializer.SerializeToElement(new Store(2, Accounts, grants, workerTags, registeredHosts, guestSeeds, 2,
                RecentActivity: SnapshotRecentActivity(), RecentCodexActivity: SnapshotAccountTools(),
                WireGuard: SnapshotWireGuard(), HostResources: SnapshotHostResources(), MfaPolicy: mfaPolicy), Wire.Json);
    }
    internal static void ValidateBackup(JsonElement backup)
    {
        var store = backup.Deserialize<Store>(Wire.Json);
        if (store is not { Format: 1 or 2, Accounts.Length: <= MaxAccounts } ||
            store.Accounts.Any(a => a is not { Username.Length: > 0 and <= 32, Salt.Length: 32, Hash.Length: 32, Profiles: not null, Removed: not null }))
            throw new InvalidDataException("Invalid Nest account backup.");
    }
    internal static void RestoreBackup(string path, JsonElement backup) => PrivateNestFile.Write(path,
        (backup.Deserialize<Store>(Wire.Json) ?? throw new InvalidDataException("Invalid Nest account backup.")) with { LoginSessions = null }, MaxStoreBytes);
    private void Replace(Account old, Account updated) =>
        Save(Accounts.Select(a => ReferenceEquals(a, old) ? updated : a).ToArray());
    private void Save(Account[] updated, Grant[]? updatedGrants = null, Dictionary<string, string[]>? updatedWorkerTags = null,
        RegisteredHost[]? updatedHosts = null, GuestSeed[]? updatedGuestSeeds = null)
    {
        var hosts = updatedHosts ?? registeredHosts;
        var nextManagementStamp = NextManagementAccessStamp(updated, updatedGrants, updatedHosts);
        PrivateNestFile.Write(path, new Store(hosts.Length == 0 ? 1 : 2, updated, updatedGrants ?? grants, updatedWorkerTags ?? workerTags,
            hosts, updatedGuestSeeds ?? guestSeeds, 2, SnapshotSessions(updated), SnapshotRecentActivity(), SnapshotAccountTools(),
            SnapshotWireGuard(), SnapshotHostResources(), SnapshotHostUserBindings(), SnapshotHostSmbCredentials(), mfaPolicy), MaxStoreBytes);
        if (nextManagementStamp is not null) { machineManagementAccessStamp = nextManagementStamp; machineManagementGeneration++; }
        accounts = updated;
        if (updatedGrants is not null) grants = updatedGrants;
        if (updatedWorkerTags is not null) workerTags = updatedWorkerTags;
        registeredHosts = hosts;
        if (updatedGuestSeeds is not null) guestSeeds = updatedGuestSeeds;
    }

    private (int, NestReply) SignedIn(Account account)
    {
        var now = SessionNow;
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var expires = now + SessionLength;
        var absolute = now + MaxSessionLength;
        ChangeSessions(() =>
        {
            foreach (var key in sessions.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray()) sessions.Remove(key);
            foreach (var key in sessions.Where(p => SameName(p.Value.Username, account.Username))
                .OrderByDescending(p => p.Value.Expires).Skip(15).Select(p => p.Key).ToArray()) sessions.Remove(key);
            sessions.Add(TokenKey(token), new Session(account.Username, expires, CredentialStamp(account), absolute));
        });
        return (200, new NestReply(new NestLogin(account.Username, token, expires, account.MustChange, account.Role),
            AgenticEnabled: IsAgenticEnabled));
    }

    internal (int Status, string? Owner) AndroidTvInstallAccount(string? token)
    {
        lock (gate)
        {
            var account = FindSession(token);
            if (account is null) return (401, null);
            return account is { Role: "Admin", MustChange: false } ? (200, account.Username) : (403, null);
        }
    }

    internal sealed record WebViewerTarget(string Username, string Role, string ProfileName, Guid ProfileId,
        string HostId, string HostKey, string ViewerKey, Connection Connection, Guid? GrantId);

    internal bool HasActiveSession(string? token)
    {
        lock (gate) return FindSession(token) is { Banned: false };
    }

    internal bool IsSessionValidForUser(string? token, string expectedUsername)
    {
        lock (gate)
        {
            return FindSession(token) is { Banned: false, MustChange: false } account &&
                SameName(account.Username, expectedUsername) &&
                !RequiresMfaEnrollment(account) &&
                (IsAgenticEnabled || !NestProtocol.IsAgenticRole(account.Role));
        }
    }

    internal bool TryResolveWebTarget(string? token, Guid? profileId, string? hostId,
        out WebViewerTarget? target, out string error, out int statusCode)
    {
        target = null;
        lock (gate)
        {
            if (FindSession(token) is not { } account)
            {
                statusCode = 401;
                error = "Sign in to Nest again.";
                return false;
            }
            if (account.MustChange)
            {
                statusCode = 403;
                error = "Set a new password before connecting to machines.";
                return false;
            }
            if (RequiresMfaEnrollment(account))
            {
                statusCode = 403;
                error = "Two-factor authentication enrollment is required before accessing Nest resources.";
                return false;
            }
            if (!IsAgenticEnabled && NestProtocol.IsAgenticRole(account.Role))
            {
                statusCode = 403;
                error = AgenticDisabledMessage;
                return false;
            }

            NestProfile? profile = null;
            if (profileId is { } pid && pid != Guid.Empty)
                profile = account.Profiles.FirstOrDefault(p => p.Id == pid);
            else if (!string.IsNullOrWhiteSpace(hostId))
                profile = account.Profiles.FirstOrDefault(p => IsManagedHost(p, hostId) ||
                    p.Endpoint.Cloud.Any(c => string.Equals(c.HostId, hostId, StringComparison.Ordinal)));

            if (profile is null)
            {
                if (account.Role == "Admin" && !string.IsNullOrWhiteSpace(hostId) &&
                    findHost?.Invoke(hostId) is { PreviewUntil: null } adminHost &&
                    registeredHosts.FirstOrDefault(h => h.Id == adminHost.Id && h.Pending is null && h.Kind != "runner") is { } reg)
                {
                    var added = AddGrant(account, adminHost, reg.Target, reg.RelayUrl, Guid.NewGuid(), reg.Kind, adminOnly: true);
                    if (added.Status != 200 || added.Reply.Profiles is not { Length: > 0 })
                    {
                        statusCode = added.Status;
                        error = added.Reply.Error ?? "Could not issue administrator access to this machine.";
                        return false;
                    }
                    profile = added.Reply.Profiles[0];
                    account = FindAccount(account.Username)!;
                }
                else
                {
                    statusCode = 403;
                    error = "You do not have access to this machine.";
                    return false;
                }
            }

            if (!AccountMayUse(account, profile))
            {
                statusCode = 403;
                error = "This machine is restricted for your account role.";
                return false;
            }

            Enrollment? enrolled = null;
            CloudEndpoint? matchedCloud = null;
            foreach (var cloud in profile.Endpoint.Cloud)
            {
                if (!string.IsNullOrWhiteSpace(hostId) && !string.Equals(cloud.HostId, hostId, StringComparison.Ordinal))
                    continue;
                if (findHost?.Invoke(cloud.HostId) is { PreviewUntil: null } candidate)
                {
                    enrolled = candidate;
                    matchedCloud = cloud;
                    break;
                }
            }
            if (enrolled is null || matchedCloud is null)
            {
                statusCode = 403;
                error = "Web Viewer only supports machines enrolled on this Nest.";
                return false;
            }

            string tokenHash = TokenKey(matchedCloud.Key);
            var matchedGrant = grants.FirstOrDefault(g => g.HostId == enrolled.Id && SameName(g.Owner, account.Username) &&
                (!g.AdminOnly || account.Role == "Admin") && Wire.SecretEquals(tokenHash, g.KeyHash));
            bool directViewerKey = Wire.SecretEquals(matchedCloud.Key, enrolled.ViewerKey);
            if (!directViewerKey && matchedGrant is null)
            {
                statusCode = 403;
                error = "This machine grant is no longer valid.";
                return false;
            }

            target = new WebViewerTarget(
                account.Username,
                account.Role,
                profile.Name,
                profile.Id,
                enrolled.Id,
                enrolled.HostKey,
                matchedCloud.Key,
                profile.Endpoint,
                matchedGrant?.Id);
            statusCode = 200;
            error = "";
            return true;
        }
    }

    private Account? FindSession(string? token)
    {
        _ = Accounts;
        if (token is not { Length: 64 } || !token.All(Uri.IsHexDigit) ||
            !sessions.TryGetValue(TokenKey(token), out var session) || session.Expires <= SessionNow) return null;
        return FindAccount(session.Username) is { Banned: false } account && CredentialStamp(account) == session.CredentialStamp ? account : null;
    }
    private void Revoke(string username)
    {
        deviceLogins.Revoke(username);
        ChangeSessions(() =>
        { foreach (var key in sessions.Where(p => SameName(p.Value.Username, username)).Select(p => p.Key).ToArray()) sessions.Remove(key); });
    }

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool ValidUsername(string? value) => value is { Length: >= 3 and <= 32 } &&
        char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool ValidPassword(string? value) => value is { Length: >= 12 and <= 128 };
    private static byte[] Hash(string password, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
    private static string TokenKey(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
    private static (int, NestReply) Ok() => (200, new NestReply());
    private static (int, NestReply) Error(int status, string error) => (status, new NestReply(Error: error));

    public void Dispose()
    {
        StopReminderScheduler();
        lock (gate) collaboration?.Dispose();
        passwordRate.Dispose();
        registerRate.Dispose();
        passwordWorkers.Dispose();
        seedRate.Dispose();
    }
}
