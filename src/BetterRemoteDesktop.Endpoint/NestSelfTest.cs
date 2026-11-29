using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestSelfTest
{
    internal static async Task Run()
    {
        NestTvLinkSelfTest.Run();
        string root = Path.Combine(Path.GetTempPath(), "brd-nest-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        string configPath = Path.Combine(root, "endpoint.json");
        var allowed = new Enrollment("test-seed-host", "Seed host", EndpointConfig.NewKey(), EndpointConfig.NewKey(),
            MachineKind: "vm", EnrolledAt: DateTimeOffset.UtcNow);
        var banned = new Enrollment("test-banned-host", "Banned host", EndpointConfig.NewKey(), EndpointConfig.NewKey());
        var config = new EndpointConfig(EndpointConfig.NewKey(), [allowed, banned], [], [banned.Id]) { AgenticEnabled = true };
        config.Save(configPath);
        int relayPort = FreePort(), adminPort = FreePort();
        string relay = $"http://127.0.0.1:{relayPort}/relay";
        string guestRelay = relay.Replace("http:", "ws:");
        allowed = allowed with { RelayUrl = guestRelay };
        config = config with { Hosts = [allowed, banned] };
        config.Save(configPath);
        string admin = $"http://127.0.0.1:{adminPort}/admin/accounts";
        string enrollmentAdmin = admin.Replace("/accounts", "/enrollments");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        var viewerPath = Path.Combine(root, "bundled-viewer.exe");
        byte[] fixtureViewer = File.ReadAllBytes(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../BetterRemoteDesktop.Client/bin/Release/net10.0-windows/brd-client.dll")));
        File.WriteAllBytes(viewerPath, fixtureViewer);
        var hostPath = Path.Combine(root, "bundled-host.exe");
        byte[] fixtureHost = "synthetic Host Only installer bytes"u8.ToArray();
        File.WriteAllBytes(hostPath, fixtureHost);
        var setupPath = Path.Combine(root, "bundled-setup.exe");
        byte[] fixtureSetup = "synthetic client and host setup bytes"u8.ToArray();
        foreach (string component in new[] { BrdUpdate.Viewer, BrdUpdate.Service })
        {
            string feed = Path.Combine(root, "Updates", component);
            Directory.CreateDirectory(feed);
            File.WriteAllText(Path.Combine(feed, "manifest.json"), "fixture manifest");
        }
        string downloadUrl = relay.Replace("/relay", NestDownloads.Route);
        var app = new RelayServer(configPath).Create("127.0.0.1", relayPort, adminPort,
            viewerDownloadPath: viewerPath, hostDownloadPath: hostPath, setupDownloadPath: setupPath);
        try
        {
            await app.StartAsync();
            await NestCollaborationHttpTest.Run(relay, admin, config.AdminKey, root);
            const string name = "Owner-Test", originalPassword = "synthetic-long-password";
            var owner = (await Viewer(new("register", name, originalPassword))).Login!;
            var other = (await Viewer(new("register", "Other-Test", "synthetic-other-password"))).Login!;
            var pairing = new Connection("127.0.0.1", 47990, new string('A', 64), "synthetic-pairing-secret");
            var saved = new NestProfile(Guid.NewGuid(), "Synthetic host", pairing);
            await Viewer(new("add", Profile: saved), owner.Token);
            await Viewer(new("add", Profile: saved), owner.Token);
            var fresh = (await Viewer(new("login", "owner-test", originalPassword))).Login!;
            string nonce = new('A', 64);
            var proofRequest = new NestCommand("control-proof", Username: other.Username, HostId: allowed.Id, Challenge: nonce);
            await Viewer(proofRequest, expected: HttpStatusCode.Unauthorized);
            await Viewer(proofRequest with { HostId = banned.Id }, fresh.Token, HttpStatusCode.Forbidden);
            await Viewer(proofRequest with { Challenge = "invalid" }, fresh.Token, HttpStatusCode.BadRequest);
            var proof = (await Viewer(proofRequest, fresh.Token)).ControlProof;
            var firstProof = (await Viewer(proofRequest, owner.Token)).ControlProof;
            var otherProof = (await Viewer(proofRequest, other.Token)).ControlProof;
            Check(proof?.Account == owner.Username && firstProof?.Account == owner.Username &&
                proof.HostId == allowed.Id && otherProof?.Account == other.Username,
                "control proofs use the signed-in account across logins and ignore the requested username");
            Check((await Viewer(new("list"), fresh.Token)).Profiles!.Single().Endpoint.Token == pairing.Token,
                "fresh sign-in restores full pairing and import retries are idempotent");
            var original = (await Viewer(new("list"), owner.Token)).Profiles!.Single();
            await Viewer(new("update", Profile: original with { Name = "Renamed synthetic host" }), owner.Token);
            var renamed = (await Viewer(new("list"), fresh.Token)).Profiles!.Single();
            Check(renamed.Name == "Renamed synthetic host" && renamed.Id == original.Id && renamed.Version == original.Version + 1 &&
                renamed.Endpoint.Token == pairing.Token, "renames sync across Nest sign-ins and preserve the pairing");
            await Viewer(new("update", Profile: original with { Name = "Stale name" }), fresh.Token, HttpStatusCode.Conflict);
            Check((await Viewer(new("list"), other.Token)).Profiles!.Length == 0, "account libraries are isolated");
            var listEnrollments = new NestEnrollmentCommand("list");
            using (var publicList = await Post(relay.Replace("/relay", "/admin/enrollments"), config.AdminKey, listEnrollments))
                Check(publicList.StatusCode == HttpStatusCode.Forbidden, "new enrollment administration is excluded from the relay port");
            using (var accountList = await Post(enrollmentAdmin, other.Token, listEnrollments))
                Check(accountList.StatusCode == HttpStatusCode.Forbidden, "worker accounts cannot read unassigned enrollment inventory");
            var inbox = await Enrollments(listEnrollments);
            Check(inbox.Machines.Length == 2 &&
                inbox.Machines.Any(machine => machine.Id == allowed.Id && machine.EnrolledAt == allowed.EnrolledAt) &&
                inbox.Machines.Any(machine => machine.Id == banned.Id && machine is { Allowed: false, EnrolledAt: null }),
                "new enrollment inbox includes unassigned and legacy entries with their allowed status");
            var added = new Enrollment("test-fresh-host", "New runner", EndpointConfig.NewKey(), EndpointConfig.NewKey(),
                EnrolledAt: allowed.EnrolledAt!.Value.AddSeconds(1));
            (config with { Hosts = [.. config.Hosts, added] }).Save(configPath);
            Check((await Enrollments(listEnrollments)).Machines.Any(machine => machine.Id == added.Id),
                "refresh sees a newly enrolled runner without restarting Nest");
            var settings = new NestEnrollmentCommand("settings", added.Id, IncludeAssigned: true, MachineKind: "physical", NotForCodex: false);
            using (var denied = await Post(enrollmentAdmin, owner.Token, settings))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "only Nest administrators can change machine settings");
            using (var denied = await Post(relay.Replace("/relay", "/admin/enrollments"), config.AdminKey, settings))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "machine settings are not exposed on the public listener");
            foreach (var invalid in new[] { settings with { MachineKind = "desktop" }, settings with { NotForCodex = null },
                settings with { Name = "" }, settings with { Tags = ["bad tag"] }, settings with { HostId = "missing" } })
            {
                using var denied = await Post(enrollmentAdmin, config.AdminKey, invalid);
                Check(denied.StatusCode == HttpStatusCode.BadRequest, "invalid machine settings are rejected without changing inventory");
            }
            Check((await Enrollments(settings)).Machines.Single(m => m.Id == added.Id) is { Kind: "physical", NotForCodex: false },
                "legacy Desktop can be changed to Physical from Nest");
            var changedHost = EndpointConfig.Load(configPath).Hosts.Single(h => h.Id == added.Id);
            Check(changedHost.HostKey == added.HostKey && changedHost.ViewerKey == added.ViewerKey && changedHost.EnrolledAt == added.EnrolledAt,
                "type edits preserve enrollment credentials and identity");
            var regular = new NestProfile(Guid.NewGuid(), added.Name, pairing with
            {
                Cloud = [new CloudEndpoint("Test Nest", relay.Replace("http:", "ws:"), added.Id, added.ViewerKey)],
                Route = "cloud"
            });
            await Viewer(new("add", Profile: regular), owner.Token);
            Check((await Enrollments(listEnrollments)).Machines.All(m => m.Id != added.Id),
                "an enrollment with an authorized saved pairing is assigned");
            await Viewer(new("remove", Id: regular.Id), owner.Token);
            var tagRunner = new NestEnrollmentCommand("worker-tags", allowed.Id, ["Testing", "build", "testing"]);
            var tagged = await Enrollments(tagRunner);
            Check(tagged.Machines.Single(m => m.Id == allowed.Id).WorkerTags.SequenceEqual(["build", "testing"]) &&
                (await Viewer(new("machines"), other.Token)).Machines!.Length == 0,
                "worker tags normalize and leave an unassigned runner private");
            using (var invalid = await Post(enrollmentAdmin, config.AdminKey, tagRunner with { Tags = ["bad tag"] }))
                Check(invalid.StatusCode == HttpStatusCode.BadRequest, "invalid worker tags are rejected");
            var target = new BirdSeedTarget(pairing.Host, pairing.Port, pairing.Fingerprint);
            var issue = new NestCommand("seed-create", HostId: allowed.Id, Target: target);
            string seedAdmin = admin.Replace("/accounts", "/seeds");
            await Viewer(issue, owner.Token, HttpStatusCode.Forbidden);
            using (var publicIssue = await Post(relay.Replace("/relay", "/admin/seeds"), config.AdminKey, issue))
                Check(publicIssue.StatusCode == HttpStatusCode.Forbidden, "Bird Seed administration is excluded from the relay port");
            using (var unauthorized = await Post(seedAdmin, other.Token, issue))
                Check(unauthorized.StatusCode == HttpStatusCode.Forbidden, "account sessions cannot issue administrative Bird Seeds");
            using (var disallowed = await Post(seedAdmin, config.AdminKey, issue with { HostId = banned.Id }))
                Check(disallowed.StatusCode == HttpStatusCode.Forbidden, "banned enrollments cannot receive Bird Seeds");
            using (var invalidTarget = await Post(seedAdmin, config.AdminKey, issue with { Target = target with { Fingerprint = "invalid" } }))
                Check(invalidTarget.StatusCode == HttpStatusCode.BadRequest, "administrative issuance requires a certificate pin");
            using (var issued = await Post(seedAdmin, config.AdminKey, issue))
            {
                issued.EnsureSuccessStatusCode();
                var seed = (await issued.Content.ReadFromJsonAsync<NestReply>(Wire.Json))!.Seed!;
                Check(issued.Headers.CacheControl?.NoStore == true && seed.Expires > DateTimeOffset.UtcNow,
                    "admin receives an expiring code in an uncached response");
                var redeem = new NestCommand("seed-redeem", Code: seed.Code);
                await Viewer(redeem with { Op = "seed-claim" }, expected: HttpStatusCode.NotFound);
                var profile = (await Viewer(redeem, other.Token)).Profiles!.Single();
                Check(profile.Endpoint.Fingerprint == target.Fingerprint && profile.Endpoint.Cloud.Single().HostId == allowed.Id &&
                    NestProtocol.IsBirdSeedConnection(profile.Endpoint), "issued Seed redeems for the selected enrollment");
                var machines = (await Viewer(new("machines"), other.Token)).Machines!;
                Check(machines is [var workerMachine] && workerMachine.Id == allowed.Id &&
                    workerMachine.WorkerTags!.SequenceEqual(["build", "testing"]) &&
                    (await Enrollments(listEnrollments)).Machines.All(m => m.Id != allowed.Id),
                    "a worker sees tags after redeeming its pairing and the machine leaves the inbox");
                var lease = (await Viewer(new("reservation-acquire", HostId: allowed.Id, Id: Guid.NewGuid(), Minutes: 10),
                    other.Token)).Reservation!;
                await Viewer(new("reservation-release", HostId: allowed.Id, Id: lease.Id), other.Token);
                await Viewer(redeem, owner.Token, HttpStatusCode.NotFound);
                using var revoke = await Post(seedAdmin, config.AdminKey, new NestCommand("seed-revoke", Id: profile.Id));
                revoke.EnsureSuccessStatusCode();
                Check((await Viewer(new("list"), other.Token)).Profiles!.Length == 0, "issued Seed access can be revoked");
            }
            await GuestSeeds(seedAdmin, issue, allowed, other.Token);
            var grant = new NestCommand("grant-access", Username: other.Username, HostId: allowed.Id);
            using (var unregistered = await Post(seedAdmin, config.AdminKey, grant))
                Check(unregistered.StatusCode == HttpStatusCode.Conflict, "named grants require a registered machine");
            var register = new NestCommand("host-register", HostId: allowed.Id, Target: target,
                HostKind: "runner", RelayUrl: relay.Replace("http:", "ws:"), Report: new NestHostReport(NestHostReport.LocalMachineId,
                    "test-host", "1.2.3", "1.2.3+fixture", ["192.0.2.10"], ["test.example.com"], new ConnectedViewer("fixture", "Test worker", true, true, "codex")));
            await Viewer(register, other.Token, HttpStatusCode.Forbidden);
            await Viewer(register with { Report = register.Report! with { Addresses = ["invalid"] } }, allowed.HostKey, HttpStatusCode.BadRequest);
            await Viewer(register, allowed.HostKey);
            await ViewerMetadataReports(register, allowed, other.Token);
            var reportedCli = new ConnectedViewer(Guid.NewGuid().ToString("N"), "CLI operator", false, false, "cli");
            await Viewer(register with { Report = register.Report! with { Controller = null, Activity = new(reportedCli, DateTimeOffset.UtcNow, false) } }, allowed.HostKey);
            Check((await Enrollments(new("list", IncludeAssigned: true))).Machines.Single(h => h.Id == allowed.Id).Report is
                { Controller: null, Activity.Actor.ClientKind: "cli", Activity.Connected: false },
                "Nest forwards CLI badge activity independently of controller ownership");
            await Viewer(register with { Report = register.Report! with { Controller = null, Activity = new(reportedCli, DateTimeOffset.UtcNow, true, Transferring: true) } }, allowed.HostKey);
            Check((await Enrollments(new("list", IncludeAssigned: true))).Machines.Single(h => h.Id == allowed.Id).Report is
                { Controller: null, Activity.Connected: true, Activity.Transferring: true },
                "Nest forwards the host's CLI file transfer indicator without inventing input control");
            await Viewer(register, allowed.HostKey);
            var localOpen = new NestCommand("admin-view-open", HostId: allowed.Id);
            using (var runnerView = await Post(seedAdmin, config.AdminKey, localOpen))
                Check(runnerView.StatusCode == HttpStatusCode.Conflict, "Nest Viewer rejects job runners as desktops");
            var localHost = allowed with { Id = "local-viewer-fixture", HostKey = EndpointConfig.NewKey(), ViewerKey = EndpointConfig.NewKey() };
            var beforeLocalViewer = EndpointConfig.Load(configPath);
            (beforeLocalViewer with { Hosts = [.. beforeLocalViewer.Hosts, localHost] }).Save(configPath);
            await Enrollments(new("list", IncludeAssigned: true));
            await Viewer(register with { HostId = localHost.Id, HostKind = "service" }, localHost.HostKey);
            localOpen = localOpen with { HostId = localHost.Id };
            using (var publicView = await Post(relay.Replace("/relay", "/admin/seeds"), config.AdminKey, localOpen))
                Check(publicView.StatusCode == HttpStatusCode.Forbidden, "Nest Viewer authority cannot be used on the public listener");
            using (var accountView = await Post(seedAdmin, other.Token, localOpen))
                Check(accountView.StatusCode == HttpStatusCode.Forbidden, "an account token cannot impersonate local Nest authority");
            using (var localView = await Post(seedAdmin, config.AdminKey, localOpen))
            {
                localView.EnsureSuccessStatusCode();
                var localProfile = (await localView.Content.ReadFromJsonAsync<NestReply>(Wire.Json))!.Profiles!.Single();
                await Viewer(new("seed-check", HostId: localHost.Id, Code: localProfile.Endpoint.Token), localHost.HostKey);
                using var proofReply = await Post(seedAdmin, config.AdminKey, new NestCommand("admin-view-proof", HostId: localHost.Id,
                    Id: localProfile.Id, Challenge: nonce));
                proofReply.EnsureSuccessStatusCode();
                Check((await proofReply.Content.ReadFromJsonAsync<NestReply>(Wire.Json))!.ControlProof is { Account: "Nest administrator" },
                    "local admin launches a desktop and proves control without a Viewer login");
                using var closeView = await Post(seedAdmin, config.AdminKey, new NestCommand("admin-view-close", Id: localProfile.Id));
                closeView.EnsureSuccessStatusCode();
                await Viewer(new("seed-check", HostId: localHost.Id, Code: localProfile.Endpoint.Token), localHost.HostKey, HttpStatusCode.Forbidden);
                Check(true, "Nest Viewer close revokes temporary desktop access over the real HTTP route");
            }
            beforeLocalViewer.Save(configPath);
            await Enrollments(new("list", IncludeAssigned: true));
            using (var unprivileged = await Post(seedAdmin, owner.Token, grant))
                Check(unprivileged.StatusCode == HttpStatusCode.Forbidden, "viewers cannot issue named grants");
            using (var publicGrant = await Post(relay.Replace("/relay", "/admin/seeds"), config.AdminKey, grant))
                Check(publicGrant.StatusCode == HttpStatusCode.Forbidden, "named grants require the private admin listener");
            using (var issued = await Post(seedAdmin, config.AdminKey, grant)) issued.EnsureSuccessStatusCode();
            using (var repeat = await Post(seedAdmin, config.AdminKey, grant)) repeat.EnsureSuccessStatusCode();
            var named = (await Viewer(new("list"), other.Token)).Profiles!.Single();
            Check(named is { Managed: true, HostKind: "runner" } && named.Endpoint.Token != pairing.Token &&
                (await Viewer(new("list"), owner.Token)).Profiles!.All(p => p.Id != named.Id),
                "named access is idempotent and only appears in the selected account");
            await Viewer(new("update", Profile: named with { Endpoint = named.Endpoint with { Route = "local-first" } }), other.Token);
            named = (await Viewer(new("list"), other.Token)).Profiles!.Single();
            Check(named.Endpoint.Route == "local-first" && named.Managed, "managed grants allow a local-first routing preference");
            foreach (var modified in new[]
            {
                named.Endpoint with { Host = "192.0.2.99" },
                named.Endpoint with { Token = "replacement-secret" },
                named.Endpoint with { Fingerprint = new string('D', 64) },
                named.Endpoint with { Cloud = [named.Endpoint.Cloud[0] with { Key = "replacement-key" }] }
            })
                await Viewer(new("update", Profile: named with { Endpoint = modified }), other.Token, HttpStatusCode.BadRequest);
            Check(true, "routing edits cannot replace managed addresses, certificates, or credentials");
            TestRoutingMigration(root);
            TestRateLimitingAndLockout(root);
            var all = new NestEnrollmentCommand("list", IncludeAssigned: true);
            var inventory = (await Enrollments(all)).Machines.Single(m => m.Id == allowed.Id);
            Check(inventory.AssignedTo.SequenceEqual([other.Username]) && inventory.Registered && inventory.WorkerTags.Contains("build"),
                "the complete inventory shows the assigned account, registration, and tags");
            Check(inventory.Report?.Version == "1.2.3" && inventory.LastCheckIn is not null && inventory.Report.Controller?.ClientKind == "codex" &&
                inventory.Report.Domains.SequenceEqual(["test.example.com"]), "authenticated host telemetry supplies build, network and control indicators");
            var activeLease = (await Viewer(new("reservation-acquire", HostId: allowed.Id, Id: Guid.NewGuid(), Minutes: 10), other.Token)).Reservation!;
            var exclusion = new NestEnrollmentCommand("settings", allowed.Id, IncludeAssigned: true, MachineKind: "vm", NotForCodex: true);
            Check((await Enrollments(exclusion)).Machines.Single(m => m.Id == allowed.Id) is { NotForCodex: true, Kind: "vm", Reserved: false },
                "Not For Codex is independent of machine type and removes existing reservations");
            Check((await Viewer(new("machines"), other.Token)).Machines!.Length == 0, "excluded machines are hidden from worker discovery");
            await Viewer(new("reservation-acquire", HostId: allowed.Id, Id: Guid.NewGuid(), Minutes: 10), other.Token, HttpStatusCode.NotFound);
            await Viewer(new("reservation-check", HostId: allowed.Id, Id: activeLease.Id), allowed.HostKey, HttpStatusCode.Forbidden);
            await Viewer(new("seed-check", HostId: allowed.Id, Code: named.Endpoint.Token), allowed.HostKey);
            Check((await Viewer(new("list"), other.Token)).Profiles!.Any(p => p.Id == named.Id), "ordinary account access survives worker exclusion");
            await Enrollments(exclusion with { NotForCodex = false });
            await Viewer(new("reservation-check", HostId: allowed.Id, Id: activeLease.Id), allowed.HostKey, HttpStatusCode.Forbidden);
            Check((await Viewer(new("machines"), other.Token)).Machines!.Length == 1, "re-enabling restores discovery without reviving old reservations");
            await Enrollments(settings with { NotForCodex = true });
            var renamedHost = new NestEnrollmentCommand("rename", allowed.Id, IncludeAssigned: true, Name: "Build runner");
            Check((await Enrollments(renamedHost)).Machines.Single(m => m.Id == allowed.Id).Name == renamedHost.Name &&
                (await Viewer(new("machines"), other.Token)).Machines!.Single().Name == renamedHost.Name &&
                (await Viewer(new("list"), other.Token)).Profiles!.Single().Name == named.Name,
                "an enrollment rename updates worker discovery and keeps the saved connection name");
            var newTarget = target with { Fingerprint = new string('B', 64) };
            await Viewer(register with { Target = newTarget }, allowed.HostKey);
            using (var pending = await Post(seedAdmin, config.AdminKey, grant with { Username = owner.Username }))
                Check(pending.StatusCode == HttpStatusCode.Conflict, "a changed certificate needs review before granting new access");
            using (var approve = await Post(seedAdmin, config.AdminKey, new NestCommand("grant-approve-pin", HostId: allowed.Id, Target: newTarget)))
                approve.EnsureSuccessStatusCode();
            Check((await Viewer(new("list"), other.Token)).Profiles!.Single().Endpoint.Fingerprint == newTarget.Fingerprint,
                "approved fingerprints sync to existing named grants");
            using (var revoke = await Post(seedAdmin, config.AdminKey, new NestCommand("seed-revoke", Id: named.Id)))
                revoke.EnsureSuccessStatusCode();
            await Viewer(new("seed-check", HostId: allowed.Id, Code: named.Endpoint.Token), allowed.HostKey, HttpStatusCode.Forbidden);
            Check((await Admin("list")).Accounts.Single(a => a.Username == name).SavedHosts == 1, "Nest admin lists accounts and host counts");
            using (var denied = await Post(relay.Replace("/relay", "/admin/accounts"), config.AdminKey, new NestAdminCommand("list")))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "Nest administration is excluded from the relay port");
            Check(await ForwardedStatus(fresh.Token) == HttpStatusCode.Forbidden, "untrusted forwarded HTTPS is rejected");

            await Admin("ban", name);
            await Viewer(new("list"), owner.Token, HttpStatusCode.Unauthorized);
            await Viewer(new("login", name, originalPassword), expected: HttpStatusCode.Unauthorized);
            Check((await Admin("list")).Accounts.Single(a => a.Username == name).Banned, "ban revokes existing sign-ins and blocks new ones");
            await Admin("unban", name);
            var unbanned = (await Viewer(new("login", name, originalPassword))).Login!;
            var temporary = (await Admin("reset", name)).TemporaryPassword!;
            await Viewer(new("list"), unbanned.Token, HttpStatusCode.Unauthorized);
            await Viewer(new("login", name, originalPassword), expected: HttpStatusCode.Unauthorized);
            var reset = (await Viewer(new("login", name, temporary))).Login!;
            Check(reset.MustChange, "password reset issues a temporary password");
            await Viewer(new("list"), reset.Token, HttpStatusCode.Forbidden);
            var renewed = (await Viewer(new("password", Password: "synthetic-new-password"), reset.Token)).Login!;
            Check(!renewed.MustChange && (await Viewer(new("list"), renewed.Token)).Profiles!.Length == 1,
                "choosing a new password restores access to the existing library");
            await Viewer(new("remove", Id: saved.Id), renewed.Token);
            await Viewer(new("add", Profile: saved), renewed.Token);
            Check((await Viewer(new("list"), renewed.Token)).Profiles!.Length == 0, "removal survives delayed retries from another viewer");
            var again = saved with { Id = Guid.NewGuid() };
            await Viewer(new("add", Profile: again), renewed.Token);
            var bytes = File.ReadAllBytes(Path.Combine(root, "nest.bin"));
            Check(bytes.AsSpan().IndexOf("synthetic-pairing-secret"u8) < 0 && bytes.AsSpan().IndexOf("synthetic-new-password"u8) < 0,
                "pairing and password are not plaintext on disk");
            using (var unpublished = await http.GetAsync(downloadUrl))
                Check(unpublished.StatusCode == HttpStatusCode.NotFound, "bundled viewer starts unpublished");
            string viewerFeed = relay.Replace("/relay", "/download/updates/viewer/manifest.json");
            string hostFeed = relay.Replace("/relay", "/download/updates/service/manifest.json");
            using (var unpublished = await http.GetAsync(viewerFeed))
                Check(unpublished.StatusCode == HttpStatusCode.NotFound, "viewer update feed follows Nest download publication");
            using (var anonymousHost = await http.GetAsync(hostFeed))
                Check(anonymousHost.StatusCode == HttpStatusCode.Forbidden, "service updates require a host enrollment");
            Check(await ServiceUpdateStatus(allowed.Id, allowed.HostKey) == HttpStatusCode.OK &&
                await ServiceUpdateStatus(allowed.Id, allowed.ViewerKey) == HttpStatusCode.Forbidden &&
                await ServiceUpdateStatus(banned.Id, banned.HostKey) == HttpStatusCode.Forbidden,
                "service updates are scoped to allowed host credentials");

            async Task<HttpStatusCode> ServiceUpdateStatus(string id, string key)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, hostFeed);
                request.Headers.Add("X-BiRD-Host", id);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var response = await http.SendAsync(request);
                return response.StatusCode;
            }
            using (var invalid = await Post(admin.Replace("/accounts", "/downloads"), config.AdminKey,
                new NestDownloadCommand("publish", "http://unsafe.example.test/relay")))
                Check(invalid.StatusCode == HttpStatusCode.BadRequest, "publishing requires a secure or loopback relay URL");
            using (var forbidden = await Post(relay.Replace("/relay", "/admin/downloads"), config.AdminKey, new NestDownloadCommand("status")))
                Check(forbidden.StatusCode == HttpStatusCode.Forbidden, "download administration is private");
            File.Delete(Path.Combine(root, "Updates", BrdUpdate.Viewer, "manifest.json"));
            File.Delete(Path.Combine(root, "Updates", BrdUpdate.Service, "manifest.json"));
            using (var publish = await Post(admin.Replace("/accounts", "/downloads"), config.AdminKey,
                new NestDownloadCommand("publish", relay.Replace("http:", "ws:"))))
            {
                publish.EnsureSuccessStatusCode();
                var download = await publish.Content.ReadFromJsonAsync<NestDownloadStatus>(Wire.Json);
                Check(download?.Url == downloadUrl && download.Sha256 == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fixtureViewer)),
                    "Nest returns the exact public viewer link and checksum");
            }
            using (var response = await http.GetAsync(downloadUrl))
                Check(response.IsSuccessStatusCode && response.Headers.ETag is not null &&
                    response.Content.Headers.ContentDisposition?.FileName?.Trim('"') == "brd-client.exe" &&
                    (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(fixtureViewer),
                    "guest download returns only the bundled viewer");
            using (var directory = await http.GetAsync(relay.Replace("/relay", "/download/")))
                Check(directory.IsSuccessStatusCode && (await directory.Content.ReadAsByteArrayAsync()).SequenceEqual(fixtureViewer),
                    "download directory URL falls back to the standalone viewer when no setup is bundled");
            File.WriteAllBytes(setupPath, fixtureSetup);
            using (var directory = await http.GetAsync(relay.Replace("/relay", "/download/")))
            using (var setup = await http.GetAsync(relay.Replace("/relay", NestDownloads.SetupRoute)))
            using (var standalone = await http.GetAsync(downloadUrl))
                Check(directory.Content.Headers.ContentDisposition?.FileName?.Trim('"') == "BiRD-Setup.exe" &&
                    (await directory.Content.ReadAsByteArrayAsync()).SequenceEqual(fixtureSetup) &&
                    (await setup.Content.ReadAsByteArrayAsync()).SequenceEqual(fixtureSetup) &&
                    (await standalone.Content.ReadAsByteArrayAsync()).SequenceEqual(fixtureViewer),
                    "the download directory serves full Setup while its standalone viewer link keeps serving the viewer");
            using (var viewer = await http.GetAsync(relay.Replace("/relay", "/viewer/")))
            using (var namedViewer = await http.GetAsync(relay.Replace("/relay", NestDownloads.ViewerFileRoute)))
            using (var headRequest = new HttpRequestMessage(HttpMethod.Head, relay.Replace("/relay", "/viewer/")))
            using (var head = await http.SendAsync(headRequest))
                Check(viewer.IsSuccessStatusCode && namedViewer.IsSuccessStatusCode && head.IsSuccessStatusCode &&
                    viewer.Content.Headers.ContentDisposition?.FileName?.Trim('"') == "brd-client.exe" &&
                    (await viewer.Content.ReadAsByteArrayAsync()).SequenceEqual(fixtureViewer) &&
                    (await namedViewer.Content.ReadAsByteArrayAsync()).SequenceEqual(fixtureViewer) &&
                    head.Content.Headers.ContentLength == fixtureViewer.Length,
                    "viewer directory and named link always serve the small standalone viewer, including HEAD");
            using (var viewerRangeRequest = new HttpRequestMessage(HttpMethod.Get, relay.Replace("/relay", "/viewer/")))
            {
                viewerRangeRequest.Headers.Range = new RangeHeaderValue(0, 3);
                using var viewerRange = await http.SendAsync(viewerRangeRequest);
                Check(viewerRange.StatusCode == HttpStatusCode.PartialContent &&
                    (await viewerRange.Content.ReadAsByteArrayAsync()).SequenceEqual(fixtureViewer[..4]),
                    "viewer directory supports resumable byte ranges");
            }
            using (var privateViewerFile = await http.GetAsync(relay.Replace("/relay", "/viewer/endpoint.json")))
                Check(privateViewerFile.StatusCode == HttpStatusCode.NotFound, "viewer alias never exposes endpoint state");
            using (var feed = await http.GetAsync(viewerFeed))
                Check(feed.IsSuccessStatusCode && BrdUpdate.VerifyManifest(await feed.Content.ReadAsByteArrayAsync(), BrdUpdate.Viewer,
                    new NestUpdatePublisher(root).PublicKey, DateTimeOffset.UtcNow).Length == fixtureViewer.Length,
                    "published viewers can read the update manifest before sign-in");
            await NestUpdateTrust.Bootstrap(guestRelay, CancellationToken.None);
            Check(NestUpdateTrust.Read(guestRelay) == new NestUpdatePublisher(root).PublicKey,
                "setup obtains and pins the selected Nest's signing key over its trusted transport");
            using (var different = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
            {
                bool refused = false;
                try { NestUpdateTrust.Pin(guestRelay, Convert.ToBase64String(different.ExportSubjectPublicKeyInfo())); }
                catch (InvalidDataException) { refused = true; }
                Check(refused, "a different signing key cannot silently replace an existing Nest pin");
            }
            string stages = Path.Combine(root, "update-staging");
            var signingFixture = new NestUpdatePublisher(root);
            string availabilityManifest = Path.Combine(root, "Updates", "viewer", "manifest.json");
            byte[] previousManifest = File.ReadAllBytes(availabilityManifest), fixtureKey = signingFixture.BackupKey();
            try
            {
                using var signer = System.Security.Cryptography.ECDsa.Create(); signer.ImportPkcs8PrivateKey(fixtureKey, out _);
                var previousRelease = BrdUpdate.VerifyManifest(previousManifest, BrdUpdate.Viewer, signingFixture.PublicKey, DateTimeOffset.UtcNow);
                foreach (long sequence in new[] { BrdUpdate.Sequence - 1, BrdUpdate.Sequence, BrdUpdate.Sequence + 1 })
                {
                    byte[] payload = JsonSerializer.SerializeToUtf8Bytes(previousRelease with { Sequence = sequence }, Wire.Json);
                    File.WriteAllBytes(availabilityManifest, JsonSerializer.SerializeToUtf8Bytes(new BrdUpdateEnvelope(payload,
                        signer.SignData(payload, System.Security.Cryptography.HashAlgorithmName.SHA256)), Wire.Json));
                    Check((await BrdUpdate.CheckAvailability(guestRelay, BrdUpdate.Viewer, CancellationToken.None)).State ==
                        (sequence > BrdUpdate.Sequence ? BrdUpdateState.Available : BrdUpdateState.Current),
                        "viewer-only signed check offers only a strictly newer release: " + sequence);
                }
                byte[] incompatible = JsonSerializer.SerializeToUtf8Bytes(previousRelease with { Component = BrdUpdate.Service, Sequence = BrdUpdate.Sequence + 1 }, Wire.Json);
                File.WriteAllBytes(availabilityManifest, JsonSerializer.SerializeToUtf8Bytes(new BrdUpdateEnvelope(incompatible,
                    signer.SignData(incompatible, System.Security.Cryptography.HashAlgorithmName.SHA256)), Wire.Json));
                Check((await BrdUpdate.CheckAvailability(guestRelay, BrdUpdate.Viewer, CancellationToken.None)).State == BrdUpdateState.CheckFailed,
                    "viewer-only check refuses an incompatible signed host release");
                File.Delete(availabilityManifest);
                Check((await BrdUpdate.CheckAvailability(guestRelay, BrdUpdate.Viewer, CancellationToken.None)).State == BrdUpdateState.NotPublished && !Directory.Exists(stages),
                    "checking an unavailable viewer release does not stage or install a package");
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(fixtureKey); File.WriteAllBytes(availabilityManifest, previousManifest); }
            signingFixture.PublishVerified(BrdUpdate.Viewer, viewerPath, Math.Max(BrdUpdate.Sequence, signingFixture.Status().Viewer!.Sequence) + 1);
            var stagedUpdate = await BrdUpdate.Download(guestRelay, BrdUpdate.Viewer, stages, 0, CancellationToken.None);
            Check(stagedUpdate is not null && BrdUpdate.Reopen(stages, Path.GetFileName(stagedUpdate.Directory), BrdUpdate.Viewer).Release == stagedUpdate.Release,
                "About downloads and re-verifies updates using the protected Nest key without a build-embedded key");
            using (var rangeRequest = new HttpRequestMessage(HttpMethod.Get, downloadUrl))
            {
                rangeRequest.Headers.Range = new RangeHeaderValue(0, 3);
                using var range = await http.SendAsync(rangeRequest);
                Check(range.StatusCode == HttpStatusCode.PartialContent && (await range.Content.ReadAsByteArrayAsync()).Length == 4,
                    "viewer download supports resumable byte ranges");
            }
            using (var privateFile = await http.GetAsync(relay.Replace("/relay", "/download/endpoint.json")))
                Check(privateFile.StatusCode == HttpStatusCode.NotFound, "download route never serves endpoint state");
            using (var installer = await http.GetAsync(relay.Replace("/relay", "/deploy/")))
            using (var noTicket = await http.GetAsync(relay.Replace("/relay", "/deploy/bird-ticket.json")))
            {
                byte[] downloaded = await installer.Content.ReadAsByteArrayAsync();
                using var setup = new MemoryStream(downloaded);
                Check(installer.Content.Headers.ContentDisposition?.FileName?.Trim('"') == "BiRD-HostOnly.exe" &&
                    downloaded.AsSpan().StartsWith(fixtureHost) &&
                    PublicHostBootstrap.Read(setup) == new PublicHostBootstrap(1, relay.Replace("http:", "ws:")) &&
                    DeploymentEnvelope.Read(setup) is null && noTicket.StatusCode == HttpStatusCode.NotFound,
                    "public Host Only setup preserves the executable and adds only public Nest routing");
            }
            string deployAdmin = admin.Replace("/accounts", "/deployments");
            var deployment = new DeploymentCommand("configure", new("Team Nest", "team.example.test"));
            using (var denied = await Post(relay.Replace("/relay", "/admin/deployments"), config.AdminKey, deployment))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "deployment administration requires the loopback admin listener");
            using (var configured = await Post(deployAdmin, config.AdminKey, deployment))
                Check((await configured.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json))?.Settings ==
                    new NestDeploymentSettings("Team Nest", "wss://team.example.test/relay"), "Nest saves a named canonical relay for bundles");
            string challenge = EndpointConfig.NewKey();
            using (var probe = await Post(relay, null, new NestCommand("deployment-probe", Code: challenge)))
                Check((await probe.Content.ReadFromJsonAsync<DeploymentProbe>(Wire.Json))?.Proof == DeploymentTickets.Prove(config.AdminKey, challenge),
                    "an anonymous probe can verify the specific Nest without sending admin credentials");

            await app.StopAsync();
            await app.DisposeAsync();
            app = new RelayServer(configPath).Create("127.0.0.1", relayPort, adminPort, IPAddress.Loopback, viewerPath, hostPath, setupPath);
            await app.StartAsync();
            var restarted = (await Viewer(new("login", name, "synthetic-new-password"))).Login!;
            Check((await Viewer(new("list"), restarted.Token)).Profiles!.Single().Id == again.Id, "library survives endpoint restart");
            Check((await Enrollments(new("list", IncludeAssigned: true))).Machines.Single(m => m.Id == added.Id) is { Kind: "physical", NotForCodex: true },
                "machine type and worker exclusion survive Nest restart");
            var persisted = (await Enrollments(listEnrollments)).Machines.Single(m => m.Id == allowed.Id);
            Check(persisted.WorkerTags.SequenceEqual(["build", "testing"]) && persisted.Name == "Build runner" && persisted.Registered,
                "worker tags, machine rename, and grant registration survive restart");
            var removal = new NestEnrollmentCommand("remove", added.Id, IncludeAssigned: true);
            using (var denied = await Post(enrollmentAdmin, restarted.Token, removal))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "account tokens cannot remove enrollments through local admin API");
            using (var denied = await Post(relay.Replace("/relay", "/admin/enrollments"), config.AdminKey, removal))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "machine removal is unavailable on the public listener");
            using (var invalid = await Post(enrollmentAdmin, config.AdminKey, removal with { HostId = null }))
                Check(invalid.StatusCode == HttpStatusCode.BadRequest, "removal requires an explicit enrollment ID");
            var retiredProfile = regular with { Id = Guid.NewGuid() };
            await Viewer(new("add", Profile: retiredProfile), restarted.Token);
            Check((await Enrollments(removal)).Machines.All(m => m.Id != added.Id) &&
                (await Enrollments(listEnrollments)).Machines.All(m => m.Id != added.Id),
                "removal clears both Enrolled Machines and New Enrollments");
            Check((await Viewer(new("list"), restarted.Token)).Profiles!.All(p => p.Id != retiredProfile.Id) &&
                (await Viewer(new("list"), restarted.Token)).Profiles!.Any(p => p.Id == again.Id),
                "removal revokes that machine's saved access and preserves unrelated profiles");
            var afterRemoval = EndpointConfig.Load(configPath);
            await Viewer(new("add", Profile: retiredProfile), restarted.Token);
            Check((await Viewer(new("list"), restarted.Token)).Profiles!.All(p => p.Id != retiredProfile.Id),
                "delayed account sync cannot resurrect a removed machine profile");
            Check(afterRemoval.Hosts.All(h => h.Id != added.Id) && afterRemoval.Hosts.Any(h => h.Id == allowed.Id) &&
                afterRemoval.AdminKey == config.AdminKey, "removal persists while preserving other machines and Nest authority");
            await Enrollments(removal);
            Check(await ForwardedStatus(restarted.Token) == HttpStatusCode.OK, "configured TLS reverse proxy can serve Nest accounts");
            using (var head = new HttpRequestMessage(HttpMethod.Head, downloadUrl))
            using (var response = await http.SendAsync(head))
                Check(response.IsSuccessStatusCode && response.Content.Headers.ContentLength == fixtureViewer.Length,
                    "published link survives restart and returns its length on HEAD");
            using (var unpublish = await Post(admin.Replace("/accounts", "/downloads"), config.AdminKey, new NestDownloadCommand("unpublish")))
                unpublish.EnsureSuccessStatusCode();
            using (var removed = await http.GetAsync(downloadUrl))
                Check(removed.StatusCode == HttpStatusCode.NotFound, "unpublishing withdraws the viewer link");
            using (var removedViewer = await http.GetAsync(relay.Replace("/relay", "/viewer/")))
                Check(removedViewer.StatusCode == HttpStatusCode.NotFound, "unpublishing also withdraws the viewer directory alias");

            string ticketFile = Path.Combine(root, "host-deployment-ticket.json");
            string relayAddress = relay.Replace("http:", "ws:");
            EndpointConfig.Update(configPath, current => current with
            {
                AllowOnly = true, Allow = current.Hosts.Where(host => !current.Deny.Contains(host.Id)).Select(host => host.Id).ToArray()
            });
            DeploymentTickets.Issue(configPath, ticketFile, relayAddress, "physical", 1, 1, null);
            var ticket = System.Text.Json.JsonSerializer.Deserialize<HostDeploymentTicket>(File.ReadAllBytes(ticketFile), Wire.Json)!;
            var machine = new HostDeploymentClaim("Domain workstation", EndpointConfig.NewKey());
            var redeemed = await Task.WhenAll(Redeem(ticket.Ticket, machine), Redeem(ticket.Ticket, machine));
            var deployed = redeemed[0]!;
            Check(deployed == redeemed[1] && EndpointConfig.Load(configPath).DeploymentPermits!.Single().Used == 1,
                "concurrent retries for the same installation use one deployment slot and identity");
            Check(await Redeem(ticket.Ticket, new HostDeploymentClaim(machine.Name, EndpointConfig.NewKey()),
                HttpStatusCode.Forbidden) is null, "the ticket device limit cannot be exceeded by reusing a machine name");
            var deploymentState = EndpointConfig.Load(configPath);
            Check(DeploymentTickets.Claim(deploymentState, ticket.Ticket, machine, deploymentState.DeploymentPermits!.Single().Expires).Endpoint is null,
                "expired tickets cannot issue or recover credentials");
            Check(deploymentState.Hosts.Single(host => host.Id == deployed.HostId).ViewerKey != deployed.Key &&
                !File.ReadAllText(configPath).Contains(ticket.Ticket, StringComparison.Ordinal) && deploymentState.Allow.Contains(deployed.HostId),
                "deployment stores a ticket digest and returns only the allowed host credential");
            await Viewer(new NestCommand("host-register", HostId: deployed.HostId, HostKind: "service", RelayUrl: relayAddress,
                Target: new BirdSeedTarget("domain-workstation.example.test", 47990, pairing.Fingerprint)), deployed.Key);
            Check((await Enrollments(listEnrollments)).Machines.Single(host => host.Id == deployed.HostId) is
                { AssignedTo.Length: 0, Registered: true, Kind: "physical" }, "the service checks in as an unassigned machine");
            await Viewer(new NestCommand("list"), ticket.Ticket, HttpStatusCode.Unauthorized);
            using (var technicianGrant = await Post(admin.Replace("/accounts", "/seeds"), config.AdminKey,
                new NestCommand("grant-access", Username: "Other-Test", HostId: deployed.HostId)))
                technicianGrant.EnsureSuccessStatusCode();
            var technician = (await Viewer(new("login", "Other-Test", "synthetic-other-password"))).Login!;
            Check((await Viewer(new("list"), technician.Token)).Profiles!.Any(p => p.Managed && p.Endpoint.Route == "local-first" &&
                p.Endpoint.Cloud.Any(e => e.HostId == deployed.HostId)),
                "a technician receives a Direct-first deployed machine only after the administrator grants access");
            DeploymentTickets.Revoke(configPath, deploymentState.DeploymentPermits!.Single().Id);
            await Redeem(ticket.Ticket, machine, HttpStatusCode.Forbidden);
            Check(EndpointConfig.Load(configPath).Hosts.Any(host => host.Id == deployed.HostId),
                "revoking a ticket closes enrollment and preserves the installed host");

            var request = new HostDeploymentClaim("Public VM", EndpointConfig.NewKey(), "vm");
            await RequestDeployment(request, HttpStatusCode.Forbidden);
            using (var configured = await Post(deployAdmin, config.AdminKey,
                new DeploymentCommand("configure", new("Fixture Nest", relayAddress, PublicEnrollment: true))))
                configured.EnsureSuccessStatusCode();
            await Task.WhenAll(RequestDeployment(request, HttpStatusCode.Accepted), RequestDeployment(request, HttpStatusCode.Accepted));
            Check(EndpointConfig.Load(configPath).Hosts.All(host => host.Name != request.Name),
                "public installer requests have no host enrollment before approval");
            using (var denied = await Post(relay.Replace("/relay", "/admin/deployments"), config.AdminKey, new DeploymentCommand("requests")))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "pending public requests are visible only through local administration");
            DeploymentRequestInfo pendingRequest;
            using (var list = await Post(deployAdmin, config.AdminKey, new DeploymentCommand("requests")))
                pendingRequest = (await list.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json))!.Requests!.Single();
            Check(pendingRequest.Code == HostDeploymentProtocol.ProofDigest(request.Proof)[..12] && pendingRequest.MachineKind == "vm",
                "a duplicate public request retains its matching device code and VM type");
            string previewId;
            using (var preview = await Post(deployAdmin, config.AdminKey, new DeploymentCommand("preview", Id: pendingRequest.Id)))
            {
                preview.EnsureSuccessStatusCode(); previewId = (await preview.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json))!.EnrollmentId!;
            }
            var provisional = await RequestDeployment(request, HttpStatusCode.OK);
            Check(provisional?.HostId == previewId && EndpointConfig.Load(configPath).Hosts.Single(h => h.Id == previewId).PreviewUntil > DateTimeOffset.UtcNow &&
                (await Enrollments(new("list", IncludeAssigned: true))).Machines.All(h => h.Id != previewId),
                "administrator preview starts an expiring connection without normal enrollment");
            await Viewer(register with { HostId = previewId, HostKind = "service" }, provisional!.Key);
            using (var denied = await Post(seedAdmin, config.AdminKey, new NestCommand("grant-access", Username: "Other-Test", HostId: previewId)))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "a preview cannot receive ordinary account grants");
            using (var previewViewer = await Post(seedAdmin, config.AdminKey, new NestCommand("admin-view-open", HostId: previewId)))
                Check(previewViewer.IsSuccessStatusCode, "local administrator can view a pending machine before approval");
            EndpointConfig.Update(configPath, existing => existing with { Hosts = existing.Hosts.Select(h => h.Id == previewId
                ? h with { PreviewUntil = DateTimeOffset.UtcNow.AddSeconds(-1) } : h).ToArray() });
            await Enrollments(new("list", IncludeAssigned: true));
            using (var expired = await Post(seedAdmin, config.AdminKey, new NestCommand("admin-view-open", HostId: previewId)))
                Check(expired.StatusCode == HttpStatusCode.Forbidden, "expired previews cannot obtain new desktop credentials");
            using (var approved = await Post(deployAdmin, config.AdminKey, new DeploymentCommand("approve", Id: pendingRequest.Id)))
                approved.EnsureSuccessStatusCode();
            var publicHost = await RequestDeployment(request, HttpStatusCode.OK);
            Check(publicHost is not null && publicHost == await RequestDeployment(request, HttpStatusCode.OK) &&
                publicHost.HostId == previewId && EndpointConfig.Load(configPath).Hosts.Single(h => h.Id == previewId).PreviewUntil is null &&
                EndpointConfig.Load(configPath).Hosts.Count(h => h.Name == request.Name) == 1,
                "approval issues one recoverable host identity to the requesting machine");
            var rejectedClaim = new HostDeploymentClaim("Rejected preview", EndpointConfig.NewKey(), "physical");
            await RequestDeployment(rejectedClaim, HttpStatusCode.Accepted);
            DeploymentRequestInfo rejectedRequest;
            using (var requests = await Post(deployAdmin, config.AdminKey, new DeploymentCommand("requests")))
                rejectedRequest = (await requests.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json))!.Requests!.Single();
            string rejectedId;
            using (var preview = await Post(deployAdmin, config.AdminKey, new DeploymentCommand("preview", Id: rejectedRequest.Id)))
                rejectedId = (await preview.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json))!.EnrollmentId!;
            using (var rejected = await Post(deployAdmin, config.AdminKey, new DeploymentCommand("reject", Id: rejectedRequest.Id))) rejected.EnsureSuccessStatusCode();
            Check(EndpointConfig.Load(configPath).Hosts.All(h => h.Id != rejectedId), "rejecting a request removes its temporary preview identity");
            await RequestDeployment(rejectedClaim, HttpStatusCode.Forbidden);
            await RequestDeployment(machine with { MachineKind = "physical" }, HttpStatusCode.Forbidden);
            using var installerFixture = new MemoryStream();
            installerFixture.Write("generic installer fixture"u8);
            Check(DeploymentEnvelope.Read(installerFixture) is null, "the generic installer contains no embedded ticket");
            DeploymentEnvelope.Append(installerFixture, "private fixture"u8);
            Check(DeploymentEnvelope.Read(installerFixture)!.AsSpan().SequenceEqual("private fixture"u8),
                "a private installer carries its enrollment ticket in the same file");

            using (var rate = await Post(deployAdmin, config.AdminKey, new DeploymentCommand("bandwidth", UploadKbps: 16_000)))
                Check((await rate.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json))?.UploadKbps == 16_000,
                    "the administrator can save an internet upload budget");
            await VerifyPortableBackup();
            using (var local = await Post(deployAdmin, config.AdminKey, new DeploymentCommand("local-only")))
                Check((await local.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json))?.LocalOnly == true,
                    "an administrator can switch Nest to Local Only");
            Check(await ForwardedStatus(restarted.Token) == HttpStatusCode.Forbidden &&
                (await Viewer(new("list"), restarted.Token)).Profiles is not null,
                "Local Only rejects forwarded requests and keeps the loopback relay");
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            string origin = NestProtocol.AccountUri(guestRelay).GetLeftPart(UriPartial.Authority);
            string pin = Path.Combine(Identity.DefaultDirectory, "UpdateTrust", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(origin)))) + ".bin";
            if (File.Exists(pin) && NestUpdateTrust.Read(guestRelay) == new NestUpdatePublisher(root).PublicKey) { File.Delete(pin); File.Delete(pin + ".lock"); }
            Directory.Delete(root, true);
        }

        async Task GuestSeeds(string seedAdmin, NestCommand issue, Enrollment host, string viewerToken)
        {
            string hostState = Path.Combine(root, "guest-seed-host");
            var identity = Identity.Create(hostState, FreePort());
            var endpoint = new CloudEndpoint("Guest test", guestRelay, host.Id, host.HostKey);
            File.WriteAllText(CloudTransport.SettingsPath(hostState),
                System.Text.Json.JsonSerializer.Serialize(new CloudHostSettings([endpoint]), Wire.Json));
            using var stop = new CancellationTokenSource();
            var hosting = new Host(hostState, IPAddress.Loopback, true, false, false).Run(stop.Token, _ => { });
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                while (true)
                {
                    if (hosting.IsCompleted) { await hosting; throw new Exception("Guest fixture host stopped."); }
                    using var status = await Post(seedAdmin.Replace("/admin/seeds", "/admin"), config.AdminKey, new AdminCommand("status"));
                    status.EnsureSuccessStatusCode();
                    var inventory = await status.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(limit.Token);
                    if (inventory.GetProperty("connections").EnumerateArray().Count(peer =>
                        peer.GetProperty("host").GetString() == host.Id && peer.GetProperty("role").GetString() == "host" &&
                        peer.GetProperty("state").GetString() == "Waiting") >= 2) break;
                    await Task.Delay(150, limit.Token);
                }
                issue = issue with { Target = new BirdSeedTarget("127.0.0.1", identity.Port, identity.Fingerprint) };
                await Viewer(issue with { Op = "codex-seed-create" }, viewerToken, HttpStatusCode.Forbidden);
                var presented = await Issue("presentation-create");
                var viewClaim = new NestCommand("seed-claim", Code: presented.Code);
                var first = (await Viewer(viewClaim)).Profiles!.Single();
                var second = (await Viewer(viewClaim)).Profiles!.Single();
                var signedIn = (await Viewer(viewClaim with { Op = "seed-redeem" }, viewerToken)).Profiles!.Single();
                Check(presented.Expires is null && first.Id == second.Id && first.Id == signedIn.Id &&
                    NestProtocol.IsPresentationKey(first.Endpoint.Token), "guests and accounts can reuse the same view-only Presentation Seed");
                using (var reloaded = new NestAccounts(Path.Combine(root, "nest.bin"), findHost: id => id == host.Id ? host : null))
                    Check(reloaded.Execute(viewClaim, null, "restart-fixture").Status == 200, "Presentation Seed survives reopening Nest storage");
                await using (var remote = await Remote.Open(first.Endpoint, limit.Token))
                {
                    var screen = await remote.Call(new Request("screenshot", Width: 320), limit.Token);
                    Check(screen.GetProperty("jpeg").GetString()?.Length > 0, "Presentation guest can view the screen");
                    foreach (string op in new[] { "control-claim", "key", "files", "clipboard-info", "clipboard-get", "clipboard-put",
                        "resume-clipboard-get", "resume-clipboard-put", "resume-file-get", "resume-file-put", "resume-read", "resume-write", "resume-finish", "resume-cancel" })
                    {
                        try { await remote.Call(new Request(op), limit.Token); throw new Exception("View-only host operation was accepted."); }
                        catch (InvalidOperationException ex) when (ex.Message == "This Presentation Seed allows viewing only.") { }
                    }
                    await Revoke(first.Id);
                    await WaitForDisconnect(remote);
                    Check((await Viewer(new("list"), viewerToken)).Profiles!.All(p => p.Id != first.Id),
                        "revocation removes Presentation profiles");
                    await Viewer(viewClaim, expected: HttpStatusCode.NotFound);
                    await Viewer(new("seed-check", HostId: host.Id, Code: first.Endpoint.Token), host.HostKey, HttpStatusCode.Forbidden);
                }

                var code = await Issue("codex-seed-create");
                string seedFile = Path.Combine(root, "codex-seed-test.txt");
                string guestFile = Path.Combine(root, "codex-guest-test.bin");
                File.WriteAllText(seedFile, code.Code);
                Check(BetterRemoteDesktop.Program.Main(["nest-seed", "--nest-url", guestRelay, "--seed-file", seedFile, "--out", guestFile]) == 0,
                    "the CLI claims a Codex Seed without a Nest session");
                var guest = PrivateNestFile.Read<Connection>(guestFile, 8192)!;
                Check(NestProtocol.IsCodexKey(guest.Token) && !File.ReadAllBytes(guestFile).AsSpan().StartsWith("{"u8),
                    "the CLI saves a Windows-protected Codex connection");
                await Viewer(new("seed-claim", Code: code.Code), expected: HttpStatusCode.NotFound);
                await using (var remote = await Remote.Open(guest, limit.Token))
                {
                    _ = await remote.Call(new Request("status"), limit.Token);
                    await Issue("codex-seed-create");
                    await Viewer(new("seed-check", HostId: host.Id, Code: guest.Token), host.HostKey, HttpStatusCode.Forbidden);
                    await WaitForDisconnect(remote);
                    Check(true, "generating a new Codex Seed disconnects the earlier claimed connection");
                }
            }
            finally { await stop.CancelAsync(); await hosting; }

            async Task<BirdSeed> Issue(string operation)
            {
                using var response = await Post(seedAdmin, config.AdminKey, issue with { Op = operation });
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<NestReply>(Wire.Json))!.Seed!;
            }

            async Task Revoke(Guid id)
            {
                using var response = await Post(seedAdmin, config.AdminKey, new NestCommand("seed-revoke", Id: id));
                response.EnsureSuccessStatusCode();
            }

            async Task WaitForDisconnect(Remote remote)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                while (true)
                {
                    try { await remote.Call(new Request("status"), deadline.Token); }
                    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { return; }
                    await Task.Delay(150, deadline.Token);
                }
            }
        }

        async Task<NestReply> Viewer(NestCommand command, string? token = null, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var response = await Post(relay, token, command);
            if (response.StatusCode != expected)
                throw new InvalidOperationException($"{command.Op} returned {(int)response.StatusCode}, expected {(int)expected}.");
            return (await response.Content.ReadFromJsonAsync<NestReply>(Wire.Json))!;
        }
        async Task<NestAdminReply> Admin(string op, string? user = null)
        {
            using var response = await Post(admin, config.AdminKey, new NestAdminCommand(op, user));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<NestAdminReply>(Wire.Json))!;
        }
        async Task<NestEnrollmentReply> Enrollments(NestEnrollmentCommand command)
        {
            using var response = await Post(enrollmentAdmin, config.AdminKey, command);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<NestEnrollmentReply>(Wire.Json))!;
        }
        async Task<HttpResponseMessage> Post<T>(string url, string? token, T body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body, options: Wire.Json) };
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await http.SendAsync(request);
        }
        async Task ViewerMetadataReports(NestCommand originalReport, Enrollment host, string accountToken)
        {
            var viewers = Enumerable.Range(0, 64).Select(i => new ConnectedViewer(Guid.NewGuid().ToString("N"),
                new string('\u754c', 80), true, i == 0, "codex", Guid.NewGuid().ToString(), new string('\u7248', 128), "android")).ToArray();
            var large = originalReport with { Report = originalReport.Report! with { Viewers = viewers, Controller = viewers[0],
                Activity = new(viewers[1], DateTimeOffset.UtcNow, true) } };
            int size = JsonSerializer.SerializeToUtf8Bytes(large, Wire.Json).Length;
            Check(size > 32768 && size < NestProtocol.MaxHostReportBytes && large.Report!.Valid(), "64 valid escaped viewer versions exercise the real HTTP body boundary");
            async Task<HttpStatusCode> Report(NestCommand body, string? token, string? header, bool duplicate = false)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, relay) { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, Wire.Json)) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                request.Headers.ExpectContinue = true;
                if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (header is not null) request.Headers.Add(NestProtocol.HostReportHeader, duplicate ? new[] { header, header } : [header]);
                using var response = await http.SendAsync(request); return response.StatusCode;
            }
            Check(await Report(large, host.HostKey, null) == HttpStatusCode.RequestEntityTooLarge, "ordinary host requests retain the small default body limit");
            Check(await Report(large, null, host.Id) == HttpStatusCode.Forbidden && await Report(large, accountToken, host.Id) == HttpStatusCode.Forbidden,
                "anonymous and account tokens cannot request the host report allowance");
            Check(await Report(large, banned.HostKey, banned.Id) == HttpStatusCode.Forbidden && await Report(large, host.HostKey, host.Id, duplicate: true) == HttpStatusCode.Forbidden,
                "blocked enrollment and ambiguous header cannot request the allowance");
            Check(await Report(large with { Op = "list" }, host.HostKey, host.Id) == HttpStatusCode.BadRequest &&
                await Report(large with { HostId = banned.Id }, host.HostKey, host.Id) == HttpStatusCode.BadRequest,
                "authenticated allowance is restricted to the declared host registration");
            Check(await Report(large, host.HostKey, host.Id) == HttpStatusCode.OK, "64 viewer report passes real HTTP with the authenticated bounded allowance");
            var inventory = (await Enrollments(new("list", IncludeAssigned: true))).Machines.Single(h => h.Id == host.Id).Report!;
            Check(inventory.Viewers!.SequenceEqual(viewers) && inventory.Controller == viewers[0] && inventory.Activity!.Actor == viewers[1],
                "Nest enrollment inventory retains every version and platform without borrowing a host build");
            var oversized = large with { Report = large.Report! with { Build = new string('x', NestProtocol.MaxHostReportBytes) } };
            Check(await Report(oversized, host.HostKey, host.Id) == HttpStatusCode.RequestEntityTooLarge, "authenticated host report remains bounded");
            await Viewer(originalReport, host.HostKey);
        }
        async Task<CloudEndpoint?> Redeem(string ticket, HostDeploymentClaim claim, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, relay) { Content = JsonContent.Create(claim, options: Wire.Json) };
            request.Headers.Authorization = new AuthenticationHeaderValue(HostDeploymentProtocol.Scheme, ticket);
            using var response = await http.SendAsync(request);
            Check(response.StatusCode == expected, "deployment claim returns the expected status");
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<CloudEndpoint>(Wire.Json) : null;
        }
        async Task<CloudEndpoint?> RequestDeployment(HostDeploymentClaim claim, HttpStatusCode expected)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, relay) { Content = JsonContent.Create(claim, options: Wire.Json) };
            request.Headers.Authorization = new AuthenticationHeaderValue(HostDeploymentProtocol.RequestScheme);
            using var response = await http.SendAsync(request);
            Check(response.StatusCode == expected, "public enrollment request returns the expected status");
            return response.StatusCode == HttpStatusCode.OK
                ? await response.Content.ReadFromJsonAsync<CloudEndpoint>(Wire.Json) : null;
        }
        async Task VerifyPortableBackup()
        {
            string exportPath = admin.Replace("/accounts", "/backup/export");
            const string passphrase = "synthetic backup passphrase";
            using (var response = await BackupRequest(relay.Replace("/relay", "/admin/backup/export"), config.AdminKey, passphrase))
                Check(response.StatusCode == HttpStatusCode.Forbidden, "backup export requires the loopback admin listener");
            byte[] bytes;
            using (var response = await BackupRequest(exportPath, config.AdminKey, passphrase))
            {
                response.EnsureSuccessStatusCode();
                bytes = await response.Content.ReadAsByteArrayAsync();
            }
            Check(bytes.AsSpan().StartsWith("BRDNBK01"u8) && bytes.AsSpan().IndexOf("Owner-Test"u8) < 0,
                "a portable backup encrypts account data");
            string settingsUrl = admin.Replace("/accounts", "/backup/settings"), nowUrl = admin.Replace("/accounts", "/backup/run-now");
            using (var publicSettings = await Post(relay.Replace("/relay", "/admin/backup/settings"), config.AdminKey, new NestBackupSettingsCommand("status")))
                Check(publicSettings.StatusCode == HttpStatusCode.Forbidden, "backup schedule settings are unavailable on the public listener");
            string accountToken = (await Viewer(new("login", "Collaboration-A", "synthetic-collaboration-password"))).Login!.Token;
            using (var unauthorizedSettings = await Post(settingsUrl, accountToken, new NestBackupSettingsCommand("status")))
                Check(unauthorizedSettings.StatusCode == HttpStatusCode.Forbidden, "a Viewer login cannot read or change local backup settings");
            using (var settingsResponse = await Post(settingsUrl, config.AdminKey, new NestBackupSettingsCommand("save", true, Path.Combine(root, "scheduled-backups"), Passphrase: passphrase)))
            {
                settingsResponse.EnsureSuccessStatusCode();
                var settings = (await settingsResponse.Content.ReadFromJsonAsync<NestBackupSettings>(Wire.Json))!;
                Check(settings is { Enabled: true, Hour: 2, Keep: 14, HasPassphrase: true }, "Nest saves the selected 2 AM / 14-backup schedule without returning the passphrase");
            }
            using (var started = await Post(nowUrl, config.AdminKey, new NestBackupSettingsCommand("run-now")))
                Check(started.StatusCode == HttpStatusCode.Accepted, "Back up now starts without holding the settings UI request open");
            NestBackupSettings scheduled;
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                do
                {
                    await Task.Delay(100, deadline.Token);
                    using var status = await Post(settingsUrl, config.AdminKey, new NestBackupSettingsCommand("status"));
                    status.EnsureSuccessStatusCode(); scheduled = (await status.Content.ReadFromJsonAsync<NestBackupSettings>(Wire.Json))!;
                } while (scheduled.Running);
            }
            Check(scheduled.LastSuccess is not null && scheduled.LastError is null && File.Exists(scheduled.LastFile), "scheduled exporter produces a completed local encrypted backup");
            bytes = File.ReadAllBytes(scheduled.LastFile!);
            string target = Path.Combine(root, "restore");
            Identity.ProtectDirectory(target);
            string targetPath = Path.Combine(target, "endpoint.json");
            var fresh = new EndpointConfig(EndpointConfig.NewKey(), [], [], []);
            fresh.Save(targetPath);
            int targetRelay = FreePort(), targetAdmin = FreePort();
            var receiver = new RelayServer(targetPath).Create("127.0.0.1", targetRelay, targetAdmin,
                viewerDownloadPath: viewerPath, hostDownloadPath: hostPath, setupDownloadPath: setupPath);
            try
            {
                await receiver.StartAsync();
                string url = $"http://127.0.0.1:{targetAdmin}/admin/backup/import";
                using (var wrong = await BackupRequest(url, fresh.AdminKey, "synthetic wrong passphrase", bytes))
                    Check(wrong.StatusCode == HttpStatusCode.BadRequest, "backup import rejects the wrong passphrase");
                using (var staged = await BackupRequest(url, fresh.AdminKey, passphrase, bytes))
                    Check(staged.StatusCode == HttpStatusCode.Accepted && EndpointConfig.Load(targetPath).Hosts.Length == 0,
                        "restore is staged before the service restart");
            }
            finally { await receiver.StopAsync(); await receiver.DisposeAsync(); }
            NestBackup.ApplyPending(targetPath);
            var restored = EndpointConfig.Load(targetPath);
            Check(new NestUpdatePublisher(target).PublicKey == new NestUpdatePublisher(root).PublicKey,
                "encrypted Nest backup preserves update signing trust on restore");
            using var restoredAccounts = new NestAccounts(Path.Combine(target, "nest.bin"));
            Check(restored.AdminKey == fresh.AdminKey && restored.Hosts.Length == EndpointConfig.Load(configPath).Hosts.Length &&
                restored.UploadBudgetKbps == 16_000 &&
                restoredAccounts.Execute(new("login", "Owner-Test", "synthetic-new-password"), null, "restore test").Status == 200,
                "restore re-encrypts accounts and keeps the new Nest administration identity");
            var restoredLogin = restoredAccounts.Execute(new("login", "Collaboration-A", "synthetic-collaboration-password"), null, "restore test").Reply.Login!;
            var restoredDirectory = restoredAccounts.Execute(new("collaboration", Collaboration: new("directory", Projects: ["integration"])), restoredLogin.Token, "restore test");
            Check(restoredDirectory.Reply.Collaboration?.Agents is { Length: 4 } restoredAgents &&
                restoredAgents.All(a => !a.Online) && restoredAgents.Any(a => a.Name == "HTTP Alice") &&
                restoredAgents.Any(a => a.Name == "HTTP Bob") && restoredAgents.Any(a => a.Name == "Nest bridge fixture") &&
                restoredAgents.Any(a => a.Name == "Inbox alert fixture"),
                "portable Nest backup restores collaboration users and agents offline");
            Guid restoredAgent = restoredDirectory.Reply.Collaboration!.Agents!.Single(a => a.Name == "HTTP Alice").Id;
            var restoredJob = restoredAccounts.Execute(new("collaboration", Collaboration: new("job-read", restoredAgent, JobTag: "BIRD-HTTP-001")), restoredLogin.Token, "restore job");
            Check(restoredJob.Reply.Collaboration?.Jobs is [{ Tag: "BIRD-HTTP-001", Details.References.Length: 1 }],
                "scheduled encrypted backup restores job tags, participants and GitHub references on a new Nest");

            async Task<HttpResponseMessage> BackupRequest(string url, string adminKey, string phrase, byte[]? data = null)
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(data ?? []) };
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
                message.Headers.Add(NestBackup.PassphraseHeader, Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(phrase)));
                return await http.SendAsync(message);
            }
        }
        async Task<HttpStatusCode> ForwardedStatus(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, relay)
            { Content = JsonContent.Create(new NestCommand("list"), options: Wire.Json) };
            request.Headers.Host = "nest.example.test";
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("X-Forwarded-For", "192.0.2.18");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }
    }

    private static void TestRoutingMigration(string root)
    {
        string file = Path.Combine(root, "routing-migration.bin");
        var endpoint = new Connection("192.0.2.42", 47990, new string('A', 64), "synthetic-route-key") { Route = "cloud" };
        var managed = new NestProfile(Guid.NewGuid(), "LAN host", endpoint, 1, true, "desktop");
        var explicitCloud = managed with { Id = Guid.NewGuid(), Managed = false };
        var loopback = managed with { Id = Guid.NewGuid(), Endpoint = endpoint with { Host = "127.0.0.1" } };
        var old = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            format = 2,
            accounts = new[] { new { username = "fixture", salt = new byte[32], hash = new byte[32], banned = false,
                mustChange = false, profiles = new[] { managed, explicitCloud, loopback }, removed = Array.Empty<Guid>() } }
        }, Wire.Json);
        NestAccounts.RestoreBackup(file, old);
        using (var migrated = new NestAccounts(file))
        {
            var backup = migrated.Backup();
            var profiles = backup.GetProperty("accounts")[0].GetProperty("profiles")
                .Deserialize<NestProfile[]>(Wire.Json)!;
            Check(profiles[0].Endpoint.Route == "local-first" && profiles[0].Version == 2 &&
                profiles[1].Endpoint.Route == "cloud" && profiles[2].Endpoint.Route == "cloud",
                "legacy managed LAN grants migrate once without changing imported or loopback routes");
            var document = System.Text.Json.Nodes.JsonNode.Parse(backup.GetRawText())!;
            document["accounts"]![0]!["profiles"]![0]!["endpoint"]!["route"] = "cloud";
            NestAccounts.RestoreBackup(file, System.Text.Json.JsonSerializer.SerializeToElement(document, Wire.Json));
        }
        using (var reopened = new NestAccounts(file))
        {
            var backup = reopened.Backup();
            Check(backup.GetProperty("accounts")[0].GetProperty("profiles")[0]
                .GetProperty("endpoint").GetProperty("route").GetString() == "cloud",
                "a later explicit cloud choice survives a Nest restart");
            var v1Trapped = System.Text.Json.Nodes.JsonNode.Parse(backup.GetRawText())!;
            v1Trapped["routingDefaultsVersion"] = 1;
            NestAccounts.RestoreBackup(file, System.Text.Json.JsonSerializer.SerializeToElement(v1Trapped, Wire.Json));
        }
        using var upgradedV2 = new NestAccounts(file);
        Check(upgradedV2.Backup().GetProperty("accounts")[0].GetProperty("profiles")[0]
            .GetProperty("endpoint").GetProperty("route").GetString() == "local-first",
            "v1 managed LAN grants trapped on cloud upgrade once to local-first on v2");
    }

    private static void TestRateLimitingAndLockout(string root)
    {
        var bounded = new BoundedPartitionedRateLimiter(5, TimeSpan.FromMinutes(1), maxEntries: 64);
        for (int i = 0; i < 20_000; i++)
        {
            using (bounded.AttemptAcquire($"198.51.{i >> 8}.{i & 0xFF}")) { }
        }
        Check(bounded.EntryCount <= 64, $"BoundedPartitionedRateLimiter caps memory under 20k distinct keys ({bounded.EntryCount} <= 64)");

        using var accounts = new NestAccounts(Path.Combine(root, "ratelimit-lockout.bin"));
        var created = accounts.Admin(new("create", "lockout-user", "User"));
        var tempLogin = accounts.Execute(new("login", "lockout-user", created.TemporaryPassword!), null, "127.0.0.1");
        Check(tempLogin.Status == 200, "temporary login succeeds for lockout test account");
        var changed = accounts.Execute(new("password", Password: "synthetic-lockout-pass"), tempLogin.Reply.Login!.Token, "127.0.0.1");
        Check(changed.Status == 200, "password update succeeds for lockout test account");

        // 1. IPv6 /64 IID rotation shares one rate-limit bucket (12/min).
        for (int i = 1; i <= 12; i++)
        {
            var r = accounts.Execute(new("login", "nonexistent-user", "synthetic-wrong-pass"), null, $"2001:db8:1:2::{i:x}");
            Check(r.Status == 401, $"IPv6 /64 attempt {i} returns 401 before bucket exhaustion");
        }
        var ipv6Blocked = accounts.Execute(new("login", "nonexistent-user", "synthetic-wrong-pass"), null, "2001:db8:1:2::dead:beef");
        Check(ipv6Blocked.Status == 429, "IPv6 /64 IID rotation shares rate-limit bucket and hits 429");

        // 2. 5 distinct IPs exhausting per-source limits do NOT globally lock out a 6th legitimate IP.
        for (int ip = 1; ip <= 5; ip++)
        {
            for (int attempt = 0; attempt < 12; attempt++)
                _ = accounts.Execute(new("login", "nonexistent-user", "synthetic-wrong-pass"), null, $"198.51.100.{ip}");
        }
        var sixthIpOk = accounts.Execute(new("login", "lockout-user", "synthetic-lockout-pass"), null, "198.51.100.6");
        Check(sixthIpOk.Status == 200, "5 exhausted source IPs do not lock out a 6th legitimate IP");

        // 3. Per-account lockout triggers after 5 failed attempts across distinct IPs and clears on admin reset.
        for (int i = 0; i < 5; i++)
        {
            var fail = accounts.Execute(new("login", "lockout-user", "synthetic-wrong-pass"), null, $"198.51.100.{20 + i}");
            Check(fail.Status == 401, $"failed login {i + 1}/5 returns 401");
        }
        var locked = accounts.Execute(new("login", "lockout-user", "synthetic-lockout-pass"), null, "198.51.100.30");
        Check(locked.Status == 429, "per-account lockout blocks even the right password from a fresh IP");

        var reset = accounts.Admin(new("reset", "lockout-user"));
        var afterReset = accounts.Execute(new("login", "lockout-user", reset.TemporaryPassword!), null, "198.51.100.31");
        Check(afterReset.Status == 200, "admin reset clears per-account lockout");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
