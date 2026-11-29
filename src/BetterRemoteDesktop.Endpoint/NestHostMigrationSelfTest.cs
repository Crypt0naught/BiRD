using System.Text.Json.Nodes;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestHostMigrationSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-host-migration-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        int checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
            checks++; Console.WriteLine("PASS " + message);
        }
        try
        {
            string path = Path.Combine(root, "nest.bin");
            var host = new Enrollment("fixture-host", "Fixture", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", "ws://127.0.0.1:1/relay");
            var target = new BirdSeedTarget("192.0.2.44", 47990, new string('A', 64));
            bool allowed = true;
            using var accounts = new NestAccounts(path, findHost: id => allowed && id == host.Id ? host : null, inventory: () => [host], online: _ => true);
            var admin = accounts.Execute(new("register", "fixture-admin", "synthetic-admin-password"), null, "fixture").Reply.Login!;
            var user = accounts.Execute(new("register", "fixture-user", "synthetic-user-password"), null, "fixture").Reply.Login!;
            accounts.Admin(new("role", admin.Username, "Admin"));
            Check(accounts.Execute(new("host-register", HostId: host.Id, Target: target, HostKind: "desktop"), host.HostKey, "fixture").Status == 200, "legacy desktop registration exists");
            Check(accounts.GrantAccess(new("grant-access", Username: user.Username, HostId: host.Id)).Item1 == 200, "existing user has a managed grant");
            var command = new NestCommand("host-promote-service", HostId: host.Id, Target: target);
            var report = new NestHostReport("", "Fixture", "1.0.29+fixture", "fixture-build", [], [], null);
            var serviceReport = new NestCommand("host-register", HostId: host.Id, Target: target, HostKind: "service", Report: report);
            Check(accounts.Execute(serviceReport, host.HostKey, "fixture").Status == 409, "ordinary service report cannot silently replace a desktop enrollment");
            Check(accounts.Execute(command, null, "fixture").Status == 401 && accounts.Execute(command, user.Token, "fixture").Status == 400 && accounts.Execute(command, admin.Token, "fixture").Status == 400,
                "account API exposes no promotion operation even to a logged-in Admin");
            byte[] unchanged = File.ReadAllBytes(path);
            foreach (var invalid in new[] { command with { HostId = "missing" }, command with { Target = null },
                command with { Target = target with { Host = "192.0.2.45" } }, command with { Target = target with { Port = 47991 } },
                command with { Target = target with { Fingerprint = new string('B', 64) } } })
                Check(accounts.PromoteServiceHost(invalid).Status is 403 or 409 && unchanged.SequenceEqual(File.ReadAllBytes(path)), "missing or stale exact identity is refused without a storage write");
            allowed = false;
            Check(accounts.PromoteServiceHost(command).Status == 403 && unchanged.SequenceEqual(File.ReadAllBytes(path)), "blocked enrollment cannot migrate");
            allowed = true;
            var before = JsonNode.Parse(accounts.Backup().GetRawText())!;
            Check(accounts.PromoteServiceHost(command).Status == 200, "local administrator explicitly promotes the same desktop identity");
            var expected = before.DeepClone();
            expected["registeredHosts"]!.AsArray().Single()!["kind"] = "service";
            Check(JsonNode.DeepEquals(expected, JsonNode.Parse(accounts.Backup().GetRawText())), "only the registration kind changes; targets, relay, grants, roles and profiles are preserved");
            Check(accounts.Execute(new("list"), user.Token, "fixture").Status == 200 && accounts.Execute(new("list"), admin.Token, "fixture").Status == 200,
                "existing user and administrator sessions remain valid");
            byte[] promoted = File.ReadAllBytes(path);
            Check(accounts.PromoteServiceHost(command).Status == 200 && promoted.SequenceEqual(File.ReadAllBytes(path)), "an exact repeated promotion is idempotent without rewriting storage");
            Check(accounts.Execute(serviceReport, host.HostKey, "fixture").Status == 200 && accounts.Execute(new("admin-machines"), admin.Token, "fixture").Reply.Inventory!.Single().HostVersion == report.Version,
                "real service reports now populate the Host version in authorized inventory");
            Check(accounts.Execute(serviceReport with { HostKind = "desktop" }, host.HostKey, "fixture").Status == 409, "ordinary reports cannot downgrade the service registration");
            Check(accounts.Execute(serviceReport with { Target = target with { Fingerprint = new string('B', 64) } }, host.HostKey, "fixture").Status == 200, "a different certificate remains pending normal approval");
            byte[] pending = File.ReadAllBytes(path);
            Check(accounts.PromoteServiceHost(command).Status == 409 && pending.SequenceEqual(File.ReadAllBytes(path)), "promotion cannot approve or discard a pending certificate");
            Console.WriteLine($"Nest Host migration tests passed: {checks}; synthetic protected state only.");
        }
        finally
        {
            var directory = new DirectoryInfo(root);
            if (directory.Parent!.FullName != Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar) || !directory.Name.StartsWith("bird-host-migration-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected fixture cleanup path.");
            directory.Delete(recursive: true);
        }
    }
}
