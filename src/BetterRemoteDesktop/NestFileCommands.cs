using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record NestFileCommand(string Tool, Guid Agent, Guid Recipient, Guid Id,
    string? Path, long Length, string? Sha256, string? JobTag);

internal sealed class NestFileToolFailure(string tool, Guid id, bool attempted, Exception cause) : IOException(
    tool switch
    {
        "bird_send_file" when attempted => $"File send was not confirmed for {id:D}. Inspect bird_file_status and bird_message_receipt with this original ID before any explicit retry. No automatic retry was made.",
        "bird_save_file" => $"File retrieval was not confirmed for {id:D}. Check the destination with bird_local_file_info before any retry. Existing files are never overwritten; no automatic retry was made.",
        "bird_file_status" => $"File status was not confirmed for {id:D}. No transfer was started by this read.",
        _ => "Local file access or checksum verification failed before any transfer request was sent."
    }, cause);

internal static class NestFileCommands
{
    internal static NestFileCommand FromMcp(string tool, JsonElement args)
    {
        string[] allowed = tool switch
        {
            "bird_local_file_info" => ["path"],
            "bird_file_status" => ["agent", "id", "job"],
            "bird_send_file" => ["agent", "recipient", "id", "path", "length", "sha256", "job"],
            "bird_save_file" => ["agent", "id", "output", "length", "sha256", "job"],
            _ => throw new ArgumentException("Unknown file tool.")
        };
        if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal)))
            throw new ArgumentException("Supply only the documented file-tool fields.");
        string Read(string key) => args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! : throw new ArgumentException("Missing or invalid file field: " + key);
        Guid Id(string key) => Guid.TryParse(Read(key), out var id) && id != Guid.Empty ? id : throw new ArgumentException("Use a nonempty UUID: " + key);
        if (tool == "bird_local_file_info") return new(tool, default, default, default, Read("path"), 0, null, null);
        Guid agent = Id("agent"), artifact = Id("id"), recipient = tool == "bird_send_file" ? Id("recipient") : Guid.Empty;
        string? job = args.TryGetProperty("job", out _) ? Read("job") : null;
        if (job is not null && (job.Length is < 3 or > 64 || !char.IsAsciiLetter(job[0]) ||
            job.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))))
            throw new ArgumentException("Supply the existing shared job tag, or omit it for an ordinary file.");
        job = job?.ToUpperInvariant();
        if (tool == "bird_file_status") return new(tool, agent, recipient, artifact, null, 0, null, job);
        if (!args.TryGetProperty("length", out var size) || size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var length) ||
            length is < 0 or > NestCollaborationProtocol.MaxArtifactBytes)
            throw new ArgumentException("Supply the exact file length, from zero to 64 MiB.");
        string hash = Read("sha256");
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new ArgumentException("Supply the exact 64-character SHA-256 hex digest.");
        return new(tool, agent, recipient, artifact, Read(tool == "bird_send_file" ? "path" : "output"), length, hash.ToUpperInvariant(), job);
    }
}
