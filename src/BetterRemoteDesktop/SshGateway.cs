using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class SshGateway
{
    private sealed record Configuration(Dictionary<string, Target> Targets);
    private sealed record Target(string ConnectionFile, string? LeaseFile = null);
    private static readonly string[] Commands =
    [
        "targets", "status <target>", "job-tasks <target>", "job-start <target> <job-id> <task>",
        "job-status <target> <job-id>", "job-cancel <target> <job-id>"
    ];

    internal static int Run(string configPath, string? command)
    {
        try
        {
            if (command is { Length: > 512 } || command?.Any(c => c is < ' ' or > '~') == true)
                throw new ArgumentException("Invalid SSH command. Use help for the available commands.");
            string[] words = command?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            if (words is [] or ["help"])
            {
                Program.Print(new { commands = Commands });
                return 0;
            }

            var config = ReadConfig(configPath);
            if (words is ["targets"])
            {
                Program.Print(config.Targets.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => new { name = entry.Key, jobs = entry.Value.LeaseFile is not null }).ToArray());
                return 0;
            }

            if (words.Length < 2 || !config.Targets.TryGetValue(words[1], out var target))
                throw new ArgumentException("Choose a configured target. Use targets to list them.");

            string directory = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
            string connection = ResolveFile(target.ConnectionFile, directory, "pairing");
            if (words is ["status", _])
                return Program.Main(["status", "--connection", connection]);

            string operation = words[0];
            bool validJob = words is ["job-tasks", _] or ["job-start", _, _, _] or ["job-status" or "job-cancel", _, _];
            if (!validJob) throw new ArgumentException("Unsupported SSH command. Use help for the available commands.");
            if (target.LeaseFile is null) throw new ArgumentException("Jobs are not enabled for this target.");
            string lease = ResolveFile(target.LeaseFile, directory, "reservation");
            var args = new List<string> { operation, "--connection", connection, "--lease-file", lease };
            if (words.Length >= 3)
            {
                if (!Guid.TryParseExact(words[2], "D", out var id) || id == Guid.Empty)
                    throw new ArgumentException("Supply a non-empty job ID in GUID format.");
                args.AddRange(["--id", id.ToString("D")]);
            }
            if (words.Length == 4)
            {
                if (!IsName(words[3], 80)) throw new ArgumentException("Supply the name of a configured test task.");
                args.AddRange(["--name", words[3]]);
            }
            return Program.Main(args.ToArray());
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine(JsonSerializer.Serialize(new Reply(false, ex.Message), Wire.Json));
            return 1;
        }
    }

    private static Configuration ReadConfig(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length is <= 0 or > 64 * 1024) throw new InvalidDataException();
            var config = JsonSerializer.Deserialize<Configuration>(input, Wire.Json);
            if (config?.Targets is not { Count: >= 1 and <= 64 } targets || targets.Any(entry =>
                !IsName(entry.Key, 64) || entry.Value is not { ConnectionFile: { } file } ||
                string.IsNullOrWhiteSpace(file) || (entry.Value.LeaseFile is { } lease && string.IsNullOrWhiteSpace(lease))))
                throw new InvalidDataException();
            return config;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        { throw new ArgumentException("The SSH gateway configuration could not be read. Check the target mappings and file permissions."); }
    }

    private static string ResolveFile(string file, string directory, string kind)
    {
        try
        {
            string path = Path.GetFullPath(file, directory);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(path)) throw new IOException();
            return path;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        { throw new ArgumentException($"The configured {kind} file is unavailable on the gateway."); }
    }

    private static bool IsName(string name, int limit) => name.Length > 0 && name.Length <= limit &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
