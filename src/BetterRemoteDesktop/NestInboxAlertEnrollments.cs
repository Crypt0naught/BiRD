using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record NestInboxAlertEnrollment(string NestId, string Account, Guid Agent, Guid Thread);

// Adapters share consent for a protected session. The watcher owns the delivery lease for one inbox.
internal sealed class NestInboxAlertEnrollments : IAsyncDisposable
{
    internal delegate Task<NestInboxAlerts> StartWatcher(Guid agent, Guid thread, NestInboxAlertEnrollment? expected,
        Func<NestInboxAlertEnrollment, CancellationToken, Task> beforeStart,
        Func<NestInboxAlertEnrollment, CancellationToken, Task<bool>> isEnrolled, CancellationToken ct);
    private sealed record ActiveWatcher(NestInboxAlertEnrollment Enrollment, NestInboxAlerts Watcher);

    private const int Limit = 64;
    private const int MaxFileBytes = 32 * 1024;
    private readonly string path;
    private readonly StartWatcher start;
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource stop = new();
    private readonly Task restoration;
    private readonly Dictionary<Guid, ActiveWatcher> watchers = [];

    internal NestInboxAlertEnrollments(Options options)
        : this(Path.Combine(Identity.DefaultDirectory, "InboxAlertEnrollments", SessionKey(options.Required("session")) + ".json"),
            (agent, thread, expected, beforeStart, isEnrolled, ct) =>
                options.Flag("windows-inbox-alerts")
                    ? NestInboxAlerts.StartWindows(options, agent, thread.ToString(), ct, expected, beforeStart, isEnrolled)
                    : NestInboxAlerts.Start(options, agent, thread.ToString(), ct, expected, beforeStart, isEnrolled))
    { }

    internal NestInboxAlertEnrollments(string path, StartWatcher start)
    {
        this.path = path;
        this.start = start;
        restoration = Task.Run(Restore);
    }

