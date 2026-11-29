using System.Buffers;
using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterRemoteDesktop;

public sealed record Connection(string Host, int Port, string Fingerprint, string Token)
{
    public CloudEndpoint[] Cloud { get; init; } = [];
    public string Route { get; init; } = "direct";
    [JsonIgnore] public Func<CancellationToken, Task>? OnAuthenticated { get; init; }
    [JsonIgnore] public Func<CancellationToken, Task<LocalNetworkAddress[]?>>? RefreshLocalNetworks { get; init; }
    public LocalNetworkAddress[]? LocalNetworks { get; init; }
}
public sealed record HostConfig(int Port, string Token, string Password, string Fingerprint);
public sealed record Request(string Op, string? Token = null, int X = 0, int Y = 0,
    string Button = "left", int Delta = 0, string Text = "", int Quality = 65, int Width = 1600,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int VideoBitrate = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TargetAppearance? Target = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Length = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Monitor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? VideoCodecs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VideoDetail = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool FocusVideo = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int CaptureHeight = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VideoFast = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VideoTiming = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JobRequest? Job = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VideoRelay30 = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VideoHighBandwidth = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ScreenshotJpeg = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NestControlProof? ControlProof = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ViewerLink = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SharedVideo = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClientKind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UserHandoffRequest? Handoff = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClientVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InteractionPlatform = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] double TypingAspect = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TypingFocusId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool TextFocus = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AudioCodec = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CodexToolCall? ToolActivity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long PictureZoomRevision = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LiveDesktopView = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool FollowDesktopControl = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long DesktopGeneration = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VideoFrameFeedback = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VideoCast = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VideoRegionUpdates = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Modifiers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ViewerPlatform = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VideoNativeSize = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SshOpenRequest? Ssh = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MinPlayoutDelayMs = null);
public sealed record Reply(bool Ok, string? Error = null, object? Data = null);
public sealed record Frame(string Jpeg, int Width, int Height, int SourceWidth, int SourceHeight,
    int OriginX, int OriginY, double CaptureMs, long Sequence);

public static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const int MaxReply = 24 * 1024 * 1024;
    [ThreadStatic]
    private static ArrayBufferWriter<byte>? writeBuffer;

    public static async Task Write(Stream stream, object data, CancellationToken ct)
    {
        var writer = writeBuffer ??= new ArrayBufferWriter<byte>(512);
        writer.Clear();
        int len;
        byte[] rented;
        try
        {
            using (var json = new Utf8JsonWriter(writer))
                JsonSerializer.Serialize(json, data, Json);
            var span = writer.WrittenSpan;
            len = span.Length;
            if (len > MaxReply) throw new InvalidDataException("Message too large.");
            rented = ArrayPool<byte>.Shared.Rent(4 + len);
            BinaryPrimitives.WriteInt32BigEndian(rented, len);
            span.CopyTo(rented.AsSpan(4));
        }
        finally
        {
            writer.Clear();
        }
        try
        {
            await stream.WriteAsync(rented.AsMemory(0, 4 + len), ct);
            await stream.FlushAsync(ct);
        }
        finally { ArrayPool<byte>.Shared.Return(rented, clearArray: true); }
    }
    public static async Task<T> Read<T>(Stream stream, int max, CancellationToken ct)
    {
        byte[] header = ArrayPool<byte>.Shared.Rent(4);
        int size;
        try
        {
            await stream.ReadExactlyAsync(header.AsMemory(0, 4), ct);
            size = BinaryPrimitives.ReadInt32BigEndian(header);
        }
        finally { ArrayPool<byte>.Shared.Return(header, clearArray: false); }
        if (size <= 0 || size > max) throw new InvalidDataException("Invalid message length.");
        byte[] body = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            await stream.ReadExactlyAsync(body.AsMemory(0, size), ct);
            return JsonSerializer.Deserialize<T>(body.AsSpan(0, size), Json) ?? throw new InvalidDataException("Empty message.");
        }
        finally { ArrayPool<byte>.Shared.Return(body, clearArray: true); }
    }
    public static bool SecretEquals(string? a, string b)
    {
        if (a is null || a.Length != b.Length) return false;
        return CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));
    }
}

public static class Identity
{
    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterRemoteDesktop");
    public static void ProtectDirectory(string path) => ProtectDirectory(path, machine: false);

    internal static void ProtectDirectory(string path, bool machine)
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        using var identity = WindowsIdentity.GetCurrent();
        if (machine)
        {
            acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            Allow(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        }
        else Allow(identity.User!);
        if (machine && !Directory.Exists(path)) acl.CreateDirectory(path);
        else Directory.CreateDirectory(path).SetAccessControl(acl);

        void Allow(SecurityIdentifier sid) => acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
    }
    public static HostConfig Create(string dir, int port) => Create(dir, port, machine: false);

