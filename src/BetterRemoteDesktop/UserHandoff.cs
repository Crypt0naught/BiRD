using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

public sealed record UserHandoffTarget(string TargetId, uint SessionId, string UserSid, string UserName,
    string Destination, string Root, long MaximumLength, bool NoReplace = true);
public sealed record UserHandoffRequest(string TargetId, uint SessionId, string UserSid, string Destination,
    string Name, long Length, string Sha256, Guid Id);
public sealed record UserHandoffReceipt(Guid Id, uint SessionId, string UserSid, string Destination,
    string Path, string Name, long Length, string Sha256, string State = "verified");
public sealed record UserHandoffStatus(Guid Id, uint SessionId, string UserSid, string Destination,
    string Path, string Name, string Bundle, string Reservation, string Incoming, string Final, string State = "observed");

internal sealed class HandoffException(string code, string message, string delivery = "not_started") : IOException(message)
{
    internal string Code { get; } = code;
    internal string Delivery { get; } = delivery;
}

internal static class UserHandoff
{
    internal const string Info = "handoff-target", Send = "handoff-file", Status = "handoff-status";
    internal static UserHandoffStatus Inspect(HandoffUser user, UserHandoffRequest request, Action check, Action<string> phase)
    {
        // No enumeration, file opens, capacity locks, cleanup or directory creation.
        // Access denied is an error, never interpreted as absence.
        return user.Run(() =>
        {
            string Attributes(string path)
            {
                try
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new HandoffException("destination_unavailable", "The inspected inbox path contains a link or junction.");
                    return (attributes & FileAttributes.Directory) != 0 ? "directory" : "file";
                }
                catch (FileNotFoundException) { return "missing"; }
                catch (DirectoryNotFoundException) { return "missing"; }
            }
            phase("status_guard"); UserHandoff.LocalDirectory(user.Root);
            for (var ancestor = new DirectoryInfo(user.Root); ancestor is not null; ancestor = ancestor.Parent)
                if (Attributes(ancestor.FullName) == "file")
                    throw new HandoffException("destination_unavailable", "An inbox ancestor is not a directory.");
            string folder = Path.Combine(user.Root, request.Id.ToString("N"));
            phase("status_bundle"); string bundle = Attributes(folder);
            if (bundle == "file") throw new HandoffException("destination_unavailable", "The handoff bundle is not a directory.");
            phase("status_reservation"); string reservation = Attributes(Path.Combine(user.Root, ".reserve-" + request.Id.ToString("N")));
            phase("status_incoming"); string incoming = Attributes(Path.Combine(folder, ".incoming"));
            phase("status_final"); string final = Attributes(Path.Combine(folder, request.Name));
            phase("status_final_check"); check();
            return new UserHandoffStatus(request.Id, user.SessionId, user.Sid, request.Destination,
                Path.Combine(folder, request.Name), request.Name, bundle, reservation, incoming, final);
        });
    }
    // Only fixed operation names and numeric OS diagnostics cross the wire. Never
    // include Exception.Message: filesystem errors can contain private paths.
    internal static string FailureDiagnostic(string stage, Exception exception)
    {
        string category = exception switch
        {
            UnauthorizedAccessException => "access_denied", Win32Exception => "windows",
            IOException => "io", OperationCanceledException => "cancelled",
            ArgumentException => "argument", _ => "operation"
        };
        int? native = exception is Win32Exception win32 ? win32.NativeErrorCode
            : (exception.InnerException as Win32Exception)?.NativeErrorCode;
        return $"The handoff could not complete (stage={stage}; category={category}; hresult=0x{exception.HResult:X8}" +
            (native is { } code ? $"; native={code}" : "") + "). Reconcile this operation ID before retrying.";
    }
    internal static void Validate(UserHandoffRequest request)
    {
        try
        {
            FileTransfer.ValidateName(request.Name); FileTransfer.ValidateLength(request.Length);
            if (request.Name.Equals(".incoming", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException();
        }
        catch (ArgumentException) { throw new HandoffException("invalid_request", "Invalid handoff filename or size."); }
        if (request.Id == Guid.Empty || request.Destination != "inbox" || string.IsNullOrEmpty(request.TargetId) ||
            request.TargetId.Length != 64 || string.IsNullOrEmpty(request.UserSid))
            throw new HandoffException("invalid_request", "Select the advertised user, session and inbox target.");
        ValidateHash(request.Sha256);
    }
    internal static void ValidateHash(string hash)
    {
        if (hash is null || hash.Length != 64 || hash.Any(c => !Uri.IsHexDigit(c)))
            throw new HandoffException("invalid_hash", "Supply the expected raw file SHA-256 (64 hexadecimal characters).");
    }
    internal static void Match(UserHandoffTarget target, UserHandoffRequest request)
    {
        if (target.TargetId != request.TargetId || target.SessionId != request.SessionId ||
            target.UserSid != request.UserSid || target.Destination != request.Destination)
            throw new HandoffException("target_changed", "The selected user, session or desktop changed. Discover and select the target again.");
    }
    internal static string SavedPath(UserHandoffTarget target, UserHandoffRequest request) =>
        Path.Combine(target.Root, request.Id.ToString("N"), request.Name);
    internal static JsonElement ReadReply(JsonElement reply, string uncertain)
    {
        if (reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("ok", out var ok) &&
            reply.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            if (ok.ValueKind == JsonValueKind.True) return data.Clone();
            if (ok.ValueKind == JsonValueKind.False && data.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                code.GetString() is { Length: > 0 and <= 64 } id && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
                data.TryGetProperty("delivery", out var delivery) && delivery.ValueKind == JsonValueKind.String &&
                delivery.GetString() is ("not_started" or "rejected" or "unknown") &&
                reply.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String && error.GetString() is { Length: > 0 and <= 1024 } message)
                throw new HandoffException(id, message, delivery.GetString()!);
        }
        throw new HandoffException("invalid_reply", "The host returned an invalid handoff reply. Reconcile the operation ID before retrying.", uncertain);
    }
    internal static void ValidateReady(JsonElement ready, Guid id)
    {
        if (ready.ValueKind != JsonValueKind.Object || !ready.TryGetProperty("ready", out var accepted) || accepted.ValueKind != JsonValueKind.True ||
            !ready.TryGetProperty("id", out var operation) || operation.ValueKind != JsonValueKind.String || !operation.TryGetGuid(out var actual) || actual != id)
            throw new HandoffException("invalid_reply", "The host did not acknowledge this handoff ID. No file bytes were sent.", "unknown");
    }
    internal static void ValidateReceipt(UserHandoffTarget target, UserHandoffRequest request, UserHandoffReceipt receipt)
    {
        if (receipt.Id != request.Id || receipt.SessionId != request.SessionId || receipt.UserSid != request.UserSid ||
            receipt.Name != request.Name || receipt.Destination != request.Destination || receipt.Length != request.Length ||
            !string.Equals(receipt.Sha256, request.Sha256, StringComparison.OrdinalIgnoreCase) || receipt.State != "verified" ||
            !string.Equals(receipt.Path, SavedPath(target, request), StringComparison.OrdinalIgnoreCase))
            throw new HandoffException("invalid_receipt", "The host receipt did not match this handoff and selected inbox path.", "unknown");
    }
    // Every ancestor is checked. All filesystem operations also run as the selected user,
    // so replacing a path cannot turn a handoff into a SYSTEM filesystem operation.
    internal static void LocalDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.Length < 3 || path[1] != ':' ||
            GetDriveType(Path.GetPathRoot(path)!.Replace('/', '\\')) != 3) // DRIVE_FIXED
            throw new HandoffException("destination_unavailable", "The inbox must be on a local fixed disk.");
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new HandoffException("destination_unavailable", "The inbox cannot contain links or junctions.");
    }
    // DriveInfo lives in a separate managed assembly. First loading that assembly
    // while impersonating a user fails when the installed host runtime is private
    // to SYSTEM/administrators. Use its underlying Windows call directly, without
    // moving any path checks or filesystem operations out of user impersonation.
    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveType(string root);
}

