using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BetterRemoteDesktop;

internal sealed class HostCodexConfiguration(string codex, string userDirectory, string runtimeRoot, string executable, string machine,
    string? fixtureHome = null)
{
    private static readonly JsonSerializerOptions RuleJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const string RuleHeader = "# Managed by BiRD Host Only Codex setup.\n";
    private string Server => "bird-host-" + machine[..16];
    private string Key => "mcp_servers." + Server;

    internal static string? FindCodex()
    {
        string bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
        if (Directory.Exists(bin))
        {
            var installed = Directory.EnumerateDirectories(bin)
                .Select(folder => new FileInfo(Path.Combine(folder, "codex.exe")))
                .Where(file => file.Exists)
                .OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault();
            if (installed is not null) return installed.FullName;
        }
        foreach (string part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = part.Trim().Trim('"');
            if (Path.IsPathFullyQualified(directory) && FindCliInDirectory(directory) is { } cli) return cli;
        }
        return null;
    }

    internal static string? FindCliInDirectory(string directory)
    {
        string direct = Path.Combine(directory, "codex.exe");
        if (File.Exists(direct)) return Path.GetFullPath(direct);
        if (!File.Exists(Path.Combine(directory, "codex.cmd"))) return null;

        string modules = Path.Combine(directory, "node_modules", "@openai");
        string package = Path.Combine(modules, "codex");
        string[] architectures = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? ["arm64", "x64"] : ["x64"];
        foreach (string architecture in architectures)
        {
            string platform = "codex-win32-" + architecture;
            string target = architecture == "arm64" ? "aarch64-pc-windows-msvc" : "x86_64-pc-windows-msvc";
            foreach (string root in new[] { Path.Combine(package, "node_modules", "@openai", platform), Path.Combine(modules, platform), package })
            {
                string vendor = Path.Combine(root, "vendor", target);
                foreach (string folder in new[] { "bin", "codex" })
                {
                    string candidate = Path.Combine(vendor, folder, "codex.exe");
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
            }
        }
        return null;
    }

    internal static bool IsManagedRuntime(string root, string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetFileName(path).Equals("brd.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string version = Path.GetFileName(directory);
        return string.Equals(Path.GetDirectoryName(directory), root, StringComparison.OrdinalIgnoreCase) &&
            version.Length == 64 && version.All(Uri.IsHexDigit);
    }

    private sealed record Configuration(string UserFile, string Version, string? Command, string? Session);

    internal async Task<string?> ConfiguredSession(CancellationToken ct)
    {
        using var rpc = new CodexRpc(Start("app-server", "--stdio"));
        await rpc.Initialize(ct);
        return (await Read(rpc, ct)).Session;
    }

    internal async Task<bool> Install(string session, CancellationToken ct)
    {
        using var rpc = new CodexRpc(Start("app-server", "--stdio"));
        await rpc.Initialize(ct);
        var current = await Read(rpc, ct);
        if (current.Session is { } existing && !string.Equals(existing, session, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The existing BiRD entry uses a different local Nest sign-in.");

        string rules = Path.Combine(Path.GetDirectoryName(current.UserFile)!, "rules");
        Directory.CreateDirectory(rules);
        string path = Path.Combine(rules, Server + ".rules");
        string? before = File.Exists(path) ? File.ReadAllText(path) : null;
        if (before is not null && (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) || !OwnsRule(before, session)))
            throw new InvalidOperationException("A custom rule already uses the BiRD Host Only filename.");
        string desired = Rule(executable, session);
        string? pending = before == desired ? null : path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool updateCommand = !string.Equals(current.Command, executable, StringComparison.OrdinalIgnoreCase);
        try
        {
            if (pending is not null)
            {
                File.WriteAllText(pending, desired, new UTF8Encoding(false));
                await VerifyRule(pending, session, ct);
            }
            if (updateCommand)
            {
                string key = current.Command is null ? Key : Key + ".command";
                object value = current.Command is null ? new { command = executable, args = Args(session) } : executable;
                var result = await rpc.Call("config/value/write",
                    new { keyPath = key, value, mergeStrategy = "replace", expectedVersion = current.Version }, ct);
                if (result.GetProperty("status").GetString() != "ok" ||
                    !string.Equals(result.GetProperty("filePath").GetString(), current.UserFile, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Codex did not save the entry in its user configuration.");
            }
            var verified = await Read(rpc, ct);
            if (!string.Equals(verified.Command, executable, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(verified.Session, session, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Codex did not select the configured BiRD entry.");
            bool changed = updateCommand;
            if (pending is not null)
            {
                if ((File.Exists(path) ? File.ReadAllText(path) : null) != before)
                    throw new InvalidOperationException("The BiRD CLI rule changed during setup. Run setup again.");
                if (before is null) File.Move(pending, path);
                else ReplaceRule(pending, path, before, desired);
                changed = true;
            }
            ct.ThrowIfCancellationRequested();
            // Repeat setup also repairs a missing guard. Use the existing full
            // protected Host runtime, never an exe-only copy of that runtime.
            bool guardChanged = BirdboxGuardSetup.Install(executable, Path.GetDirectoryName(verified.UserFile)!);
            return changed || guardChanged;
        }
        finally { if (pending is not null && File.Exists(pending)) File.Delete(pending); }
    }

    private string[] Args(string session) => ["mcp", "--session", session, "--machine", machine];

    private static void ReplaceRule(string pending, string path, string before, string desired)
    {
        string backup = pending + ".bak";
        File.Replace(pending, path, backup);
        if (File.ReadAllText(backup) == before)
        {
            File.Delete(backup);
            return;
        }
        if (File.ReadAllText(path) == desired)
        {
            File.Replace(backup, path, null);
            throw new InvalidOperationException("The BiRD CLI rule changed during setup. The prior file was restored.");
        }
        throw new InvalidOperationException($"The BiRD CLI rule changed during setup. The concurrent copy is saved at {backup}.");
    }

    private async Task<Configuration> Read(CodexRpc rpc, CancellationToken ct)
    {
        var read = await rpc.Call("config/read", new { includeLayers = true }, ct);
        var layer = read.GetProperty("layers").EnumerateArray().Single(entry =>
            entry.GetProperty("name").GetProperty("type").GetString() == "user" &&
            (!entry.GetProperty("name").TryGetProperty("profile", out var profile) || profile.ValueKind == JsonValueKind.Null));
        string file = layer.GetProperty("name").GetProperty("file").GetString()!;
        string version = layer.GetProperty("version").GetString()!;
        if (!Path.IsPathFullyQualified(file) || !Path.GetFileName(file).Equals("config.toml", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Codex did not report a user configuration file.");
        var config = read.GetProperty("config");
        if (!config.TryGetProperty("mcp_servers", out var servers) || servers.ValueKind != JsonValueKind.Object ||
            !servers.TryGetProperty(Server, out var existing))
            return new(file, version, null, null);

        if (!read.GetProperty("origins").TryGetProperty(Key + ".command", out var origin) ||
            origin.GetProperty("name").GetProperty("type").GetString() != "user" ||
            !string.Equals(origin.GetProperty("name").GetProperty("file").GetString(), file, StringComparison.OrdinalIgnoreCase) ||
            !existing.TryGetProperty("command", out var command) || command.GetString() is not { } path ||
            !IsManagedRuntime(runtimeRoot, path) || !existing.TryGetProperty("args", out var args) ||
            args.ValueKind != JsonValueKind.Array || args.EnumerateArray().Select(arg => arg.GetString()).ToArray()
                is not ["mcp", "--session", { } session, "--machine", var selectedMachine] ||
            selectedMachine != machine || !Path.IsPathFullyQualified(session))
            throw new InvalidOperationException("A different configuration already owns the BiRD Host Only MCP name.");
        if (existing.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
            throw new InvalidOperationException("The BiRD Host Only MCP server is disabled in Codex settings.");
        return new(file, version, path, session);
    }

    internal static string Rule(string exe, string session)
    {
        string Quote(string value) => JsonSerializer.Serialize(value, RuleJson);
        return RuleHeader + $"prefix_rule(pattern=[{Quote(exe)}, [\"nest-session-status\", \"nest-assigned\"], \"--session\", {Quote(session)}], decision=\"allow\")\n";
    }

    private bool OwnsRule(string text, string session)
    {
        if (!text.StartsWith(RuleHeader, StringComparison.Ordinal)) return false;
        var match = Regex.Match(text[RuleHeader.Length..], """^prefix_rule\(pattern=\[("(?:[^"\\]|\\.)*"), """);
        if (!match.Success) return false;
        try
        {
            return JsonSerializer.Deserialize<string>(match.Groups[1].Value) is { } path &&
                IsManagedRuntime(runtimeRoot, path) && Rule(path, session) == text;
        }
        catch (JsonException) { return false; }
    }

    private async Task VerifyRule(string path, string session, CancellationToken ct)
    {
        using var process = Start("execpolicy", "check", "--rules", path, "--", executable, "nest-assigned", "--session", session);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            string response = await output;
            _ = await errors;
            if (process.ExitCode != 0) throw new InvalidOperationException("Codex could not check the BiRD CLI rule.");
            using var result = JsonDocument.Parse(response);
            if (result.RootElement.GetProperty("decision").GetString() != "allow")
                throw new InvalidOperationException("The BiRD CLI rule failed its direct invocation check.");
        }
        finally { StopProcess(process); }
    }

    private Process Start(params string[] args)
    {
        var launch = new ProcessStartInfo(codex)
        {
            WorkingDirectory = userDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        if (fixtureHome is not null) launch.Environment["CODEX_HOME"] = fixtureHome;
        foreach (string arg in args) launch.ArgumentList.Add(arg);
        return Process.Start(launch) ?? throw new IOException("Could not start Codex.");
    }

    private static void StopProcess(Process process)
    {
        if (process.HasExited) return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        process.WaitForExit(3000);
    }

    private sealed class CodexRpc : IDisposable
    {
        private readonly Process process;
        private int id;

        internal CodexRpc(Process process)
        {
            this.process = process;
            process.StandardInput.AutoFlush = true;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
        }

        internal async Task Initialize(CancellationToken ct)
        {
            await Call("initialize", new { clientInfo = new { name = "bird_host_only", version = "1" } }, ct);
            await process.StandardInput.WriteLineAsync("{\"method\":\"initialized\"}".AsMemory(), ct);
        }

        internal async Task<JsonElement> Call(string method, object parameters, CancellationToken ct)
        {
            int request = ++id;
            string json = JsonSerializer.Serialize(new { id = request, method, @params = parameters });
            await process.StandardInput.WriteLineAsync(json.AsMemory(), ct);
            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                using var response = JsonDocument.Parse(line);
                var root = response.RootElement;
                if (!root.TryGetProperty("id", out var reply) || !reply.TryGetInt32(out int received) || received != request)
                    continue;
                if (root.TryGetProperty("result", out var result)) return result.Clone();
                throw new InvalidOperationException($"Codex rejected {method}. Check its configuration and run setup again.");
            }
            throw new IOException("Codex closed before completing setup.");
        }

        public void Dispose()
        {
            try
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(1000)) StopProcess(process);
            }
            finally { process.Dispose(); }
        }
    }
}