    internal static HostConfig Create(string dir, int port, bool machine)
    {
        if (port is < 1 or > 65535) throw new ArgumentException("Invalid port.");
        string config = Path.Combine(dir, "host.json");
        if (File.Exists(config)) return JsonSerializer.Deserialize<HostConfig>(File.ReadAllText(config), Wire.Json)!;
        if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
            throw new InvalidOperationException("A new identity needs a new or empty state directory; existing files and permissions will not be changed.");
        ProtectDirectory(dir, machine);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=BetterRemoteDesktop", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
        var settings = new HostConfig(port, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), cert.GetCertHashString(HashAlgorithmName.SHA256));
        WriteIdentityFile(Path.Combine(dir, "host.pfx"), cert.Export(X509ContentType.Pfx, settings.Password), machine);
        WriteIdentityFile(config, JsonSerializer.SerializeToUtf8Bytes(settings, Wire.Json), machine);
        return settings;
    }

    private static FileSecurity PrivateFile(SecurityIdentifier owner)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(owner);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    internal static FileSecurity ServiceFile() => PrivateFile(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));

    internal static FileSecurity PrivateFileForCurrentContext()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            ? ServiceFile()
            : PrivateFile(identity.User!);
    }

    private static void WriteIdentityFile(string path, byte[] bytes, bool machine)
    {
        if (!machine) { File.WriteAllBytes(path, bytes); return; }
        using var file = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096,
            FileOptions.None, ServiceFile());
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }
    public static void Export(string dir, string host, string destination)
    {
        WindowsHostService.RequireAdministrator();
        ExportConnection(ReadHostConnection(dir, host), destination);
    }

    internal static Connection ReadHostConnection(string dir, string host)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Host address required.");
        var config = JsonSerializer.Deserialize<HostConfig>(File.ReadAllText(Path.Combine(dir, "host.json")), Wire.Json)
            ?? throw new InvalidDataException("Invalid host identity.");
        return CloudTransport.IncludeCloud(new Connection(host, config.Port, config.Fingerprint, config.Token), dir);
    }

    public static void ExportSavedConnection(Connection connection, string destination)
    {
        if (NestProtocol.IsBirdSeedConnection(connection)) throw new InvalidOperationException("Bird Seed connections cannot be exported.");
        ExportConnection(connection, destination, requireAdministrator: false);
    }

    internal static void ExportConnection(Connection connection, string destination, bool requireAdministrator = true)
    {
        if (requireAdministrator) WindowsHostService.RequireAdministrator();
        using var identity = WindowsIdentity.GetCurrent();
        var file = new FileInfo(destination);
        bool created = false;
        try
        {
            using var output = file.Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096,
                FileOptions.None, PrivateFile(identity.User!));
            created = true;
            JsonSerializer.Serialize(output, connection, Wire.Json);
        }
        catch
        {
            if (created) file.Delete();
            throw;
        }
    }

    internal static void ExportService(string dir, string host, string destination, bool replaceToken)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Host address required.");
        destination = Path.GetFullPath(destination);
        using var gate = new FileInfo(Path.Combine(dir, "pairing.lock")).Create(FileMode.OpenOrCreate,
            FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete, FileShare.None, 4096,
            FileOptions.DeleteOnClose, ServiceFile());
        string path = Path.Combine(dir, "host.json");
        var config = JsonSerializer.Deserialize<HostConfig>(File.ReadAllText(path), Wire.Json)!;
        if (replaceToken) config = config with { Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) };
        bool created = false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            using (var output = new FileInfo(destination).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096,
                FileOptions.None, PrivateFile(identity.User!)))
            {
                created = true;
                JsonSerializer.Serialize(output, CloudTransport.IncludeCloud(new Connection(host, config.Port, config.Fingerprint, config.Token), dir), Wire.Json);
                output.Flush(flushToDisk: true);
            }
            if (replaceToken)
            {
                string staged = Path.Combine(dir, $"host.{Guid.NewGuid():N}.pending");
                try
                {
                    WriteIdentityFile(staged, JsonSerializer.SerializeToUtf8Bytes(config, Wire.Json), machine: true);
                    File.Replace(staged, path, destinationBackupFileName: null);
                }
                finally { File.Delete(staged); }
            }
        }
        catch
        {
            if (created) File.Delete(destination);
            throw;
        }
    }
}

public sealed partial class Remote : IAsyncDisposable
{
    internal bool SupportsTransferResume { get; private set; }
    private Connection? savedConnection;
    internal Func<CancellationToken, Task<Remote>>? ResumeConnector;
    private TcpClient? tcp;
    private Stream? ssl;
    public bool UsesQuic { get; private set; }
    public bool UsesMediaHub { get; private set; }
    private bool supportsVideo;
    internal bool SupportsVideo => supportsVideo;
    public bool SupportsViewerPresence { get; private set; }
    public bool SupportsSharedVideo { get; private set; }
    internal bool SupportsPictureZoom { get; private set; }
    internal bool SupportsTypingManualPreview { get; private set; }
    internal bool SupportsTypingSharedFocus { get; private set; }
    internal string? ViewerLink { get; private set; }
    public bool SupportsFocusVideo { get; private set; }
    private bool supportsVideoDetail, supportsRelayDetail, supportsFastVideo, supportsRelay30, fastVideo, timedVideo, extendedBandwidth;
    public string? RelayUrl { get; private set; }
    public bool UsesRelay => RelayUrl is not null;
    internal Connection PinnedRoute => savedConnection! with { Route = UsesRelay ? "cloud" : "direct" };
    internal bool SupportsVisualClick { get; private set; }
    internal bool SupportsDrag { get; private set; }
    internal bool SupportsModifiedClick { get; private set; }
    internal bool SupportsControlLease { get; private set; }
    internal bool SupportsControlHandoff { get; private set; }
    internal bool SupportsAgentControlRequests { get; private set; }
    internal bool SupportsAgentSessions { get; private set; }
    internal bool SupportsSecureAttention { get; private set; }
    internal bool SupportsHostRestart { get; private set; }
    internal bool SupportsLocalInputLeaseControl { get; private set; }
    internal bool SupportsCursorShape { get; private set; }
    internal bool SupportsCliActivity { get; private set; }
    internal bool SupportsTextFocus { get; private set; }
    internal bool SupportsLiveDesktopView { get; private set; }
    internal bool SupportsLiveDesktopKeyframes { get; private set; }
    internal bool SupportsPublicTimeCheck { get; private set; }
    internal bool SupportsMediaClock { get; private set; }
    internal bool SupportsEmbeddedSsh { get; private set; }
    internal NestControlChallenge? ControlChallenge { get; private set; }
    public static Task<Remote> Open(Connection connection, CancellationToken ct) => Open(connection, ct, null);

