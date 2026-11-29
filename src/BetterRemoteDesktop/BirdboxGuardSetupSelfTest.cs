using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace BetterRemoteDesktop;

internal static class BirdboxGuardSetupSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-guard-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string home = Path.Combine(root, "Codex home 'fixture'");
            string executable = Path.Combine(root, "runtime 'fixture'", "brd.exe");
            string upgrade = Path.Combine(root, "runtime-upgrade", "brd.exe");
            Directory.CreateDirectory(home); Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upgrade)!);
            File.WriteAllText(executable, "fixture bytes, never executed"); File.WriteAllText(upgrade, "upgrade fixture bytes, never executed");
            string hooks = Path.Combine(home, "hooks.json");
            string custom = """
                {"description":"operator configuration","hooks":{"Stop":[{"hooks":[{"type":"command","command":"operator stop","timeout":2}]}],
                "UserPromptSubmit":[{"matcher":"operator scope","hooks":[{"type":"command","command":"operator prompt","statusMessage":"Checking BiRD Call freshness","timeout":2}]}]}}
                """;
            File.WriteAllText(hooks, custom);
            var original = JsonNode.Parse(custom)!;
            var trust = new Dictionary<string, byte[]>();
            foreach (string name in new[] { "hooks.trust.json", "hook-trust.json", "trust.json", "config.toml" })
            {
                string file = Path.Combine(home, name);
                byte[] bytes = Encoding.UTF8.GetBytes("operator-owned trust/config sentinel: " + name);
                File.WriteAllBytes(file, bytes); trust[file] = bytes;
            }
            Check(BirdboxGuardSetup.Install(executable, home), "first guard installation reports a configuration change");
            var installed = JsonNode.Parse(File.ReadAllText(hooks))!;
            Check(installed["description"]!.ToString() == "operator configuration" &&
                JsonNode.DeepEquals(original["hooks"]!["Stop"], installed["hooks"]!["Stop"]) &&
                JsonNode.DeepEquals(original["hooks"]!["UserPromptSubmit"]![0], installed["hooks"]!["UserPromptSubmit"]![0]),
                "unrelated hook groups, their settings and top-level properties are preserved");
            Check(Handler(installed)["command"]!.ToString() == BirdboxGuardSetup.Command(executable) &&
                Handler(installed)["commandWindows"]!.ToString() == BirdboxGuardSetup.Command(executable) &&
                File.ReadAllText(Directory.GetFiles(home, "hooks.json.birdbox-*.bak").Single()) == custom,
                "guard targets the existing full runtime directly and retains the exact previous hooks backup");
            byte[] once = File.ReadAllBytes(hooks); DateTime written = File.GetLastWriteTimeUtc(hooks);
            Check(!BirdboxGuardSetup.Install(executable, home) && File.ReadAllBytes(hooks).SequenceEqual(once) &&
                File.GetLastWriteTimeUtc(hooks) == written && Directory.GetFiles(home, "hooks.json.birdbox-*.bak").Length == 1,
                "repeat installation performs no write and creates no gratuitous backup");
            Check(BirdboxGuardSetup.Install(upgrade, home), "runtime upgrade replaces the exact owned single-handler group");
            installed = JsonNode.Parse(File.ReadAllText(hooks))!;
            Check(installed["hooks"]!["UserPromptSubmit"]!.AsArray().Count == 2 &&
                Handler(installed)["command"]!.ToString() == BirdboxGuardSetup.Command(upgrade),
                "runtime upgrade leaves one managed handler and retains custom hooks in order");
            var lookalike = installed["hooks"]!["UserPromptSubmit"]![1]!.DeepClone();
            lookalike["matcher"] = "operator customization";
            installed["hooks"]!["UserPromptSubmit"]!.AsArray().Insert(1, lookalike);
            File.WriteAllText(hooks, installed.ToJsonString());
            Check(!BirdboxGuardSetup.Install(upgrade, home) &&
                JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(hooks))!["hooks"]!["UserPromptSubmit"]![1], lookalike),
                "a customized BiRD-looking hook group is preserved rather than claimed by the installer");
            installed = JsonNode.Parse(File.ReadAllText(hooks))!;
            installed["hooks"]!["UserPromptSubmit"]!.AsArray().RemoveAt(2);
            File.WriteAllText(hooks, installed.ToJsonString());
            Check(BirdboxGuardSetup.Install(upgrade, home) && Handler(JsonNode.Parse(File.ReadAllText(hooks))!)["command"]!.ToString() == BirdboxGuardSetup.Command(upgrade),
                "repeat setup repairs a missing managed guard without changing customized hooks");
            foreach (var sentinel in trust) Check(File.ReadAllBytes(sentinel.Key).SequenceEqual(sentinel.Value), "guard setup never changes user trust or config files");

            foreach (string malformed in new[] { "{invalid JSON", "[]", "{\"hooks\":[]}", "{\"hooks\":{\"UserPromptSubmit\":{}}}" })
            {
                File.WriteAllText(hooks, malformed);
                bool refused = false;
                try { BirdboxGuardSetup.Install(upgrade, home); } catch (InvalidOperationException) { refused = true; }
                Check(refused && File.ReadAllText(hooks) == malformed, "malformed existing hooks are rejected without overwrite");
            }
            File.WriteAllText(hooks, custom);
            string concurrent = "{\"operator\":\"concurrent edit\",\"hooks\":{}}";
            bool conflict = false;
            try { BirdboxGuardSetup.Install(upgrade, home, () => File.WriteAllText(hooks, concurrent)); }
            catch (InvalidOperationException) { conflict = true; }
            Check(conflict && File.ReadAllText(hooks) == concurrent && Directory.GetFiles(home, "*.tmp").Length == 0,
                "an edit during setup is preserved and the pending file is cleaned up");
            string absentHome = Path.Combine(root, "missing-runtime-home");
            bool missing = false;
            try { BirdboxGuardSetup.Install(Path.Combine(root, "missing.exe"), absentHome); } catch (InvalidOperationException) { missing = true; }
            Check(missing && !Directory.Exists(absentHome), "a missing executable is rejected before creating user configuration");
            RunMultifile(root);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static JsonNode Handler(JsonNode root) => root["hooks"]!["UserPromptSubmit"]!.AsArray().Last()!["hooks"]![0]!;

    private static void RunMultifile(string root)
    {
        string source = AppContext.BaseDirectory;
        string assembly = Path.Combine(source, "brd.dll");
        if (!File.Exists(assembly) || !File.Exists(Path.Combine(source, "brd.exe")))
        { Console.WriteLine("SKIP actual multifile executable: run this fixture from a multifile build to exercise its full runtime."); return; }
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(assembly)));
        string runtime = Path.Combine(root, "HostTray", "CodexRuntime", hash);
        Directory.CreateDirectory(runtime);
        // A multifile host is staged as a complete directory, never an exe-only copy.
        foreach (string file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(runtime, Path.GetFileName(file)));
        string executable = Path.Combine(runtime, "brd.exe"), home = Path.Combine(root, "multifile-codex");
        Check(BirdboxGuardSetup.Install(executable, home) && File.Exists(Path.Combine(runtime, "brd.runtimeconfig.json")),
            "a stable full HostTray runtime can directly own the prepared hook");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (string.Equals(Path.GetFileName(Environment.ProcessPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            string sdkRoot = Path.GetDirectoryName(Environment.ProcessPath)!;
            start.Environment["DOTNET_ROOT"] = sdkRoot; start.Environment["DOTNET_ROOT_X64"] = sdkRoot;
        }
        start.ArgumentList.Add("nest-birdbox-alert-guard");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write("{}"); process.StandardInput.Close();
        if (!process.WaitForExit(15000)) { process.Kill(); throw new InvalidOperationException("Multifile guard fixture exceeded its deadline."); }
        Task.WaitAll(output, error);
        Check(process.ExitCode == 0 && string.IsNullOrWhiteSpace(output.Result),
            "the actual staged multifile guard executable starts and safely passes a non-alert hook input");
    }

    private static void Check(bool result, string message)
    { if (!result) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
