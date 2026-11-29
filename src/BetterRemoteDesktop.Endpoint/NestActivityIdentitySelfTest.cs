using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestActivityIdentitySelfTest
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }
        foreach (string name in new[] { "Coordinator - 11/12 8pm", "Coordinator — 11/13 12am", "Coordinator successor 11/12 4pm pending", "Coordinator 11/12/2026 8:30pm" })
            Check(CodexSessionDisplayName.Short(name) == "Coordinator", "known dated Coordinator session uses its short display name");
        Check(CodexSessionDisplayName.Short("Director of BiRD Development") == "BiRD Director" &&
            CodexSessionDisplayName.Short("TeamA development - Sol High") == "TeamA", "known registered role names use the requested short labels");
        foreach (string separator in new[] { "—", "–", "-", "ΓÇö", "â€”" })
            Check(CodexSessionDisplayName.Short("Worker " + separator + " Team Roster") == "Worker", "known Worker separator variant has a stable short label");
        foreach (string name in new[] { "Ada", "Worker Guidelines", "Coordinator Analysis", "Human · tool-user", "Human · local Nest administrator", "Release validation — nightly" })
            Check(CodexSessionDisplayName.Short(name) == name, "unrelated session and human labels preserve their wording");

        string root = Path.Combine(Path.GetTempPath(), "bird-activity-identity-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        var machine = new Enrollment("identity-host", "Fixture", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "ws://127.0.0.1:1/relay");
        var second = machine with { Id = "identity-second", HostKey = EndpointConfig.NewKey(), ViewerKey = EndpointConfig.NewKey() };
        var target = new BirdSeedTarget("127.0.0.1", 47990, new string('D', 64));
        NestAccounts Open() => new(Path.Combine(root, "accounts.bin"), findHost: id => id == machine.Id ? machine : id == second.Id ? second : null,
            inventory: () => [machine, second], online: _ => true);
        string adminToken, ownerToken, movedToken, otherToken;
        var thread = Guid.NewGuid().ToString();
        var unmatchedCall = Guid.NewGuid().ToString("N");
        var recoveredCall = Guid.NewGuid().ToString("N");
        var conflictingCall = Guid.NewGuid().ToString("N");
        var report = new NestHostReport("", "Fixture", "1.0.67", "fixture", [], [], null, []);
        NestReply Feed(NestAccounts accounts, string token) => accounts.Execute(new("activity-feed"), token, "fixture").Reply;
        NestRecentTrigger Find(NestAccounts accounts, string token, string id) => Feed(accounts, token).RecentCodexTriggers!.Single(item => item.Id == id);
        NestRecentTrigger Event(string owner, string id, string? rawThread, string tool = "status") =>
            new("codex-tool", DateTimeOffset.UtcNow, new("actor-" + owner, owner, true, false, "cli", rawThread), "cli", tool, id);
        void Report(NestAccounts accounts, Enrollment host, NestRecentTrigger[] events) =>
            Check(accounts.Execute(new("host-register", HostId: host.Id, Target: target, HostKind: "service",
                Report: report with { CodexActivities = events }), host.HostKey, "fixture").Status == 200, "authenticated fixture history is accepted");
        string finalCall;
        using (var accounts = Open())
        {
            var admin = accounts.Execute(new("register", "identity-admin", "synthetic-identity-password"), null, "fixture").Reply.Login!;
            adminToken = admin.Token; accounts.Admin(new("role", admin.Username, "Admin"));
            var owner = accounts.Execute(new("register", "registered-owner", "synthetic-identity-password"), null, "fixture").Reply.Login!;
            ownerToken = owner.Token; accounts.Admin(new("collaboration-enable", owner.Username));
            var moved = accounts.Execute(new("register", "migrated-owner", "synthetic-identity-password"), null, "fixture").Reply.Login!;
            movedToken = moved.Token; accounts.Admin(new("collaboration-enable", moved.Username));
            var other = accounts.Execute(new("register", "other-owner", "synthetic-identity-password"), null, "fixture").Reply.Login!;
            otherToken = other.Token; accounts.Admin(new("collaboration-enable", other.Username));
            void Register(string token, string name, string rawThread) => Check(accounts.Execute(new("collaboration",
                Collaboration: new("register", Guid.NewGuid(), Name: name, Thread: rawThread, Projects: ["bird"])), token, "fixture").Status == 200,
                "fixture registers an existing session identity");
            Register(ownerToken, "TeamA development - Sol High", thread);
            var migratedCall = Guid.NewGuid().ToString("N");
            accounts.Execute(new("list", ToolActivity: new(migratedCall, "cli", "key", thread)), movedToken, "fixture");
            var migrated = Find(accounts, adminToken, migratedCall);
            Check(migrated.SessionName == "TeamA" && migrated.Actor is { Name: "migrated-owner" } && migrated.Actor.AgentThread == thread,
                "a migrated account's exact globally unique registered thread gains its short label while original identity remains unchanged");
            accounts.Execute(new("list", ToolActivity: new(unmatchedCall, "mcp", "bird_agents")), movedToken, "fixture");
            Check(Find(accounts, adminToken, unmatchedCall).SessionName is null, "an owner alone cannot identify a missing caller thread");
            accounts.Execute(new("list", ToolActivity: new(recoveredCall, "cli", "status")), movedToken, "fixture");
            Report(accounts, machine, [Event(moved.Username, recoveredCall, thread)]);
            Check(Find(accounts, adminToken, recoveredCall) is { SessionName: "TeamA", Actor.AgentThread: not null },
                "the exact action GUID and verified owner identify the corresponding registered session");
            var accountCopy = accounts.Execute(new("list"), movedToken, "fixture").Reply.RecentCodexTriggers!.Single(item => item.Id == recoveredCall);
            Check(accountCopy.SessionName == "TeamA" && accountCopy.Actor!.AgentThread is null,
                "corroboration supplies the display label without rewriting the recorded actor thread");
            var wrongOwner = Guid.NewGuid().ToString("N");
            accounts.Execute(new("list", ToolActivity: new(wrongOwner, "cli", "status")), movedToken, "fixture");
            Report(accounts, machine, [Event(owner.Username, wrongOwner, thread)]);
            Check(accounts.Execute(new("list"), movedToken, "fixture").Reply.RecentCodexTriggers!.Single(item => item.Id == wrongOwner).SessionName is null,
                "a matching action GUID from another owner cannot attribute a missing-thread event");
            var wrongTool = Guid.NewGuid().ToString("N");
            accounts.Execute(new("list", ToolActivity: new(wrongTool, "cli", "status")), movedToken, "fixture");
            Report(accounts, machine, [Event(moved.Username, wrongTool, thread, "key")]);
            Check(accounts.Execute(new("list"), movedToken, "fixture").Reply.RecentCodexTriggers!.Single(item => item.Id == wrongTool).SessionName is null,
                "a different tool under the same action GUID is insufficient corroboration");
            accounts.Execute(new("list", ToolActivity: new(conflictingCall, "cli", "status")), movedToken, "fixture");
            var secondThread = Guid.NewGuid().ToString();
            Register(ownerToken, "Ada", secondThread);
            Report(accounts, machine, [Event(moved.Username, conflictingCall, thread)]);
            Report(accounts, second, [Event(moved.Username, conflictingCall, secondThread)]);
            Check(accounts.Execute(new("list"), movedToken, "fixture").Reply.RecentCodexTriggers!.Single(item => item.Id == conflictingCall).SessionName is null,
                "conflicting exact-call thread evidence remains unattributed");
            Register(otherToken, "Different identity", thread);
            Check(Find(accounts, adminToken, migratedCall).SessionName is null, "multiple registered owners of a thread disable the cross-owner fallback");
            var exact = Guid.NewGuid().ToString("N");
            accounts.Execute(new("list", ToolActivity: new(exact, "cli", "status", thread)), ownerToken, "fixture");
            Check(Find(accounts, adminToken, exact).SessionName == "TeamA", "an exact owner and thread retain priority over ambiguous cross-owner registrations");
            finalCall = Guid.NewGuid().ToString("N");
            accounts.Execute(new("list", ToolActivity: new(finalCall, "cli", "status", secondThread)), movedToken, "fixture");
            Check(Find(accounts, adminToken, finalCall).SessionName == "Ada", "a different uniquely registered session resolves by its exact thread");
            Check(Feed(accounts, movedToken).RecentCodexTriggers!.All(item => item.Actor!.Name == moved.Username),
                "display reconciliation preserves ordinary activity access filtering");
        }
        using (var accounts = Open())
        {
            Check(Find(accounts, adminToken, finalCall).SessionName == "Ada" &&
                accounts.Execute(new("list"), movedToken, "fixture").Reply.RecentCodexTriggers!.Single(item => item.Id == recoveredCall).SessionName is null,
                "stored registration ambiguity and short display names survive a Nest restart");
        }
        Console.WriteLine($"Activity session identity checks passed: {checks}.");
    }
}
