using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Agent-facing workflow. Never prints a pairing, enrollment key, or seed.
public static class CodexCli
{
    private const int Limit = 16384;
    private sealed record Profile(Connection Endpoint, DateTimeOffset Saved);

    public static int Run(string[] args)
    {
        string phase = "arguments";
        try
        {
            if (args.Length == 0 || args[0] is not ("doctor" or "connect" or "diagnose" or "profiles" or "run"))
                throw new ArgumentException("Unknown workflow command.");
            using var activity = CodexToolScope.Begin("cli", "brd-dev." + args[0]);
            int separator = Array.IndexOf(args, "--");
            var options = Options.Parse(args.Skip(1).Take(separator < 0 ? args.Length - 1 : separator - 1).ToArray());
            string root = StateDirectory(options.Required("state"));
            phase = "storage";
            if (args[0] is "doctor" or "connect") Preflight(root);
            if (args[0] == "doctor")
            {
                Program.Print(new { schema = 1, phase = "ready", state = root,
                    permissionProfile = Environment.GetEnvironmentVariable("CODEX_PERMISSION_PROFILE"),
                    storage = "encrypted-current-user", network = "not-tested",
                    nextAction = "Use connect to claim a seed, then diagnose to test the route. Network policy is not changed." });
                return 0;
            }
            if (args[0] == "profiles")
            {
                Program.Print(new { schema = 1, profiles = Directory.Exists(root)
                    ? Directory.GetFiles(root, "*.brdprofile").Select(Path.GetFileNameWithoutExtension).Order().ToArray() : [] });
                return 0;
            }
            string name = options.Required("name");
            string path = ProfilePath(root, name);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(options.Int("timeout", 15), 1, 120)));
            if (args[0] == "connect")
            {
                if (File.Exists(path)) throw new ArgumentException("This profile already exists. Choose a new --name; existing access was preserved.");
                // Reserve the destination before consuming a one-time seed. Dispose removes a failed reservation.
                using var reservation = new FileStream(path + ".claim", FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                int sources = new[] { "seed-file", "connection", "guest-connection" }.Count(options.Has);
                if (sources != 1) throw new ArgumentException("Supply exactly one --seed-file, --connection, or --guest-connection.");
                Connection endpoint;
                if (options.Has("connection")) endpoint = Program.LoadConnection(options.Required("connection"));
                else if (options.Has("guest-connection")) endpoint = NestCli.GuestConnection(options.Required("guest-connection"));
                else
                {
                phase = "seed-redemption";
                string seedPath = options.Required("seed-file");
                var info = new FileInfo(seedPath);
                if (info.Length is < 1 or > 128) throw new ArgumentException("Invalid seed file size.");
                string code = File.ReadAllText(seedPath).Trim();
                var reply = NestCli.Send(options.Get("nest-url", NestProtocol.DefaultRelay),
                    new NestCommand("seed-claim", Code: code), null, timeout.Token).GetAwaiter().GetResult();
                if (reply.Profiles is not [var guest] || !NestCli.ValidGuestConnection(guest.Endpoint))
                    throw new InvalidDataException("Nest did not return a valid guest connection.");
                endpoint = guest.Endpoint;
                }
                phase = "save-profile";
                PrivateNestFile.Write(path, new Profile(endpoint, DateTimeOffset.UtcNow), Limit);
                // Reopen the persisted file before reporting success. No credentials go to stdout.
                _ = Read(path);
                phase = "status";
                var status = Status(Read(path).Endpoint, timeout.Token).GetAwaiter().GetResult();
                Program.Print(new { schema = 1, name, phase = "ready", profileSaved = true, status });
                return 0;
            }
            phase = "load-profile";
            var profile = Read(path);
            if (args[0] == "diagnose")
            {
                phase = "status";
                var status = Status(profile.Endpoint, timeout.Token).GetAwaiter().GetResult();
                Program.Print(new { schema = 1, name, phase = "ready", route = ConnectionIssue.RouteName(profile.Endpoint),
                    permissionProfile = Environment.GetEnvironmentVariable("CODEX_PERMISSION_PROFILE"), status,
                    inputClaimed = false, nextAction = "Status proves this pairing works; it does not prove video or another client's Nest grant." });
                return 0;
            }
            if (args[0] == "run")
            {
                if (separator < 0 || separator == args.Length - 1) throw new ArgumentException("Use run --state DIR --name NAME -- COMMAND [OPTIONS].");
                var command = args[(separator + 1)..];
                if (command[0] is not ("status" or "text-focus" or "screenshot" or "live-view" or "move" or "click" or "drag" or "scroll" or "key" or "text" or "files" or "send-file" or "save-file"))
                    throw new ArgumentException("run supports status, text focus, screenshot, live-view, input and file commands only.");
                if (command.Any(value => value is "--connection" or "--guest-connection" or "--protected-connection" or "--session" or "--machine"))
                    throw new ArgumentException("run uses the named profile; do not supply another connection.");
                // The core CLI reads this encrypted file; it is removed after the command, not stored in TEMP.
                string handoff = Path.Combine(root, ".run-" + Guid.NewGuid().ToString("N") + ".bin");
                try
                {
                    PrivateNestFile.Write(handoff, profile.Endpoint, Limit);
                    return Program.Main([.. command, "--protected-connection", handoff]);
                }
                finally { File.Delete(handoff); }
            }
            throw new ArgumentException("Unknown workflow command.");
        }
        catch (Exception ex)
        {
            string code = ex switch
            {
                UnauthorizedAccessException => "storage-denied",
                CryptographicException => "credential-unreadable",
                FileNotFoundException => "profile-not-found",
                NestRequestFailed => "seed-rejected",
                ArgumentException => "invalid-arguments",
                OperationCanceledException => "timeout",
                _ => phase is "storage" or "save-profile" or "load-profile" ? "storage-failed" : "connection-failed"
            };
            var issue = ConnectionIssue.Describe(ex);
            string detail = phase == "arguments" || ex is ArgumentException ? ex.Message :
                code == "seed-rejected" ? "The seed was rejected. It may be expired, revoked, or already claimed." :
                code.StartsWith("storage") || code == "credential-unreadable" ? "Use a persistent writable folder and the same Windows user. No policy was changed." :
                code == "profile-not-found" ? "The named profile is missing. Check --state and --name." : issue.Detail;
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, schema = 1, code, phase, detail,
                nextAction = phase == "status" ? "The profile was retained if saved. Retry diagnose without redeeming another seed." :
                    "Resolve the reported prerequisite, then retry. Do not paste credentials into logs." }, Wire.Json));
            return 1;
        }
    }

    internal static string StateDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Use an absolute --state directory that persists between commands.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (full.Equals(temp, StringComparison.OrdinalIgnoreCase) || full.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            full.Contains("\\Packages\\sandbox.", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Do not keep profiles in TEMP or a disposable sandbox folder. Choose a persistent --state directory.");
        return full;
    }

    internal static string ProfilePath(string root, string name)
    {
        if (name.Length is < 1 or > 64 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Profile names use 1–64 letters, numbers, hyphens, or underscores.");
        FileTransfer.ValidateName(name + ".brdprofile");
        return Path.Combine(root, name + ".brdprofile");
    }

    private static void Preflight(string root)
    {
        Directory.CreateDirectory(root);
        string probe = Path.Combine(root, ".probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            PrivateNestFile.Write(probe, new { value = "storage-check" }, Limit);
            using var verification = PrivateNestFile.Read<JsonDocument>(probe, Limit);
            if (verification?.RootElement.GetProperty("value").GetString() != "storage-check")
                throw new IOException("Storage round trip failed.");
        }
        finally { File.Delete(probe); }
    }

    private static Profile Read(string path) => PrivateNestFile.Read<Profile>(path, Limit)
        ?? throw new FileNotFoundException("Profile not found.");

    private static async Task<JsonElement> Status(Connection connection, CancellationToken ct)
    {
        await using var remote = await Remote.Open(connection, ct);
        if (remote.SupportsCliActivity)
            await remote.Call(new Request(ViewerRegistry.Register, Text: Environment.UserName, ClientKind: "cli"), ct);
        return await remote.Call(new Request("status"), ct);
    }
}
