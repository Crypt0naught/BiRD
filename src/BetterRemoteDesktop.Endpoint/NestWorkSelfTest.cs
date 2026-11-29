using BetterRemoteDesktop;
using System.Security.Cryptography;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestWorkSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-work-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        var now = DateTimeOffset.UtcNow;
        Guid alice = Guid.NewGuid(), bob = Guid.NewGuid(), eve = Guid.NewGuid(), jobId = Guid.NewGuid(), sliceId = Guid.NewGuid();
        const string tag = "BIRD-001";
        using var store = new NestCollaboration(Path.Combine(root, "source"), () => now);
        NestCollaborationReply Call(string owner, NestCollaborationCommand c) => store.Execute(owner, c, u => u is "alice" or "bob" or "eve", _ => false);
        void Deny(string owner, NestCollaborationCommand c, int status)
        {
            try { Call(owner, c); throw new Exception("Expected rejection: " + c.Op); }
            catch (CollaborationRejected ex) { Check(ex.Status == status, c.Op + " rejects crossed scope or stale authority"); }
        }
        NestCollaborationCommand Change(string op, Guid agent, Guid id, NestWorkChange change, string job = tag) => new(op, agent, Id: id, JobTag: job, Work: change);
        NestWorkChange Work(long? revision = null, NestWorkDetails? details = null) => new(Guid.NewGuid(), revision, details);
        foreach (var (owner, agent) in new[] { ("alice", alice), ("bob", bob), ("eve", eve) })
            Call(owner, new("register", agent, Name: owner, Thread: owner + "-thread", Projects: ["bird"]));
        var definition = new NestWorkDetails("Shared development", Acceptance: "Every slice is reviewed", Repository: "https://github.com/example/bird",
            References: [new("https://github.com/example/bird", "issue", "42")]);
        var create = Change("job-create", alice, jobId, Work(details: definition) with { Project = "BiRD", Participants = ["bob"] });
        var job = Call("alice", create).Jobs!.Single();
        Check(Call("alice", create).Jobs!.Single() == job || Call("alice", create).Jobs!.Single().Id == job.Id, "job creation retry preserves identity");
        Deny("alice", create with { JobTag = null, Work = Work(details: definition) }, 400);
        Deny("eve", new("job-read", eve, JobTag: tag), 404);
        Check(Call("bob", new("job-list", bob)).Jobs!.Single().Tag == tag && Call("eve", new("job-list", eve)).Jobs!.Length == 0, "job list is restricted to explicit participants");
        var details = new NestWorkDetails("Implement slice", HeadCommit: new string('A', 40), Branch: "codex/work", Acceptance: "Pass loopback checks");
        var slice = Call("alice", Change("job-slice-create", alice, sliceId, Work(details: details))).Slices!.Single();
        var checkout = Change("job-checkout", alice, sliceId, Work(slice.Revision));
        slice = Call("alice", checkout).Slices!.Single();
        Deny("bob", Change("job-checkout", bob, sliceId, Work(slice.Revision)), 409);
        var stale = slice;
        now = now.AddMinutes(16);
        slice = Call("bob", Change("job-checkout", bob, sliceId, Work(slice.Revision))).Slices!.Single();
        Check(slice.Agent == bob && slice.Lease != stale.Lease, "expired checkout gets a new owner and fencing token");
        Deny("alice", Change("job-checkin", alice, sliceId, Work(stale.Revision, details) with { Lease = stale.Lease!.Value, Status = "ready" }), 409);
        slice = Call("bob", Change("job-checkin", bob, sliceId, Work(slice.Revision, details) with { Lease = slice.Lease!.Value, Status = "ready" })).Slices!.Single();
        Deny("bob", Change("job-complete", bob, sliceId, Work(slice.Revision)), 409);
        Deny("bob", Change("job-record-add", bob, Guid.NewGuid(), Work(slice.Revision, details) with { Kind = "review", Status = "approved", Slice = sliceId }), 409);
        var review = Call("alice", Change("job-record-add", alice, Guid.NewGuid(), Work(slice.Revision, details) with { Kind = "review", Status = "approved", Slice = sliceId })).Records!.Single();
        slice = Call("bob", Change("job-checkout", bob, sliceId, Work(slice.Revision))).Slices!.Single();
        details = details with { HeadCommit = new string('B', 40) };
        slice = Call("bob", Change("job-checkin", bob, sliceId, Work(slice.Revision, details) with { Lease = slice.Lease!.Value, Status = "ready" })).Slices!.Single();
        Deny("bob", Change("job-complete", bob, sliceId, Work(slice.Revision)), 409);
        Deny("alice", Change("job-record-update", alice, review.Id, Work(review.Revision, details) with { Kind = "review", Status = "approved", Slice = sliceId }), 409);
        Call("alice", Change("job-record-add", alice, Guid.NewGuid(), Work(slice.Revision, details) with { Kind = "review", Status = "approved", Slice = sliceId }));
        var blocker = Call("bob", Change("job-record-add", bob, Guid.NewGuid(), Work(details: new("Waiting for LabHost")) with { Kind = "blocker", Status = "open" })).Records!.Single();
        Deny("bob", Change("job-complete", bob, sliceId, Work(slice.Revision)), 409);
        Call("bob", Change("job-record-update", bob, blocker.Id, Work(blocker.Revision, blocker.Details with { Outcome = "LabHost passed" }) with { Kind = "blocker", Status = "resolved" }));
        slice = Call("bob", Change("job-complete", bob, sliceId, Work(slice.Revision))).Slices!.Single();
        Check(slice.State == "done", "completion requires current revision review and resolved blockers");
        var second = Call("alice", Change("job-slice-create", alice, Guid.NewGuid(), Work(details: new("Dependent slice")))).Slices!.Single();
        second = Call("alice", Change("job-dependency", alice, second.Id, Work(second.Revision) with { Dependency = sliceId, Status = "add" })).Slices!.Single();
        Call("alice", Change("job-cancel", alice, second.Id, Work(second.Revision)));
        var messageId = Guid.NewGuid();
        Call("alice", new("send", alice, bob, messageId, Text: "Review BIRD-001", JobTag: tag));
        Deny("bob", new("message", bob, Id: messageId), 409);
        Check(Call("bob", new("message", bob, Id: messageId, JobTag: tag)).Messages!.Single().JobTag == tag, "messages carry an explicit job tag through reads");
        Deny("alice", new("send", alice, eve, Guid.NewGuid(), Text: "Crossed job", JobTag: tag), 404);
        Guid file = Guid.NewGuid(); string hash = Convert.ToHexString(SHA256.HashData([]));
        Call("alice", new("artifact-begin", alice, bob, file, FileName: "evidence.txt", Length: 0, Sha256: hash, JobTag: tag));
        Call("alice", new("artifact-finish", alice, Id: file, JobTag: tag));
        now = now.AddDays(8);
        Check(Call("alice", new("artifact-status", alice, Id: file, JobTag: tag)).Artifacts!.Single().Complete, "job evidence survives general file handoff expiry");
        Check(Call("bob", new("message", bob, Id: messageId, JobTag: tag)).Messages!.Length == 1, "job messages remain available after general-message expiry");
        Call("alice", Change("job-record-add", alice, Guid.NewGuid(), Work(details: new("Test evidence", Evidence: [new("test", "Passed", ExitCode: 0, Artifact: file, Sha256: hash)])) with { Kind = "evidence", Status = "pass" }));
        Deny("alice", Change("job-record-add", alice, Guid.NewGuid(), Work(details: new("Bad link", References: [new("https://github.com.evil.invalid/x/y", "issue", "1")])) with { Kind = "reference", Status = "linked" }), 400);
        var audit = Call("bob", new("job-audit", bob, JobTag: tag)).Audit!;
        Check(audit.Length >= 14 && audit.All(a => a.JobTag == tag && a.Agent != Guid.Empty), "audit records job, authenticated actor and request IDs");
        var interrupted = Call("alice", Change("job-slice-create", alice, Guid.NewGuid(), Work(details: new("Interrupted work")))).Slices!.Single();
        interrupted = Call("alice", Change("job-checkout", alice, interrupted.Id, Work(interrupted.Revision))).Slices!.Single();
        var snapshot = store.Backup();
        NestCollaboration.Restore(Path.Combine(root, "restored"), snapshot);
        using var restored = new NestCollaboration(Path.Combine(root, "restored"), () => now);
        Check(restored.Execute("bob", new("job-slices", bob, JobTag: tag), _ => true, _ => false).Slices!.Any(s => s.Id == sliceId && s.State == "done"), "backup/restore preserves completed slices and exact code revisions");
        Check(restored.Execute("bob", new("artifact-status", bob, Id: file, JobTag: tag), _ => true, _ => false).Artifacts!.Single().Complete, "backup/restore preserves retained job evidence files");
        Check(restored.Execute("alice", new("job-slices", alice, JobTag: tag), _ => true, _ => false).Slices!.Single(s => s.Id == interrupted.Id) is { State: "interrupted", Lease: null },
            "restoring or restarting Nest never revives a stale work checkout");
        Check(restored.Execute("alice", new("job-audit", alice, JobTag: tag), _ => true, _ => false).Audit!.Any(a => a.Operation == "job-restart-interrupted" && a.Agent is null),
            "Nest records checkout recovery as a system action, not as an agent action");
        Call("alice", Change("job-cancel", alice, interrupted.Id, Work(interrupted.Revision)));
        job = Call("alice", Change("job-members", alice, job.Id, Work(job.Revision) with { Participants = [] })).Jobs!.Single();
        Deny("bob", new("job-read", bob, JobTag: tag), 404);
        Check(Call("bob", new("inbox", bob)).Messages!.All(m => m.JobTag != tag), "removing a participant removes job activity from their inbox");
        Check(Call("alice", Change("job-close", alice, job.Id, Work(job.Revision))).Jobs!.Single().State == "closed", "owner closes a job after work and blockers are resolved");
        Migration(root, now);
        Console.WriteLine("Development jobs self-test passed.");
    }

    private static void Migration(string root, DateTimeOffset now)
    {
        string path = Path.Combine(root, "legacy"); BetterRemoteDesktop.Identity.ProtectDirectory(path);
        string agent = Guid.NewGuid().ToString("N"), message = Guid.NewGuid().ToString("N");
        using (var legacy = new NestSqlite(Path.Combine(path, "collaboration.db")))
        {
            legacy.Query("CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL)"); legacy.Query("INSERT INTO meta VALUES('nest','legacy-nest')");
            legacy.Query("CREATE TABLE agents(id TEXT PRIMARY KEY,owner TEXT NOT NULL,name TEXT NOT NULL,thread TEXT NOT NULL,host TEXT,summary TEXT NOT NULL,seen INTEGER NOT NULL,boot TEXT NOT NULL,revoked INTEGER NOT NULL,UNIQUE(owner,thread))");
            legacy.Query("CREATE TABLE projects(agent TEXT REFERENCES agents(id),tag TEXT NOT NULL,PRIMARY KEY(agent,tag))");
            legacy.Query("CREATE TABLE messages(id TEXT PRIMARY KEY,sender TEXT NOT NULL REFERENCES agents(id),recipient TEXT NOT NULL REFERENCES agents(id),text TEXT NOT NULL,state TEXT NOT NULL,result TEXT NOT NULL,created INTEGER NOT NULL,updated INTEGER NOT NULL)");
            legacy.Query("CREATE TABLE artifacts(id TEXT PRIMARY KEY,sender TEXT NOT NULL REFERENCES agents(id),recipient TEXT NOT NULL REFERENCES agents(id),name TEXT NOT NULL,length INTEGER NOT NULL,hash TEXT NOT NULL,uploaded INTEGER NOT NULL,complete INTEGER NOT NULL,expires INTEGER NOT NULL)");
            legacy.Query("CREATE TABLE events(cursor INTEGER PRIMARY KEY AUTOINCREMENT,kind TEXT NOT NULL,id TEXT NOT NULL,a TEXT,b TEXT,at INTEGER NOT NULL)");
            legacy.Query("INSERT INTO agents VALUES(?,'alice','Legacy chat','legacy-thread',NULL,'Preserved',?,'old',0)", agent, now.ToUnixTimeMilliseconds());
            legacy.Query("INSERT INTO messages VALUES(?,?,?,'Legacy message','queued','',?,?)", message, agent, agent, now.ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds());
            legacy.Query("PRAGMA user_version=1");
        }
        using var migrated = new NestCollaboration(path, () => now);
        var inbox = migrated.Execute("alice", new("inbox", Guid.Parse(agent)), _ => true, _ => false);
        Check(migrated.NestId == "legacy-nest" && inbox.Messages is [{ Text: "Legacy message", JobTag: null }],
            "version-one migration retains existing identities and general messages");
    }
    private static void Check(bool pass, string message) { if (!pass) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