    private static string SessionKey(string session) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(session).ToUpperInvariant())));

    internal async Task<object> Change(Guid agent, Guid thread, string operation, CancellationToken ct)
    {
        if (agent == Guid.Empty || thread == Guid.Empty || operation is not ("enable" or "disable" or "status"))
            throw new ArgumentException("Use an exact agent and chat for enable, disable or status.");

        await gate.WaitAsync(ct);
        try
        {
            if (operation == "disable")
            {
                using (var store = await LockStore(create: false, ct))
                {
                    if (store is not null)
                    {
                        var entries = Read();
                        if (Find(entries, agent, thread) is { } removed)
                            Save(entries.Where(entry => entry != removed).ToArray());
                    }
                }
                await StopWatcher(agent);
                return new { agent, thread, state = "disabled" };
            }

            var enrollment = Find(await ReadStore(ct), agent, thread);
            if (operation == "enable" && enrollment is null)
                return (await Start(agent, thread, expected: null, ct)).Status;
            if (enrollment is not null && watchers.TryGetValue(agent, out var active) && active.Enrollment == enrollment)
                return active.Watcher.Status;
            return new { agent, thread, state = enrollment is not null ? "enrolled" : "disabled" };
        }
        finally { gate.Release(); }
    }

    private static NestInboxAlertEnrollment? Find(NestInboxAlertEnrollment[] entries, Guid agent, Guid thread)
    {
        var enrollment = entries.SingleOrDefault(entry => entry.Agent == agent);
        if (enrollment is not null && enrollment.Thread != thread)
            throw new ArgumentException("This enrollment belongs to a different chat.");
        return enrollment;
    }

    private async Task<NestInboxAlerts> Start(Guid agent, Guid thread, NestInboxAlertEnrollment? expected, CancellationToken ct)
    {
        NestInboxAlertEnrollment? verified = null;
        async Task BeforeStart(NestInboxAlertEnrollment enrollment, CancellationToken token)
        {
            using var store = await LockStore(create: expected is null, token);
            NestInboxAlertEnrollment[] entries = store is null ? [] : Read();
            var current = Find(entries, agent, thread);
            if ((expected is not null && current != expected) || (current is not null && current != enrollment))
                throw new InvalidDataException("The alert enrollment changed before the watcher could start.");
            if (current is null)
            {
                if (entries.Length >= Limit) throw new ArgumentException("The protected session has reached its inbox watcher limit.");
                Save([.. entries, enrollment]);
            }
            verified = enrollment;
        }
        await StopWatcher(agent);
        var watcher = await start(agent, thread, expected, BeforeStart, IsEnrolled, ct);
        watchers.Add(agent, new(verified!, watcher));
        return watcher;
    }

    private async Task<bool> IsEnrolled(NestInboxAlertEnrollment enrollment, CancellationToken ct) =>
        (await ReadStore(ct)).Contains(enrollment);

    private async Task StopWatcher(Guid agent)
    {
        if (watchers.Remove(agent, out var active)) await active.Watcher.DisposeAsync();
    }

    private async Task Restore()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                NestInboxAlertEnrollment[] snapshot = [];
                await gate.WaitAsync(stop.Token);
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    snapshot = await ReadStore(deadline.Token);
                    foreach (var active in watchers.Values.ToArray())
                        if (active.Watcher.Completion.IsCompleted || !snapshot.Contains(active.Enrollment))
                            await StopWatcher(active.Enrollment.Agent);
                }
                catch (Exception ex) when (Unavailable(ex) || ex is OperationCanceledException) { }
                finally { gate.Release(); }
                foreach (var enrollment in snapshot)
                {
                    await gate.WaitAsync(stop.Token);
                    try
                    {
                        if (watchers.ContainsKey(enrollment.Agent)) continue;
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(5));
                        await Start(enrollment.Agent, enrollment.Thread, enrollment, deadline.Token);
                    }
                    catch (Exception ex) when (Unavailable(ex) || ex is OperationCanceledException) { }
                    finally { gate.Release(); }
                }
            } while (await timer.WaitForNextTickAsync(stop.Token));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static bool Unavailable(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or ArgumentException or InvalidOperationException or HttpRequestException
        or System.Net.WebSockets.WebSocketException or TimeoutException;

    private async Task<FileStream?> LockStore(bool create, CancellationToken ct)
    {
        string folder = Path.GetDirectoryName(path)!;
        if (create) Directory.CreateDirectory(folder);
        else if (!Directory.Exists(folder)) return null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            { await Task.Delay(25, ct); }
        }
    }

    private async Task<NestInboxAlertEnrollment[]> ReadStore(CancellationToken ct)
    {
        using var store = await LockStore(create: false, ct);
        return store is null ? [] : Read();
    }

    private NestInboxAlertEnrollment[] Read()
    {
        if (!File.Exists(path)) return [];
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > MaxFileBytes) throw new InvalidDataException("Alert enrollment data exceeds its limit.");
        var entries = JsonSerializer.Deserialize<NestInboxAlertEnrollment[]>(file, Wire.Json);
        if (entries is null || entries.Length > Limit || entries.Any(entry => entry is null ||
                entry.NestId is not { Length: > 0 and <= 128 } || entry.Account is not { Length: >= 3 and <= 32 } ||
                entry.Agent == Guid.Empty || entry.Thread == Guid.Empty) ||
            entries.Select(entry => entry.Agent).Distinct().Count() != entries.Length)
            throw new InvalidDataException("Invalid alert enrollment data.");
        return entries;
    }

    private void Save(NestInboxAlertEnrollment[] entries)
    {
        if (entries.Length == 0) File.Delete(path);
        else
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, entries, Wire.Json);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await restoration; }
        finally
        {
            foreach (var active in watchers.Values) await active.Watcher.DisposeAsync();
            stop.Dispose();
            gate.Dispose();
        }
    }
}
