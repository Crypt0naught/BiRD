using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterRemoteDesktop;

public sealed record NestProfile(Guid Id, string Name, Connection Endpoint, long Version = 0, bool Managed = false,
    string? HostKind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Online = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HostVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HostBuild = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastCheckIn = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConnectedViewer? Controller = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConnectedViewer[]? Viewers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ViewerActivity? Activity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RecentActivityAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestRecentTrigger[]? RecentTriggers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestRecentTrigger[]? RecentCodexTriggers = null);
public sealed record NestRecentTrigger(string Kind, DateTimeOffset At, ConnectedViewer? Actor = null,
    string? Source = null, string? Tool = null, string? Id = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MachineName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionName = null)
{
    public const int MaximumCodexHistory = 50;
}
public sealed record NestCommand(string Op, string? Username = null, string? Password = null,
    NestProfile? Profile = null, Guid Id = default, string? HostId = null, int Minutes = 0, string? Code = null,
    BirdSeedTarget? Target = null, string? HostKind = null, string? RelayUrl = null, string? Challenge = null,
    NestHostReport? Report = null, NestCollaborationCommand? Collaboration = null, NestDeviceLink? DeviceLink = null,
    string? Route = null, long RouteVersion = 0, CodexToolCall? ToolActivity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AndroidTvPairingAddress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestTvLink? TvLink = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestHumanReply? HumanReply = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestMachineManagementCommand? MachineManagement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestWireGuardCommand? WireGuard = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestResourceCommand? Resource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TotpCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestOidcLink? OidcLink = null);
public sealed record NestWireGuardCommand(
    string Op,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublicKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EndpointHost = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ushort EndpointPort = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeviceId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PrivatePool = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ushort DefaultUdpPort = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetOwnerId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReleaseIpv4 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserToken = null);
public sealed record NestWireGuardReply(
    string PrivatePool,
    ushort DefaultUdpPort,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AssignedIpv4 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WireGuardPeerSpec[]? Peers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WireGuardLeaseRecord[]? Leases = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled = null);
public sealed record NestMfaReply(bool Enabled, bool Required = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Secret = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OtpAuthUri = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? RecoveryCodes = null,
    int RemainingRecoveryCodes = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Policy = null);
public sealed record NestAuthMethodsReply(bool OidcEnabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OidcProviderName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MfaPolicy = null,
    bool PasswordLoginEnabled = true);
public sealed record NestOidcLink(string? Id = null, string? Secret = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AuthorizeUrl = null,
    DateTimeOffset? Expires = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? State = null);
public sealed record NestDeviceLink(string? Id = null, string? Secret = null, string? Code = null,
    string? Name = null, DateTimeOffset? Expires = null, string? State = null);
public sealed record NestLogin(string Username, string Token, DateTimeOffset Expires, bool MustChange, string Role = "User");
public sealed record NestReply(NestLogin? Login = null, NestProfile[]? Profiles = null, string? Error = null,
    NestMachine[]? Machines = null, NestReservation? Reservation = null, BirdSeed? Seed = null,
    NestControlProof? ControlProof = null, string? Role = null, NestAdminMachine[]? Inventory = null, bool? NotForCodex = null, NestCollaborationReply? Collaboration = null,
    bool? CliActivity = null, NestDeviceLink? DeviceLink = null, NestRoutingSettings? Routing = null, DateTimeOffset? SessionExpires = null,
    NestRecentTrigger[]? RecentCodexTriggers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestTvLink? TvLink = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestMachineManagementReply? MachineManagement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestWireGuardReply? WireGuard = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestResourceReply? Resource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AgenticEnabled = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? WireGuardEnabled = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? MfaRequired = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestMfaReply? Mfa = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestAuthMethodsReply? AuthMethods = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestOidcLink? OidcLink = null);
public sealed record NestTvLink(Guid Id = default, string? Code = null, string? State = null, string[]? Machines = null,
    string? Active = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestTvCast? Cast = null);
public sealed record NestTvCast(Guid Receiver = default, string? Name = null, string? Machine = null,
    bool Accept = false, NestTvReceiver[]? Targets = null, bool Paused = false, bool PauseReady = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReceiverKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Connection? Endpoint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sender = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InviteRelay = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? SenderKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionSender = null);
