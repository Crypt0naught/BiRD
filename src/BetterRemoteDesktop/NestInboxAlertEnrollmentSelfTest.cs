using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class NestInboxAlertEnrollmentSelfTest
{
    internal static async Task Run()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bird-enrollment-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string store = Path.Combine(folder, "enrolled.json");
        string seen = Path.Combine(folder, "seen.json");
        var enrolled = new NestInboxAlertEnrollment("fixture-nest", "fixture-account", Guid.NewGuid(), Guid.NewGuid());
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        Guid[] pending = [first];
        int starts = 0, restoreAttempts = 0, restored = 0, updates = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        CancellationToken ct = deadline.Token;

        async Task<NestInboxAlerts> Start(Guid agent, Guid thread, NestInboxAlertEnrollment? expected,
            Func<NestInboxAlertEnrollment, CancellationToken, Task> persist,
            Func<NestInboxAlertEnrollment, CancellationToken, Task<bool>> isEnrolled, CancellationToken token)
        {
            AgentSelfTest.Check(agent == enrolled.Agent && thread == enrolled.Thread &&
                (expected is null || expected == enrolled), "startup supplies the exact enrolled Nest identity and chat");
            if (expected is not null && Interlocked.Increment(ref restoreAttempts) == 1)
                throw new InvalidDataException("Fixture owner is not ready yet.");
            var watcher = await StartFixtureWatcher(enrolled, seen, () => Volatile.Read(ref pending),
                () => Interlocked.Increment(ref updates), persist, isEnrolled, token);
            if (expected is not null) Interlocked.Increment(ref restored);
            Interlocked.Increment(ref starts);
            return watcher;
        }

        try
        {
            await RejectChangedSession(folder, ct);
            await using (var adapter = new NestInboxAlertEnrollments(store, Start))
            {
                AgentSelfTest.Check(State(await adapter.Change(enrolled.Agent, enrolled.Thread, "status", ct)) == "disabled" &&
                    !File.Exists(store), "inspecting status does not opt in the inbox");
                AgentSelfTest.Check(State(await adapter.Change(enrolled.Agent, enrolled.Thread, "enable", ct)) == "watching",
                    "explicit enable starts an alert watcher");
                using var saved = JsonDocument.Parse(File.ReadAllBytes(store));
                var savedEnrollment = saved.RootElement.EnumerateArray().Single();
                AgentSelfTest.Check(savedEnrollment.Deserialize<NestInboxAlertEnrollment>(Wire.Json) == enrolled &&
                    savedEnrollment.EnumerateObject().Select(property => property.Name).ToHashSet()
                        .SetEquals(["nestId", "account", "agent", "thread"]), "the durable file contains only the enrollment identity");
                await WaitFor(() => Volatile.Read(ref updates) == 1 && File.Exists(seen), ct);
                await adapter.Change(enrolled.Agent, enrolled.Thread, "enable", ct);
                AgentSelfTest.Check(starts == 1, "repeated enable retains the same watcher");
                bool wrongThreadRejected = false;
                try { await adapter.Change(enrolled.Agent, Guid.NewGuid(), "disable", ct); }
                catch (ArgumentException) { wrongThreadRejected = true; }
                AgentSelfTest.Check(wrongThreadRejected && File.Exists(store), "a different chat cannot disable the enrollment");
            }

            await using (var restarted = new NestInboxAlertEnrollments(store, Start))
            {
                await WaitFor(() => Volatile.Read(ref restoreAttempts) >= 1, ct);
                AgentSelfTest.Check(State(await restarted.Change(enrolled.Agent, enrolled.Thread, "status", ct)) == "enrolled",
                    "a failed startup attempt preserves the enrollment and retries");
                await WaitFor(() => Volatile.Read(ref restored) == 1, ct);
                AgentSelfTest.Check(State(await restarted.Change(enrolled.Agent, enrolled.Thread, "status", ct)) == "watching" &&
                    updates == 1, "restart restores the watcher without re-alerting on the old queued message");
                Volatile.Write(ref pending, [first, second]);
                await WaitFor(() => Volatile.Read(ref updates) == 2, ct);
                AgentSelfTest.Check(updates == 2, "a fresh queued message marks the chat unread after restart");
                AgentSelfTest.Check(State(await restarted.Change(enrolled.Agent, enrolled.Thread, "disable", ct)) == "disabled" &&
                    !File.Exists(store), "disable stops alerts and removes the durable enrollment");
            }

            await using (var disabled = new NestInboxAlertEnrollments(store, Start))
                AgentSelfTest.Check(State(await disabled.Change(enrolled.Agent, enrolled.Thread, "status", ct)) == "disabled" &&
                    starts == 2, "restart does not restore a disabled inbox");
            await SharedSession(folder, enrolled, ct);
            await CheckWindowsDelivery(folder, enrolled, ct);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static async Task CheckWindowsDelivery(string folder, NestInboxAlertEnrollment enrollment, CancellationToken ct)
    {
        string path = Path.Combine(folder, "windows.json");
        Guid first = Guid.NewGuid(), second = Guid.NewGuid(), third = Guid.NewGuid();
        Guid[] waiting = [first, second];
        var counts = new System.Collections.Concurrent.ConcurrentQueue<int>();
        NestCollaborationReply Inbox()
        {
            var ids = Volatile.Read(ref waiting);
            return new(enrollment.NestId, InboxStatus: new(ids, ids.Length, 64));
        }
        Task<IInboxAlertDelivery> Open(CancellationToken _) => Task.FromResult<IInboxAlertDelivery>(new RecordingDelivery(counts.Enqueue));
        NestInboxAlerts Start() => new(new RecordingDelivery(counts.Enqueue), enrollment.Agent, enrollment.Thread.ToString(),
            File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), path,
            Inbox(), _ => Task.FromResult(Inbox()), Open, windows: true);

        await using (var watcher = Start())
        {
            await WaitFor(() => File.Exists(path), ct);
            AgentSelfTest.Check(counts.SequenceEqual([2]), "Windows delivery batches waiting messages without a Codex connection");
        }
        await using (var restarted = Start())
        {
            AgentSelfTest.Check(counts.SequenceEqual([2]), "Windows delivery does not repeat previously notified messages on restart");
            Volatile.Write(ref waiting, [first, second, third]);
            await WaitFor(() => counts.Count == 2, ct);
            AgentSelfTest.Check(counts.SequenceEqual([2, 1]), "Windows delivery counts only the fresh message after restart");
        }
    }

    private sealed class RecordingDelivery(Action<int> record) : IInboxAlertDelivery
    {
        public Task Notify(int newMessages, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            record(newMessages);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task SharedSession(string folder, NestInboxAlertEnrollment first, CancellationToken ct)
    {
        var second = first with { Agent = Guid.NewGuid(), Thread = Guid.NewGuid() };
        string store = Path.Combine(folder, "shared.json");
        string firstSeen = Path.Combine(folder, "first.json"), secondSeen = Path.Combine(folder, "second.json");
        Guid[] firstPending = [Guid.NewGuid()], secondPending = [Guid.NewGuid()];
        int firstUpdates = 0, secondUpdates = 0;

        NestInboxAlertEnrollments.StartWatcher StartFor(NestInboxAlertEnrollment owned, string seen,
            Func<Guid[]> pending, Action mark) => (agent, thread, expected, persist, isEnrolled, token) =>
        {
            if (agent != owned.Agent || thread != owned.Thread || (expected is not null && expected != owned))
                throw new InvalidDataException("This fixture owner exposes only its own chat.");
            return StartFixtureWatcher(owned, seen, pending, mark, persist, isEnrolled, token);
        };

        var startFirst = StartFor(first, firstSeen, () => Volatile.Read(ref firstPending), () => Interlocked.Increment(ref firstUpdates));
        var startSecond = StartFor(second, secondSeen, () => Volatile.Read(ref secondPending), () => Interlocked.Increment(ref secondUpdates));
        await using (var firstAdapter = new NestInboxAlertEnrollments(store, startFirst))
        await using (var secondAdapter = new NestInboxAlertEnrollments(store, startSecond))
        {
            var optIns = await Task.WhenAll(
                Task.Run(() => firstAdapter.Change(first.Agent, first.Thread, "enable", ct), ct),
                Task.Run(() => secondAdapter.Change(second.Agent, second.Thread, "enable", ct), ct));
            AgentSelfTest.Check(optIns.All(result => State(result) == "watching") &&
                JsonSerializer.Deserialize<NestInboxAlertEnrollment[]>(File.ReadAllBytes(store), Wire.Json)!
                    .ToHashSet().SetEquals([first, second]), "two adapters can opt in distinct chats on one protected session");
            AgentSelfTest.Check(State(await secondAdapter.Change(first.Agent, first.Thread, "status", ct)) == "enrolled" &&
                State(await firstAdapter.Change(second.Agent, second.Thread, "status", ct)) == "enrolled" &&
                State(await secondAdapter.Change(first.Agent, first.Thread, "enable", ct)) == "enrolled",
                "both adapters can inspect shared enrollment without duplicating the watcher");
            await WaitFor(() => Volatile.Read(ref firstUpdates) == 1 && Volatile.Read(ref secondUpdates) == 1 &&
                File.Exists(firstSeen) && File.Exists(secondSeen), ct);

            AgentSelfTest.Check(State(await secondAdapter.Change(first.Agent, first.Thread, "disable", ct)) == "disabled",
                "an adapter can disable a chat watched by another adapter");
            Volatile.Write(ref firstPending, [.. firstPending, Guid.NewGuid()]);
            await WaitFor(() => LeaseReleased(firstSeen), ct);
            AgentSelfTest.Check(firstUpdates == 1 &&
                State(await firstAdapter.Change(first.Agent, first.Thread, "status", ct)) == "disabled" &&
                State(await secondAdapter.Change(second.Agent, second.Thread, "status", ct)) == "watching",
                "cross-adapter disable stops the old watcher and leaves the other inbox enabled");
        }

        await using var firstRestarted = new NestInboxAlertEnrollments(store, startFirst);
        await using var secondRestarted = new NestInboxAlertEnrollments(store, startSecond);
        await WaitFor(() => !LeaseReleased(secondSeen), ct);
        AgentSelfTest.Check(State(await firstRestarted.Change(first.Agent, first.Thread, "status", ct)) == "disabled" &&
            State(await secondRestarted.Change(second.Agent, second.Thread, "status", ct)) == "watching" &&
            firstUpdates == 1 && secondUpdates == 1, "shared restart restores only the still-enrolled chat without a duplicate alert");
    }

    private static bool LeaseReleased(string seen)
    {
        try
        {
            using var lease = File.Open(seen + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return false; }
    }

    private static async Task<NestInboxAlerts> StartFixtureWatcher(NestInboxAlertEnrollment enrollment, string seen,
        Func<Guid[]> pending, Action mark, Func<NestInboxAlertEnrollment, CancellationToken, Task> persist,
        Func<NestInboxAlertEnrollment, CancellationToken, Task<bool>> isEnrolled, CancellationToken ct)
    {
        NestCollaborationReply Inbox()
        {
            Guid[] ids = pending();
            return new(enrollment.NestId, InboxStatus: new(ids, ids.Length, 64));
        }
        Task<CodexAgentBridge> Open(CancellationToken _) => Task.FromResult(
            new CodexAgentBridge(enrollment.Thread.ToString(), (method, _, _) =>
            {
                if (method == "thread/readState/update")
                {
                    mark();
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        readState = new { revision = "unread", firstUnread = new { type = "threadStart" } }
                    }, Wire.Json));
                }
                AgentSelfTest.Check(method == "thread/read", "alerts only read or update the opted-in chat's unread state");
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    thread = new { id = enrollment.Thread.ToString() },
                    readState = new { revision = "read", firstUnread = (object?)null }
                }, Wire.Json));
            }));
        var lease = File.Open(seen + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            await persist(enrollment, ct);
            return new(await Open(ct), enrollment.Agent, enrollment.Thread.ToString(), lease, seen,
                Inbox(), _ => Task.FromResult(Inbox()), async token => await Open(token),
                token => isEnrolled(enrollment, token));
        }
        catch { lease.Dispose(); throw; }
    }

    private static async Task RejectChangedSession(string folder, CancellationToken ct)
    {
        string session = Path.Combine(folder, "session.bin");
        const string relay = "ws://127.0.0.1:1/relay";
        var login = new NestLogin("fixture-account", new string('A', 64), DateTimeOffset.UtcNow.AddMinutes(10), false);
        PrivateNestFile.Write(session, new { relay, login }, 8192);
        var identity = NestCli.ReadAlertSession(session);
        PrivateNestFile.Write(session, new { relay, login = login with { Username = "other-account" } }, 8192);
        bool rejected = false;
        try { await NestCli.CollaborateForAlert(session, identity, new("directory"), ct); }
        catch (InvalidDataException) { rejected = true; }
        AgentSelfTest.Check(rejected, "a replacement Nest account cannot inherit the pinned alert session");
    }

    private static string? State(object status) => JsonSerializer.SerializeToElement(status, Wire.Json).GetProperty("state").GetString();

    private static async Task WaitFor(Func<bool> condition, CancellationToken ct)
    {
        while (!condition()) await Task.Delay(25, ct);
    }
}
