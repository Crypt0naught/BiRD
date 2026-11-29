using System.Text.Json;
using System.Text.Json.Nodes;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestRecentActivitySelfTest
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }
        string root = Path.Combine(Path.GetTempPath(), "bird-recent-activity-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        string path = Path.Combine(root, "accounts.bin");
        var a = new Enrollment("recent-a", "Alpha", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "ws://127.0.0.1:1/relay");
        var b = a with { Id = "recent-b", Name = "Beta", HostKey = EndpointConfig.NewKey(), ViewerKey = EndpointConfig.NewKey() };
        var legacy = a with { Id = "recent-legacy", Name = "Legacy", HostKey = EndpointConfig.NewKey(), ViewerKey = EndpointConfig.NewKey() };
        var target = new BirdSeedTarget("127.0.0.1", 47990, new string('D', 64));
        bool onlineA = true, onlineB = true;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        NestAccounts Open() => new(path, findHost: id => id == a.Id ? a : id == b.Id ? b : id == legacy.Id ? legacy : null,
            inventory: () => [a, b, legacy], online: id => id == a.Id ? onlineA : id == b.Id && onlineB, sessionClock: () => now);
        var report = new NestHostReport(new string('A', 64), "Fixture", "1.0.28", "fixture-build", ["192.0.2.99"], ["fixture.invalid"], null, []);
        NestCommand Report(Enrollment host, NestHostReport value) => new("host-register", HostId: host.Id, Target: target, HostKind: "service", Report: value);
        string Hash() => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        NestAdminMachine[] Catalog(NestAccounts accounts, string token) => accounts.Execute(new("admin-machines"), token, "fixture").Reply.Inventory!;
        string adminToken, userToken, bothToken;
        DateTimeOffset? finalA; NestRecentTrigger[] finalTriggers;
        using (var accounts = Open())
        {
            var admin = accounts.Execute(new("register", "recent-admin", "synthetic-recent-password"), null, "recent-admin").Reply.Login!;
            accounts.Admin(new("role", admin.Username, "Admin")); adminToken = admin.Token;
            var user = accounts.Execute(new("register", "recent-limited", "synthetic-recent-password"), null, "recent-user").Reply.Login!; userToken = user.Token;
            var both = accounts.Execute(new("register", "recent-both", "synthetic-recent-password"), null, "recent-both").Reply.Login!; bothToken = both.Token;
            Check(accounts.Execute(Report(a, report), a.HostKey, "fixture").Status == 200, "authorized Host report records its initial positive online edge");
            var initialA = Catalog(accounts, adminToken).Single(machine => machine.Id == a.Id);
            Check(initialA.RecentActivityAt == now && initialA.RecentTriggers is [{ Kind: "host-online" }], "Nest emits an authoritative timestamp and typed initial trigger");
            now += TimeSpan.FromMinutes(1);
            accounts.Execute(Report(b, report), b.HostKey, "fixture");
            Check(Catalog(accounts, adminToken).Select(machine => machine.Id).SequenceEqual([b.Id, a.Id, legacy.Id]), "newer activity orders the same enrolled catalog ahead of older and unknown machines");
            string unchanged = Hash(); now += TimeSpan.FromMinutes(1);
            accounts.Execute(Report(a, report with { Version = "1.0.29", Build = "new-build" }), a.HostKey, "fixture");
            Check(Catalog(accounts, adminToken).Single(machine => machine.Id == a.Id).RecentActivityAt == initialA.RecentActivityAt && Hash() == unchanged,
                "ordinary Host check-in and version changes neither reorder nor rewrite durable activity");
            var codex = new ConnectedViewer("codex-one", "Fixture Android Codex", true, false, "codex", "00000000-0000-4000-8000-000000000001", "1.0.28", "android");
            var active = report with { Activity = new(codex, now, true), Viewers = [] };
            accounts.Execute(Report(a, active), a.HostKey, "fixture");
            var accessed = Catalog(accounts, adminToken)[0];
            Check(accessed.Id == a.Id && accessed.RecentTriggers![0] is { Kind: "codex-connected", Actor.InteractionPlatform: "android" },
                "a new Android Codex connection moves its machine to the top and retains its combined actor marker");
            using (var legacyReader = Open())
                Check(Catalog(legacyReader, adminToken).Single(machine => machine.Id == a.Id).RecentTriggers!.Length == 2,
                    "existing two-event protected history loads unchanged with the larger retention limit");
            unchanged = Hash(); var accessedAt = accessed.RecentActivityAt;
            now += TimeSpan.FromMinutes(1);
            accounts.Execute(Report(a, active with { Activity = active.Activity! with { At = now } }), a.HostKey, "fixture");
            Check(Catalog(accounts, adminToken)[0].RecentActivityAt == accessedAt && Hash() == unchanged,
                "a persistent badge heartbeat timestamp is not a new activity trigger or disk write");
            accounts.Execute(Report(a, active with { Activity = active.Activity! with { At = now, Transferring = true } }), a.HostKey, "fixture");
            var transferring = Catalog(accounts, adminToken)[0];
            Check(transferring.RecentTriggers is [{ Kind: "transfer-started", Actor.InteractionPlatform: "android" }, { Kind: "codex-connected" }, { Kind: "host-online" }],
                "transfer start records one newer safe trigger without discarding older retained activity");
            string historyJson = JsonSerializer.Serialize(transferring.RecentTriggers, Wire.Json);
            Check(!historyJson.Contains(a.HostKey) && !historyJson.Contains(new string('A', 64)) && !historyJson.Contains("192.0.2.99") && !historyJson.Contains("fixture.invalid"),
                "trigger history contains no Host credentials, machine GUID, address inventory or raw report");
            now += TimeSpan.FromMinutes(1);
            accounts.Execute(Report(a, report), a.HostKey, "fixture");
            Check(Catalog(accounts, adminToken)[0].RecentActivityAt == transferring.RecentActivityAt,
                "clearing activity and transfers preserves the historical ordering and trigger time");
            var human = new ConnectedViewer("human-one", "Fixture Viewer", true, false, Version: "1.0.28");
            now += TimeSpan.FromMinutes(1);
            accounts.Execute(Report(a, report with { Viewers = [human] }), a.HostKey, "fixture");
            var joined = Catalog(accounts, adminToken)[0];
            Check(joined.RecentTriggers![0].Kind == "viewer-joined", "new viewer arrival is a positive typed trigger");
            unchanged = Hash();
            now += TimeSpan.FromMinutes(1);
            var controlled = report with { Viewers = [human], Controller = human with { Controlling = true } };
            Check(accounts.Execute(Report(a, controlled), a.HostKey, "fixture").Status == 200,
                "Nest still accepts a Host report when the controller changes");
            var current = Catalog(accounts, adminToken)[0];
            Check(current.RecentActivityAt == joined.RecentActivityAt &&
                current.RecentTriggers!.SequenceEqual(joined.RecentTriggers) && Hash() == unchanged,
                "controller-only changes do not add, reorder or rewrite recorded activity");
            var cli = new ConnectedViewer("cli-one", "Fixture CLI", false, false, "cli");
            var mcpView = new LiveDesktopActivity(Guid.NewGuid(), codex, now, true);
            var cliView = new LiveDesktopActivity(Guid.NewGuid(), cli, now.AddSeconds(1), false);
            var watching = controlled with { LiveViews = [cliView, mcpView] };
            Check(accounts.Execute(Report(a, watching), a.HostKey, "fixture").Status == 200 &&
                Catalog(accounts, adminToken)[0].RecentTriggers is
                    [{ Kind: "cli-live-view", Actor.Verified: false }, { Kind: "mcp-live-view", Actor.Verified: true }, { Kind: "viewer-joined" }, ..],
                "one report records distinct CLI and MCP views, including a stream already closed");
            unchanged = Hash();
            now += TimeSpan.FromMinutes(1);
            accounts.Execute(Report(a, watching with { LiveViews = [mcpView with { Connected = false }, cliView] }), a.HostKey, "fixture");
            Check(Hash() == unchanged, "repeated live view reports and close do not repeat activity");
            accounts.GrantAccess(new("grant-access", Username: user.Username, HostId: a.Id));
            accounts.GrantAccess(new("grant-access", Username: both.Username, HostId: a.Id));
            accounts.GrantAccess(new("grant-access", Username: both.Username, HostId: b.Id));
            var limited = accounts.Execute(new("list"), userToken, "fixture").Reply.Profiles!;
            Check(limited.Length == 1 && limited[0].RecentTriggers!.SequenceEqual(Catalog(accounts, adminToken)[0].RecentTriggers!) && limited[0].Endpoint.Cloud[0].HostId == a.Id,
                "regular account history is emitted only for its explicitly assigned machine");
            var all = accounts.Execute(new("list"), bothToken, "fixture").Reply.Profiles!;
            Check(all.Select(profile => profile.Endpoint.Cloud[0].HostId).SequenceEqual([a.Id, b.Id]) && all[0].RecentActivityAt == Catalog(accounts, adminToken)[0].RecentActivityAt,
                "all authorized clients receive the same authoritative order and timestamps after access filtering");
            var forged = new NestProfile(Guid.NewGuid(), "Forged recent history", new("127.0.0.1", 47990, new string('D', 64), new string('E', 64)))
                { RecentActivityAt = now.AddDays(10), RecentTriggers = [new("codex-connected", now.AddDays(10), codex)] };
            accounts.Execute(new("add", Profile: forged), userToken, "fixture");
            Check(accounts.Execute(new("list"), userToken, "fixture").Reply.Profiles!.Single(profile => profile.Id == forged.Id) is { RecentActivityAt: null, RecentTriggers: null },
                "submitted fake history cannot fabricate authoritative ordering or reveal unassigned activity");
            onlineA = false;
            var offline = Catalog(accounts, adminToken).Single(machine => machine.Id == a.Id);
            finalA = offline.RecentActivityAt; finalTriggers = offline.RecentTriggers!;
            Check(offline.RecentActivityAt == all[0].RecentActivityAt && offline.RecentTriggers!.SequenceEqual(all[0].RecentTriggers!),
                "offline transition retains historical timestamps and recorded triggers");
            // Save an actual baseline transition without creating a new activity.
            accounts.Execute(Report(a, controlled), a.HostKey, "fixture");
            Check(Catalog(accounts, adminToken).Single(machine => machine.Id == legacy.Id) is { RecentActivityAt: null, RecentTriggers: null },
                "legacy enrollment with no activity remains unknown and sorts after known history");
        }
        now += TimeSpan.FromHours(1);
        // Put one retired event in this disposable protected fixture, as a
        // previous Nest release would have written it.
        const int storeLimit = 20 * 1024 * 1024;
        var store = PrivateNestFile.Read<JsonObject>(path, storeLimit)!;
        var old = store["recentActivity"]!.AsArray().Single(item => item?["hostId"]?.GetValue<string>() == a.Id)!;
        old["at"] = JsonSerializer.SerializeToNode(now, Wire.Json);
        old["controllerId"] = "legacy-controller";
        old["triggers"]!.AsArray().Insert(0, JsonSerializer.SerializeToNode(new NestRecentTrigger("controller-changed", now), Wire.Json));
        PrivateNestFile.Write(path, store, storeLimit);
        using (var reopened = Open())
        {
            var catalog = Catalog(reopened, adminToken);
            Check(catalog[0].Id == a.Id && catalog[0].RecentActivityAt == finalA && catalog[0].RecentTriggers!.SequenceEqual(finalTriggers),
                "upgrading an old Nest drops the retired controller event and restores the retained activity timestamp");
            var login = reopened.Execute(new("login", "recent-both", "synthetic-recent-password"), null, "later-login").Reply.Login!;
            Check(reopened.Execute(new("list"), login.Token, "fixture").Reply.Profiles!.Select(profile => profile.Endpoint.Cloud[0].HostId).SequenceEqual([a.Id, b.Id]),
                "a different later login sees server history rather than rebuilding activity order locally");
            onlineA = true;
            reopened.Execute(Report(a, report), a.HostKey, "fixture");
            Check(Catalog(reopened, adminToken)[0].RecentTriggers is [{ Kind: "host-online" }, { Kind: "cli-live-view" }, { Kind: "mcp-live-view" }, ..],
                "a newly observed positive online edge records a fresh event while keeping the prior history");
            string unchanged = Hash(); var time = Catalog(reopened, adminToken)[0].RecentActivityAt;
            now += TimeSpan.FromSeconds(5); reopened.Execute(Report(a, report), a.HostKey, "fixture");
            Check(Hash() == unchanged && Catalog(reopened, adminToken)[0].RecentActivityAt == time,
                "routine report after restart does not create another online event");
            var unknown = JsonSerializer.Deserialize<NestAdminMachine>("{\"id\":\"old\",\"name\":\"Old\"}", Wire.Json)!;
            Check(unknown.RecentActivityAt is null && unknown.RecentTriggers is null, "older catalogs without recent fields stay explicitly unknown");
        }
        using (var stillOnline = Open())
        {
            var before = Catalog(stillOnline, adminToken)[0]; string unchanged = Hash();
            now += TimeSpan.FromHours(1);
            stillOnline.Execute(Report(a, report), a.HostKey, "fixture");
            Check(Catalog(stillOnline, adminToken)[0].RecentActivityAt == before.RecentActivityAt && Hash() == unchanged,
                "persisted positive-edge baseline prevents a routine still-online report from bubbling again after restart");
        }
        NestRecentTrigger[] ten;
        using (var expanded = Open())
        {
            NestHostReport latest = report;
            for (int i = 0; i < 14; i++)
            {
                now += TimeSpan.FromSeconds(1);
                latest = report with { Viewers = [new ConnectedViewer("retained-" + i, "History fixture " + i, true, false)] };
                Check(expanded.Execute(Report(a, latest), a.HostKey, "fixture").Status == 200,
                    "authorized viewer-arrival trigger is recorded within the ten-event retention test");
            }
            ten = Catalog(expanded, adminToken).Single(machine => machine.Id == a.Id).RecentTriggers!;
            Check(ten.Length == 10 && ten.Select(item => item.Actor?.Id).SequenceEqual(Enumerable.Range(4, 10).Reverse().Select(i => "retained-" + i)),
                "fourteen new events retain exactly the newest ten, evicting only the oldest activity");
            Check(ten.Zip(ten.Skip(1)).All(pair => pair.First.At > pair.Second.At),
                "all ten recorded timestamps are strictly newest-first");
            string unchanged = Hash();
            now += TimeSpan.FromMinutes(1);
            expanded.Execute(Report(a, latest with { Version = "new-fixture-version" }), a.HostKey, "fixture");
            Check(Hash() == unchanged && Catalog(expanded, adminToken).Single(machine => machine.Id == a.Id).RecentTriggers!.SequenceEqual(ten),
                "routine reports neither rewrite nor displace the ten recorded events");
        }
        now += TimeSpan.FromHours(1);
        using (var persistedTen = Open())
        {
            Check(Catalog(persistedTen, adminToken).Single(machine => machine.Id == a.Id).RecentTriggers!.SequenceEqual(ten),
                "all ten retained events survive protected-store restart and an hour of inactivity");
            var limited = persistedTen.Execute(new("list"), userToken, "fixture").Reply.Profiles!;
            var withHistory = limited.Where(profile => profile.RecentTriggers is not null).ToArray();
            Check(withHistory.Length == 1 && withHistory[0].Endpoint.Cloud[0].HostId == a.Id && withHistory[0].RecentTriggers!.SequenceEqual(ten),
                "assigned clients receive all ten authoritative events without exposing unassigned machine history");
        }
        Console.WriteLine($"Nest recent activity tests passed: {checks}. Synthetic protected account store only; no installed Nest or devices.");
    }
}
