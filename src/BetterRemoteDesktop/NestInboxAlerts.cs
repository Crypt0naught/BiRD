using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal interface IInboxAlertDelivery : IAsyncDisposable
{
    Task Notify(int newMessages, CancellationToken ct);
}

internal interface IInboxAlertMessageDelivery : IInboxAlertDelivery
{
    Task Notify(Guid[] messages, CancellationToken ct);
}

// One local watcher per registered inbox. Delivery never changes a Nest receipt.
internal sealed class NestInboxAlerts : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly FileStream lease;
    private readonly Task worker;
    private readonly string transport;
    private string state = "watching";
    private NestCollaborationReply current;
    private sealed record Progress(DateTimeOffset LastPollAttempt, DateTimeOffset LastPollSuccess,
        DateTimeOffset? LastDeliveryAttempt = null, DateTimeOffset? LastDeliverySuccess = null,
        string? LastError = null, DateTimeOffset? LastErrorAt = null);
    private Progress progress = new(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    internal string Thread { get; }
    internal Guid Agent { get; }
    internal Task Completion => worker;
    internal object Status
    {
        get
        {
            var reply = Volatile.Read(ref current);
            var queue = reply.InboxStatus;
            var latest = Volatile.Read(ref progress);
            return new { agent = Agent, thread = Thread, state = Volatile.Read(ref state),
                transport,
                processId = Environment.ProcessId, updated = DateTimeOffset.UtcNow,
                latest.LastPollAttempt, latest.LastPollSuccess, latest.LastDeliveryAttempt, latest.LastDeliverySuccess,
                latest.LastError, latest.LastErrorAt,
                pending = queue?.Waiting.Length ?? Waiting(reply.Messages ?? [], Agent).Count,
                queued = queue?.Queued, capacity = queue?.Capacity };
        }
    }

    internal void WriteHealth(string path)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(Status, Wire.Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { RecordError("health", ex); }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { RecordError("health", ex); }
        }
    }

    private void RecordError(string stage, Exception error)
    {
        string code = error switch
        {
            NestSessionProblem problem => problem.Code,
            NestRequestFailed failure => "http-" + (int)failure.Status,
            HttpRequestException request => request.HttpRequestError.ToString(),
            OperationCanceledException or TimeoutException => "timeout",
            _ => error.GetType().Name
        };
        Volatile.Write(ref progress, progress with { LastError = stage + ":" + code, LastErrorAt = DateTimeOffset.UtcNow });
    }

    internal NestInboxAlerts(IInboxAlertDelivery delivery, Guid agent, string thread, FileStream lease, string path,
        NestCollaborationReply inbox, Func<CancellationToken, Task<NestCollaborationReply>> poll,
        Func<CancellationToken, Task<IInboxAlertDelivery>> open,
        Func<CancellationToken, Task<bool>>? isEnrolled = null, bool windows = false)
    {
        Thread = thread;
        Agent = agent;
        this.lease = lease;
        transport = delivery is NativeCodexQueueAlertDelivery ? "native-codex-queue" : windows ? "windows-toast" : "codex-read-state";
        current = inbox;
        worker = Watch(path, inbox, poll, open, delivery, isEnrolled, windows);
    }

    internal static Task<NestInboxAlerts> Start(Options options, Guid agent, string thread, CancellationToken ct,
        NestInboxAlertEnrollment? expected = null,
        Func<NestInboxAlertEnrollment, CancellationToken, Task>? beforeStart = null,
        Func<NestInboxAlertEnrollment, CancellationToken, Task<bool>>? isEnrolled = null)
    {
        var endpoint = CodexAgentBridge.Endpoint(options);
        thread = Guid.Parse(thread).ToString();
        string? endpointToken = CodexAgentBridge.Token(options);
        return StartCore(options, agent, thread, (entry, _, token) => Open(entry, token), windows: false, ct, expected, beforeStart, isEnrolled);

        async Task<IInboxAlertDelivery> Open(NestAgent _, CancellationToken token)
        {
            var bridge = new CodexAgentBridge(thread);
            try
            {
                await bridge.Connect(endpoint, endpointToken, token, inspectOnly: true, inboxAlerts: true);
                return bridge;
            }
            catch { await bridge.DisposeAsync(); throw; }
        }
    }

    internal static Task<NestInboxAlerts> StartWindows(Options options, Guid agent, string thread,
        CancellationToken ct, NestInboxAlertEnrollment? expected = null,
        Func<NestInboxAlertEnrollment, CancellationToken, Task>? beforeStart = null,
        Func<NestInboxAlertEnrollment, CancellationToken, Task<bool>>? isEnrolled = null) =>
        StartCore(options, agent, Guid.Parse(thread).ToString(), (entry, _, token) => WindowsInboxAlertDelivery.Open(entry, token),
            windows: true, ct, expected, beforeStart, isEnrolled);

    internal static Task<NestInboxAlerts> StartNativeQueue(Options options, Guid agent, string thread, CancellationToken ct)
    {
        if (!options.Flag("accept-messages"))
            throw new ArgumentException("Use --accept-messages only when the owner has enabled native same-chat Birdbox notifications.");
        string executable = Path.GetFullPath(options.Required("codex-cli-path"));
        string hash = options.Required("codex-cli-sha256");
        return StartCore(options, agent, Guid.Parse(thread).ToString(),
            (entry, enrollment, token) => NativeCodexQueueAlertDelivery.Open(executable, hash, entry, enrollment, token),
            windows: true, ct, nativeQueue: true);
    }

    private static async Task<NestInboxAlerts> StartCore(Options options, Guid agent, string thread,
        Func<NestAgent, NestInboxAlertEnrollment, CancellationToken, Task<IInboxAlertDelivery>> open, bool windows, CancellationToken ct,
        NestInboxAlertEnrollment? expected = null,
        Func<NestInboxAlertEnrollment, CancellationToken, Task>? beforeStart = null,
        Func<NestInboxAlertEnrollment, CancellationToken, Task<bool>>? isEnrolled = null, bool nativeQueue = false)
    {
        string session = options.Required("session");
        var identity = NestCli.ReadAlertSession(session);
        if (expected is not null && expected.Account != identity.Account)
            throw new InvalidDataException("The protected Nest session no longer matches the alert enrollment.");
        bool legacyNest = false;
        Task<NestCollaborationReply> Call(NestCollaborationCommand command, CancellationToken token) =>
            NestCli.CollaborateForAlert(session, identity, command, token);
        async Task<NestCollaborationReply> Poll(CancellationToken token)
        {
            if (!legacyNest)
            {
                try
                {
                    var status = await Call(new(NestCollaborationProtocol.InboxStatusLookup, agent), token);
                    if (windows && status.InboxStatus is null)
                        throw new InvalidDataException("This Nest does not return Birdbox queue metadata for Windows alerts.");
                    return status;
                }
                catch (NestRequestFailed ex) when (!windows && ex.Status == HttpStatusCode.BadRequest && ex.Message == "Unknown collaboration operation.")
                { legacyNest = true; }
            }
            return await Call(new("inbox", agent), token);
        }

        string? path = expected is null ? null : StatePath(expected.NestId, agent);
        FileStream? lease = path is null ? null : ClaimWatcher(path);
        try
        {
            var directory = await Call(new("directory"), ct);
            if (directory.Agents?.SingleOrDefault(entry => entry.Id == agent) is not { Revoked: false } entry ||
                !string.Equals(entry.Owner, identity.Account, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParse(entry.Thread, out var registered) || registered.ToString() != thread)
                throw new ArgumentException("Use the agent ID already registered for this exact Codex chat.");
            var enrollment = new NestInboxAlertEnrollment(directory.NestId, identity.Account, agent, registered);
            if (expected is not null && expected != enrollment)
                throw new InvalidDataException("The Nest registration no longer matches the alert enrollment.");
            // Nest verifies that the configured account owns this inbox.
            var inbox = await Poll(ct);
            if (directory.NestId != inbox.NestId) throw new IOException("The Nest identity changed during setup.");
            path ??= StatePath(directory.NestId, agent);
            lease ??= ClaimWatcher(path);
            Task<IInboxAlertDelivery> Open(CancellationToken token) => open(entry, enrollment, token);
            var delivery = await Open(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (beforeStart is not null) await beforeStart(enrollment, ct);
                string seenPath = nativeQueue ? Path.ChangeExtension(path, ".native-queue.json") :
                    windows ? Path.ChangeExtension(path, ".windows.json") : path;
                return new(delivery, agent, thread, lease, seenPath, inbox, Poll, Open,
                    isEnrolled is null ? null : token => isEnrolled(enrollment, token), windows);
            }
            catch { await delivery.DisposeAsync(); throw; }
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }

    private static string StatePath(string nestId, Guid agent)
    {
        string folder = Path.Combine(Identity.DefaultDirectory, "InboxAlerts");
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nestId + "/" + agent)));
        return Path.Combine(folder, key + ".json");
    }

    private static FileStream ClaimWatcher(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { return File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("This inbox already has a local alert watcher or its state is unavailable.", ex); }
    }

    private async Task Watch(string path, NestCollaborationReply inbox, Func<CancellationToken, Task<NestCollaborationReply>> poll,
        Func<CancellationToken, Task<IInboxAlertDelivery>> open, IInboxAlertDelivery? delivery,
        Func<CancellationToken, Task<bool>>? isEnrolled, bool windows)
    {
        try
        {
            var saved = new FileInfo(path);
            if (saved.Exists && saved.Length > 8192) throw new InvalidDataException("Inbox alert state exceeds its limit.");
            var seen = saved.Exists ? JsonSerializer.Deserialize<HashSet<Guid>>(File.ReadAllBytes(path), Wire.Json) ?? [] : [];
            string nestId = inbox.NestId;
            while (!stop.IsCancellationRequested)
            {
                if (inbox.NestId != nestId) throw new IOException("The Nest identity changed.");
                Volatile.Write(ref current, inbox);
                var queued = inbox.InboxStatus?.Waiting.ToHashSet() ?? Waiting(inbox.Messages ?? [], Agent);
                bool notified = true;
                int newMessages = queued.Count(id => !seen.Contains(id));
                if (newMessages > 0)
                {
                    Volatile.Write(ref progress, progress with { LastDeliveryAttempt = DateTimeOffset.UtcNow });
                    using var alert = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    alert.CancelAfter(TimeSpan.FromSeconds(10));
                    try
                    {
                        delivery ??= await open(alert.Token);
                        if (isEnrolled is not null && !await isEnrolled(alert.Token)) return;
                        // Opening/reconnecting delivery may take time. Recheck the authenticated
                        // waiting set just before dispatch, including arrivals during that delay.
                        Volatile.Write(ref progress, progress with { LastPollAttempt = DateTimeOffset.UtcNow });
                        var freshInbox = await poll(alert.Token);
                        if (freshInbox.NestId != nestId) throw new IOException("The Nest identity changed.");
                        inbox = freshInbox;
                        Volatile.Write(ref current, inbox);
                        Volatile.Write(ref progress, progress with { LastPollSuccess = DateTimeOffset.UtcNow });
                        queued = inbox.InboxStatus?.Waiting.ToHashSet() ?? Waiting(inbox.Messages ?? [], Agent);
                        newMessages = queued.Count(id => !seen.Contains(id));
                        if (delivery is IInboxAlertMessageDelivery messages)
                        { if (newMessages > 0) await messages.Notify(queued.Where(id => !seen.Contains(id)).ToArray(), alert.Token); }
                        else if (newMessages > 0) await delivery.Notify(newMessages, alert.Token);
                        Volatile.Write(ref progress, progress with { LastDeliverySuccess = DateTimeOffset.UtcNow });
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested &&
                        (ex is WebSocketException or IOException or HttpRequestException or OperationCanceledException or TimeoutException ||
                         ex is NestRequestFailed failure && failure.Status is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests))
                    {
                        notified = false;
                        RecordError("delivery", ex);
                        Volatile.Write(ref state, delivery is IInboxAlertMessageDelivery ? "waiting-for-native-queue" :
                            windows ? "waiting-for-windows-notification" : "waiting-for-codex");
                        if (delivery is not null) await delivery.DisposeAsync();
                        delivery = null;
                    }
                }
                if (notified) Volatile.Write(ref state, "watching");
                if (notified && !seen.SetEquals(queued))
                {
                    string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(queued, Wire.Json));
                        File.Move(temporary, path, overwrite: true);
                    }
                    finally { File.Delete(temporary); }
                    seen = queued;
                }

                while (!stop.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stop.Token);
                    try
                    {
                        using var request = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        request.CancelAfter(TimeSpan.FromSeconds(10));
                        if (isEnrolled is not null && !await isEnrolled(request.Token)) return;
                        Volatile.Write(ref progress, progress with { LastPollAttempt = DateTimeOffset.UtcNow });
                        inbox = await poll(request.Token);
                        Volatile.Write(ref progress, progress with { LastPollSuccess = DateTimeOffset.UtcNow });
                        break;
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested &&
                        (ex is HttpRequestException or OperationCanceledException ||
                         ex is NestRequestFailed failure && failure.Status is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests))
                    { RecordError("poll", ex); Volatile.Write(ref state, "waiting-for-nest"); }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        { RecordError("watcher", ex); Volatile.Write(ref state, "failed"); throw; }
        finally { if (delivery is not null) await delivery.DisposeAsync(); }
    }

    internal static HashSet<Guid> Waiting(IEnumerable<NestAgentMessage> messages, Guid agent) =>
        messages.Where(message => message.Recipient == agent && message.State == "queued").Select(message => message.Id).ToHashSet();

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await worker; }
        catch (Exception) when (Volatile.Read(ref state) == "failed") { /* Exposed by Completion and Status. */ }
        finally
        {
            lease.Dispose();
            stop.Dispose();
        }
    }
}