internal sealed class HandoffCliProgress(Guid id, long total) : IProgress<long>
{
    private long previous, last;
    internal void Stage(string phase, long bytes) => Console.Error.WriteLine(JsonSerializer.Serialize(
        new { schema = "bird.handoff.progress.v1", id, phase, bytes, total }, Wire.Json));
    public void Report(long bytes)
    {
        if (bytes < previous) return;
        previous = bytes;
        if (bytes == total) Stage("awaiting_verification", bytes);
        else if (last == 0 || Stopwatch.GetElapsedTime(last).TotalMilliseconds >= 250)
        { Stage("sending", bytes); last = Stopwatch.GetTimestamp(); }
    }
}

// A short-lived selected non-SYSTEM account token; this does not certify a medium-
// integrity/nonadministrator runtime actor. Never open files through the service
// token, including directory creation, rename, cleanup and final readback.
internal sealed class HandoffUser : IDisposable
{
    private readonly WindowsIdentity identity;
    internal uint SessionId { get; }
    internal string Sid => identity.User?.Value ?? throw new HandoffException("user_unavailable", "No Windows user SID.");
    internal string Name => identity.Name;
    internal string LogonId { get; }
    internal string Root { get; }
    private HandoffUser(WindowsIdentity identity, uint sessionId, string? testRoot = null, string? testLogon = null, Action<string>? phase = null)
    {
        this.identity = identity; SessionId = sessionId;
        phase?.Invoke("token_statistics");
        if (!GetStatistics(identity.AccessToken, 10, out var statistics, Marshal.SizeOf<TokenStatistics>(), out _)) throw new Win32Exception();
        LogonId = testLogon ?? statistics.AuthenticationId.ToString("X16");
        phase?.Invoke("known_folder");
        Root = testRoot ?? Run(() =>
        {
            Guid folder = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
            Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref folder, 0, identity.AccessToken.DangerousGetHandle(), out var pointer));
            try { return Path.Combine(Marshal.PtrToStringUni(pointer)!, "BetterRemoteDesktop", "Handoffs"); }
            finally { Marshal.FreeCoTaskMem(pointer); }
        });
    }
    internal T Run<T>(Func<T> action) => WindowsIdentity.RunImpersonated(identity.AccessToken, action);
    internal static HandoffUser Open(Action<string>? phase = null)
    {
        uint session = ConsoleWorker.ActiveSession;
        using var process = Process.GetCurrentProcess();
        if (session is 0 or uint.MaxValue || process.SessionId != session)
            throw new HandoffException("user_unavailable", "A signed-in active console user is required.");
        phase?.Invoke("select_token");
        using var current = WindowsIdentity.GetCurrent();
        WindowsIdentity selected;
        if (current.IsSystem)
        {
            if (!WTSQueryUserToken(session, out var token))
                throw new HandoffException("user_unavailable", "The signed-in console user token is unavailable.");
            using (token) selected = new WindowsIdentity(token.DangerousGetHandle());
        }
        else
        {
            // An interactively launched administrator host must also use its filtered token.
            if (!GetTokenInformation(current.AccessToken, 18, out int elevation, sizeof(int), out _)) throw new Win32Exception();
            if (elevation == 2)
            {
                if (!GetLinkedToken(current.AccessToken, 19, out IntPtr linked, IntPtr.Size, out _)) throw new Win32Exception();
                using var token = new SafeAccessTokenHandle(linked);
                selected = new WindowsIdentity(token.DangerousGetHandle());
            }
            else selected = new WindowsIdentity(current.AccessToken.DangerousGetHandle());
        }
        try
        {
            if (selected.IsSystem) throw new HandoffException("user_unavailable", "An ordinary signed-in user is required.");
            return new(selected, session, phase: phase);
        }
        catch { selected.Dispose(); throw; }
    }
    internal static HandoffUser ForTest(string root, string? logon = null) => new(WindowsIdentity.GetCurrent(), (uint)Environment.ProcessId, root, logon);
    public void Dispose() => identity.Dispose();
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int size, out int needed);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)] private static extern bool GetLinkedToken(SafeAccessTokenHandle token, int kind, out IntPtr value, int size, out int needed);
    [StructLayout(LayoutKind.Sequential)] private struct TokenStatistics
    {
        public long TokenId, AuthenticationId, ExpirationTime;
        public int TokenType, ImpersonationLevel;
        public uint DynamicCharged, DynamicAvailable, GroupCount, PrivilegeCount;
        public long ModifiedId;
    }
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)] private static extern bool GetStatistics(SafeAccessTokenHandle token, int kind, out TokenStatistics value, int size, out int needed);
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}

