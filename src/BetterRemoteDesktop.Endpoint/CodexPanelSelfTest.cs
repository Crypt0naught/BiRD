using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class CodexPanelSelfTest
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool ok, string label) { if (!ok) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }
        var workerInfo = new NestAccountInfo("agentic-coord", false, false, 0);
        var genericWorker = workerInfo with { Username = "build-worker", Role = "Codex" };
        var adminInfo = workerInfo with { Username = "operator", Role = "Admin" };
        Check(CodexGuide.IsCodexAccount(workerInfo) && CodexGuide.IsCodexAccount(genericWorker) && !CodexGuide.IsCodexAccount(adminInfo), "Codex names and explicit roles are shown without relabeling other accounts");
        var machine = new NestEnrollmentInfo("fixture-a", "Alpha", "physical", null, false, true, [], [workerInfo.Username], false, true);
        Check(CodexGuide.AccessLabel(workerInfo, machine) == "Granted", "offline hosts retain granted access");
        Check(CodexGuide.AccessLabel(adminInfo, machine) == "Inherited from Admin role", "Admin inheritance is explicit");
        Check(CodexGuide.AccessLabel(genericWorker, machine with { NotForCodex = true }) == "Not For Agentic", "worker exclusion is not a false missing grant");
        Check(CodexGuide.AccessLabel(workerInfo, machine with { ReviewRequired = true }).Contains("certificate"), "pending certificate review is explicit");
        Check(CodexGuide.AccessLabel(workerInfo with { Banned = true }, machine) == "Account banned", "bans override assignment display");
        string handoff = CodexGuide.Handoff(workerInfo, "wss://nest.fixture.invalid/relay?private=DO_NOT_EXPORT#fragment", machine);
        Check(handoff.Contains("https://nest.fixture.invalid/download/mcp/") && handoff.Contains("Existing Nest username: agentic-coord") && handoff.Contains("Machine ID: fixture-a"), "handoff derives this Nest's download and selected account/machine");
        Check(!handoff.Contains("DO_NOT_EXPORT") && !handoff.Contains("#fragment"), "handoff strips address query and fragment");
        Check(!CodexGuide.Handoff(workerInfo, "wss://user:DO_NOT_EXPORT@nest.fixture.invalid/relay", null).Contains("DO_NOT_EXPORT"), "credential-bearing relay is not exported");
        Check(handoff.Contains("nest-register") && handoff.Contains("nest-session-status") && handoff.Contains("nest-login") &&
            handoff.Contains("nest-assigned") && handoff.Contains("does not wake idle chats"),
            "handoff includes new login registration, session reuse, discovery and transport limits");
        string[] mcpTools = ["bird_agents", "bird_register", "bird_send", "bird_inbox", "bird_inbox_alerts", "bird_receipt", "bird_message_receipt", "bird_connect", "bird_control", "bird_input", "bird_text_focus", "bird_live_view", "bird_custody", "bird_disconnect"];
        Check(mcpTools.All(name => handoff.Contains(name)) && handoff.Contains("brd.exe --help") &&
            handoff.Contains("nest-session-file-diagnostic"), "handoff lists the released MCP tools and how to discover CLI commands");
        Check(handoff.Contains("handoff-file") && handoff.Contains("nest-reminder") && handoff.Contains("nest-job") &&
            handoff.Contains("ssh-shell") && handoff.Contains("wg-register"),
            "handoff summarizes all available CLI capabilities (files, reminders, jobs, SSH, WireGuard)");
        Check(!handoff.Contains("Director of BiRD Development") && !handoff.Contains("codex app-server"),
            "handoff omits project-specific BiRD bureaucracy and Codex-only app-server boilerplate");
        string audit = CodexGuide.Handoff(workerInfo, "wss://nest.fixture.invalid/relay?private=DO_NOT_EXPORT", machine, audit: true);
        Check(audit.StartsWith("BiRD Agentic audit handoff") && audit.Contains("Existing Nest username: agentic-coord") &&
            !audit.Contains("DO_NOT_EXPORT") && !handoff.Contains("AUDIT BIRD USAGE"), "audit handoff is opt-in and reuses the credential-free Nest selection");
        Check(audit.Contains("job-list") && audit.Contains("job-audit") && audit.Contains("existing job membership") &&
            audit.Contains("Outside BiRD") && audit.Contains("Evidence missing") &&
            audit.Contains("smallest BiRD change"), "audit handoff checks tool usage and proposes a bridge within existing access");
        foreach (string doc in new[] { "MCP.md", "CODEX-CLI.md", "AGENT-SESSIONS.md", "USER-HANDOFF.md", "NEST-COLLABORATION.md" })
            Check(typeof(CodexGuide).Assembly.GetManifestResourceStream("BiRD." + doc) is null, "internal AI doc not embedded in shipping binary: " + doc);

        string root = Path.Combine(Path.GetTempPath(), "bird-codex-panel-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        string path = Path.Combine(root, "accounts.bin");
        var a = new Enrollment("fixture-a", "Alpha", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "ws://127.0.0.1:1/relay");
        var b = a with { Id = "fixture-b", Name = "Beta", HostKey = EndpointConfig.NewKey(), ViewerKey = EndpointConfig.NewKey() };
        using (var accounts = new NestAccounts(path, findHost: id => id == a.Id ? a : id == b.Id ? b : null, inventory: () => [a, b]))
        {
            var worker = accounts.Execute(new("register", workerInfo.Username, "synthetic-fixture-password"), null, "fixture").Reply.Login!;
            var other = accounts.Execute(new("register", "other-worker", "synthetic-other-password"), null, "fixture").Reply.Login!;
            var admin = accounts.Execute(new("register", "fixture-admin", "synthetic-admin-password"), null, "fixture").Reply.Login!;
            accounts.Admin(new("role", admin.Username, "Admin"));
            foreach (var host in new[] { a, b })
                Check(accounts.Execute(new("host-register", HostId: host.Id, Target: new("127.0.0.1", 47990, new string('D', 64)), HostKind: "service", RelayUrl: host.RelayUrl), host.HostKey, "fixture").Status == 200, "synthetic host registers");
            foreach (var (name, id) in new[] { (worker.Username, a.Id), (worker.Username, b.Id), (other.Username, a.Id) })
                Check(accounts.GrantAccess(new("grant-access", Username: name, HostId: id)).Item1 == 200, "existing grant path assigns account/machine");
            var inventory = new EndpointConfig(EndpointConfig.NewKey(), [a, b], [], []);
            NestEnrollmentInfo Alpha() => accounts.Enrollments(new("list", IncludeAssigned: true), inventory, _ => true).Machines.Single(m => m.Id == a.Id);
            Check(Alpha() is { AccessUsers: { } access, RevocableUsers: { } revocable } && access.Contains(admin.Username) &&
                !revocable.Contains(admin.Username) && revocable.Contains(worker.Username), "machine access marks explicit grants separately from inherited Admin access");
            var first = accounts.Execute(new("list"), worker.Token, "fixture").Reply.Profiles!.Single(p => p.Endpoint.Cloud[0].HostId == a.Id);
            Check(accounts.Execute(new("account-machine-revoke", Username: other.Username, HostId: a.Id), worker.Token, "fixture").Status != 200, "ordinary account cannot call administrator removal operation");
            var revoked = accounts.RevokeAccountMachine(new("account-machine-revoke", Username: worker.Username.ToUpperInvariant(), HostId: a.Id));
            Check(revoked.Status == 200 && revoked.Revoked.SequenceEqual(new[] { first.Id }) && accounts.SeedGrant(a.Id, first.Endpoint.Token) is null, "selected account's grant is invalidated and returned for disconnection");
            Check(accounts.Execute(new("list"), worker.Token, "fixture").Reply.Profiles is [{ Endpoint.Cloud: [{ HostId: "fixture-b" }] }], "same account's other machine remains available");
            Check(accounts.Execute(new("list"), other.Token, "fixture").Reply.Profiles!.Length == 1, "other account keeps access to the same machine");
            Check(Alpha().RevocableUsers!.SequenceEqual(new[] { other.Username }), "machine access reflects removal for only the selected account");
            Check(accounts.RevokeAccountMachine(new("account-machine-revoke", Username: worker.Username, HostId: a.Id)).Revoked.Length == 0, "reconciled repeat removal is a no-op");
            Check(accounts.RevokeAccountMachine(new("account-machine-revoke", Username: admin.Username, HostId: a.Id)).Status == 409, "inherited Admin access cannot be presented as revoked");
            Check(accounts.RevokeAccountMachine(new("account-machine-revoke", Username: "missing", HostId: a.Id)).Status == 404, "unknown account is rejected");
        }
        using (var reopened = new NestAccounts(path, findHost: id => id == a.Id ? a : b, inventory: () => [a, b]))
        {
            Check(reopened.AdminSeeds(new("seeds")).Access.Count(g => g.Owner == workerInfo.Username) == 1, "revocation survives protected-store reopen");
        }
        Console.WriteLine($"Codex panel: {checks} checks passed.");
    }
}
