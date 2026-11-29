using System.Net.Http.Json;
using System.Text.Json;

namespace BetterRemoteDesktop.Client;

internal sealed partial class NestLibrary
{
    internal static async Task TestSessionHttp(string relay, string fixture)
    {
        int checks = 0;
        void Check(bool ok, string message) { if (!ok) throw new Exception(message); checks++; Console.WriteLine("PASS " + message); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        string directory = Path.Combine(fixture, "viewer-state");
        Identity.ProtectDirectory(directory);
        var profile = JsonSerializer.Deserialize<NestProfile>(File.ReadAllText(Path.Combine(fixture, "profile.json")), Wire.Json)!;
        var library = new NestLibrary(directory);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        async Task<int> Count(string op) => int.Parse(await http.GetStringAsync(new Uri(NestProtocol.AccountUri(relay), "/fixture-count/" + op), ct));
        try
        {
            await library.SignIn(relay, "viewer_fixture", "synthetic-viewer-password", true, ct);
            var current = library.state!;
            await library.Send(NestProtocol.AccountUri(relay), current.Login, new NestCommand("add", Profile: profile), ct);
            var initial = library.Login!;
            int before = await Count("session-activity");
            var bad = library.WithConnectionActivity(profile.Endpoint with { Token = "invalid-synthetic-token" }, profile.Id);
            bool rejected = false;
            try { await using var unused = await Remote.Open(bad, ct); } catch (Exception ex) when (ex.GetType().Name == "HostAccessException" || ex is IOException or System.Security.Authentication.AuthenticationException) { rejected = true; }
            Check(rejected && await Count("session-activity") == before, "failed machine authentication never renews a Viewer login");
            var wrongPin = library.WithConnectionActivity(profile.Endpoint with { Fingerprint = new string('0', 64) }, profile.Id);
            try { await using var unused = await Remote.Open(wrongPin, ct); } catch (Exception ex) when (ex.GetType().Name == "HostIdentityException" || ex is IOException) { }
            Check(await Count("session-activity") == before, "failed certificate identity checks never renew a Viewer login");
            await Task.Delay(30, ct);
            var connected = library.WithConnectionActivity(profile.Endpoint, profile.Id);
            await library.gate.WaitAsync(ct);
            try
            {
                var opening = Remote.Open(connected, ct);
                Check(await Task.WhenAny(opening, Task.Delay(1500, ct)) == opening,
                    "a busy Nest session writer does not delay an authenticated desktop connection");
                await using var remote = await opening;
                Check((await remote.Call(new Request("status"), ct)).GetProperty("synthetic").GetBoolean(), "activity test reaches a real TLS-authenticated synthetic machine as an observer");
            }
            finally { library.gate.Release(); }
            for (int i = 0; i < 100 && library.Login!.Expires <= initial.Expires; i++) await Task.Delay(10, ct);
            Check(library.Login!.Expires > initial.Expires && await Count("session-activity") == before + 1, "successful Viewer connection persists the renewed expiry exactly once");
            await using (var extra = await Remote.Open(connected, ct)) { }
            Check(await Count("session-activity") == before + 1, "auxiliary channels sharing a logical connection do not renew again");
            int damagedAttempts = 0;
            var damaged = profile.Endpoint with { OnAuthenticated = NestSessionActivity.Once(_ =>
                { damagedAttempts++; throw new InvalidDataException("synthetic oversized protected session metadata"); }) };
            await using (var remote = await Remote.Open(damaged, ct))
                Check((await remote.Call(new Request("status"), ct)).GetProperty("synthetic").GetBoolean(),
                    "invalid protected renewal metadata leaves an authenticated machine connection usable");
            await using (var extra = await Remote.Open(damaged, ct)) { }
            Check(damagedAttempts == 1, "malformed renewal metadata makes no second activity or credential attempt");
            var renewed = library.Login!;
            library.Persist(library.state! with { Login = renewed with { Expires = DateTimeOffset.UtcNow.AddDays(-1) } });
            library.Close();
            library = new NestLibrary(directory);
            Check(library.Login is not null, "Viewer restores a protected session whose cached deadline may be stale");
            await library.Sync(ct); // Fixture update-key route is 404: no shared trust/configuration writes.
            Check(library.Login?.Expires == renewed.Expires, "authoritative session status repairs stale cached expiry without a password prompt");
            var staleAccount = library.WithConnectionActivity(profile.Endpoint, profile.Id);
            await library.SignIn(relay, "other_fixture", "synthetic-other-password", true, ct);
            int switched = await Count("session-activity");
            await using (var old = await Remote.Open(staleAccount, ct)) { }
            Check(await Count("session-activity") == switched, "account switch discards an old connection's pending renewal");
            await library.Send(NestProtocol.AccountUri(relay), library.Login, new NestCommand("logout"), ct);
            int lists = await Count("list"), logins = await Count("login");
            await library.Sync(ct); await library.Sync(ct);
            Check(library.Login is null && library.Warning?.Contains("Sign in again", StringComparison.Ordinal) == true &&
                await Count("list") == lists + 1 && await Count("login") == logins,
                "revoked Viewer login stops polling and reports one disposition without automatic credential retries");
            Console.WriteLine($"Viewer login/session HTTP checks passed: {checks}. No live user, vault, trust store or input used.");
        }
        finally { library.Close(); }
    }
}