internal sealed class HandoffStaging : IDisposable
{
    private readonly HandoffUser user;
    private readonly UserHandoffRequest request;
    private readonly string folder, pending, destination, reservation;
    private bool committed, moved;
    internal bool Published => moved;
    internal FileStream Output { get; }
    internal HandoffStaging(HandoffUser user, UserHandoffRequest request, long capacity = 4L * 1024 * 1024 * 1024, Action<string>? phase = null)
    {
        this.user = user; this.request = request;
        UserHandoff.Validate(request);
        folder = Path.Combine(user.Root, request.Id.ToString("N"));
        pending = Path.Combine(folder, ".incoming"); destination = Path.Combine(folder, request.Name);
        reservation = Path.Combine(user.Root, ".reserve-" + request.Id.ToString("N"));
        Output = user.Run(() =>
        {
            phase?.Invoke("guard_root"); UserHandoff.LocalDirectory(user.Root);
            phase?.Invoke("create_root"); Directory.CreateDirectory(user.Root);
            phase?.Invoke("capacity_lock");
            using var capacityLock = new FileStream(Path.Combine(user.Root, ".capacity.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            long used = 0;
            phase?.Invoke("read_capacity");
            if (new DirectoryInfo(user.Root).EnumerateDirectories().Take(256).Count() >= 256)
                throw new HandoffException("inbox_full", "The BiRD inbox has 256 handoffs. Remove old handoff folders before retrying.");
            foreach (var file in new DirectoryInfo(user.Root).EnumerateFiles(".reserve-*"))
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length != sizeof(long)) throw new IOException("Invalid handoff reservation.");
                byte[] bytes = File.ReadAllBytes(file.FullName);
                if (bytes.Length != sizeof(long) || BitConverter.ToInt64(bytes) < 0) throw new IOException("Invalid handoff reservation.");
                // Completed folders removed by their owner release their reservation on the next upload.
                string existing = Path.Combine(user.Root, file.Name[9..]);
                if (!Directory.Exists(existing)) { file.Delete(); continue; }
                used = checked(used + BitConverter.ToInt64(bytes));
            }
            if (request.Length > capacity || used > capacity - request.Length)
                throw new HandoffException("inbox_full", "The BiRD inbox is full. Remove old handoff folders before retrying.");
            if (Directory.Exists(folder) || File.Exists(folder))
                throw new HandoffException("already_exists", "This handoff ID already exists. Nothing was replaced.");
            phase?.Invoke("create_bundle"); Directory.CreateDirectory(folder);
            try
            {
                phase?.Invoke("create_reservation");
                using (var reserve = new FileStream(reservation, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    reserve.Write(BitConverter.GetBytes(request.Length));
                phase?.Invoke("create_incoming");
                return new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            }
            catch { Cleanup(); throw; }
        });
    }
    internal UserHandoffReceipt Commit(Action check, Action? afterPublication = null)
    {
        Output.Dispose(); check();
        return user.Run<UserHandoffReceipt>(() =>
        {
            UserHandoff.LocalDirectory(folder);
            using (var file = new FileStream(pending, FileMode.Open, FileAccess.Read, FileShare.None))
                Verify(file);
            check(); File.Move(pending, destination, overwrite: false); moved = true;
            afterPublication?.Invoke();
            // Re-open the final path using the ordinary user's token and hash actual saved bytes.
            using var saved = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            string hash = Verify(saved); check();
            committed = true;
            return new(request.Id, user.SessionId, user.Sid, request.Destination, destination, request.Name, saved.Length, hash);
        });
    }
    private string Verify(FileStream file)
    {
        string hash = Convert.ToHexString(SHA256.HashData(file));
        if (file.Length != request.Length || !hash.Equals(request.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new HandoffException("hash_mismatch", "The supplied file does not match its expected length and SHA-256.", "rejected");
        return hash;
    }
    private void Cleanup()
    {
        // After publication the user may replace the final path. Never delete it by name,
        // even when final verification/revocation fails. Keep the reservation for reconciliation.
        if (moved) return;
        try
        {
            UserHandoff.LocalDirectory(folder);
            File.Delete(pending);
            Directory.Delete(folder, recursive: false); File.Delete(reservation);
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    public void Dispose()
    {
        Output.Dispose();
        if (!committed) user.Run(() => { Cleanup(); return true; });
    }
}

public sealed partial class Host
{
    private readonly string handoffNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    // Set only by the in-process synthetic TLS self-test; never by CLI/configuration.
    private Func<HandoffUser>? handoffTestUser = null;
    private bool handoffTestSharing = true;
    private bool handoffTestDropReceipt = false;
    private Action<string>? handoffTestPublished = null;
    private Action<string>? handoffTestStage = null;
    private UserHandoffTarget DescribeHandoffUser(HandoffUser user, long generation)
    {
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{handoffNonce}:{generation}:{user.SessionId}:{user.Sid}:{user.LogonId}:{user.Root}")));
        return new(id, user.SessionId, user.Sid, user.Name, "inbox", user.Root, FileTransfer.MaximumLength);
    }
    private UserHandoffTarget HandoffTarget(long generation, Action<string>? phase = null)
    {
        return OnDesktop(() =>
        {
            if (desktopGeneration != generation)
                throw new HandoffException("target_changed", "Windows switched desktops. Reconnect and select the target again.");
            if (synthetic ? handoffTestUser is null || !handoffTestSharing : ActiveTransferFolder is null)
                throw new HandoffException("sharing_disabled", "File sharing is disabled on this host.");
            if (!synthetic)
            {
                if (consoleDesktop is not null && !string.Equals(activeDesktop, "Default", StringComparison.OrdinalIgnoreCase))
                    throw new HandoffException("desktop_unavailable", "File handoff pauses on Windows sign-in and UAC screens.");
                NativeClipboard.RequireNormalDesktop();
            }
            using var user = synthetic ? handoffTestUser!() : HandoffUser.Open(phase);
            phase?.Invoke("describe_user");
            return DescribeHandoffUser(user, generation);
        }, generation);
    }
    private async Task ServeUserHandoff(Stream stream, Request request, long generation, CancellationToken ct)
    {
        bool locked = false, accepted = false;
        UserHandoffReceipt? completed = null;
        HandoffStaging? staging = null;
        string stage = "discovery";
        void Stage(string value) { stage = value; if (synthetic) handoffTestStage?.Invoke(value); }
        try
        {
            var target = HandoffTarget(generation, value => Stage("discovery_" + value));
            if (request.Op == UserHandoff.Info) { await Wire.Write(stream, new Reply(true, Data: target), ct); return; }
            var offer = request.Handoff ?? throw new HandoffException("invalid_request", "Missing handoff request.");
            UserHandoff.Validate(offer); UserHandoff.Match(target, offer);
            if (!(locked = transferSlot.Wait(0))) throw new HandoffException("busy", "Another file transfer is in progress.");
            Stage("retained_token");
            using var user = synthetic ? handoffTestUser!() : HandoffUser.Open(value => Stage("retained_" + value));
            // Bind the retained token's logon as well as SID/session/root BEFORE staging effects.
            Stage("retained_match");
            UserHandoff.Match(DescribeHandoffUser(user, generation), offer);
            void Check() { ct.ThrowIfCancellationRequested(); UserHandoff.Match(HandoffTarget(generation), offer); }
            Stage("before_staging_check"); Check();
            if (request.Op == UserHandoff.Status)
            {
                var status = UserHandoff.Inspect(user, offer, Check, Stage);
                await Wire.Write(stream, new Reply(true, Data: status), ct); return;
            }
            using var stagingLifetime = staging = new HandoffStaging(user, offer, phase: value => Stage("staging_" + value));
            Stage("before_ready_check"); Check();
            Stage("ready_reply"); await Wire.Write(stream, new Reply(true, Data: new { ready = true, offer.Id }), ct); accepted = true;
            Stage("receive_bytes");
            byte[] buffer = new byte[65536]; long remaining = offer.Length; long last = 0;
            while (remaining > 0)
            {
                if (last == 0 || Stopwatch.GetElapsedTime(last).TotalSeconds >= 1) { Check(); last = Stopwatch.GetTimestamp(); }
                using var read = CancellationTokenSource.CreateLinkedTokenSource(ct); read.CancelAfter(TimeSpan.FromSeconds(15));
                int count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), read.Token);
                if (count == 0) throw new EndOfStreamException();
                await staging.Output.WriteAsync(buffer.AsMemory(0, count), read.Token); remaining -= count;
            }
            Stage("flush_bytes"); await staging.Output.FlushAsync(ct);
            Stage("commit");
            completed = staging.Commit(Check, synthetic && handoffTestPublished is not null
                ? () => handoffTestPublished(UserHandoff.SavedPath(target, offer)) : null);
            if (synthetic && handoffTestDropReceipt) return;
            await Wire.Write(stream, new Reply(true, Data: completed), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or Win32Exception or OperationCanceledException)
        {
            // Once content bytes have started, an early refusal closes the dedicated connection.
            // The client must report unknown delivery if it cannot read a final receipt.
            var failure = ex as HandoffException;
            if (completed is not null) return; // Saved bytes survive a lost receipt; never claim rejection.
            string delivery = failure?.Delivery ?? (accepted ? "rejected" : "not_started");
            if (staging?.Published == true) delivery = "unknown";
            else if (accepted && delivery == "not_started") delivery = "rejected";
            if (!ct.IsCancellationRequested)
                try { await Wire.Write(stream, new Reply(false, failure?.Message ?? UserHandoff.FailureDiagnostic(stage, ex),
                    new { code = failure?.Code ?? "handoff_failed", delivery }), ct); }
                catch (IOException) { }
        }
        finally { if (locked) transferSlot.Release(); }
    }
}

public sealed partial class Remote
{
    public bool SupportsUserHandoff { get; private set; }
    public bool SupportsUserHandoffStatus { get; private set; }
    private void RequireUserHandoff()
    {
        if (!SupportsUserHandoff) throw new HandoffException("unsupported", "This host needs an update for ordinary-user file handoff.");
    }
    private async Task<JsonElement> HandoffReply(CancellationToken ct, string uncertain = "not_started")
    {
        var reply = await Wire.Read<JsonElement>(ssl!, 65536, ct);
        return UserHandoff.ReadReply(reply, uncertain);
    }
    public async Task<UserHandoffTarget> GetHandoffTarget(CancellationToken ct)
    {
        RequireUserHandoff(); await Wire.Write(ssl!, new Request(UserHandoff.Info), ct);
        return (await HandoffReply(ct)).Deserialize<UserHandoffTarget>(Wire.Json) ?? throw new InvalidDataException("Missing handoff target.");
    }
    public async Task<UserHandoffStatus> GetHandoffStatus(UserHandoffRequest request, CancellationToken ct)
    {
        if (!SupportsUserHandoffStatus) throw new HandoffException("unsupported", "This host needs an update for read-only handoff status.");
        UserHandoff.Validate(request);
        var target = await GetHandoffTarget(ct); UserHandoff.Match(target, request);
        await Wire.Write(ssl!, new Request(UserHandoff.Status, Handoff: request), ct);
        var result = (await HandoffReply(ct)).Deserialize<UserHandoffStatus>(Wire.Json);
        if (result is null || result.Id != request.Id || result.SessionId != request.SessionId || result.UserSid != request.UserSid ||
            result.Destination != request.Destination || result.Name != request.Name || result.State != "observed" ||
            !string.Equals(result.Path, UserHandoff.SavedPath(target, request), StringComparison.OrdinalIgnoreCase) ||
            result.Bundle is not ("missing" or "directory") || result.Reservation is not ("missing" or "file" or "directory") ||
            result.Incoming is not ("missing" or "file" or "directory") || result.Final is not ("missing" or "file" or "directory"))
            throw new HandoffException("invalid_reply", "The host returned an invalid handoff observation.");
        return result;
    }
    public async Task<UserHandoffReceipt> SendHandoffFile(string path, UserHandoffRequest request, IProgress<long>? progress, CancellationToken ct)
    {
        RequireUserHandoff(); UserHandoff.Validate(request);
        using var source = ClipboardDisk.OpenSource(Path.GetFullPath(path));
        if (source.Length != request.Length || !Convert.ToHexString(await SHA256.HashDataAsync(source, ct)).Equals(request.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new HandoffException("source_mismatch", "The local file does not match the expected length and SHA-256.");
        source.Position = 0; bool started = false;
        // Discover on this authenticated connection, then match the caller's explicit selection.
        // This supplies the expected remote path for receipt validation without accepting a new recipient.
        var target = await GetHandoffTarget(ct); UserHandoff.Match(target, request);
        try
        {
            started = true; // Even a zero-byte file can commit before the ready reply reaches us.
            await Wire.Write(ssl!, new Request(UserHandoff.Send, Handoff: request), ct);
            UserHandoff.ValidateReady(await HandoffReply(ct, "unknown"), request.Id);
            progress?.Report(0);
            await FileTransfer.CopyExactly(source, ssl!, request.Length, progress, ct);
            var receipt = (await HandoffReply(ct, "unknown")).Deserialize<UserHandoffReceipt>(Wire.Json) ?? throw new InvalidDataException("Missing handoff receipt.");
            UserHandoff.ValidateReceipt(target, request, receipt);
            return receipt;
        }
        catch (Exception ex) when (ex is not HandoffException && ex is (IOException or OperationCanceledException or JsonException))
        { throw new HandoffException("connection_lost", "The handoff connection ended. Verify the exact handoff ID before retrying; no overwrite or automatic retry was attempted.", started ? "unknown" : "not_started"); }
    }
}
