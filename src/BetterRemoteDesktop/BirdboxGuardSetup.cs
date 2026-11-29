using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BetterRemoteDesktop;

// Only prepares a user hook. Codex remains responsible for review and trust.
// The executable is an existing stable runtime; multifile runtimes are never copied.
internal static class BirdboxGuardSetup
{
    internal const string Status = "Checking BiRD Call freshness";
    private const int MaximumBytes = 524288;
    private const string Prefix = "powershell.exe -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -Command \"& '";
    private const string Suffix = "' nest-birdbox-alert-guard\"";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal static string Command(string executable) => Prefix + executable.Replace("'", "''") + Suffix;

    internal static bool Install(string executable, string codexHome) => Install(executable, codexHome, null);

    internal static bool Install(string executable, string codexHome, Action? beforeCommit)
    {
        executable = Path.GetFullPath(executable);
        codexHome = Path.GetFullPath(codexHome);
        if (!File.Exists(executable) || executable.Any(char.IsControl))
            throw new InvalidOperationException("The existing BiRD guard runtime is unavailable.");
        string path = Path.Combine(codexHome, "hooks.json");
        byte[]? before = Read(path);
        JsonObject config;
        try
        {
            if (before is null) config = new JsonObject();
            else
            {
                using var input = new StreamReader(new MemoryStream(before), new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
                config = JsonNode.Parse(input.ReadToEnd()) as JsonObject
                    ?? throw new InvalidOperationException("Expected a Codex hooks configuration object. The original was not changed.");
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or DecoderFallbackException)
        { throw new InvalidOperationException("The Codex hooks configuration could not be read. The original was not changed.", ex); }
        var prior = config.DeepClone();
        if (!config.TryGetPropertyValue("hooks", out var hooksNode)) config["hooks"] = hooksNode = new JsonObject();
        if (hooksNode is not JsonObject hooks)
            throw new InvalidOperationException("Expected a Codex hooks event object. The original was not changed.");
        JsonArray groups;
        if (!hooks.TryGetPropertyValue("UserPromptSubmit", out var groupsNode)) groups = new JsonArray();
        else if (groupsNode is JsonArray existing) groups = existing;
        else throw new InvalidOperationException("Expected UserPromptSubmit hook groups. The original was not changed.");
        var desired = Group(executable);
        var merged = new JsonArray();
        bool replaced = false;
        foreach (var group in groups)
        {
            if (group is not JsonObject)
                throw new InvalidOperationException("Expected UserPromptSubmit hook group objects. The original was not changed.");
            if (Owns(group))
            {
                if (!replaced) merged.Add(desired.DeepClone());
                replaced = true;
            }
            else merged.Add(group.DeepClone());
        }
        if (!replaced) merged.Add(desired);
        hooks["UserPromptSubmit"] = merged;
        if (JsonNode.DeepEquals(prior, config)) return false;

        byte[] bytes = new UTF8Encoding(false).GetBytes(config.ToJsonString(Json) + Environment.NewLine);
        Directory.CreateDirectory(codexHome);
        string pending = path + ".birdbox-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(flushToDisk: true); }
            beforeCommit?.Invoke();
            if (!Same(Read(path), before))
                throw new InvalidOperationException("Codex hooks changed during setup. Review the current file and run setup again.");
            if (before is null) File.Move(pending, path);
            else
            {
                string backup = path + ".birdbox-" + Guid.NewGuid().ToString("N") + ".bak";
                File.Replace(pending, path, backup);
                if (!File.ReadAllBytes(backup).SequenceEqual(before))
                {
                    // Preserve the displaced concurrent copy and restore it if
                    // our replacement is still current. Never discard any copy.
                    if (Same(Read(path), bytes))
                    {
                        string displaced = backup + ".replacement";
                        File.Replace(backup, path, displaced);
                    }
                    throw new InvalidOperationException("Codex hooks changed during replacement. The concurrent copy was retained; review hooks.json and its BiRD backup files.");
                }
            }
            return true;
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    private static byte[]? Read(string path)
    {
        if (!File.Exists(path)) return null;
        var file = new FileInfo(path);
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("The Codex hooks file must be a regular file. The original was not changed.");
        if (file.Length > MaximumBytes)
            throw new InvalidOperationException("Review the oversized Codex hooks configuration manually. The original was not changed.");
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length > MaximumBytes)
            throw new InvalidOperationException("Review the oversized Codex hooks configuration manually. The original was not changed.");
        return bytes;
    }

    private static bool Same(byte[]? left, byte[]? right) => left is null ? right is null : right is not null && left.SequenceEqual(right);

    private static JsonObject Group(string executable)
    {
        string command = Command(executable);
        return new JsonObject { ["hooks"] = new JsonArray(new JsonObject {
            ["type"] = "command", ["command"] = command, ["commandWindows"] = command,
            ["timeout"] = 6, ["statusMessage"] = Status }) };
    }

    private static bool Owns(JsonNode group)
    {
        if (group is not JsonObject outer || outer.Count != 1 || outer["hooks"] is not JsonArray { Count: 1 } handlers ||
            handlers[0] is not JsonObject handler || handler["command"] is not JsonValue value || !value.TryGetValue<string>(out var command) ||
            !command.StartsWith(Prefix, StringComparison.Ordinal) || !command.EndsWith(Suffix, StringComparison.Ordinal)) return false;
        string executable = command[Prefix.Length..^Suffix.Length].Replace("''", "'");
        return Path.IsPathFullyQualified(executable) && !executable.Any(char.IsControl) &&
            JsonNode.DeepEquals(group, Group(executable));
    }
}