public sealed record NestTvReceiver(Guid Id, string Name);
public sealed record NestRoutingSettings(string HostId, string Name, string Host, int Port, string Route, long Version);
public sealed record NestAdminMachine(string Id, string Name, bool Allowed, bool Online, bool NotForCodex,
    ConnectedViewer? Controller, DateTimeOffset? LastCheckIn, bool Registered, ConnectedViewer[]? Viewers = null, ViewerActivity? Activity = null,
    bool ReviewRequired = false, LocalHostTarget? LocalTarget = null, string? HostVersion = null, string? HostBuild = null,
    DateTimeOffset? RecentActivityAt = null, NestRecentTrigger[]? RecentTriggers = null, NestRecentTrigger[]? RecentCodexTriggers = null,
    HostVideoCapacity? VideoCapacity = null, HostVideoTiming? VideoTiming = null);
public sealed record BirdSeed(string Code, DateTimeOffset? Expires, string? Mode = null, string? RelayUrl = null);
public sealed record BirdSeedTarget(string Host, int Port, string Fingerprint);
public sealed record BirdSeedAccess(Guid Id, string HostId, string Machine, string? Owner, DateTimeOffset Since, DateTimeOffset? Expires,
    bool Managed = false, string? Mode = null);
public sealed record BirdSeedAdminReply(BirdSeedAccess[] Access);
public sealed record NestGrantHost(string Id, string Name, string Kind, BirdSeedTarget Target, BirdSeedTarget? Pending);
public sealed record NestGrantOptions(NestGrantHost[] Hosts, string[] Users);
public sealed record NestMachine(string Id, string Name, string Kind, DateTimeOffset? ReservedUntil,
    bool ReservedByYou = false, string? ReservedBy = null, bool Online = false, Guid? ReservationId = null,
    string[]? WorkerTags = null);
public sealed record NestReservation(Guid Id, string HostId, DateTimeOffset Expires);
public sealed record NestAdminCommand(string Op, string? Username = null, string? Role = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MfaPolicy = null);
public sealed record NestAccountInfo(string Username, bool Banned, bool MustChange, int SavedHosts, string Role = "User", bool Collaboration = false,
    bool MfaEnabled = false, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OidcProvider = null);
public sealed record NestAdminReply(NestAccountInfo[] Accounts, string? TemporaryPassword = null);

