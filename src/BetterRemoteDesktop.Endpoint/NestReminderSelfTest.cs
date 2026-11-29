using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestReminderSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-reminders-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        int checks = 0;
        try
        {
            using (var f = new Fixture(Path.Combine(root, "basic")))
            {
                var create = f.Create("one time");
                var initial = f.Call(create).Reminders!.Single();
                Check(initial.State == "scheduled" && initial.NextDueAt == create.Reminder!.DueAt && initial.LastMessageId is null, "create persists a self-only scheduled reminder");
                Check(f.Call(create).Reminders!.Single() == initial, "identical create is idempotent");
                Deny(() => f.Call(create with { Text = "changed" }), 409, "UUID conflicting text is rejected");
                Deny(() => f.Call(create with { Reminder = create.Reminder! with { RepeatSeconds = 60 } }), 409, "UUID conflicting interval is rejected");
                Deny(() => f.Call(f.Create("other recipient") with { Recipient = f.Bob }), 400, "reminders cannot target another agent");
                Deny(() => f.Call(f.Create("bad interval", repeat: 59)), 400, "recurrence cannot create a tight loop");
                Deny(() => f.Call(f.Create("bad interval", repeat: long.MaxValue)), 400, "oversized interval is rejected");
                Deny(() => f.Call(f.Create("past") with { Reminder = new(f.Now.AddSeconds(-1)) }), 400, "first due time must be future");
                Deny(() => f.Call(f.Create("distant") with { Reminder = new(f.Now.AddDays(367)) }), 400, "first due time is bounded");
                Deny(() => f.Call(f.Create(new string('x', 4097))), 400, "oversized message rejected");
                Deny(() => f.Store.Execute("bob", new("reminder-list", f.Alice), _ => true, _ => false), 403, "another account cannot list an agent's reminders");
                Check(f.Store.Execute("bob", new("reminder-list", f.Bob), _ => true, _ => false).Reminders!.Length == 0, "another agent sees no reminder metadata");
                Check(f.Tick() == 0, "nothing delivered early");
                f.Reopen();
                Check(f.Call(new("reminder-list", f.Alice)).Reminders!.Single().Id == create.Id, "pending reminder survives reopen");
                f.Now = f.Now.AddSeconds(3);
                Check(f.Tick() == 1, "due one-time reminder inserts one message");
                var done = f.Call(create).Reminders!.Single();
                Check(done.State == "completed" && done.NextDueAt is null && done.LastDeliveredAt == f.Now && done.LastMessageId is not null, "one-time completion is durable with message identity");
                var message = f.Call(new("inbox", f.Alice)).Messages!.Single();
                Check(message.Id == done.LastMessageId && message.Sender == f.Alice && message.Recipient == f.Alice && message.State == "queued", "normal inbox receives normal self-message");
                Check(f.Call(new(NestCollaborationProtocol.InboxStatusLookup, f.Alice)).InboxStatus!.Waiting.SequenceEqual([message.Id]), "existing alert lookup sees due message");
                Check(f.Call(new("events")).Events!.Any(e => e.Kind == "message" && e.Id == message.Id), "normal message event emitted");
                f.Reopen();
                Check(f.Tick() == 0 && f.Call(new("inbox", f.Alice)).Messages!.Length == 1 && f.Call(create).Reminders!.Single().State == "completed", "restart after delivery cannot duplicate occurrence");
                Deny(() => f.Call(new("reminder-resume", f.Alice, Id: create.Id)), 409, "completed one-time reminder cannot restart");
                var wire = JsonSerializer.Deserialize<NestCollaborationReply>(JsonSerializer.Serialize(f.Call(create), Wire.Json), Wire.Json)!;
                Check(wire.Reminders!.Single().LastMessageId == done.LastMessageId && wire.Reminders![0].DueAt == initial.DueAt, "public reply roundtrips schedule and message identity");
            }
            using (var f = new Fixture(Path.Combine(root, "recurring")))
            {
                var create = f.Create("recurring", repeat: 60);
                var start = create.Reminder!.DueAt;
                f.Call(create);
                f.Now = start.AddSeconds(605);
                Check(f.Tick() == 1, "downtime collapses many missed intervals into one occurrence");
                var first = f.Call(create).Reminders!.Single();
                Check(first.NextDueAt == start.AddSeconds(660), "recurrence preserves original phase after downtime");
                f.Reopen(); f.Now = start.AddSeconds(660);
                Check(f.Tick() == 0, "unread previous occurrence prevents pileup after restart");
                f.Now = f.Now.AddSeconds(5);
                Check(f.Tick() == 0, "backoff prevents immediate capacity retry");
                f.Call(new("receipt", f.Alice, Id: first.LastMessageId!.Value, State: "accepted"));
                f.Now = start.AddSeconds(720);
                Check(f.Tick() == 1, "accepted/read occurrence permits next scheduled reminder without task completion");
                var next = f.Call(create).Reminders!.Single();
                Check(next.LastMessageId != first.LastMessageId && next.NextDueAt == start.AddSeconds(780), "new occurrence has fresh identity and future phase");
                f.Now = start.AddSeconds(100);
                Check(f.Tick() == 0, "backward clock movement cannot deliver early");
                f.Now = start.AddSeconds(780);
                f.Call(new("receipt", f.Alice, Id: next.LastMessageId!.Value, State: "uncertain"));
                Check(f.Tick() == 0, "uncertain unread/inflight result prevents duplicate reminder pileup");
            }
            using (var f = new Fixture(Path.Combine(root, "controls")))
            {
                var create = f.Create("controls", repeat: 60);
                f.Call(create);
                Check(f.Call(new("reminder-pause", f.Alice, Id: create.Id)).Reminders!.Single().State == "paused", "pause is durable");
                f.Now = f.Now.AddMinutes(10); f.Reopen();
                Check(f.Tick() == 0, "paused overdue reminder remains paused after restart");
                Check(f.Call(new("reminder-resume", f.Alice, Id: create.Id)).Reminders!.Single().State == "scheduled" && f.Tick() == 1, "resume delivers at most one coalesced overdue occurrence");
                var queued = f.Call(create).Reminders!.Single().LastMessageId;
                var cancelled = f.Call(new("reminder-cancel", f.Alice, Id: create.Id)).Reminders!.Single();
                Check(cancelled.State == "cancelled" && cancelled.NextDueAt is null && cancelled.LastMessageId == queued, "cancel preserves already committed occurrence identity");
                Check(f.Call(new("message", f.Alice, Id: queued!.Value)).Messages!.Single().State == "queued", "cancel future occurrences does not retract already queued message");
                f.Reopen(); f.Now = f.Now.AddDays(1);
                Check(f.Tick() == 0 && f.Call(create).Reminders!.Single().State == "cancelled", "uncertain original create replay cannot resurrect cancellation");
                Deny(() => f.Call(new("reminder-resume", f.Alice, Id: create.Id)), 409, "cancel is terminal");
                Check(f.Call(new("reminder-cancel", f.Alice, Id: create.Id)).Reminders!.Single().State == "cancelled", "duplicate cancellation is idempotent");
            }
            using (var f = new Fixture(Path.Combine(root, "date-limit")))
            {
                f.Now = DateTimeOffset.MaxValue.AddSeconds(-90);
                var create = f.Create("last representable phase", repeat: 60); f.Call(create);
                f.Now = f.Now.AddSeconds(75);
                Check(f.Tick() == 1 && f.Call(create).Reminders!.Single().State == "completed", "unrepresentable future date ends recurrence without arithmetic failure");
            }
            using (var f = new Fixture(Path.Combine(root, "concurrent")))
            {
                var create = f.Create("concurrent", repeat: 60);
                var creates = Enumerable.Range(0, 8).Select(_ => Task.Run(() => f.Call(create).Reminders!.Single().Id)).ToArray();
                Task.WaitAll(creates);
                Check(creates.All(t => t.Result == create.Id) && f.Call(new("reminder-list", f.Alice)).Reminders!.Length == 1, "concurrent identical creates preserve single schedule");
                f.Now = f.Now.AddSeconds(3);
                var ticks = Enumerable.Range(0, 8).Select(_ => Task.Run(f.Tick)).ToArray(); Task.WaitAll(ticks);
                Check(ticks.Sum(t => t.Result) == 1, "concurrent due ticks atomically deliver once");
                var racing = f.Create("cancel racing", repeat: 60); f.Call(racing); f.Now = f.Now.AddSeconds(3);
                using var ready = new ManualResetEventSlim();
                var tick = Task.Run(() => { ready.Wait(); return f.Tick(); });
                var cancel = Task.Run(() => { ready.Wait(); return f.Call(new("reminder-cancel", f.Alice, Id: racing.Id)); });
                ready.Set(); Task.WaitAll(tick, cancel);
                var final = f.Call(racing).Reminders!.Single();
                Check(final.State == "cancelled" && (tick.Result == 0 ? final.LastMessageId is null : final.LastMessageId is not null), "cancel/due race has one serialized commit order");
                Check(f.Tick() == 0, "cancellation race never leaves future delivery enabled");
            }
            using (var f = new Fixture(Path.Combine(root, "full")))
            {
                var create = f.Create("backpressure"); f.Call(create);
                var ids = new List<Guid>();
                for (int i = 0; i < NestCollaborationProtocol.MaxQueuedPerInbox; i++)
                {
                    var id = Guid.NewGuid(); ids.Add(id);
                    f.Call(new("send", f.Alice, f.Alice, id, Text: "capacity fixture"));
                }
                f.Now = f.Now.AddSeconds(3);
                Check(f.Tick() == 0 && f.Call(create).Reminders!.Single().LastMessageId is null, "full inbox defers reminder without marking delivered");
                f.Call(new("receipt", f.Alice, Id: ids[0], State: "accepted")); f.Reopen();
                Check(f.Tick() == 0, "full inbox backoff survives process restart");
                f.Now = f.Now.AddSeconds(60);
                Check(f.Tick() == 1, "deferred reminder delivers once after inbox space and backoff");
            }
            using (var f = new Fixture(Path.Combine(root, "store-full")))
            {
                var create = f.Create("store cap"); f.Call(create);
                using (var raw = new NestSqlite(Path.Combine(f.Path, "collaboration.db"))) raw.Transaction(() =>
                {
                    for (int i = 0; i < NestCollaborationProtocol.MaxStoredMessages; i++)
                        raw.Query("INSERT INTO messages VALUES(?,?,?,?,'completed','',?,?,NULL)", Guid.NewGuid().ToString("N"), f.Alice.ToString("N"), f.Alice.ToString("N"), "fixture", f.Now.ToUnixTimeMilliseconds(), f.Now.ToUnixTimeMilliseconds());
                    return true;
                });
                f.Now = f.Now.AddSeconds(3);
                Check(f.Tick() == 0, "global message store capacity defers delivery");
                f.Now = f.Now.AddDays(8);
                Check(f.Tick() == 1, "normal retention releases store capacity for deferred reminder");
            }
            using (var f = new Fixture(Path.Combine(root, "scope")))
            {
                Guid jobId = Guid.NewGuid();
                var work = new NestWorkChange(Guid.NewGuid(), Details: new("Reminder scope"), Project: "bird", Participants: ["bob"]);
                var job = f.Call(new("job-create", f.Alice, Id: jobId, JobTag: "BIRD-REMINDER", Work: work)).Jobs!.Single();
                var create = f.Create("scoped") with { Agent = f.Bob, JobTag = job.Tag };
                f.Call(create, "bob");
                f.Call(new("job-members", f.Alice, Id: jobId, JobTag: job.Tag, Work: new(Guid.NewGuid(), job.Revision, Participants: [])));
                f.Now = f.Now.AddSeconds(3);
                Check(f.Tick() == 0, "removed job member cannot receive scheduled job message");
                Check(f.Call(new("reminder-list", f.Bob), "bob").Reminders!.Length == 0, "removed job membership hides schedule text");
                Deny(() => f.Call(create, "bob"), 404, "idempotent create does not bypass removed job membership");
                var revoke = f.Create("revoked agent"); f.Call(revoke);
                f.Call(new("revoke", f.Alice)); f.Now = f.Now.AddSeconds(3);
                Check(f.Tick() == 0, "revoked agent cannot receive queued reminders");
            }
            using (var f = new Fixture(Path.Combine(root, "caps")))
            {
                for (int i = 0; i < NestCollaborationProtocol.MaxRemindersPerAgent; i++) f.Call(f.Create("limit " + i));
                Deny(() => f.Call(f.Create("overflow")), 409, "per-agent active schedules are bounded");
                var first = f.Call(new("reminder-list", f.Alice)).Reminders!.First();
                f.Call(new("reminder-cancel", f.Alice, Id: first.Id));
                Check(f.Call(f.Create("new after cancel")).Reminders!.Single().State == "scheduled", "terminal schedule frees active capacity while retaining identity");
                Check(f.Call(new("reminder-list", f.Alice)).Reminders!.Any(r => r.Id == first.Id && r.State == "cancelled"), "cancelled identity retained for idempotency window");
                for (int i = 0; i < 3; i++)
                {
                    Guid agent = Guid.NewGuid();
                    f.Call(new("register", agent, Name: "more", Thread: Guid.NewGuid().ToString(), Projects: []));
                    for (int j = 0; j < NestCollaborationProtocol.MaxRemindersPerAgent; j++) f.Call(f.Create("account cap") with { Agent = agent });
                }
                Guid extra = Guid.NewGuid(); f.Call(new("register", extra, Name: "extra", Thread: Guid.NewGuid().ToString(), Projects: []));
                Deny(() => f.Call(f.Create("account overflow") with { Agent = extra }), 409, "per-account cap applies across registered agents");
                f.Call(new("revoke", f.Alice));
                Check(f.Call(f.Create("freed account capacity") with { Agent = extra }).Reminders!.Single().State == "scheduled", "permanent agent revoke releases its active account quota atomically");
            }
            using (var f = new Fixture(Path.Combine(root, "revoke-lifecycle")))
            {
                var create = f.Create("keep delivered message", repeat: 60); f.Call(create);
                var paused = f.Create("paused agent reminder", repeat: 60); f.Call(paused);
                f.Call(new("reminder-pause", f.Alice, Id: paused.Id));
                f.Now = f.Now.AddSeconds(3); Check(f.Tick() == 1, "revoke fixture has one committed unread occurrence");
                var delivered = f.Call(create).Reminders!.Single().LastMessageId;
                f.Call(new("revoke", f.Alice));
                using var raw = new NestSqlite(Path.Combine(f.Path, "collaboration.db"));
                Check(raw.Number("SELECT COUNT(*) FROM reminders WHERE agent=? AND state='cancelled' AND next IS NULL", f.Alice.ToString("N")) == 2 &&
                    raw.Number("SELECT COUNT(*) FROM messages WHERE id=? AND state='queued'", delivered!.Value.ToString("N")) == 1, "revocation cancels scheduled and paused timers but preserves queued occurrence");
                Guid nextAgent = Guid.NewGuid(); f.Call(new("register", nextAgent, Name: "replacement", Thread: Guid.NewGuid().ToString(), Projects: []));
                Deny(() => f.Call(create with { Agent = nextAgent }), 409, "revoked schedule identity cannot be revived by another registered agent");
                f.Reopen(); f.Now = f.Now.AddMinutes(5);
                Check(f.Tick() == 0 && raw.Number("SELECT COUNT(*) FROM messages") == 1, "revoked timers never fire again after restart");
            }
            using (var f = new Fixture(Path.Combine(root, "legacy-revoked")))
            {
                var future = f.Create("restored future timer") with { Reminder = new(f.Now.AddDays(1)) }; f.Call(future);
                var paused = f.Create("restored paused timer"); f.Call(paused);
                f.Call(new("reminder-pause", f.Alice, Id: paused.Id));
                using var raw = new NestSqlite(Path.Combine(f.Path, "collaboration.db"));
                // Model an older store with irreversible agent revocation but no
                // schedule cleanup, including timers absent from the due query.
                raw.Query("UPDATE agents SET revoked=1 WHERE id=?", f.Alice.ToString("N"));
                f.Reopen();
                Check(f.Tick() == 0 && raw.Number("SELECT COUNT(*) FROM reminders WHERE state='cancelled' AND next IS NULL") == 2,
                    "tick reconciles old restored revoked-agent future and paused timers into terminal history");
            }
            using (var f = new Fixture(Path.Combine(root, "retention")))
            {
                var retained = new List<Guid>();
                for (int i = 0; i < 129; i++)
                {
                    var create = f.Create("retained " + i); retained.Add(create.Id); f.Call(create);
                    f.Call(new("reminder-cancel", f.Alice, Id: create.Id));
                }
                var first = f.Call(new("reminder-list", f.Alice));
                var second = f.Call(new("reminder-list", f.Alice, After: first.Cursor));
                Check(first.Reminders!.Length == 128 && second.Reminders!.Length == 1 && first.Reminders.Select(r => r.Id).Intersect(second.Reminders.Select(r => r.Id)).Count() == 0, "retained schedule history paginates without duplicate IDs");
                Check(f.Call(new("reminder-list", f.Alice, After: second.Cursor)).Cursor == 0, "list cursor reaches explicit zero end");
                Deny(() => f.Call(new("reminder-list", f.Alice, Id: retained[0], After: first.Cursor)), 400, "exact lookup cannot combine with page cursor");
                Deny(() => f.Call(new("reminder-pause", f.Alice, Id: retained[0], After: first.Cursor)), 400, "mutations reject page cursor");
                var active = f.Create("active indefinitely", repeat: 60); f.Call(active);
                f.Call(new("reminder-pause", f.Alice, Id: active.Id));
                f.Now = f.Now.AddDays(29); f.Reopen();
                Check(f.Call(new("reminder-list", f.Alice, Id: retained[0])).Reminders!.Single().State == "cancelled", "terminal identity remains for full thirty-day window");
                f.Now = f.Now.AddDays(2);
                Check(f.Call(new("reminder-list", f.Alice)).Reminders!.Single().Id == active.Id, "expired terminal history prunes without aging out paused schedule");
                Check(f.Call(f.Create("new identity after expired tombstone") with { Id = retained[0] }).Reminders!.Single().State == "scheduled", "expired UUID identity may be explicitly reused after retention window");
            }
            using (var f = new Fixture(Path.Combine(root, "transaction")))
            {
                var create = f.Create("transaction rollback"); f.Call(create); f.Now = f.Now.AddSeconds(3);
                using var raw = new NestSqlite(Path.Combine(f.Path, "collaboration.db"));
                raw.Query("CREATE TRIGGER reminder_fault BEFORE UPDATE ON reminders WHEN NEW.last_message IS NOT NULL BEGIN SELECT RAISE(ABORT,'synthetic fault'); END");
                try { f.Tick(); throw new Exception("Expected simulated storage fault."); }
                catch (IOException) { Check(f.Call(new("inbox", f.Alice)).Messages!.Length == 0 && f.Call(create).Reminders!.Single().LastMessageId is null, "storage fault rolls back message and schedule atomically"); }
                raw.Query("DROP TRIGGER reminder_fault"); f.Reopen();
                Check(f.Tick() == 1 && f.Tick() == 0, "restart after rolled-back delivery produces exactly one occurrence");
                var snapshot = f.Store.Backup();
                string restoredPath = Path.Combine(root, "restored-reminder");
                NestCollaboration.Restore(restoredPath, snapshot);
                using var restored = new NestCollaboration(restoredPath, () => f.Now);
                Check(restored.TickReminders(_ => true) == 0 && restored.Execute("alice", new("reminder-list", f.Alice), _ => true, _ => false).Reminders!.Single().State == "completed", "backup restore preserves delivered occurrence and terminal state");
            }
            using (var f = new Fixture(Path.Combine(root, "global-caps")))
            {
                using var raw = new NestSqlite(Path.Combine(f.Path, "collaboration.db"));
                void Seed(int count, string state, string text = "global fixture") => raw.Transaction(() =>
                {
                    raw.Query("DELETE FROM reminders");
                    for (int i = 0; i < count; i++) raw.Query("INSERT INTO reminders VALUES(?,?,?,?,?,NULL,?,?,NULL,NULL,?,?,?)", Guid.NewGuid().ToString("N"), f.Bob.ToString("N"), text, null,
                        f.Now.AddDays(1).ToUnixTimeMilliseconds(), state, state == "scheduled" ? f.Now.AddDays(1).ToUnixTimeMilliseconds() : null,
                        f.Now.ToUnixTimeMilliseconds(), f.Now.ToUnixTimeMilliseconds(), f.Now.AddDays(1).ToUnixTimeMilliseconds());
                    return true;
                });
                Seed(NestCollaborationProtocol.MaxStoredReminders, "cancelled");
                Deny(() => f.Call(f.Create("retained cap")), 409, "global retained cap includes unexpired terminal identities");
                Seed(NestCollaborationProtocol.MaxActiveReminders, "scheduled");
                Guid other = Guid.NewGuid(); f.Call(new("register", other, Name: "other", Thread: Guid.NewGuid().ToString(), Projects: []), "other");
                Deny(() => f.Call(f.Create("global active cap") with { Agent = other }, "other"), 409, "global active cap applies across account boundaries");
                string unicode = new('界', 4096);
                Seed(NestCollaborationProtocol.MaxStoredReminderTextBytes / System.Text.Encoding.UTF8.GetByteCount(unicode), "cancelled", unicode);
                Deny(() => f.Call(f.Create(unicode)), 409, "global UTF8 byte budget accounts for non-ASCII retained text");
            }
            Accounts();
            ProductionTimer();
            Console.WriteLine($"Nest reminder self-test passed ({checks} checks).");
        }
        finally { Directory.Delete(root, recursive: true); }

        void Accounts()
        {
            string path = Path.Combine(root, "accounts", "nest.bin");
            Identity.ProtectDirectory(System.IO.Path.GetDirectoryName(path)!);
            var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var accounts = new NestAccounts(path, sessionClock: () => now);
            var login = accounts.Execute(new("register", "owner", "synthetic-password-for-test"), null, "test").Reply.Login!;
            accounts.Admin(new("collaboration-enable", "owner"));
            Guid agent = Guid.NewGuid();
            (int Status, NestReply Reply) Call(NestCollaborationCommand c) => accounts.Execute(new("collaboration", Collaboration: c), login.Token, "test");
            Check(Call(new("register", agent, Name: "owner", Thread: Guid.NewGuid().ToString(), Projects: [])).Status == 200, "account fixture registers through authenticated protocol");
            var request = new NestCollaborationCommand("reminder-create", agent, Id: Guid.NewGuid(), Text: "account policy", Reminder: new(now.AddSeconds(2)));
            Check(Call(request).Status == 200, "authenticated account creates schedule");
            accounts.StartReminderScheduler();
            accounts.Admin(new("collaboration-disable", "owner")); now = now.AddSeconds(3);
            Check(accounts.TickReminders() == 0 && Call(request).Status == 403, "collaboration revocation blocks creation and due delivery");
            accounts.Admin(new("collaboration-enable", "owner")); accounts.Admin(new("ban", "owner")); now = now.AddSeconds(60);
            Check(accounts.TickReminders() == 0 && Call(request).Status == 401, "banned account loses protocol and reminder delivery");
            accounts.Admin(new("unban", "owner")); accounts.Admin(new("reset", "owner")); now = now.AddSeconds(60);
            Check(accounts.TickReminders() == 0, "forced password change blocks due delivery without relying on old session");
            accounts.StopReminderScheduler();
        }
        void ProductionTimer()
        {
            string path = Path.Combine(root, "timer", "nest.bin");
            Identity.ProtectDirectory(System.IO.Path.GetDirectoryName(path)!);
            using var accounts = new NestAccounts(path);
            var login = accounts.Execute(new("register", "timer", "synthetic-password-for-test"), null, "test").Reply.Login!;
            accounts.Admin(new("collaboration-enable", "timer"));
            Guid agent = Guid.NewGuid();
            (int Status, NestReply Reply) Call(NestCollaborationCommand c) => accounts.Execute(new("collaboration", Collaboration: c), login.Token, "test");
            Call(new("register", agent, Name: "Timer", Thread: Guid.NewGuid().ToString(), Projects: []));
            var result = Call(new("reminder-create", agent, Id: Guid.NewGuid(), Text: "no polling", Reminder: new(DateTimeOffset.UtcNow.AddMilliseconds(100))));
            Check(result.Status == 200, "production clock fixture creates imminent reminder");
            accounts.StartReminderScheduler();
            Task.Delay(1800).GetAwaiter().GetResult();
            accounts.StopReminderScheduler();
            Check(Call(new("inbox", agent)).Reply.Collaboration!.Messages!.Single().Text == "no polling", "production timer delivers without any polling request and joins on stop");
        }
        void Deny(Action call, int status, string label)
        {
            try { call(); throw new Exception("Expected reminder rejection: " + label); }
            catch (CollaborationRejected ex) { Check(ex.Status == status, label); }
        }
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("Nest reminder test failed: " + label);
            checks++; Console.WriteLine("PASS " + label);
        }
    }

    private sealed class Fixture : IDisposable
    {
        internal string Path { get; }
        internal DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        internal Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();
        internal NestCollaboration Store;
        internal Fixture(string path)
        {
            Path = path;
            Store = new(path, () => Now);
            Call(new("register", Alice, Name: "Alice", Thread: Guid.NewGuid().ToString(), Projects: []));
            Call(new("register", Bob, Name: "Bob", Thread: Guid.NewGuid().ToString(), Projects: []), "bob");
        }
        internal NestCollaborationReply Call(NestCollaborationCommand c, string owner = "alice") => Store.Execute(owner, c, _ => true, _ => false);
        internal NestCollaborationCommand Create(string text, long? repeat = null) => new("reminder-create", Alice, Id: Guid.NewGuid(), Text: text, Reminder: new(Now.AddSeconds(2), repeat));
        internal int Tick() => Store.TickReminders(_ => true);
        internal void Reopen() { Store.Dispose(); Store = new(Path, () => Now); }
        public void Dispose() => Store.Dispose();
    }
}
