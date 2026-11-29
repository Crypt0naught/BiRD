using System.Security.Cryptography;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestDeviceLoginSelfTest
{
    internal static void Run()
    {
        int count = 0;
        void Check(bool ok, string text) { if (!ok) throw new Exception(text); count++; Console.WriteLine("PASS " + text); }
        void Reject(Action action, int status, string text)
        { bool rejected = false; try { action(); } catch (DeviceLoginRejected ex) { rejected = ex.Status == status; } Check(rejected, text); }
        var now = DateTimeOffset.UtcNow;
        var links = new NestDeviceLogins(() => now);
        Reject(() => links.Start(""), 400, "empty device name rejected");
        Reject(() => links.Start("line\nbreak"), 400, "control characters rejected");
        var request = links.Start("Workstation");
        Reject(() => links.Claim(request.Id, request.Secret), 409, "claim requires explicit approval");
        Reject(() => links.Approve(request.Code, "alice", "OtherDevice"), 409, "approval must match selected device name");
        Reject(() => links.Claim(request.Id, new string('0', 64)), 401, "wrong private proof rejected without consuming request");
        var approved = links.Approve(request.Code, "alice", "Workstation");
        Check(approved.Secret is null && approved.Id is null && approved.State == "approved", "approving computer receives no claim secret or session token");
        Check(links.Approve(request.Code, "alice", "Workstation").State == "approved", "same-account approval is idempotent");
        Reject(() => links.Approve(request.Code, "bob", "Workstation"), 409, "another account cannot replace approval");
        Check(links.Claim(request.Id, request.Secret) == "alice", "private proof claims only approving account");
        Reject(() => links.Claim(request.Id, request.Secret), 401, "claim is single-use");
        request = links.Start("Expired"); links.Approve(request.Code, "alice", "Expired"); now = now.AddMinutes(6);
        Reject(() => links.Claim(request.Id, request.Secret), 401, "expired approval cannot be claimed");
        for (int i = 0; i < 64; i++) links.Start("bounded");
        Reject(() => links.Start("overflow"), 429, "pending requests are bounded");

        string root = Path.Combine(Path.GetTempPath(), "bird-device-login-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        try
        {
            string storePath = Path.Combine(root, "nest.bin");
            using var accounts = new NestAccounts(storePath);
            var alice = accounts.Execute(new("register", "device-alice", "fixture-password-alice-2026"), null, "fixture-a").Reply.Login!;
            var bob = accounts.Execute(new("register", "device-bob", "fixture-password-bob-2026"), null, "fixture-b").Reply.Login!;
            string before = accounts.Backup().GetRawText(); // Excludes deliberately persisted login-session metadata.
            var started = accounts.Execute(new("device-login-start", DeviceLink: new(Name: "Workstation")), null, "fixture-start");
            Check(started.Status == 200 && started.Reply.DeviceLink?.Secret is { Length: 64 }, "account endpoint starts a private five-minute request");
            var link = started.Reply.DeviceLink!;
            Check(accounts.Execute(new("device-login-approve", DeviceLink: new(Code: link.Code, Name: "Workstation")), null, "fixture-anon").Status == 401, "unauthenticated approval rejected");
            var approval = accounts.Execute(new("device-login-approve", DeviceLink: new(Code: link.Code, Name: "Workstation")), alice.Token, "fixture-approve");
            Check(approval.Status == 200 && approval.Reply.Login is null && approval.Reply.DeviceLink!.Secret is null, "existing signed-in account approves without credential export");
            Check(accounts.Execute(new("device-login-approve", DeviceLink: new(Code: link.Code, Name: "Workstation")), bob.Token, "fixture-bob").Status == 409, "account endpoint preserves original approver");
            var claimed = accounts.Execute(new("device-login-claim", DeviceLink: new(Id: link.Id, Secret: link.Secret)), null, "fixture-claim");
            Check(claimed.Status == 200 && claimed.Reply.Login?.Username == alice.Username, "claim creates a session for the existing account");
            var signedIn = claimed.Reply.Login!;
            Check(accounts.Execute(new("list"), signedIn.Token, "fixture-new").Status == 200, "new session authenticates normally");
            Check(accounts.Execute(new("list"), alice.Token, "fixture-old").Status == 200, "source session remains valid");
            Check(accounts.Execute(new("device-login-claim", DeviceLink: new(Id: link.Id, Secret: link.Secret)), null, "fixture-replay").Status == 401, "endpoint rejects replay");
            Check(accounts.Backup().GetRawText() == before, "device sign-in changes no accounts, passwords, or grants");
            link = accounts.Execute(new("device-login-start", DeviceLink: new(Name: "Workstation")), null, "revocation-start").Reply.DeviceLink!;
            accounts.Execute(new("device-login-approve", DeviceLink: new(Code: link.Code, Name: "Workstation")), alice.Token, "revocation-approve");
            accounts.Admin(new("ban", alice.Username)); accounts.Admin(new("unban", alice.Username));
            Check(accounts.Execute(new("device-login-claim", DeviceLink: new(Id: link.Id, Secret: link.Secret)), null, "revocation-claim").Status == 401,
                "ban/unban invalidates previously approved device proofs");
            alice = accounts.Execute(new("login", alice.Username, "fixture-password-alice-2026"), null, "reset-login").Reply.Login!;
            link = accounts.Execute(new("device-login-start", DeviceLink: new(Name: "Workstation")), null, "reset-start").Reply.DeviceLink!;
            accounts.Execute(new("device-login-approve", DeviceLink: new(Code: link.Code, Name: "Workstation")), alice.Token, "reset-approve");
            string temporary = accounts.Admin(new("reset", alice.Username)).TemporaryPassword!;
            var temporaryLogin = accounts.Execute(new("login", alice.Username, temporary), null, "reset-temporary").Reply.Login!;
            Check(accounts.Execute(new("password", Password: "new-fixture-password-2026"), temporaryLogin.Token, "reset-complete").Status == 200, "fixture completes normal password reset");
            Check(accounts.Execute(new("device-login-claim", DeviceLink: new(Id: link.Id, Secret: link.Secret)), null, "reset-claim").Status == 401,
                "reset/password completion cannot revive an old device approval");
            string privatePath = Path.Combine(root, "no-overwrite.bin");
            PrivateNestFile.WriteNew(privatePath, new { value = "original" }, 8192);
            byte[] original = File.ReadAllBytes(privatePath); bool refused = false;
            try { PrivateNestFile.WriteNew(privatePath, new { value = "replacement" }, 8192); } catch (IOException) { refused = true; }
            Check(refused && File.ReadAllBytes(privatePath).SequenceEqual(original), "atomic private publication preserves a destination created before final commit");
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(root)) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
                !Path.GetFileName(root).StartsWith("bird-device-login-", StringComparison.Ordinal)) throw new IOException("Unexpected fixture cleanup path.");
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine($"Device login tests passed: {count}.");
    }
}
