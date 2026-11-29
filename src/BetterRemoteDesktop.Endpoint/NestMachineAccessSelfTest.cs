using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestMachineAccessSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-machine-access-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        TestRouting(Path.Combine(root, "routing.bin"));
        TestLocalHints(Path.Combine(root, "local-hints.bin"));
        TestViewerMetadata(Path.Combine(root, "viewer-metadata.bin"));
        string path = Path.Combine(root, "accounts.bin");
        var host = new Enrollment("machine", "Test desktop", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "ws://127.0.0.1:1/relay");
        var blocked = host with { Id = "blocked", Name = "Blocked" };
        var target = new BirdSeedTarget("127.0.0.1", 47990, new string('A', 64));
        using var accounts = new NestAccounts(path, findHost: id => id == host.Id ? host : null, inventory: () => [host, blocked], online: _ => false);
        NestReply Execute(NestCommand command, string? token = null, int status = 200)
        {
            var result = accounts.Execute(command, token, "access-fixture");
            Check(result.Status == status, $"{command.Op} enforces expected authorization ({status})");
            return result.Reply;
        }
        var admin = Execute(new("register", "test-admin", "synthetic-admin-password")).Login!;
        var worker = Execute(new("register", "test-codex", "synthetic-worker-password")).Login!;
        Check(admin.Role == "User" && worker.Role == "User", "new accounts default to User");
        Execute(new("admin-machines"), admin.Token, 403);
        Execute(new("admin-connect", HostId: host.Id), admin.Token, 403);
        Execute(new("admin-panel-open", HostId: host.Id), admin.Token, 403);
        Execute(new("role", Username: admin.Username), admin.Token, 400);
        try { accounts.Admin(new("role", admin.Username, "SuperAdmin")); throw new Exception("Invalid role accepted."); }
        catch (ArgumentException) { Check(true, "role validation rejects unknown privileges"); }
        accounts.Admin(new("role", admin.Username, "Admin")); accounts.Admin(new("role", worker.Username, "Codex"));
        Execute(new("host-register", HostId: host.Id, Target: target, HostKind: "service", RelayUrl: host.RelayUrl), host.HostKey);
        Check(accounts.LocalViewer(new("admin-view-open", HostId: blocked.Id)).Item1 == 403, "local viewer cannot open blocked or absent hosts");
        var local = accounts.LocalViewer(new("admin-view-open", HostId: host.Id)).Item2.Profiles!.Single();
        Check(NestProtocol.ValidProfile(local) && local.Endpoint.Token != host.HostKey && local.Endpoint.Token != host.ViewerKey &&
            !NestProtocol.IsAdminPanelKey(local.Endpoint.Token), "Nest Viewer gets a temporary full desktop grant, never a permanent host key");
        Check(accounts.SeedGrant(host.Id, local.Endpoint.Token) == local.Id && accounts.SeedGrant(blocked.Id, local.Endpoint.Token) is null,
            "local desktop grant is bound to one enrolled machine");
        foreach (var (address, expectedRoute) in new[] { ("127.0.0.1", "cloud"), ("::1", "cloud"), ("localhost", "cloud"),
            ("192.0.2.77", "local-first"), ("desktop.fixture.invalid", "local-first") })
        {
            Execute(new("host-register", HostId: host.Id, Target: target with { Host = address }, HostKind: "service", RelayUrl: host.RelayUrl), host.HostKey);
            var routed = accounts.LocalViewer(new("admin-view-open", HostId: host.Id)).Item2.Profiles!.Single();
            Check(routed.Endpoint.Route == expectedRoute && routed.Endpoint.Host == address && routed.Endpoint.Port == target.Port &&
                routed.Endpoint.Fingerprint == target.Fingerprint, "Nest-authority routing uses the approved saved target and keeps loopback targets on relay");
            accounts.LocalViewer(new("admin-view-close", Id: routed.Id));
            Check(accounts.SeedGrant(host.Id, routed.Endpoint.Token) is null, "inspected Nest-authority routing grants can be revoked independently");
        }
        Execute(new("host-register", HostId: host.Id, Target: target, HostKind: "service", RelayUrl: host.RelayUrl), host.HostKey);
        Check(Execute(new("list"), admin.Token).Profiles!.Length == 0,
            "Nest-authority routing does not require or create a personal machine assignment");
        Execute(new("admin-view-open", HostId: host.Id), admin.Token, 400);
        Execute(new("admin-view-proof", HostId: host.Id, Id: local.Id, Challenge: new string('B', 64)), admin.Token, 400);
        var localProof = accounts.LocalViewer(new("admin-view-proof", HostId: host.Id, Id: local.Id, Challenge: new string('B', 64))).Item2.ControlProof;
        Check(localProof is { Account: "Nest administrator" } && localProof.HostId == host.Id,
            "Nest authority supplies control proof without an account login");
        Check(accounts.LocalViewer(new("admin-view-proof", HostId: host.Id, Id: local.Id, Challenge: "bad")).Item1 == 400 &&
            accounts.LocalViewer(new("admin-view-proof", HostId: host.Id, Id: Guid.NewGuid(), Challenge: new string('B', 64))).Item1 == 403,
            "local proof requires a valid nonce and the exact active grant");
        accounts.LocalViewer(new("admin-view-close", Id: local.Id));
        Check(accounts.SeedGrant(host.Id, local.Endpoint.Token) is null &&
            accounts.LocalViewer(new("admin-view-proof", HostId: host.Id, Id: local.Id, Challenge: new string('B', 64))).Item1 == 403,
            "closing the Nest Viewer revokes both reconnect and control proof");
        var inventory = Execute(new("admin-machines"), admin.Token).Inventory!;
        Check(inventory.Length == 2 && inventory.Single(m => m.Id == blocked.Id) is { Allowed: false }, "Admin sees the whole inventory including blocked machines");
        Execute(new("admin-connect", HostId: blocked.Id), admin.Token, 403);
        var profile = Execute(new("admin-connect", HostId: host.Id), admin.Token).Profiles!.Single();
        Check(Execute(new("admin-connect", HostId: host.Id), admin.Token).Profiles!.Single().Id == profile.Id, "Admin connection grants are idempotent");
        var panel = Execute(new("admin-panel-open", HostId: host.Id), admin.Token).Profiles!.Single();
        Check(NestProtocol.IsAdminPanelKey(panel.Endpoint.Token) && panel.Endpoint.Token != profile.Endpoint.Token, "Codex panels use distinct restricted credentials");
        var localPanel = accounts.AdminAgentPanel(new("admin-panel-open", HostId: host.Id)).Item2.Profiles!.Single();
        accounts.LocalViewer(new("admin-view-close", Id: localPanel.Id));
        accounts.LocalViewer(new("admin-view-close", Id: panel.Id));
        Check(accounts.SeedGrant(host.Id, localPanel.Endpoint.Token) is null && accounts.SeedGrant(host.Id, panel.Endpoint.Token) == panel.Id,
            "Nest window cleanup revokes its local chat credentials without revoking another account's panel");
        Execute(new("seed-check", HostId: host.Id, Code: panel.Endpoint.Token), host.HostKey);
        Execute(new("seed-check", HostId: blocked.Id, Code: panel.Endpoint.Token), host.HostKey, 403);
        Execute(new("admin-panel-proof", HostId: host.Id, Challenge: "invalid"), admin.Token, 400);
        var proof = Execute(new("admin-panel-proof", HostId: host.Id, Challenge: new string('B', 64)), admin.Token).ControlProof!;
        Check(proof.Account == admin.Username && proof.HostId == host.Id && proof.Signature.Length == 64, "Admin prompts carry a signed account proof bound to the host nonce");
        Check(accounts.GrantAccess(new("grant-access", Username: worker.Username, HostId: host.Id)).Item1 == 200, "Codex role receives explicit machine access");
        var workerProfile = Execute(new("list"), worker.Token).Profiles!.Single();
        host = host with { NotForCodex = true };
        Check(Execute(new("list"), worker.Token).Profiles!.Length == 0, "Not For Codex hides excluded profiles from Codex accounts");
        Execute(new("seed-check", HostId: host.Id, Code: workerProfile.Endpoint.Token), host.HostKey, 403);
        Execute(new("control-proof", HostId: host.Id, Challenge: new string('C', 64)), worker.Token, 403);
        Check(accounts.GrantAccess(new("grant-access", Username: worker.Username, HostId: host.Id)).Item1 == 403, "excluded machines reject new Codex grants");
        Check(accounts.IssueSeed(new("codex-seed-create", HostId: host.Id, Target: target)).Item1 == 403, "excluded machines reject Codex Seeds");
        Execute(new("admin-connect", HostId: host.Id), admin.Token);
        accounts.Admin(new("role", admin.Username, "User"));
        Execute(new("admin-machines"), admin.Token, 403);
        Execute(new("admin-panel-proof", HostId: host.Id, Challenge: new string('D', 64)), admin.Token, 403);
        Execute(new("seed-check", HostId: host.Id, Code: panel.Endpoint.Token), host.HostKey, 403);
        Execute(new("seed-check", HostId: host.Id, Code: profile.Endpoint.Token), host.HostKey, 403);
        Check(Execute(new("list"), admin.Token) is { Role: "User", Profiles.Length: 0 }, "demotion revokes Admin-only desktop and panel access on existing sessions");
        using var reloaded = new NestAccounts(path);
        Check(reloaded.Admin(new("list")).Accounts.Single(a => a.Username == worker.Username).Role == "Codex", "roles survive storage reload");
        var pinned = accounts.LocalViewer(new("admin-view-open", HostId: host.Id)).Item2.Profiles!.Single();
        Check(reloaded.SeedGrant(host.Id, pinned.Endpoint.Token) is null, "local Viewer credentials never survive a Nest restart");
        var changedTarget = target with { Fingerprint = new string('E', 64) };
        Execute(new("host-register", HostId: host.Id, Target: changedTarget, HostKind: "service", RelayUrl: host.RelayUrl), host.HostKey);
        Check(Execute(new("admin-machines"), admin.Token, 403).Inventory is null,
            "review metadata remains restricted to administrators after account demotion");
        accounts.Admin(new("role", admin.Username, "Admin"));
        Check(Execute(new("admin-machines"), admin.Token).Inventory!.Single(m => m.Id == host.Id).ReviewRequired &&
            accounts.Enrollments(new("list", IncludeAssigned: true), new EndpointConfig("fixture", [host], [], []), _ => false)
                .Machines.Single().ReviewRequired, "both Bird's Eye inventory routes expose pending certificate review without certificate details");
        Check(accounts.SeedGrant(host.Id, pinned.Endpoint.Token) is null && accounts.LocalViewer(new("admin-view-open", HostId: host.Id)).Item1 == 409,
            "pending host certificate changes invalidate old local Viewer access");
        Check(accounts.ApproveHostPin(new("grant-approve-pin", HostId: host.Id, Target: changedTarget)).Item1 == 200 &&
            accounts.SeedGrant(host.Id, pinned.Endpoint.Token) is null, "approving a new certificate does not revive old Viewer credentials");
        Check(!Execute(new("admin-machines"), admin.Token).Inventory!.Single(m => m.Id == host.Id).ReviewRequired,
            "approved host certificate clears the attention metadata");
        var removalViewer = accounts.LocalViewer(new("admin-view-open", HostId: host.Id)).Item2.Profiles!.Single();
        var removalPanel = accounts.AdminAgentPanel(new("admin-panel-open", HostId: host.Id)).Item2.Profiles!.Single();
        var remaining = new EndpointConfig("fixture", [blocked], [], []);
        var removed = accounts.Enrollments(new("remove", host.Id, IncludeAssigned: true), remaining, _ => false);
        Check(removed.Machines is [var kept] && kept.Id == blocked.Id, "removal returns remaining inventory only");
        Check(accounts.SeedGrant(host.Id, removalViewer.Endpoint.Token) is null &&
            accounts.SeedGrant(host.Id, removalPanel.Endpoint.Token) is null &&
            accounts.SeedGrant(host.Id, workerProfile.Endpoint.Token) is null,
            "removal revokes ordinary, local desktop and Codex panel grants");
        Check(accounts.GrantOptions().Hosts.All(h => h.Id != host.Id) && Execute(new("list"), worker.Token).Profiles!.Length == 0,
            "removal clears registration and saved account access");
        using var afterRemoval = new NestAccounts(path);
        Check(afterRemoval.GrantOptions().Hosts.All(h => h.Id != host.Id) && afterRemoval.Admin(new("list")).Accounts.Length == 2,
            "removal persists without deleting accounts");
        accounts.Enrollments(new("remove", host.Id, IncludeAssigned: true), remaining, _ => false);
        Check(accounts.GrantOptions().Hosts.Length == 0, "repeated removal remains harmless");
        Console.WriteLine("Machine access self-test passed.");
    }
    private static void TestRouting(string path)
    {
        var host = new Enrollment("routing-fixture", "Offline desktop", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "ws://127.0.0.1:1/relay");
        var target = new BirdSeedTarget("127.0.0.1", 47990, new string('A', 64));
        using var accounts = new NestAccounts(path, findHost: id => id == host.Id ? host : null);
        var login = accounts.Execute(new("register", "routing-admin", "synthetic-routing-password"), null, "routing-fixture").Reply.Login!;
        Check(accounts.Execute(new("admin-routing-read", HostId: host.Id), login.Token, "routing-fixture").Status == 403 &&
            accounts.Execute(new("admin-routing-save", HostId: host.Id, Route: "direct"), login.Token, "routing-fixture").Status == 403,
            "routing inspection and changes require Admin authority");
        accounts.Admin(new("role", login.Username, "Admin"));
        accounts.Execute(new("host-register", HostId: host.Id, Target: target, HostKind: "service", RelayUrl: host.RelayUrl), host.HostKey, "routing-fixture");
        byte[] before = File.ReadAllBytes(path);
        var read = accounts.Execute(new("admin-routing-read", HostId: host.Id), login.Token, "routing-fixture");
        Check(read.Status == 200 && read.Reply is { Profiles: null, Login: null, Routing: { Host: "127.0.0.1", Port: 47990, Route: "cloud", Version: 0 } } &&
            !System.Text.Json.JsonSerializer.Serialize(read.Reply, Wire.Json).Contains(host.HostKey, StringComparison.Ordinal) &&
            !System.Text.Json.JsonSerializer.Serialize(read.Reply, Wire.Json).Contains(host.ViewerKey, StringComparison.Ordinal),
            "offline unassigned routing inspection returns only saved-target metadata without desktop credentials");
        Check(before.SequenceEqual(File.ReadAllBytes(path)) && accounts.Execute(new("list"), login.Token, "routing-fixture").Reply.Profiles!.Length == 0,
            "routing inspection creates no personal assignment, grant or storage write");
        var unchanged = accounts.Execute(new("admin-routing-save", HostId: host.Id, Route: "cloud"), login.Token, "routing-fixture");
        Check(unchanged.Status == 200 && before.SequenceEqual(File.ReadAllBytes(path)), "saving an unchanged route creates no grant or storage write");
        Check(accounts.Execute(new("admin-routing-save", HostId: host.Id, Route: "invalid"), login.Token, "routing-fixture").Status == 400 &&
            accounts.Execute(new("admin-routing-save", HostId: host.Id, Route: "direct", RouteVersion: 1), login.Token, "routing-fixture").Status == 409,
            "invalid and stale routing changes are rejected");
        var saved = accounts.Execute(new("admin-routing-save", HostId: host.Id, Route: "local-first", Target: target with { Host = "spoof.fixture.invalid" }), login.Token, "routing-fixture");
        Check(saved.Status == 200 && saved.Reply.Routing is { Host: "127.0.0.1", Route: "local-first", Version: 2 },
            "an explicit route change preserves the approved target and versions its Admin preference");
        Check(accounts.Execute(new("admin-routing-save", HostId: host.Id, Route: "direct", RouteVersion: 0), login.Token, "routing-fixture").Status == 409,
            "a stale viewer cannot overwrite a newer Admin routing preference");
        using (var reloaded = new NestAccounts(path, findHost: id => id == host.Id ? host : null))
        {
            var next = reloaded.Execute(new("login", login.Username, "synthetic-routing-password"), null, "routing-fixture").Reply.Login!;
            Check(reloaded.Execute(new("admin-routing-read", HostId: host.Id), next.Token, "routing-fixture").Reply.Routing?.Route == "local-first",
                "Admin routing preferences survive Nest storage reload");
        }
        accounts.Admin(new("role", login.Username, "User"));
        Check(accounts.Execute(new("admin-routing-read", HostId: host.Id), login.Token, "routing-fixture").Status == 403 &&
            accounts.Execute(new("list"), login.Token, "routing-fixture").Reply.Profiles!.Length == 0,
            "demotion revokes routing inspection and its Admin-only saved grant");
    }

    private static void TestLocalHints(string path)
    {
        bool online = true, allowed = true;
        var host = new Enrollment("local-machine", "Local fixture", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "ws://127.0.0.1:1/relay");
        using var accounts = new NestAccounts(path, findHost: id => allowed && id == host.Id ? host : null,
            inventory: () => [host], online: _ => online);
        var login = accounts.Execute(new("register", "local-admin", "synthetic-local-password"), null, "local-fixture").Reply.Login!;
        accounts.Admin(new("role", login.Username, "Admin"));
        var target = new BirdSeedTarget("fixture-host.invalid", 47990, new string('A', 64));
        var report = new NestHostReport("", "fixture-host", "fixture", "fixture", ["172.21.4.107"], [], null,
            Networks: [new("172.21.4.107", 12)]);
        Check(accounts.Execute(new("host-register", HostId: host.Id, Target: target, HostKind: "service", Report: report), host.HostKey, "local-fixture").Status == 200,
            "host check-in accepts its actual wide subnet prefix");
        var inventory = accounts.Execute(new("admin-machines"), login.Token, "local-fixture").Reply;
        var hints = accounts.WithLocalHints(inventory).Inventory!.Single().LocalTarget;
        Check(hints is { Port: 47990, Networks: [ { PrefixLength: 12 } ] } && hints.Fingerprint == target.Fingerprint,
            "authorized inventory carries only recent approved listener, prefix and certificate hints");
        var enrollment = accounts.Enrollments(new("list", IncludeAssigned: true), new EndpointConfig(EndpointConfig.NewKey(), [host], [host.Id], []), _ => online).Machines.Single();
        Check(enrollment.LocalTarget is { } nestHints && nestHints.Port == hints!.Port && nestHints.Fingerprint == hints.Fingerprint && nestHints.Networks.SequenceEqual(hints.Networks),
            "Nest monitor enrollment inventory receives the same authenticated LAN hints as the Viewer");
        var profile = accounts.WithLocalHints(accounts.Execute(new("admin-connect", HostId: host.Id), login.Token, "local-fixture").Reply).Profiles!.Single();
        Check(profile.Endpoint.LocalNetworks is [{ PrefixLength: 12 }] && profile.Endpoint.Route == "local-first",
            "desktop connection receives subnet hints without changing its route preference");
        profile = System.Text.Json.JsonSerializer.Deserialize<NestProfile>(System.Text.Json.JsonSerializer.Serialize(profile, Wire.Json), Wire.Json)!;
        Check(accounts.Execute(new("update", Profile: profile with { Name = "Renamed local fixture" }), login.Token, "local-fixture").Status == 200 &&
            accounts.Execute(new("list"), login.Token, "local-fixture").Reply.Profiles!.Single().Endpoint.LocalNetworks is null,
            "normal managed edits accept reply hints but never persist stale interface metadata");
        online = false;
        Check(accounts.WithLocalHints(inventory).Inventory!.Single().LocalTarget is null, "offline check-in cannot retain a LAN indicator hint");
        Check(accounts.Enrollments(new("list", IncludeAssigned: true), new EndpointConfig(EndpointConfig.NewKey(), [host], [host.Id], []), _ => online).Machines.Single().LocalTarget is null,
            "offline Nest monitor inventory also suppresses local probes");
        online = true; allowed = false;
        Check(accounts.WithLocalHints(inventory).Inventory!.Single().LocalTarget is null, "blocked enrollment cannot receive LAN hints");
        allowed = true;
        accounts.Execute(new("host-register", HostId: host.Id, Target: target with { Host = "127.0.0.1" }, HostKind: "service", Report: report), host.HostKey, "local-fixture");
        Check(accounts.WithLocalHints(inventory).Inventory!.Single().LocalTarget is null, "loopback-bound host never advertises physical LAN addresses as listeners");
        Check(accounts.Execute(new("host-register", HostId: host.Id, Target: target, HostKind: "service", Report: report with { Networks = [new("172.21.4.107", 0)] }), host.HostKey, "local-fixture").Status == 400,
            "invalid subnet reports are rejected before discovery");
        accounts.Execute(new("host-register", HostId: host.Id, Target: target with { Fingerprint = new string('B', 64) }, HostKind: "service", Report: report), host.HostKey, "local-fixture");
        Check(accounts.WithLocalHints(inventory).Inventory!.Single().LocalTarget is null, "pending certificate review suppresses local probes");
    }

    private static void TestViewerMetadata(string path)
    {
        var host = new Enrollment("metadata-host", "Fixture workstation", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "ws://127.0.0.1:1/relay");
        var otherHost = host with { Id = "other-metadata-host", Name = "Other workstation", HostKey = EndpointConfig.NewKey() };
        bool online = true;
        TimeSpan metadataOffset = TimeSpan.Zero;
        using var accounts = new NestAccounts(path, findHost: id => id == host.Id ? host : id == otherHost.Id ? otherHost : null,
            inventory: () => [host, otherHost], online: _ => online, sessionClock: () => DateTimeOffset.UtcNow + metadataOffset);
        var login = accounts.Execute(new("register", "metadata-admin", "synthetic-metadata-password"), null, "fixture").Reply.Login!;
        accounts.Admin(new("role", login.Username, "Admin"));
        var actor = new ConnectedViewer("actor", "Fixture agent", true, true, "codex", Guid.NewGuid().ToString(), "1.0.25+fixture", "android");
        var phone = new ConnectedViewer("phone", "Human phone", true, false, Version: "0.1.5");
        var report = new NestHostReport("", "Fixture workstation", "host-version", "host-build", [], [], actor, [actor, phone], new(actor, DateTimeOffset.UtcNow, true));
        var command = new NestCommand("host-register", HostId: host.Id, Target: new("127.0.0.1", 47990, new string('A', 64)), HostKind: "service", Report: report);
        Check(accounts.Execute(command, host.HostKey, "fixture").Status == 200, "metadata host checks in using its existing enrollment");
        var machines = accounts.Execute(new("admin-machines"), login.Token, "fixture").Reply.Inventory!;
        var machine = machines.Single(m => m.Id == host.Id);
        Check(machine.Controller == actor && machine.Viewers!.SequenceEqual([actor, phone]) && machine.Activity!.Actor == actor,
            "admin catalog forwards actual participant version and Android marker through all presence fields");
        Check(machine.HostVersion == "host-version" && machine.HostBuild == "host-build" && machine.LastCheckIn is not null,
            "Bird's Eye inventory forwards the actual host version and build independently of participant versions");
        var enrollment = accounts.Enrollments(new("list", IncludeAssigned: true), new EndpointConfig(EndpointConfig.NewKey(), [host, otherHost], [host.Id, otherHost.Id], []), _ => online).Machines.Single(m => m.Id == host.Id);
        var mapped = ((NestAdminMachine[])typeof(MonitorWindow).GetMethod("BirdInventory", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [new[] { enrollment }])!).Single();
        Check(mapped.HostVersion == machine.HostVersion && mapped.HostBuild == machine.HostBuild && mapped.Viewers!.SequenceEqual(machine.Viewers!),
            "Windows Nest and Viewer Bird's Eye share host version and participant indicators");
        Check(machines.Single(m => m.Id == otherHost.Id) is { Controller: null, Viewers: null, Activity: null }, "metadata never crosses enrollment identities");
        var user = accounts.Execute(new("register", "metadata-user", "synthetic-metadata-password"), null, "user-fixture").Reply.Login!;
        Check(accounts.Execute(new("list"), user.Token, "fixture").Reply.Profiles is [], "unassigned regular account receives no machine or metadata catalog");
        Check(accounts.Execute(new("admin-machines"), user.Token, "fixture").Status == 403, "regular account cannot obtain the administrator inventory");
        Check(accounts.GrantAccess(new("grant-access", Username: user.Username, HostId: host.Id)).Item1 == 200, "regular account receives one explicit machine assignment");
        var assigned = accounts.Execute(new("list"), user.Token, "fixture").Reply.Profiles!.Single();
        Check(assigned is { HostVersion: "host-version", HostBuild: "host-build", Online: true } && assigned.LastCheckIn == machine.LastCheckIn &&
            assigned.Controller == actor && assigned.Viewers!.SequenceEqual([actor, phone]) && assigned.Activity!.Actor == actor,
            "assigned regular profile receives the same safe host version and fresh participant facts as admin inventory");
        Check(NestProtocol.ValidProfile(assigned with { Viewers = Enumerable.Repeat(actor with { Name = new string('x', 80) }, 64).ToArray() }),
            "valid rich reply metadata does not consume the saved connection byte allowance");
        string serialized = System.Text.Json.JsonSerializer.Serialize(assigned, Wire.Json);
        Check(!serialized.Contains("machineId") && !serialized.Contains("addresses") && !serialized.Contains("domains") && !serialized.Contains(host.HostKey) && !serialized.Contains("reviewRequired") && !serialized.Contains("notForCodex"),
            "regular profile projection includes no raw report machine identity, network inventory, host credential or admin policy metadata");
        var forged = new NestProfile(Guid.NewGuid(), "Unassigned import", new Connection("127.0.0.1", 47990, new string('A', 64), new string('C', 64))
            { Cloud = [new("Fixture", host.RelayUrl!, otherHost.Id, new string('C', 64))] }, HostVersion: "forged-version", HostBuild: "forged-build", Online: true, Viewers: [actor]);
        Check(accounts.Execute(new("add", Profile: forged), user.Token, "fixture").Status == 200, "ordinary saved import remains supported without an assigned Host grant");
        Check(accounts.Execute(new("list"), user.Token, "fixture").Reply.Profiles!.Single(p => p.Id == forged.Id) is { Online: null, HostVersion: null, HostBuild: null, LastCheckIn: null, Controller: null, Viewers: null, Activity: null },
            "forged profile metadata and an unassigned HostId cannot reveal or fabricate enrollment facts");
        Check(accounts.Execute(new("host-register", HostId: otherHost.Id, Target: command.Target, HostKind: "service"), otherHost.HostKey, "fixture").Status == 200 &&
            accounts.GrantAccess(new("grant-access", Username: user.Username, HostId: otherHost.Id)).Item1 == 200,
            "second machine can be explicitly assigned before its first inventory report");
        Check(accounts.Execute(new("list"), user.Token, "fixture").Reply.Profiles!.Single(p => p.Managed && p.Endpoint.Cloud[0].HostId == otherHost.Id) is
            { Online: true, HostVersion: null, HostBuild: null, LastCheckIn: null, Controller: null, Viewers: null, Activity: null },
            "authorized machine without a report keeps version and participant facts unknown");
        metadataOffset = TimeSpan.FromSeconds(21);
        var stale = accounts.Execute(new("list"), user.Token, "fixture").Reply.Profiles!.Single(p => p.Id == assigned.Id);
        Check(stale is { HostVersion: "host-version", HostBuild: "host-build", Controller: null, Viewers: null, Activity: null } && stale.LastCheckIn == assigned.LastCheckIn,
            "stale assigned report retains last known version and actual check-in age but clears live presence");
        Check(accounts.Execute(new("admin-machines"), login.Token, "fixture").Reply.Inventory!.Single(m => m.Id == host.Id) is { Controller: null, Viewers: null, Activity: null },
            "admin and regular profiles share the same stale presence cutoff");
        metadataOffset = TimeSpan.Zero;
        accounts.Execute(command with { Report = report with { Controller = null, Activity = null, Viewers = [phone with { Version = null }] } }, host.HostKey, "fixture");
        Check(accounts.Execute(new("admin-machines"), login.Token, "fixture").Reply.Inventory!.Single(m => m.Id == host.Id).Viewers is [{ Version: null, InteractionPlatform: null }],
            "legacy participant remains unknown rather than borrowing the host build");
        online = false;
        Check(accounts.Execute(new("admin-machines"), login.Token, "fixture").Reply.Inventory!.Single(m => m.Id == host.Id) is { Controller: null, Viewers: null, Activity: null },
            "offline enrollment clears participant metadata with its presence");
        Check(accounts.Execute(new("admin-machines"), login.Token, "fixture").Reply.Inventory!.Single(m => m.Id == host.Id) is { HostVersion: "host-version", HostBuild: "host-build" },
            "offline host keeps its last reported build while live viewer indicators are cleared");
        Check(accounts.Execute(new("list"), user.Token, "fixture").Reply.Profiles!.Single(p => p.Id == assigned.Id) is { Online: false, HostVersion: "host-version", Controller: null, Viewers: null, Activity: null },
            "offline assigned profile clears live presence while keeping its last reported Host version");
    }

    private static void Check(bool pass, string message)
    { if (!pass) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
