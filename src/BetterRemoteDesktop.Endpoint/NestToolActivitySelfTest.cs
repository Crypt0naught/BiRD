using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;
using Microsoft.AspNetCore.Http;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestToolActivitySelfTest
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }
        string root = Path.Combine(Path.GetTempPath(), "bird-tool-history-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        string path = Path.Combine(root, "accounts.bin");
        var host = new Enrollment("tool-host", "Tool host", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "ws://127.0.0.1:1/relay");
        var other = host with { Id = "unassigned", Name = "Unassigned", HostKey = EndpointConfig.NewKey(), ViewerKey = EndpointConfig.NewKey() };
        var target = new BirdSeedTarget("127.0.0.1", 47990, new string('D', 64));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        NestAccounts Open() => new(path, findHost: id => id == host.Id ? host : id == other.Id ? other : null,
            inventory: () => [host, other], online: _ => true, sessionClock: () => now);
        string Hash() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        NestAdminMachine Machine(NestAccounts accounts, string token) => accounts.Execute(new("admin-machines"), token, "fixture").Reply.Inventory!.Single(value => value.Id == host.Id);
        var actor = new ConnectedViewer("fixture-tool-worker", "tool-user", true, false, "codex", Guid.NewGuid().ToString());
        var report = new NestHostReport("", "Fixture", "1.0.34", "fixture", [], [], null, []);
        NestRecentTrigger Event(string source, string tool) => new("codex-tool", now.AddDays(-1), actor, source, tool, Guid.NewGuid().ToString("N"));
        NestCommand Report(Enrollment machine, NestRecentTrigger[] events, ConnectedViewer[]? viewers = null) =>
            new("host-register", HostId: machine.Id, Target: target, HostKind: "service", Report: report with { CodexActivities = events, Viewers = viewers ?? [] });
        string adminToken, userToken, otherToken;
        NestRecentTrigger[] retained, ownNest;
        using (var accounts = Open())
        {
            var admin = accounts.Execute(new("register", "tool-admin", "synthetic-tool-password"), null, "fixture-admin").Reply.Login!;
            accounts.Admin(new("role", admin.Username, "Admin")); adminToken = admin.Token;
            var user = accounts.Execute(new("register", "tool-user", "synthetic-tool-password"), null, "fixture-user").Reply.Login!; userToken = user.Token;
            var userOther = accounts.Execute(new("register", "tool-other", "synthetic-tool-password"), null, "fixture-other").Reply.Login!; otherToken = userOther.Token;
            var mcp = Event("mcp", "bird_control");
            var cli = Event("cli", "status");
            Check(accounts.Execute(Report(host, [mcp, cli]), host.HostKey, "fixture").Status == 200, "Host accepts explicit MCP and CLI tool records through its authenticated report");
            var initial = Machine(accounts, adminToken);
            Check(initial.RecentCodexTriggers is [{ Source: "cli", Tool: "status" }, { Source: "mcp", Tool: "bird_control" }],
                "separate Codex history retains source and actual tool newest first");
            Check(initial.RecentTriggers![0].Id == cli.Id && initial.RecentCodexTriggers![0].At >= now,
                "machine history uses the same tool identity and authoritative Nest receipt time");
            Check(initial.RecentCodexTriggers!.All(value => value.SessionName is null), "unregistered history has no inferred session name");
            accounts.Admin(new("collaboration-enable", user.Username));
            accounts.Admin(new("collaboration-enable", userOther.Username));
            Guid agent = Guid.NewGuid();
            int Register(string token, Guid id, string name) => accounts.Execute(new("collaboration",
                Collaboration: new("register", id, Name: name, Thread: actor.AgentThread, Projects: ["bird"])), token, "fixture").Status;
            Check(Register(userToken, agent, "Original session") == 200 && Register(otherToken, Guid.NewGuid(), "Different owner") == 200 &&
                Machine(accounts, adminToken).RecentCodexTriggers!.All(value => value.SessionName == "Original session"),
                "registered names label existing events by verified account and exact thread");
            Check(Register(userToken, agent, "Renamed session") == 200 &&
                Machine(accounts, adminToken).RecentTriggers![0] is { SessionName: "Renamed session" } named && named.Id == cli.Id,
                "renaming a session updates the label without replacing its historical event");
            string unchanged = Hash();
            now += TimeSpan.FromSeconds(5);
            accounts.Execute(Report(host, [mcp, cli]), host.HostKey, "fixture");
            Check(Hash() == unchanged && Machine(accounts, adminToken).RecentCodexTriggers!.Length == 2, "repeated Host check-ins neither duplicate tools nor rewrite history");
            for (int i = 0; i < 14; i++)
                accounts.Execute(Report(host, [mcp, cli], [new("human-" + i, "Human " + i, true, false)]), host.HostKey, "fixture");
            Check(Machine(accounts, adminToken).RecentTriggers!.All(value => value.Kind == "viewer-joined") &&
                Machine(accounts, adminToken).RecentCodexTriggers!.Select(value => value.Id).SequenceEqual([cli.Id, mcp.Id]),
                "human activity can fill machine history while the independent Codex records remain");
            var tools = Enumerable.Range(0, 54).Select(_ => Event("cli", "status")).ToArray();
            accounts.Execute(Report(host, tools), host.HostKey, "fixture");
            retained = Machine(accounts, adminToken).RecentCodexTriggers!;
            Check(retained.Length == 50 && retained.Select(value => value.Id).SequenceEqual(tools.TakeLast(50).Reverse().Select(value => value.Id)),
                "distinct invocations of the same CLI tool retain exactly the newest fifty events");
            Check(retained.Zip(retained.Skip(1)).All(pair => pair.First.At > pair.Second.At), "tools received in one check-in receive distinct ordered server times");
            unchanged = Hash();
            accounts.Execute(Report(host, [tools[0] with { Tool = "changed" }]), host.HostKey, "fixture");
            Check(Hash() == unchanged, "a repeated opaque action identity cannot create another event under a different label");
            Check(accounts.Execute(Report(host, [Event("map", "status")]), host.HostKey, "fixture").Status == 400 &&
                accounts.Execute(Report(host, [Event("cli", "status --password DO_NOT_RECORD")]), host.HostKey, "fixture").Status == 400 &&
                accounts.Execute(Report(host, [Event("cli", "status") with { MachineName = other.Name }]), host.HostKey, "fixture").Status == 400 &&
                accounts.Execute(Report(host, [Event("cli", "status") with { SessionName = "Forged session" }]), host.HostKey, "fixture").Status == 400,
                "invalid sources, raw arguments and Host-supplied labels cannot enter history");
            accounts.Execute(Report(other, [Event("mcp", "bird_inbox")]), other.HostKey, "fixture");
            accounts.GrantAccess(new("grant-access", Username: user.Username, HostId: host.Id));
            var assigned = accounts.Execute(new("list"), userToken, "fixture").Reply.Profiles!;
            Check(assigned.Length == 1 && assigned[0].RecentCodexTriggers!.SequenceEqual(retained),
                "ordinary profile history exposes only its authorized Host's tool records");
            var forged = new NestProfile(Guid.NewGuid(), "Imported", new("127.0.0.1", 47990, new string('D', 64), new string('E', 64)),
                RecentCodexTriggers: [Event("mcp", "bird_send")]);
            accounts.Execute(new("add", Profile: forged), userToken, "fixture");
            Check(accounts.Execute(new("list"), userToken, "fixture").Reply.Profiles!.Single(value => value.Id == forged.Id).RecentCodexTriggers is null,
                "imported profile metadata cannot fabricate authoritative tool history");
            var call = new CodexToolCall(Guid.NewGuid().ToString("N"), "mcp", "bird_inbox", actor.AgentThread);
            var response = accounts.Execute(new("list", ToolActivity: call), userToken, "fixture").Reply;
            ownNest = response.RecentCodexTriggers!;
            Check(ownNest is [{ Source: "mcp", Tool: "bird_inbox", Actor.Name: "tool-user", Actor.Verified: true, SessionName: "Renamed session" }] &&
                ownNest[0].Id == call.Id, "Nest-only tools use the registered session name and explicit source without an invented Host");
            unchanged = Hash();
            accounts.Execute(new("list", ToolActivity: call), userToken, "fixture");
            Check(Hash() == unchanged, "Nest-only invocation retries deduplicate without a disk write");
            accounts.Execute(new("list", ToolActivity: new(Guid.NewGuid().ToString("N"), "cli", "nest-agents")), otherToken, "fixture");
            Check(accounts.Execute(new("list"), userToken, "fixture").Reply.RecentCodexTriggers!.SequenceEqual(ownNest),
                "one ordinary account cannot read another account's Nest-only tools");
            Check(accounts.Execute(new("admin-machines"), adminToken, "fixture").Reply.RecentCodexTriggers!.Length == 2,
                "authenticated Nest administrators receive the aggregate Nest-only tool header");
            var config = new EndpointConfig(EndpointConfig.NewKey(), [host, other], [host.Id, other.Id], []) { AgenticEnabled = true };
            var enrollment = accounts.Enrollments(new("list", IncludeAssigned: true), config, _ => true);
            Check(enrollment.RecentCodexTriggers!.Length == 2 && enrollment.Machines.Single(value => value.Id == host.Id).RecentCodexTriggers!.SequenceEqual(retained),
                "the administrative enrollment panel receives both header and per-machine Codex history");
            using (var request = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new NestEnrollmentCommand("list", IncludeAssigned: true), Wire.Json)))
            using (var output = new MemoryStream())
            {
                var context = new DefaultHttpContext();
                context.Request.ContentType = "application/json";
                context.Request.Body = request;
                context.Response.Body = output;
                NestHttp.Enrollments(context, accounts, _ => config, _ => true, _ => ["192.0.2.1"]).GetAwaiter().GetResult();
                var served = JsonSerializer.Deserialize<NestEnrollmentReply>(output.ToArray(), Wire.Json);
                Check(context.Response.StatusCode == 200 && served?.Machines[0].ObservedAddresses is ["192.0.2.1"] &&
                    served.RecentCodexTriggers?.Any(value => value.SessionName == "Renamed session") == true,
                    "the Nest HTTP response preserves registered session names when it adds observed addresses");
            }
            string json = JsonSerializer.Serialize(response, Wire.Json);
            Check(!json.Contains("DO_NOT_RECORD") && !json.Contains(host.HostKey) && !json.Contains(host.ViewerKey),
                "public source records exclude command arguments and Host credentials");
            NestCommand Custody(Enrollment machine) => new("collaboration", Collaboration: new("custody-status", HostId: machine.Id),
                ToolActivity: new(Guid.NewGuid().ToString("N"), "mcp", "bird_custody"));
            Check(accounts.Execute(Custody(host), userToken, "fixture").Status == 200 &&
                accounts.Execute(Custody(other), userToken, "fixture").Status == 404,
                "Nest permits custody status only for the caller's assigned machine");
            ownNest = accounts.Execute(new("list"), userToken, "fixture").Reply.RecentCodexTriggers!;
            Check(ownNest is [{ Tool: "bird_custody" }, { Tool: "bird_inbox", MachineName: null }] && ownNest[0].MachineName == host.Name,
                "custody activity records the authorized machine name and excludes the inaccessible machine");
        }
        now += TimeSpan.FromHours(1);
        using (var accounts = Open())
        {
            Check(Machine(accounts, adminToken).RecentCodexTriggers!.SequenceEqual(retained) &&
                accounts.Execute(new("list"), userToken, "fixture").Reply.RecentCodexTriggers!.SequenceEqual(ownNest),
                "Host and Nest-only tool histories survive protected-store restart");
            string unchanged = Hash();
            accounts.Execute(Report(host, []), host.HostKey, "fixture");
            Check(Machine(accounts, adminToken).RecentCodexTriggers!.SequenceEqual(retained), "an idle report cannot erase recorded Codex tools");
            var legacy = JsonSerializer.Deserialize<NestProfile>("{\"id\":\"00000000-0000-4000-8000-000000000001\",\"name\":\"Old\",\"endpoint\":{\"host\":\"localhost\",\"port\":1,\"fingerprint\":\"old\",\"token\":\"old\"}}", Wire.Json)!;
            Check(legacy.RecentCodexTriggers is null, "legacy profiles preserve unknown history without guessing transport or tool");
        }
        NestActivityIdentitySelfTest.Run();
        Console.WriteLine($"Nest Codex tool history checks passed: {checks}.");
    }
}