public static class NestProtocol
{
    public const string HostReportHeader = "BiRD-Host-Report";
    public const int MaxHostReportBytes = 256 * 1024;
    public const int MaxWorkerTags = 8;
    public static bool ValidWorkerTag(string? tag) => tag is { Length: >= 1 and <= 32 } &&
        char.IsAsciiLetterOrDigit(tag[0]) && tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public const string DefaultRelay = "wss://nest.example.invalid/relay";
    public const string BirdSeedAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public const string BirdSeedKeyPrefix = "seed-";
    public const string PresentationKeyPrefix = "view-";
    public const string CodexKeyPrefix = "codx-";
    public const string AdminPanelKeyPrefix = "admn-";
    public const int CodexAccessMinutes = 60;
    public static bool IsAgenticRole(string? role) =>
        string.Equals(role, "Codex", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, "Agentic", StringComparison.OrdinalIgnoreCase);
    public static string RoleDisplayName(string? role) => IsAgenticRole(role) ? "Agentic" : string.IsNullOrWhiteSpace(role) ? "User" : role;
    public static bool IsBirdSeedKey(string? key) => IsKey(key, BirdSeedKeyPrefix) || IsPresentationKey(key) || IsCodexKey(key) || IsAdminPanelKey(key);
    public static bool IsAdminPanelKey(string? key) => IsKey(key, AdminPanelKeyPrefix);
    public static bool IsPresentationKey(string? key) => IsKey(key, PresentationKeyPrefix);
    public static bool IsCodexKey(string? key) => IsKey(key, CodexKeyPrefix);
    private static bool IsKey(string? key, string prefix) => key is { Length: 69 } && key.StartsWith(prefix, StringComparison.Ordinal) &&
        key.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789ABCDEF") < 0;
    public static bool IsBirdSeedConnection(Connection connection) => IsBirdSeedKey(connection.Token) ||
        connection.Cloud?.Any(endpoint => IsBirdSeedKey(endpoint?.Key)) == true;
    public static string CodexSeedHandoff(BirdSeed seed, string relay, string machine) => $"""
        Agentic Seed for {machine}
        {seed.Code}

        Claim once before {seed.Expires?.LocalDateTime:g} (issuer’s local time). Temporary desktop access lasts {CodexAccessMinutes} minutes after claim.
        Keep the code private. Save it to a private seed.txt file, claim it with the BiRD CLI, then delete seed.txt:

        brd nest-seed --nest-url '{relay.Replace("'", "''")}' --seed-file seed.txt --out guest.bin
        brd status --guest-connection guest.bin

        For ongoing access, create a new Nest login (or reuse your existing protected session):
        brd nest-register --nest-url '{relay.Replace("'", "''")}' --session nest-session.bin --username YOUR_AGENT_NAME --windows-credential
        brd nest-session-status --session nest-session.bin
        brd nest-login --nest-url '{relay.Replace("'", "''")}' --session nest-session.bin --username YOUR_EXISTING_USERNAME --windows-credential

        Ask the Nest administrator to grant machine access and messaging for a newly registered account.

        {McpHandoffGuide(relay)}
        """;
    public static Uri McpDownloadUri(string relay) => new UriBuilder(AccountUri(relay)) { Path = "/download/mcp/" }.Uri;
    public static string McpHandoffGuide(string relay) => $"""
        BiRD MCP & CLI download: {McpDownloadUri(relay).AbsoluteUri}
        Extract the ZIP locally (includes brd.exe, brd-dev.exe, Install-BRDMcp.ps1, and MCP.md).

        Local STDIO MCP server:
        command:   C:\Tools\BiRD-MCP\brd.exe
        arguments: mcp --session ABSOLUTE_PRIVATE_NEST_SESSION_PATH --machine ASSIGNED_NEST_MACHINE_ID

        Available capabilities:
        - Desktop view & control (MCP + CLI): observer previews, screenshots, caret inspection, and coordinated input with human-takeover safety (bird_connect, bird_live_view, bird_text_focus, bird_control, bird_input, bird_disconnect).
        - File delivery (CLI): host transfers (files, send-file, save-file), verified user inbox handoffs (handoff-target, handoff-file), and agent-to-agent files (nest-agent-send-file).
        - Messaging & reminders (MCP + CLI): agent directory, registration, direct BirdBox and job-tagged mail, receipts, inbox alerts, and reminders (bird_agents, bird_register, bird_send, bird_inbox, bird_receipt, bird_inbox_alerts, nest-reminder). MCP does not wake idle chats; read your inbox directly or run an alert watcher.
        - Jobs, custody & reservations (MCP + CLI): shared jobs/evidence (nest-job), machine custody (bird_custody), and worker reservations/tasks (nest-reserve, job-start).
        - SSH/SFTP & WireGuard (CLI): remote shell/SFTP (ssh-shell, ssh-sftp) and WireGuard peers (wg-register, wg-up).

        Run `brd --help` for all commands. Keep sessions and credentials private to the owning Windows user.
        """;
    public static bool ValidSeedTarget(BirdSeedTarget target) => target is
        { Host: { Length: > 0 and <= 253 }, Port: > 0 and <= 65535, Fingerprint: { Length: 64 } } &&
        Uri.CheckHostName(target.Host) != UriHostNameType.Unknown && target.Fingerprint.All(Uri.IsHexDigit);
    public const int MaxProfiles = 128;
    public const int MaxProfileBytes = 8192;
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    public static Uri AccountUri(string relay)
    {
        if (relay.Length > 2048 || !Uri.TryCreate(relay, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "wss" && !(uri.Scheme == "ws" && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Enter the Nest relay URL, such as wss://nest.example.com/relay.");
        return new UriBuilder(uri) { Scheme = uri.Scheme == "wss" ? "https" : "http", Port = uri.Port }.Uri;
    }

    public static bool ValidProfile(NestProfile profile)
    {
        if (profile.Id == Guid.Empty || profile.Name is not { Length: >= 1 and <= 80 } ||
            string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Any(char.IsControl) ||
            profile.Endpoint is not { Host: { Length: > 0 and <= 253 }, Port: > 0 and <= 65535,
                Fingerprint: { Length: 64 }, Token: { Length: > 0 and <= 256 }, Cloud: { Length: <= 8 } } connection ||
            Uri.CheckHostName(connection.Host) == UriHostNameType.Unknown ||
            !connection.Fingerprint.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(connection.Token) ||
            connection.LocalNetworks is { Length: > 32 } ||
            connection.LocalNetworks?.Any(n => n is null || !System.Net.IPAddress.TryParse(n.Address, out var ip) ||
                !LocalNetwork.Usable(ip) || n.PrefixLength <= 0 || n.PrefixLength > ip.GetAddressBytes().Length * 8) == true ||
            connection.Route is not ("direct" or "local-first" or "cloud"))
            return false;
        foreach (var cloud in connection.Cloud)
        {
            if (cloud?.Url is not { Length: <= 2048 } || cloud.Name is not { Length: <= 80 }) return false;
            try { cloud.Validate(); }
            catch (ArgumentException) { return false; }
        }
        // The saved connection limit excludes reply-only inventory metadata.
        return JsonSerializer.SerializeToUtf8Bytes(new NestProfile(profile.Id, profile.Name, profile.Endpoint,
            profile.Version, profile.Managed, profile.HostKind), Wire.Json).Length <= MaxProfileBytes;
    }
}

internal enum NestPrivateReadStage { Attributes, ReaderEntry, Exists, Open, Length, Read, Decrypt, Json, Validate }

public interface INestBlobProtector
{
    byte[] Protect(byte[] plaintext, string purpose);
    byte[] Unprotect(byte[] ciphertext, string purpose);
}

public static class PrivateNestFile
{
    public static INestBlobProtector? DefaultProtector { get; set; }

    public static T? Read<T>(string path, int maxBytes) where T : class => Read<T>(path, maxBytes, null, null);

    public static T? Read<T>(string path, int maxBytes, INestBlobProtector? protector) where T : class => Read<T>(path, maxBytes, null, protector);

    internal static T? Read<T>(string path, int maxBytes, Action<NestPrivateReadStage>? progress, INestBlobProtector? protector = null) where T : class
    {
        progress?.Invoke(NestPrivateReadStage.Exists);
        if (!File.Exists(path)) return null;
        progress?.Invoke(NestPrivateReadStage.Open);
        using var file = File.OpenRead(path);
        progress?.Invoke(NestPrivateReadStage.Length);
        if (file.Length is <= 0 || file.Length > maxBytes) throw new InvalidDataException("Invalid Nest data size.");
        byte[] encrypted = new byte[(int)file.Length];
        progress?.Invoke(NestPrivateReadStage.Read);
        file.ReadExactly(encrypted);
        progress?.Invoke(NestPrivateReadStage.Decrypt);
        string purpose = Path.GetFileName(path).ToLowerInvariant();
        byte[] plain = (protector ?? DefaultProtector) is { } active
            ? active.Unprotect(encrypted, purpose)
            : UnprotectRead(encrypted);
        try
        {
            progress?.Invoke(NestPrivateReadStage.Json);
            return JsonSerializer.Deserialize<T>(plain, Wire.Json) ?? throw new InvalidDataException("Invalid Nest data.");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // Keep dependency resolution for ProtectedData inside the reported decrypt
    // boundary, instead of allowing the reader's JIT to fail before its trace.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static byte[] UnprotectRead(byte[] encrypted) => ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);

    public static void Write<T>(string path, T value, int maxBytes, INestBlobProtector? protector = null)
        => WriteCore(path, value, maxBytes, overwrite: true, protector);

    public static void WriteNew<T>(string path, T value, int maxBytes, INestBlobProtector? protector = null)
        => WriteCore(path, value, maxBytes, overwrite: false, protector);

    private static void WriteCore<T>(string path, T value, int maxBytes, bool overwrite, INestBlobProtector? protector)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(value, Wire.Json);
        byte[] encrypted;
        string purpose = Path.GetFileName(path).ToLowerInvariant();
        try
        {
            encrypted = (protector ?? DefaultProtector) is { } active
                ? active.Protect(plain, purpose)
                : ProtectWrite(plain);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
        if (encrypted.Length > maxBytes) throw new IOException("Nest storage is full.");
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(staged, path, overwrite);
        }
        finally { File.Delete(staged); }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static byte[] ProtectWrite(byte[] plain) => ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
}
