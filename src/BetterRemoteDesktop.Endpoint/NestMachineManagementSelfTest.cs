using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestMachineManagementSelfTest
{
    internal static async Task Run()
    {
        int checks = 0;
        void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }
        string root = Path.Combine(Path.GetTempPath(), "bird-management-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        string configPath = Path.Combine(root, "endpoint.json"), accountPath = Path.Combine(root, "nest.bin");
        var host = new Enrollment("management-host", "Approved machine", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical",
            "ws://127.0.0.1:1/relay", DateTimeOffset.UtcNow);
        var blocked = host with { Id = "blocked-host", Name = "Blocked machine", HostKey = EndpointConfig.NewKey(), ViewerKey = EndpointConfig.NewKey() };
        var config = new EndpointConfig(EndpointConfig.NewKey(), [host, blocked], [], [blocked.Id])
        { DeploymentSettings = NestDeploymentSettings.FromAddress("Fixture", "ws://127.0.0.1:1/relay") with { PublicEnrollment = true } };
        config.Save(configPath);
        bool failProjection = false;
        NestAccounts Open() => new(accountPath,
            findHost: id => EndpointConfig.Load(configPath).Hosts.FirstOrDefault(value => value.Id == id && RelayServer.Permitted(EndpointConfig.Load(configPath), value.Id)),
            inventory: () => EndpointConfig.Load(configPath).Hosts, online: _ => failProjection ? throw new IOException("Fixture response projection failure.") : false,
            endpointConfigPath: configPath);
        string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        string adminToken, userToken, codexToken;
        string revisionBeforeRestart;
        using (var accounts = Open())
        {
            NestLogin Register(string name) => accounts.Execute(new("register", name, "synthetic-management-password"), null, "fixture").Reply.Login!;
            var admin = Register("management-admin"); adminToken = admin.Token; accounts.Admin(new("role", admin.Username, "Admin"));
            var user = Register("management-user"); userToken = user.Token;
            var codex = Register("management-codex"); codexToken = codex.Token; accounts.Admin(new("role", codex.Username, "Codex"));
            var mustChange = Register("management-reset"); accounts.Admin(new("role", mustChange.Username, "Admin"));
            string temporary = accounts.Admin(new("reset", mustChange.Username)).TemporaryPassword!;
            string temporaryToken = accounts.Execute(new("login", mustChange.Username, temporary), null, "fixture").Reply.Login!.Token;
            NestReply Api(NestMachineManagementCommand command, string? token, int expected = 200)
            {
                var result = accounts.Execute(new("machine-management", MachineManagement: command), token, "fixture");
                Check(result.Status == expected, command.Op + " enforces expected authorization/state (" + expected + ")");
                return result.Reply;
            }
            NestMachineManagementCard Card(string id = "management-host") => Api(new("card", HostId: id), adminToken).MachineManagement!.Card!;
            Api(new("read"), null, 401); Api(new("read"), userToken, 403); Api(new("read"), codexToken, 403); Api(new("read"), temporaryToken, 403);
            string savedAccounts = Hash(accountPath), savedConfig = Hash(configPath);
            var read = Api(new("read"), adminToken).MachineManagement!;
            Check(read.Machines.Length == 2 && read.Machines.All(machine => machine.Users.Length == 0) && read.Requests.Length == 0 &&
                Hash(accountPath) == savedAccounts && Hash(configPath) == savedConfig, "management reads preserve stores and emit bounded machine summaries");
            var card = Card();
            Check(!card.Registered && !card.CanGrant && card.Users.Any(value => value.Username == admin.Username && value.Inherited && !value.Removable),
                "approved machines expose inherited Admin access and await an actual Host check-in before grants");
            Api(new("user-add", host.Id, Username: user.Username, ExpectedRevision: card.Revision), adminToken, 409);
            var target = new BirdSeedTarget("127.0.0.1", 47990, new string('D', 64));
            Check(accounts.Execute(new("host-register", HostId: host.Id, Target: target, HostKind: "service", RelayUrl: host.RelayUrl), host.HostKey, "fixture").Status == 200,
                "fixture explicitly checks in the selected Host");
            card = Card();
            Api(new("user-add", host.Id, Username: user.Username), adminToken, 400);
            Api(new("user-add", host.Id, Username: user.Username, ExpectedRevision: new string('0', 64)), adminToken, 409);
            var granted = Api(new("user-add", host.Id, Username: user.Username, ExpectedRevision: card.Revision), adminToken).MachineManagement!.Card!;
            Check(granted.Users.Single(value => value.Username == user.Username) is { Inherited: false, Removable: true, Effective: true },
                "remote grant uses existing managed account access semantics");
            var profile = accounts.Execute(new("list"), userToken, "fixture").Reply.Profiles!.Single();
            Check(accounts.SeedGrant(host.Id, profile.Endpoint.Token) == profile.Id, "new direct access is a real existing managed grant");
            Api(new("user-remove", host.Id, Username: admin.Username, ExpectedRevision: granted.Revision), adminToken, 409);
            var removed = Api(new("user-remove", host.Id, Username: user.Username, ExpectedRevision: granted.Revision), adminToken);
            Check(removed.MachineManagement!.RevokedGrants.SequenceEqual([profile.Id]) && accounts.SeedGrant(host.Id, profile.Endpoint.Token) is null &&
                accounts.Execute(new("list"), userToken, "fixture").Reply.Profiles!.Length == 0, "removal atomically revokes the selected account's managed routes");
            var absent = Card();
            var initialEmptyRevision = absent.Revision;
            Check(accounts.GrantAccess(new("grant-access", HostId: host.Id, Username: user.Username)).Item1 == 200, "legacy administrator path can grant access");
            Check(accounts.RevokeAccountMachine(new("account-machine-revoke", HostId: host.Id, Username: user.Username)).Status == 200,
                "legacy administrator path can remove access");
            Check(Card().Users.Select(value => value.Username).SequenceEqual(absent.Users.Select(value => value.Username)), "ABA fixture restores the same visible user set");
            Api(new("user-add", host.Id, Username: user.Username, ExpectedRevision: initialEmptyRevision), adminToken, 409);
            card = Card();
            var race = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
                accounts.Execute(new("machine-management", MachineManagement: new("user-add", host.Id, Username: user.Username, ExpectedRevision: card.Revision)), adminToken, "fixture").Status)));
            Check(race.Order().SequenceEqual([200, 409]), "two concurrent mutations using one card revision permit exactly one state change");
            card = Card();
            var effects = new List<NestMachineManagementReply>();
            int proofCalls = 0;
            var tv = new NestAndroidTvInstall((_, _, _, _) => throw new InvalidOperationException("Unexpected TV install."), CancellationToken.None);
            var context = new DefaultHttpContext(); context.Request.Scheme = "https"; context.Request.Host = new("nest.fixture.invalid");
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.7"); context.Request.ContentType = "application/json";
            context.Request.Headers.Authorization = "Bearer " + adminToken;
            context.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new NestCommand("machine-management",
                MachineManagement: new("user-remove", host.Id, Username: user.Username, ExpectedRevision: card.Revision)), Wire.Json));
            context.Response.Body = new MemoryStream();
            await NestHttp.Viewer(context, accounts, _ => { proofCalls++; return ""; }, tv, effects.Add);
            string wire = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
            Check(context.Response.StatusCode == 200 && effects is [{ RevokedGrants.Length: 1 }] && proofCalls == 0,
                "authenticated HTTPS management forwards only committed revoked links for post-store disconnection");
            Check(!wire.Contains("revokedGrants") && !wire.Contains("configurationChanged") && !wire.Contains(host.HostKey) &&
                !wire.Contains(host.ViewerKey) && !wire.Contains(target.Fingerprint), "management DTOs exclude server effects, connection keys and target fingerprints");
            card = Card();
            Api(new("user-add", host.Id, Username: user.Username, ExpectedRevision: card.Revision), adminToken);
            card = Card();
            context = new DefaultHttpContext(); context.Request.Scheme = "https"; context.Request.Host = new("nest.fixture.invalid");
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.7"); context.Request.ContentType = "application/json";
            context.Request.Headers.Authorization = "Bearer " + adminToken;
            context.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new NestCommand("machine-management",
                MachineManagement: new("user-remove", host.Id, Username: user.Username, ExpectedRevision: card.Revision)), Wire.Json));
            context.Response.Body = new MemoryStream(); effects.Clear();
            failProjection = true;
            try { await NestHttp.Viewer(context, accounts, _ => "", tv, effects.Add); }
            finally { failProjection = false; }
            Check(context.Response.StatusCode == 503 && effects is [{ RevokedGrants.Length: 1 }] &&
                accounts.Execute(new("list"), userToken, "fixture").Reply.Profiles!.Length == 0,
                "a post-commit response failure remains uncertain and still closes the committed revoked grant");
            var legacyProfile = new NestProfile(Guid.NewGuid(), "Legacy route",
                new("127.0.0.1", 47990, target.Fingerprint, host.ViewerKey)
                { Cloud = [new("Fixture", host.RelayUrl!, host.Id, host.ViewerKey)] });
            Check(accounts.Execute(new("add", Profile: legacyProfile), userToken, "fixture").Status == 200 &&
                Card().Users.Single(value => value.Username == user.Username).AccessKind == "legacy",
                "a shared pairing profile is explicitly classified as legacy access");
            card = Card();
            Api(new("user-add", host.Id, Username: user.Username, ExpectedRevision: card.Revision), adminToken, 409);
            Check(accounts.Execute(new("list"), userToken, "fixture").Reply.Profiles!.Length == 1,
                "adding an already assigned legacy account cannot silently create a managed grant");
            Api(new("user-remove", host.Id, Username: user.Username, ExpectedRevision: card.Revision), adminToken);
            Check(EndpointConfig.Load(configPath).Hosts.Single(value => value.Id == host.Id).ViewerKey == host.ViewerKey &&
                accounts.Execute(new("list"), userToken, "fixture").Reply.Profiles!.Length == 0,
                "legacy removal deletes the saved Nest assignment while preserving the shared pairing key");
            var unknown = Guid.NewGuid().ToString("N");
            Api(new("approve", RequestId: unknown, ExpectedRevision: card.Revision), adminToken, 409);
            DeploymentRequest Pending(string name)
            {
                var claim = new HostDeploymentClaim(name, EndpointConfig.NewKey(), "physical");
                EndpointConfig.Update(configPath, current => DeploymentTickets.Request(current, claim, "fixture-source", DateTimeOffset.UtcNow).Config);
                return EndpointConfig.Load(configPath).DeploymentRequests!.Single(request => request.Name == name);
            }
            var pending = Pending("Pending fixture");
            var selected = Api(new("read"), adminToken).MachineManagement!.Requests.Single(request => request.Id == pending.Id);
            EndpointConfig.Update(configPath, current => current with
            { DeploymentRequests = current.DeploymentRequests!.Select(request => request.Id == pending.Id ? request with { Name = "Changed fixture" } : request).ToArray() });
            Api(new("approve", RequestId: pending.Id, ExpectedRevision: selected.Revision), adminToken, 409);
            selected = Api(new("read"), adminToken).MachineManagement!.Requests.Single(request => request.Id == pending.Id);
            Api(new("deny", RequestId: pending.Id, ExpectedRevision: selected.Revision), adminToken);
            Check(!Api(new("read"), adminToken).MachineManagement!.Requests.Any(request => request.Id == pending.Id), "denial removes only the selected pending request from management");
            var approval = Pending("Approved new fixture");
            selected = Api(new("read"), adminToken).MachineManagement!.Requests.Single(request => request.Id == approval.Id);
            var approved = Api(new("approve", RequestId: approval.Id, ExpectedRevision: selected.Revision), adminToken).MachineManagement!;
            Check(approved.ConfigurationChanged && approved.Card is { Registered: false, CanGrant: false } &&
                approved.Card.Users.All(value => value.Inherited), "approval enrolls exactly the reviewed request without granting users or fabricating a Host check-in");
            Api(new("approve", RequestId: approval.Id, ExpectedRevision: selected.Revision), adminToken, 409);
            var previewRequest = Pending("Preview fixture");
            var preview = host with { Id = "preview-fixture", Name = "Reviewed preview", HostKey = EndpointConfig.NewKey(), ViewerKey = EndpointConfig.NewKey(), PreviewUntil = DateTimeOffset.UtcNow.AddMinutes(10) };
            EndpointConfig.Update(configPath, current => current with { Hosts = [.. current.Hosts, preview],
                DeploymentRequests = current.DeploymentRequests!.Select(request => request.Id == previewRequest.Id ? request with { PreviewHostId = preview.Id } : request).ToArray() });
            selected = Api(new("read"), adminToken).MachineManagement!.Requests.Single(request => request.Id == previewRequest.Id);
            Check(selected.Name == preview.Name, "pending review displays the actual preview enrollment that approval would promote");
            EndpointConfig.Update(configPath, current => current with { Hosts = current.Hosts.Select(value => value.Id == preview.Id ? value with { ViewerKey = EndpointConfig.NewKey() } : value).ToArray() });
            Api(new("approve", RequestId: previewRequest.Id, ExpectedRevision: selected.Revision), adminToken, 409);
            var blockedCard = Card(blocked.Id);
            Api(new("user-add", blocked.Id, Username: user.Username, ExpectedRevision: blockedCard.Revision), adminToken, 403);
            card = Card();
            accounts.Admin(new("role", admin.Username, "User"));
            Api(new("read"), adminToken, 403);
            accounts.Admin(new("role", admin.Username, "Admin"));
            Api(new("user-add", host.Id, Username: user.Username, ExpectedRevision: card.Revision), adminToken, 409);
            revisionBeforeRestart = Card().Revision;
        }
        using (var accounts = Open())
        {
            var stale = accounts.Execute(new("machine-management", MachineManagement: new("user-add", host.Id, Username: "management-user",
                ExpectedRevision: revisionBeforeRestart)), adminToken, "fixture");
            Check(stale.Status == 409, "a process restart invalidates previously displayed card revisions");
            accounts.Execute(new("logout"), adminToken, "fixture");
            Check(accounts.Execute(new("machine-management", MachineManagement: new("read")), adminToken, "fixture").Status == 401,
                "logged-out sessions cannot use machine management");
        }
        Console.WriteLine($"Watcher machine management server checks passed: {checks}.");
    }
}
