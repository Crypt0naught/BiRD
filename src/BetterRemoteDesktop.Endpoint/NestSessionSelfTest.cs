using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestSessionSelfTest
{
    internal static async Task Run()
    {
        int checks = 0, source = 0;
        void Check(bool ok, string name) { if (!ok) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
        string root = Path.Combine(Path.GetTempPath(), "brd-login-continuity-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        string path = Path.Combine(root, "nest.bin");
        var start = DateTimeOffset.UtcNow;
        var now = start;
        NestAccounts server = new(path, sessionClock: () => now);
        (int Status, NestReply Reply) Call(NestCommand command, string? token = null) => server.Execute(command, token, "fixture-" + ++source);
        NestLogin Login(string user, string password, bool register = false)
        {
            var result = Call(new(register ? "register" : "login", user, password));
            if (result.Status != 200 || result.Reply.Login is null) throw new Exception("Synthetic login failed.");
            return result.Reply.Login;
        }
        void Restart() { server.Dispose(); server = new(path, sessionClock: () => now); }
        try
        {
            const string password = "synthetic-session-password";
            var alice = Login("alice", password, true);
            var bob = Login("bob", password, true);
            Check(alice.Expires == start.AddDays(7), "successful sign-in starts a seven-day login deadline");
            var profile = new NestProfile(Guid.NewGuid(), "Fixture workstation", new("192.0.2.10", 47990, new string('A', 64), "synthetic-access"));
            Check(Call(new("add", Profile: profile), alice.Token).Status == 200, "synthetic account owns a saved machine without changing grants");
            using (var store = PrivateNestFile.Read<JsonDocument>(path, 32 * 1024 * 1024)!)
            {
                string plain = store.RootElement.GetRawText();
                string hashed = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(alice.Token)));
                Check(!plain.Contains(alice.Token, StringComparison.Ordinal) && !plain.Contains(bob.Token, StringComparison.Ordinal) && plain.Contains(hashed, StringComparison.Ordinal),
                    "encrypted Nest store contains token hashes and never raw bearer tokens");
            }
            Restart();
            Check(Call(new("list"), alice.Token).Status == 200 && Call(new("list"), bob.Token).Status == 200,
                "first requests after restart reuse both existing Viewer/CLI logins");
            now = start.AddDays(6);
            Check(Call(new("list"), alice.Token).Reply.SessionExpires == alice.Expires, "inventory polling does not extend expiry");
            Check(Call(new("session-activity", Id: profile.Id), bob.Token).Status == 403 && Call(new("session-activity", Id: Guid.NewGuid()), alice.Token).Status == 403,
                "a connection event cannot renew through another account's or an unknown machine");
            var activity = Call(new("session-activity", Id: profile.Id), alice.Token);
            Check(activity.Status == 200 && activity.Reply.SessionExpires == now.AddDays(7), "an authenticated client's assigned-machine activity report resets the full seven-day window");
            Restart();
            now = start.AddDays(8);
            Check(Call(new("list"), alice.Token) is { Status: 200, Reply.SessionExpires: var expiry } && expiry == start.AddDays(13),
                "renewed login survives restart and its original cached expiry");
            Check(Call(new("list"), bob.Token).Status == 401, "an idle login still expires independently");
            now = start.AddDays(13);
            Check(Call(new("list"), alice.Token).Status == 401 && Call(new("session-activity", Id: profile.Id), alice.Token).Status == 401,
                "expiry is enforced at the deadline and activity cannot revive an expired login");
            alice = Login("alice", password);
            Check(alice.Expires == now.AddDays(7), "a new explicit sign-in resets expiry after genuine expiration");
            var otherDevice = Login("alice", password);
            Check(Call(new("logout"), alice.Token).Status == 200, "explicit logout is accepted");
            Restart();
            Check(Call(new("list"), alice.Token).Status == 401 && Call(new("list"), otherDevice.Token).Status == 200,
                "logout remains revoked after restart without ending another device's login");
            server.Admin(new("ban", "alice")); Restart();
            Check(Call(new("list"), otherDevice.Token).Status == 401, "administrator ban revokes persisted logins");
            server.Admin(new("unban", "alice")); Restart();
            Check(Call(new("list"), otherDevice.Token).Status == 401, "unbanning never resurrects previously revoked sessions");
            alice = Login("alice", password);
            var reset = server.Admin(new("reset", "alice")); Restart();
            Check(Call(new("list"), alice.Token).Status == 401, "password reset invalidates old credential revisions across restart");
            var temporary = Login("alice", reset.TemporaryPassword!);
            var changed = Call(new("password", Password: "synthetic-changed-password"), temporary.Token);
            Check(changed.Status == 200 && changed.Reply.Login is { MustChange: false }, "temporary-password change creates a valid replacement login");
            alice = changed.Reply.Login!; Restart();
            Check(Call(new("list"), temporary.Token).Status == 401 && Call(new("list"), alice.Token).Status == 200,
                "password-change revocation and the replacement login both survive restart");
            var tokens = new List<NestLogin>();
            for (int i = 0; i < 17; i++) { now = now.AddSeconds(1); tokens.Add(Login("alice", "synthetic-changed-password")); }
            Restart();
            Check(Call(new("list"), tokens[0].Token).Status == 401 && tokens.Skip(1).All(t => Call(new("list"), t.Token).Status == 200),
                "sixteen-session cap persists and evicts only the oldest successful sign-ins");
            var stable = tokens[^1];
            var beforeFailure = Call(new("list"), stable.Token).Reply.SessionExpires;
            bool logoutFailed = false, activityFailed = false;
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { Call(new("logout"), stable.Token); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { logoutFailed = true; }
                now = now.AddMinutes(1);
                try { Call(new("session-activity", Id: profile.Id), stable.Token); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { activityFailed = true; }
            }
            Check(logoutFailed && activityFailed, "failed account-store replacement is reported instead of claiming logout or renewal");
            Check(Call(new("list"), stable.Token).Reply.SessionExpires == beforeFailure, "failed session writes roll back the in-memory expiry and token removal");
            Restart();
            Check(Call(new("list"), stable.Token).Reply.SessionExpires == beforeFailure, "disk and memory agree after failed persistence and restart");
            var backup = server.Backup();
            string raw = backup.GetRawText();
            Check(!raw.Contains("tokenHash", StringComparison.OrdinalIgnoreCase) && !raw.Contains(tokens[^1].Token, StringComparison.Ordinal),
                "portable backups exclude all login sessions");
            string restoredPath = Path.Combine(root, "restored.bin"); NestAccounts.RestoreBackup(restoredPath, backup);
            using (var restored = new NestAccounts(restoredPath, sessionClock: () => now))
                Check(restored.Execute(new("list"), tokens[^1].Token, "restored").Status == 401, "restoring accounts onto another Nest does not transplant login authority");
            string legacyPath = Path.Combine(root, "legacy.bin");
            PrivateNestFile.Write(legacyPath, backup, 32 * 1024 * 1024);
            using (var legacy = new NestAccounts(legacyPath, sessionClock: () => now))
            {
                var renewed = legacy.Execute(new("login", "alice", "synthetic-changed-password"), null, "legacy");
                Check(renewed.Status == 200, "pre-continuity account stores remain readable and can explicitly sign in once");
            }
            int reports = 0;
            var once = NestSessionActivity.Once(_ => { Interlocked.Increment(ref reports); return Task.CompletedTask; });
            await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => once(CancellationToken.None)));
            Check(reports == 1, "parallel input/video/file channels share one activity report");
            int failures = 0;
            var failing = NestSessionActivity.Once(_ => { failures++; throw new IOException("synthetic offline Nest"); });
            await failing(CancellationToken.None); await failing(CancellationToken.None);
            Check(failures == 1, "failed activity is not retried or converted into automatic sign-in");
            int invalidData = 0;
            var malformed = NestSessionActivity.Once(_ => { invalidData++; throw new InvalidDataException("synthetic oversized protected metadata"); });
            await malformed(CancellationToken.None); await malformed(CancellationToken.None);
            Check(invalidData == 1, "invalid protected metadata cannot fail completed authentication or trigger another renewal attempt");
            var serialized = JsonSerializer.Serialize(profile.Endpoint with { OnAuthenticated = once }, Wire.Json);
            Check(!serialized.Contains("onAuthenticated", StringComparison.OrdinalIgnoreCase), "runtime activity callbacks are never exported with pairings");
            Console.WriteLine($"Nest login continuity tests passed: {checks}; temporary synthetic state only.");
        }
        finally
        {
            server.Dispose();
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
                Path.GetFileName(root).StartsWith("brd-login-continuity-", StringComparison.Ordinal)) Directory.Delete(root, true);
        }
    }
}