    public static Task<Remote> Open(Connection connection, CancellationToken ct, Action<string>? progress) =>
        Open(connection, ct, progress, audio: false);

    internal static async Task<Remote> Open(Connection connection, CancellationToken ct, Action<string>? progress, bool audio)
    {
        if (connection.Route == "local-first" && connection.LocalNetworks is { Length: > 0 } && ProxyTransport.EnvironmentProxy() is null)
        {
            var local = await QuietLocalProbe.Shared.ProbeDirect(new(connection.LocalNetworks, connection.Port, connection.Fingerprint), ct);
            if (local.Verified)
            {
                try { return await OpenTransport(connection with { Host = local.Address!, Route = "direct" }, ct, progress, null, audio); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or SocketException or AuthenticationException or OperationCanceledException)
                { /* The public route still verifies the same certificate and access grant. */ }
            }
            if (connection.Cloud.Length > 0) return await OpenTransport(connection with { Route = "cloud" }, ct, progress, null, audio);
        }
        return await OpenTransport(connection, ct, progress, null, audio);
    }
    internal static Task<Remote> OpenTcpOnlyForTest(Connection connection, CancellationToken ct) =>
        OpenTransport(connection, ct, null, null, audio: false, allowQuic: false);

    internal static async Task<Remote> OpenTransport(Connection connection, CancellationToken ct, Action<string>? progress, Stream? connectedTransport, bool audio = false, bool allowQuic = true)
    {
        var client = new Remote { savedConnection = connection };
        Stream? transport = null;
        try
        {
            bool preAuthenticatedDirectQuic = false;
            if (connection.Route is not ("direct" or "local-first" or "cloud")) throw new ArgumentException("Invalid connection route.");
            if (connectedTransport is not null) transport = connectedTransport;
            else if (connection.Route == "cloud") transport = await OpenCloud();
            else
            {
                progress?.Invoke("Connecting directly to the computer…");
                using var localTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (connection.Route == "local-first" && connection.Cloud.Length > 0) localTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                bool directQuicFailed = false;
                if (allowQuic && QuicTransport.IsSupported && ProxyTransport.EnvironmentProxy() is null &&
                    !QuicTransport.ShouldSkipDirectQuic(connection.Host, connection.Port))
                {
                    try
                    {
                        using var quicTimeout = CancellationTokenSource.CreateLinkedTokenSource(localTimeout.Token);
                        quicTimeout.CancelAfter(QuicTransport.DirectConnectTimeout);
                        transport = await QuicTransport.ConnectStreamAsync(connection.Host, connection.Port, connection.Fingerprint, quicTimeout.Token);
                        QuicTransport.RecordDirectQuicSuccess(connection.Host, connection.Port);
                        client.UsesQuic = true;
                        preAuthenticatedDirectQuic = true;
                    }
                    catch (HostIdentityException) { throw; }
                    catch (Exception ex) when (!ct.IsCancellationRequested &&
                        ex is System.Net.Quic.QuicException or SocketException or IOException or OperationCanceledException or PlatformNotSupportedException)
                    {
                        directQuicFailed = true;
                        /* Fall back immediately to Direct TCP/TLS when local UDP/QUIC is blocked or unsupported. */
                    }
                }
                if (transport is null)
                {
                    try
                    {
                        client.tcp = new TcpClient { NoDelay = true };
                        await ProxyTransport.Connect(client.tcp, connection.Host, connection.Port, localTimeout.Token);
                        if (directQuicFailed) QuicTransport.RecordDirectQuicFailure(connection.Host, connection.Port);
                        transport = client.tcp.GetStream();
                    }
                    catch (Exception ex) when (connection.Route == "local-first" && connection.Cloud.Length > 0 &&
                        !ct.IsCancellationRequested && ProxyTransport.EnvironmentProxy() is null &&
                        ex is SocketException or IOException or OperationCanceledException)
                    {
                        client.tcp?.Dispose();
                        client.tcp = null;
                        transport = await OpenCloud();
                    }
                }
            }
            async Task<Stream> OpenCloud()
            {
                progress?.Invoke("Connecting through the cloud relay…");
                Exception? failure = null;
                foreach (var endpoint in connection.Cloud)
                {
                    if (allowQuic && QuicTransport.IsSupported && ProxyTransport.EnvironmentProxy() is null)
                    {
                        var quicRelay = await CloudTransport.TryConnectQuicViewer(endpoint, ct, audio);
                        if (quicRelay is not null)
                        {
                            client.RelayUrl = endpoint.Url;
                            client.UsesQuic = true;
                            return quicRelay;
                        }
                    }
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attempt.CancelAfter(TimeSpan.FromSeconds(8));
                    try
                    {
                        var tunnel = await CloudTransport.Connect(endpoint, "viewer", attempt.Token, audio);
                        client.RelayUrl = endpoint.Url;
                        return tunnel;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested &&
                        ex is IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException)
                    {
                        if (failure is null || !CloudConnectionException.CanRetry(failure) || CloudConnectionException.CanRetry(ex))
                            failure = ex;
                    }
                }
                ct.ThrowIfCancellationRequested();
                throw new CloudConnectionException(failure);
            }
            string route = client.UsesRelay
                ? (client.UsesQuic ? "cloud QUIC relay" : "cloud relay")
                : (client.UsesQuic ? "direct QUIC connection" : "direct connection");
            if (preAuthenticatedDirectQuic)
            {
                client.ssl = transport;
            }
            else
            {
                progress?.Invoke($"Verifying the computer’s identity over the {route}…");
                bool mismatched = false;
                var tls = new SslStream(transport, false, (_, certificate, _, _) =>
                {
                    if (certificate is null) return false;
                    mismatched = !Wire.SecretEquals(certificate.GetCertHashString(HashAlgorithmName.SHA256), connection.Fingerprint.ToUpperInvariant());
                    return !mismatched;
                });
                client.ssl = tls;
                try
                {
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    { TargetHost = "BetterRemoteDesktop", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, ct);
                }
                catch (AuthenticationException ex) when (mismatched) { throw new HostIdentityException(ex); }
            }
            progress?.Invoke($"Checking access over the {route}…");
            JsonElement auth;
            try { auth = await client.Call(new Request("auth", Token: connection.Token, MinPlayoutDelayMs: AudioPlayout.TargetDelayMs), ct); }
            catch (InvalidOperationException ex) { throw new HostAccessException(ex); }
            client.SupportsClipboard = auth.TryGetProperty("clipboard", out var clipboard) && clipboard.ValueKind == JsonValueKind.True;
            client.SupportsSharedClipboard = auth.TryGetProperty("clipboardShared", out var sharedClipboard) && sharedClipboard.ValueKind == JsonValueKind.True;
            client.SupportsTransferResume = auth.TryGetProperty("transferResume", out var resume) && resume.ValueKind == JsonValueKind.True;
            client.SupportsUserHandoff = auth.TryGetProperty("userHandoff", out var userHandoff) && userHandoff.ValueKind == JsonValueKind.Number && userHandoff.TryGetInt32(out int handoffVersion) && handoffVersion == 1;
            client.SupportsUserHandoffStatus = auth.TryGetProperty("userHandoffStatus", out var handoffStatus) && handoffStatus.ValueKind == JsonValueKind.Number && handoffStatus.TryGetInt32(out int statusVersion) && statusVersion == 1;
            if (client.SupportsClipboard && auth.TryGetProperty("screenshotKey", out var screenshotKey) &&
                screenshotKey.ValueKind == JsonValueKind.String && screenshotKey.GetString() is { Length: 64 } key)
                client.ScreenshotKey = key;
            client.supportsVideo = auth.TryGetProperty("video", out var video) &&
                video.ValueKind == JsonValueKind.String && video.GetString() == VideoStream.Operation;
            client.SupportsViewerPresence = auth.TryGetProperty("viewerPresence", out var presence) && presence.ValueKind == JsonValueKind.True;
            client.SupportsSharedVideo = auth.TryGetProperty("sharedVideo", out var shared) && shared.ValueKind == JsonValueKind.True;
            client.SupportsPictureZoom = client.SupportsSharedVideo && auth.TryGetProperty("pictureZoom", out var pictureZoom) &&
                pictureZoom.ValueKind == JsonValueKind.True;
            client.SupportsTypingManualPreview = auth.TryGetProperty("typingManualPreview", out var manualTyping) && manualTyping.ValueKind == JsonValueKind.Number &&
                manualTyping.TryGetInt32(out int manualTypingVersion) && manualTypingVersion == 1;
            client.SupportsTypingSharedFocus = auth.TryGetProperty("typingSharedFocus", out var sharedTyping) && sharedTyping.ValueKind == JsonValueKind.Number &&
                sharedTyping.TryGetInt32(out int sharedTypingVersion) && sharedTypingVersion == 1;
            if (auth.TryGetProperty("viewerLink", out var link) && link.ValueKind == JsonValueKind.String && link.GetString() is { Length: 64 } token)
                client.ViewerLink = token;
            client.SupportsFocusVideo = auth.TryGetProperty("focusVideo", out var fwz) && fwz.ValueKind == JsonValueKind.True;
            client.supportsVideoDetail = auth.TryGetProperty("videoDetail", out var detail) && detail.ValueKind == JsonValueKind.True;
            client.supportsRelayDetail = auth.TryGetProperty("videoRelayDetail", out var relayDetail) && relayDetail.ValueKind == JsonValueKind.True;
            client.supportsFastVideo = auth.TryGetProperty("videoFast", out var fast) && fast.ValueKind == JsonValueKind.True;
            client.supportsRelay30 = auth.TryGetProperty("videoRelay30", out var relay30) && relay30.ValueKind == JsonValueKind.True;
            client.SupportsVisualClick = auth.TryGetProperty("visualClick", out var visual) && visual.ValueKind == JsonValueKind.True;
            client.SupportsAudio = auth.TryGetProperty("audio", out var audioSupport) && audioSupport.ValueKind == JsonValueKind.True;
            client.SupportsAacLcAudio = auth.TryGetProperty("aacLcAudio", out var aacLcAudio) && aacLcAudio.ValueKind == JsonValueKind.True;
            client.SupportsPublicTimeCheck = auth.TryGetProperty("publicTimeCheck", out var publicTime) && publicTime.ValueKind == JsonValueKind.True;
            client.SupportsMediaClock = auth.TryGetProperty("mediaClock", out var mediaClock) && mediaClock.ValueKind == JsonValueKind.True;
            client.SupportsAudioPlayout = auth.TryGetProperty("audioPlayout", out var audioPlayout) && audioPlayout.ValueKind == JsonValueKind.True;
            client.SupportsAudioRestart = auth.TryGetProperty("audioRestart", out var audioRestart) && audioRestart.ValueKind == JsonValueKind.True;
            int delay = AudioPlayout.DelayMs;
            client.supportsVideoPlayout = auth.TryGetProperty("videoPlayoutMs", out var videoPlayout) && videoPlayout.ValueKind == JsonValueKind.Number &&
                videoPlayout.TryGetInt32(out delay) && AudioPlayout.IsSupportedDelay(delay);
            client.videoPlayoutDelayMs = client.supportsVideoPlayout ? delay : AudioPlayout.DelayMs;
            client.SupportsFocusZoom = auth.TryGetProperty("focusZoom", out var focusZoom) && focusZoom.ValueKind == JsonValueKind.True;
            client.SupportsDrag = auth.TryGetProperty("drag", out var drag) && drag.ValueKind == JsonValueKind.True;
            client.SupportsModifiedClick = auth.TryGetProperty("modifiedClick", out var modifiedClick) && modifiedClick.ValueKind == JsonValueKind.True;
            client.SupportsCursorShape = auth.TryGetProperty("cursorShape", out var cursor) && cursor.ValueKind == JsonValueKind.True;
            client.SupportsCliActivity = auth.TryGetProperty("cliActivity", out var cliActivity) && cliActivity.ValueKind == JsonValueKind.True;
            client.SupportsTextFocus = auth.TryGetProperty("textFocus", out var focus) && focus.ValueKind == JsonValueKind.Number &&
                focus.TryGetInt32(out int focusVersion) && focusVersion == 1;
            client.SupportsLiveDesktopView = auth.TryGetProperty("liveDesktopView", out var liveView) && liveView.ValueKind == JsonValueKind.True;
            client.SupportsLiveDesktopKeyframes = client.SupportsLiveDesktopView &&
                auth.TryGetProperty("liveDesktopKeyframes", out var keyframes) && keyframes.ValueKind == JsonValueKind.True;
            client.SupportsControlLease = auth.TryGetProperty("exclusiveControl", out var control) && control.ValueKind == JsonValueKind.True;
            client.SupportsControlHandoff = client.SupportsControlLease &&
                auth.TryGetProperty("controlHandoff", out var handoff) && handoff.ValueKind == JsonValueKind.True;
            client.SupportsAgentControlRequests = client.SupportsControlHandoff &&
                auth.TryGetProperty("agentControlRequests", out var agentRequests) && agentRequests.ValueKind == JsonValueKind.True;
            client.SupportsAgentSessions = auth.TryGetProperty("agentSessions", out var agents) && agents.ValueKind == JsonValueKind.True;
            client.SupportsSecureAttention = client.SupportsControlLease &&
                auth.TryGetProperty("secureAttention", out var sas) && sas.ValueKind == JsonValueKind.True;
            client.SupportsHostRestart = client.SupportsControlLease &&
                auth.TryGetProperty("hostRestart", out var hostRestart) && hostRestart.ValueKind == JsonValueKind.True;
            client.SupportsLocalInputLeaseControl = client.SupportsControlLease &&
                auth.TryGetProperty("localInputLeaseControl", out var localPause) && localPause.ValueKind == JsonValueKind.True;
            client.SupportsEmbeddedSsh = auth.TryGetProperty("embeddedSsh", out var sshVersion) &&
                sshVersion.ValueKind == JsonValueKind.Number && sshVersion.TryGetInt32(out int sshV) && sshV == 1;
            if ((client.SupportsControlHandoff || client.SupportsEmbeddedSsh || NestProtocol.IsAdminPanelKey(connection.Token)) && auth.TryGetProperty("controlChallenge", out var challenge) &&
                challenge.ValueKind == JsonValueKind.Object &&
                challenge.Deserialize<NestControlChallenge>(Wire.Json) is { Enrollments.Length: > 0 } proofChallenge &&
                NestControlProof.ValidChallenge(proofChallenge.Nonce))
                client.ControlChallenge = proofChallenge;
            if (connection.OnAuthenticated is { } connected) await connected(ct);
            return client;
        }
        catch
        {
            if (client.ssl is null && transport is not null)
                try { await transport.DisposeAsync(); } catch { }
            await client.DisposeAsync();
            throw;
        }
    }
    internal async Task<TextFocusState?> InspectTextFocus(CancellationToken ct, int minimumValidityMs = 0)
    {
        if (!SupportsTextFocus) return null;
        // The Host's accessibility reader is asynchronous. Give it a short
        // opportunity to produce a fresh sample without claiming control.
        for (int attempt = 0; ; attempt++)
        {
            var reply = await Call(new Request(ControlLease.Poll, TextFocus: true), ct);
            var focus = reply.Deserialize<ControlState>(Wire.Json)?.TextFocus
                ?? throw new InvalidDataException("The Host did not return its advertised text focus metadata.");
            if (focus.VerifiedEditableCaret && focus.ValidForMs >= minimumValidityMs || attempt == 4) return focus;
            await Task.Delay(125, ct);
        }
    }
    // One request in flight per connection. Viewer uses a second connection for input.
    public async Task<JsonElement> Call(Request request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (RegisteredClientKind is "cli" or "codex" || request is { Op: ViewerRegistry.Register, ClientKind: "cli" or "codex" })
            request = request with { ToolActivity = request.ToolActivity ?? CodexToolScope.ForHost(this) };
        request = ViewerClientMetadata.ForRegistration(request);
        var stream = ssl ?? throw new IOException("Disconnected.");
        try
        {
            await Wire.Write(stream, request, ct);
            var result = await ReadResult(ct);
            if (request.Op == ViewerRegistry.Register)
            {
                RegisteredClientKind = request.ClientKind; RegisteredViewerName = request.Text;
                RegisteredClientVersion = request.ClientVersion; RegisteredInteractionPlatform = request.InteractionPlatform;
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // Replies have no request ID. After an interrupted write/read, a late
            // reply must never be consumed as the next request's result. Closing
            // also discards uncertain input; nothing here reconnects or replays it.
            await DisposeAsync();
            throw;
        }
    }
    internal string? RegisteredClientKind { get; private set; }
    internal string? RegisteredViewerName { get; private set; }
    internal string? RegisteredClientVersion { get; private set; }
    internal string? RegisteredInteractionPlatform { get; private set; }
    private async Task<JsonElement> ReadResult(CancellationToken ct)
    {
        var result = await Wire.Read<JsonElement>(ssl ?? throw new IOException("Disconnected."), Wire.MaxReply, ct);
        if (!result.GetProperty("ok").GetBoolean()) throw new InvalidOperationException(result.GetProperty("error").GetString());
        return result.GetProperty("data").Clone();
    }
    public async Task<SharedFile[]> ListFiles(CancellationToken ct) =>
        (await Call(new Request(FileTransfer.List), ct)).Deserialize<SharedFile[]>(Wire.Json) ?? [];

    public async Task UploadFile(string path, IProgress<long>? progress, CancellationToken ct)
    {
        await using var source = File.OpenRead(path);
        var length = FileTransfer.ValidateLength(source.Length);
        if (SupportsTransferResume)
        {
            using var bundle = new ClipboardBundle(new(0, "files", [new(FileTransfer.ValidateName(Path.GetFileName(path)), length)]), [source]);
            await ResumableTransfer.Upload(savedConnection!, bundle, "file-put", ct, progress, ResumeConnector, this);
            return;
        }
        using (var setup = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            setup.CancelAfter(TimeSpan.FromSeconds(15));
            await Call(new Request(FileTransfer.Send, Text: FileTransfer.ValidateName(Path.GetFileName(path)), Length: length), setup.Token);
        }
        await FileTransfer.CopyExactly(source, ssl!, length, progress, ct);
        using var receipt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        receipt.CancelAfter(TimeSpan.FromSeconds(15));
        await ReadResult(receipt.Token);
    }

    public async Task DownloadFile(string name, string destination, IProgress<long>? progress, CancellationToken ct)
    {
        destination = Path.GetFullPath(destination);
        if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("Choose a new filename. Existing files are preserved.");
        if (SupportsTransferResume)
        {
            using var bundle = await ResumableTransfer.Download(savedConnection!, "file-get", FileTransfer.ValidateName(name), ct, progress, ResumeConnector, this);
            string staged = FileTransfer.TemporaryPath(Path.GetDirectoryName(destination)!);
            try
            {
                await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await FileTransfer.CopyExactly(bundle.Streams[0], output, bundle.Offer.Parts[0].Length, null, ct);
                File.Move(staged, destination, false);
            }
            finally { File.Delete(staged); }
            return;
        }
        long length;
        using (var setup = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            setup.CancelAfter(TimeSpan.FromSeconds(15));
            var result = await Call(new Request(FileTransfer.Receive, Text: FileTransfer.ValidateName(name)), setup.Token);
            length = FileTransfer.ValidateLength(result.GetProperty("length").GetInt64());
        }
        string pending = FileTransfer.TemporaryPath(Path.GetDirectoryName(destination)!);
        try
        {
            await using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                await FileTransfer.CopyExactly(ssl!, output, length, progress, ct);
            File.Move(pending, destination);
        }
        finally { File.Delete(pending); }
    }
    private bool supportsVideoPlayout;
    private int videoPlayoutDelayMs = AudioPlayout.DelayMs;
    private bool videoFrameFeedback;
    private int videoFramesSkipped;
    internal AudioPlayout.Clock? VideoPlayoutClock { get; set; }
    internal MediaClockSample? VideoPlayoutSample { get; private set; }
    internal void SkipVideoFrame() => Interlocked.Increment(ref videoFramesSkipped);

    internal static bool CanUseMediaHub(Connection connection, bool focusVideo, string[] codecs, bool forceOptInForTest = false,
        Remote? inputSession = null, bool requireCloudRoute = true)
    {
        if (!focusVideo || !codecs.Contains("h264") || connection.Cloud.Length == 0 ||
            connection.Route == "direct" || ProxyTransport.EnvironmentProxy() is not null)
            return false;
        if (inputSession is not null)
        {
            if (!inputSession.UsesRelay) return false;
        }
        else if (requireCloudRoute && connection.Route != "cloud")
        {
            return false;
        }
        return forceOptInForTest || ViewerMediaHubSettings.Load().Enabled;
    }

    internal static async Task<(Remote Video, VideoFormat Format)?> TryOpenMediaHubVideo(
        Connection connection, Remote? inputSession, int width, int bitrate, string? monitor, string[] codecs,
        bool focusVideo, string? viewerLink, CancellationToken ct, bool forceOptInForTest = false, bool optInVerified = false)
    {
        if (!optInVerified && !CanUseMediaHub(connection, focusVideo, codecs, forceOptInForTest, inputSession))
            return null;

        var endpoints = inputSession?.RelayUrl is { } pinnedRelay
            ? connection.Cloud.Where(e => string.Equals(e.Url, pinnedRelay, StringComparison.OrdinalIgnoreCase)).DefaultIfEmpty(connection.Cloud[0])
            : connection.Cloud;

        foreach (var endpoint in endpoints)
        {
            ct.ThrowIfCancellationRequested();
            var info = await MediaHubProtocol.FetchInfoAsync(endpoint, ct, bypassCache: forceOptInForTest).ConfigureAwait(false);
            if (info is not { Enabled: true }) continue;

            // Authorize & start the Host's single outbound video ingest stream over a dedicated E2E channel
            // (never contend on or risk disposing a caller's live InputLoop SslStream!).
            MediaClockSample? clockSample = null;
            int playoutDelayMs = AudioPlayout.DelayMs;
            Remote? ownBootstrap = null;
            try
            {
                ownBootstrap = await Open(connection, ct).ConfigureAwait(false);
                try
                {
                    await ownBootstrap.Call(new Request(MediaHubProtocol.IngestOp, Text: endpoint.Url), ct).ConfigureAwait(false);
                }
                catch when (!ct.IsCancellationRequested) { continue; }
                try
                {
                    if (ownBootstrap.supportsVideoPlayout && ownBootstrap.SupportsMediaClock)
                    {
                        clockSample = await ownBootstrap.CheckMediaClock(ct).ConfigureAwait(false);
                        playoutDelayMs = ownBootstrap.videoPlayoutDelayMs;
                    }
                }
                catch when (!ct.IsCancellationRequested) { }
            }
            catch when (!ct.IsCancellationRequested) { continue; }
            finally
            {
                if (ownBootstrap is not null)
                {
                    try { await ownBootstrap.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }

            System.Net.WebSockets.ClientWebSocket? socket = null;
            Remote? client = null;
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                socket = new System.Net.WebSockets.ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
                var hello = new CloudHello("viewer", endpoint.HostId, endpoint.Key, MediaHubProtocol.ViewerTraffic);
                socket.Options.SetRequestHeader("Authorization", CloudTransport.UpgradeScheme + " " +
                    Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(hello, Wire.Json)));
                await socket.ConnectAsync(MediaHubProtocol.ViewerUri(endpoint), connectCts.Token).ConfigureAwait(false);
                var wsStream = new WebSocketStream(socket);

                await Wire.Write(wsStream, hello, connectCts.Token).ConfigureAwait(false);
                var ready = await Wire.Read<Reply>(wsStream, CloudTransport.MaxHelloSize, connectCts.Token).ConfigureAwait(false);
                if (!ready.Ok)
                {
                    wsStream.Dispose();
                    continue;
                }

                client = new Remote
                {
                    savedConnection = connection,
                    ssl = wsStream,
                    RelayUrl = endpoint.Url,
                    UsesMediaHub = true,
                    SupportsSharedVideo = true,
                    videoFrameFeedback = true
                };
                if (clockSample is { RoundTripTicks: <= AudioPlayout.MaxClockRoundTrip })
                {
                    client.VideoPlayoutSample = clockSample;
                    client.VideoPlayoutClock = new AudioPlayout.Clock(clockSample, playoutDelayMs);
                }

                var videoReq = new Request(
                    VideoStream.Operation,
                    Width: Math.Min(width, VideoFormat.DetailWidth),
                    VideoBitrate: bitrate,
                    Monitor: monitor,
                    VideoCodecs: ["h264"],
                    VideoDetail: true,
                    VideoFast: false,
                    VideoTiming: true,
                    VideoRelay30: true,
                    VideoHighBandwidth: true,
                    FocusVideo: true,
                    SharedVideo: true,
                    ViewerLink: viewerLink ?? inputSession?.ViewerLink,
                    VideoFrameFeedback: true,
                    VideoNativeSize: true);

                var reply = await client.Call(videoReq, connectCts.Token).ConfigureAwait(false);
                var format = reply.Deserialize<VideoFormat>(Wire.Json)
                    ?? throw new InvalidDataException("Invalid media hub video format.");
                format.Validate();
                client.timedVideo = format.Timed;
                client.extendedBandwidth = format.ExtendedBandwidth;
                await VideoStream.Acknowledge(wsStream, 0, connectCts.Token).ConfigureAwait(false);
                return (client, format);
            }
            catch when (!ct.IsCancellationRequested)
            {
                if (client is not null) { try { await client.DisposeAsync().ConfigureAwait(false); } catch { } }
                else { try { socket?.Dispose(); } catch { } }
            }
            catch
            {
                if (client is not null) { try { await client.DisposeAsync().ConfigureAwait(false); } catch { } }
                else { try { socket?.Dispose(); } catch { } }
                throw;
            }
        }
        return null;
    }

    internal async Task<VideoFormat> BeginVideo(CancellationToken ct, int width = 960, int bitrate = 0,
        string? monitor = null, string[]? codecs = null, bool focusVideo = false, string? viewerLink = null, bool liveDesktopView = false,
        bool allowRegionUpdates = true)
    {
        if (!supportsVideo) throw new InvalidOperationException("This host needs an update to stream H.264.");
        bool detail = supportsVideoDetail && (!UsesRelay || supportsRelayDetail) && width > VideoFormat.StandardWidth;
        bool fast = detail && !UsesRelay && supportsFastVideo;
        bool relay30 = UsesRelay && supportsRelay30;
        int maxWidth = detail ? VideoFormat.DetailWidth : VideoFormat.StandardWidth;
        width = Math.Min(width, maxWidth);
        MediaClockSample? sample = null;
        if (supportsVideoPlayout && SupportsSharedVideo && SupportsFocusVideo && !liveDesktopView)
            try { sample = await CheckMediaClock(ct); }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException) { }
        JsonElement reply;
        try
        {
            reply = await Call(new Request(VideoStream.Operation, Width: width, VideoBitrate: bitrate,
                Monitor: monitor, VideoCodecs: codecs, VideoDetail: detail, VideoFast: fast, VideoTiming: SupportsAudio,
                VideoRelay30: relay30, VideoHighBandwidth: relay30, FocusVideo: (focusVideo || SupportsSharedVideo) && SupportsFocusVideo,
                SharedVideo: SupportsSharedVideo, ViewerLink: viewerLink ?? ViewerLink, LiveDesktopView: liveDesktopView,
                VideoFrameFeedback: SupportsSharedVideo && !liveDesktopView, VideoRegionUpdates: allowRegionUpdates && SupportsSharedVideo && !liveDesktopView,
                VideoNativeSize: true), ct);
        }
        catch (InvalidOperationException ex) when (ex.Message is VideoStream.Busy or "A viewer is already streaming.")
        { throw new IOException(ex.Message, ex); }
        catch (InvalidOperationException ex) when (detail && ex.Message.StartsWith("Cannot start video stream:", StringComparison.Ordinal))
        { throw new VideoDetailUnavailableException(ex); }
        var format = reply.Deserialize<VideoFormat>(Wire.Json) ?? throw new InvalidDataException("Missing video format.");
        format.Validate();
        videoFrameFeedback = format.FocusVideo && format.FrameFeedback && !liveDesktopView;
        if (!SupportsSharedVideo && format.FrameRate != MediaFoundationVideoCodec.FramesPerSecond &&
            !(fast && format.FrameRate == 60) && !(relay30 && format.FrameRate == VideoFormat.RelayFrameRate))
            throw new InvalidDataException("The host selected a video cadence the viewer did not offer.");
        fastVideo = format.FrameRate == 60;
        if (format.Timed && !SupportsAudio) throw new InvalidDataException("Unexpected timed video stream.");
        timedVideo = format.Timed;
        bool timedPlayout = format.Timed && format.FocusVideo && sample is { RoundTripTicks: <= AudioPlayout.MaxClockRoundTrip };
        VideoPlayoutSample = timedPlayout ? sample : null;
        VideoPlayoutClock = timedPlayout ? new AudioPlayout.Clock(sample!, videoPlayoutDelayMs) : null;
        if (format.ExtendedBandwidth && !relay30 && !SupportsSharedVideo) throw new InvalidDataException("Unexpected extended relay bandwidth.");
        extendedBandwidth = format.ExtendedBandwidth;
        if (codecs is null ? format.IsHevc : !codecs.Contains(format.Codec ?? "h264"))
            throw new InvalidDataException("The host selected a video codec the viewer did not offer.");
        await VideoStream.Acknowledge(ssl!, 0, ct);
        return format;
    }
    internal async Task<VideoFormat> ReadFocusFormat(CancellationToken ct)
    {
        var format = await Wire.Read<VideoFormat>(ssl!, 65536, ct);
        format.Validate();
        if (SupportsSharedVideo)
        {
            fastVideo = format.FrameRate == 60;
            timedVideo = format.Timed;
            extendedBandwidth = format.ExtendedBandwidth;
        }
        return format;
    }
    internal Task<LiveDesktopSnapshot> ReadLiveDesktopSnapshot(CancellationToken ct) =>
        Wire.Read<LiveDesktopSnapshot>(ssl!, Wire.MaxReply, ct);
    internal async Task<(byte[] Data, int Bitrate)> ReadVideo(CancellationToken ct)
    {
        if (SupportsSharedVideo) await ReadFocusFormat(ct);
        var (data, bitrate, _) = await ReadVideoFrame(ct);
        return (data, bitrate);
    }
    internal Task<(byte[] Data, int Bitrate, long Timestamp)> ReadVideoFrame(CancellationToken ct) =>
        VideoStream.ReadPacket(ssl!, ct, fastVideo, timedVideo, extendedBandwidth);
    internal async Task AcknowledgeVideo(long sequence, CancellationToken ct)
    {
        int skipped = Interlocked.Exchange(ref videoFramesSkipped, 0);
        try
        {
            await VideoStream.Acknowledge(ssl!, videoFrameFeedback && sequence > 0
                ? VideoStream.WithFrameFeedback(sequence, skipped) : sequence, ct);
        }
        catch (IOException) when (ct.IsCancellationRequested) { ct.ThrowIfCancellationRequested(); throw; }
    }
    public async ValueTask DisposeAsync()
    {
        var stream = Interlocked.Exchange(ref ssl, null);
        try { if (stream is not null) await stream.DisposeAsync(); }
        finally
        {
            var socket = Interlocked.Exchange(ref tcp, null);
            socket?.Dispose();
        }
    }
}
