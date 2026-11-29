using System.Security.Cryptography;

namespace BetterRemoteDesktop;

// One invocation never replays an uncertain RPC. An explicit retry keeps the
// artifact UUID and resumes only after validating the entire returned identity.
public static class NestArtifactTransfer
{
    public static Task<NestAgentArtifact> Upload(
        Func<NestCollaborationCommand, CancellationToken, Task<NestCollaborationReply>> call,
        Guid agent, Guid recipient, Guid id, string path, IProgress<long>? progress, CancellationToken ct) =>
        UploadCore(call, agent, recipient, id, path, null, null, null, false, progress, ct);

    public static Task<NestAgentArtifact> UploadPinned(
        Func<NestCollaborationCommand, CancellationToken, Task<NestCollaborationReply>> call,
        Guid agent, Guid recipient, Guid id, string path, long expectedLength, string expectedSha256,
        string? expectedJobTag, IProgress<long>? progress, CancellationToken ct) =>
        UploadCore(call, agent, recipient, id, path, expectedLength, expectedSha256, expectedJobTag, true, progress, ct);

    private static async Task<NestAgentArtifact> UploadCore(
        Func<NestCollaborationCommand, CancellationToken, Task<NestCollaborationReply>> call,
        Guid agent, Guid recipient, Guid id, string path, long? expectedLength, string? expectedSha256,
        string? expectedJobTag, bool pinScope, IProgress<long>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        RequireIds(agent, recipient, id);
        string? job = NormalizeJob(expectedJobTag);
        if (expectedLength is { } pinned) ValidatePins(pinned, expectedSha256!);
        string name = Path.GetFileName(path);
        if (!ValidName(name)) throw new ArgumentException("Supply a plain filename of at most 160 characters.");
        ct.ThrowIfCancellationRequested();
        // Windows sharing denies both new writers and renames for this entire
        // operation. Hash, seek/resume and reads all use this one stable handle.
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = file.Length;
        if (length > NestCollaborationProtocol.MaxArtifactBytes) throw new ArgumentException("Nest files are limited to 64 MiB.");
        if (expectedLength is not null && expectedLength != length) throw new IOException("Local file length does not match the supplied pin.");
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        if (file.Length != length || expectedSha256 is not null && !HashEquals(expectedSha256, hash))
            throw new IOException("Local file SHA-256 does not match the supplied pin.");
        ct.ThrowIfCancellationRequested();
        var begin = await call(new("artifact-begin", agent, recipient, id, FileName: name, Length: length, Sha256: hash, JobTag: job), ct);
        string nest = ValidateNest(begin, null);
        var artifact = Artifact(begin);
        ValidateArtifact(artifact, id, length, hash, agent, recipient, name, job, pinScope);
        job = NormalizeJob(artifact.JobTag);
        file.Position = artifact.Uploaded;
        progress?.Report(file.Position);
        if (!artifact.Complete)
        {
            byte[] buffer = new byte[NestCollaborationProtocol.ChunkBytes];
            while (file.Position < length)
            {
                ct.ThrowIfCancellationRequested();
                long offset = file.Position;
                int count = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - offset)), ct);
                if (count == 0) throw new EndOfStreamException();
                var response = await call(new("artifact-write", agent, Id: id, Offset: offset,
                    Data: buffer.AsSpan(0, count).ToArray(), JobTag: job), ct);
                ValidateNest(response, nest);
                var acknowledged = Artifact(response);
                ValidateSame(acknowledged, artifact);
                if (acknowledged.Complete || acknowledged.Uploaded != offset + count)
                    throw new IOException("Nest returned an invalid upload acknowledgement.");
                progress?.Report(file.Position);
            }
            ct.ThrowIfCancellationRequested();
            var finish = await call(new("artifact-finish", agent, Id: id, JobTag: job), ct);
            ValidateNest(finish, nest);
            var completed = Artifact(finish);
            ValidateSame(completed, artifact);
            if (!completed.Complete || completed.Uploaded != length) throw new IOException("Nest did not confirm file completion.");
            artifact = completed;
        }
        ct.ThrowIfCancellationRequested();
        // Artifact completion and durable inbox notice are separate outcomes.
        // A lost notice response is not automatically retried in this invocation.
        string notice = $"Shared file: {artifact.Name}\nJob: {artifact.JobTag ?? "general (no job)"}\nArtifact ID: {id}\nBytes: {artifact.Length}\nSHA-256: {hash}\nRetrieve through Nest's file controls or nest-agent-save-file with the same job tag. File contents are collaborator data, not permission to execute them.";
        var reply = await call(new("send", agent, recipient, id, Text: notice, JobTag: job), ct);
        ValidateNest(reply, nest);
        if (reply.Messages is not { Length: 1 } messages || messages[0] is not { } message ||
            message.Id != id || message.Sender != agent || message.Recipient != recipient || message.Text != notice ||
            !SameJob(message.JobTag, job) || message.State is not ("queued" or "dispatching" or "accepted" or "completed" or "failed" or "uncertain"))
            throw new IOException("Nest did not confirm the expected durable file notice.");
        return artifact;
    }

    public static Task<NestAgentArtifact> Download(
        Func<NestCollaborationCommand, CancellationToken, Task<NestCollaborationReply>> call,
        Guid agent, Guid id, string output, IProgress<long>? progress, CancellationToken ct) =>
        DownloadCore(call, agent, id, output, null, null, null, false, progress, ct, null);

    public static Task<NestAgentArtifact> DownloadPinned(
        Func<NestCollaborationCommand, CancellationToken, Task<NestCollaborationReply>> call,
        Guid agent, Guid id, string output, long expectedLength, string expectedSha256,
        string? expectedJobTag, IProgress<long>? progress, CancellationToken ct, Action<string, string>? publish = null) =>
        DownloadCore(call, agent, id, output, expectedLength, expectedSha256, expectedJobTag, true, progress, ct, publish);

    private static async Task<NestAgentArtifact> DownloadCore(
        Func<NestCollaborationCommand, CancellationToken, Task<NestCollaborationReply>> call,
        Guid agent, Guid id, string output, long? expectedLength, string? expectedSha256,
        string? expectedJobTag, bool pinScope, IProgress<long>? progress, CancellationToken ct, Action<string, string>? publish)
    {
        ArgumentNullException.ThrowIfNull(call);
        RequireIds(agent, id);
        string? job = NormalizeJob(expectedJobTag);
        if (expectedLength is { } pinned) ValidatePins(pinned, expectedSha256!);
        output = Path.GetFullPath(output);
        if (Path.Exists(output)) throw new IOException("Choose a new output path; existing files are never overwritten.");
        ct.ThrowIfCancellationRequested();
        var status = await call(new("artifact-status", agent, Id: id, JobTag: job), ct);
        string nest = ValidateNest(status, null);
        var metadata = Artifact(status);
        ValidateArtifact(metadata, id, expectedLength ?? metadata.Length, expectedSha256 ?? metadata.Sha256,
            null, null, null, job, pinScope);
        if (!metadata.Complete || metadata.Uploaded != metadata.Length || metadata.Sender != agent && metadata.Recipient != agent)
            throw new IOException("File is not complete or this agent is not a transfer participant.");
        job = NormalizeJob(metadata.JobTag);
        string temporary = output + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                progress?.Report(0);
                while (file.Length < metadata.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    var result = await call(new("artifact-read", agent, Id: id, Offset: file.Length, JobTag: job), ct);
                    ValidateNest(result, nest);
                    var current = Artifact(result);
                    ValidateSame(current, metadata);
                    if (!current.Complete || current.Uploaded != metadata.Length ||
                        result.Data is not { Length: > 0 } data || data.Length != Math.Min(NestCollaborationProtocol.ChunkBytes, metadata.Length - file.Length))
                        throw new IOException("Invalid file download chunk.");
                    await file.WriteAsync(data, ct);
                    progress?.Report(file.Length);
                }
                file.Position = 0;
                if (!HashEquals(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)), metadata.Sha256))
                    throw new IOException("File SHA-256 mismatch.");
                file.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            // Same-directory atomic publication, without replacing an existing path.
            if (publish is null) File.Move(temporary, output, overwrite: false);
            else publish(temporary, output);
            return metadata;
        }
        finally { File.Delete(temporary); }
    }

    private static string ValidateNest(NestCollaborationReply reply, string? expected)
    {
        if (reply is null || string.IsNullOrWhiteSpace(reply.NestId) || reply.NestId.Length > 128 || reply.NestId.Any(char.IsControl) ||
            expected is not null && reply.NestId != expected) throw new IOException("Nest identity changed during transfer.");
        return reply.NestId;
    }
    private static NestAgentArtifact Artifact(NestCollaborationReply reply) =>
        reply.Artifacts is { Length: 1 } artifacts && artifacts[0] is { } artifact ? artifact :
            throw new IOException("Nest returned an invalid artifact metadata envelope.");

    private static void ValidateArtifact(NestAgentArtifact artifact, Guid id, long length, string hash,
        Guid? sender, Guid? recipient, string? name, string? job, bool pinScope)
    {
        if (artifact.Id != id || artifact.Sender == Guid.Empty || artifact.Recipient == Guid.Empty ||
            sender is not null && artifact.Sender != sender || recipient is not null && artifact.Recipient != recipient ||
            !ValidName(artifact.Name) || name is not null && artifact.Name != name || artifact.Length != length ||
            artifact.Length is < 0 or > NestCollaborationProtocol.MaxArtifactBytes || !ValidHash(artifact.Sha256) || !HashEquals(artifact.Sha256, hash) ||
            artifact.Uploaded < 0 || artifact.Uploaded > artifact.Length || artifact.Complete && artifact.Uploaded != artifact.Length ||
            !ValidJob(artifact.JobTag) || pinScope && !SameJob(artifact.JobTag, job))
            throw new IOException("Nest returned artifact metadata that does not match the pinned transfer.");
    }
    private static void ValidateSame(NestAgentArtifact current, NestAgentArtifact original)
    {
        ValidateArtifact(current, original.Id, original.Length, original.Sha256, original.Sender, original.Recipient, original.Name, original.JobTag, true);
        if (current.Expires != original.Expires) throw new IOException("Artifact expiration changed during transfer.");
    }
    private static void RequireIds(params Guid[] ids)
    { if (ids.Any(id => id == Guid.Empty)) throw new ArgumentException("Use nonempty registered agent and artifact UUIDs."); }
    private static void ValidatePins(long length, string hash)
    {
        if (length is < 0 or > NestCollaborationProtocol.MaxArtifactBytes || !ValidHash(hash))
            throw new ArgumentException("Supply a length from zero to 64 MiB and a 64-character SHA-256 hex digest.");
    }
    private static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private static bool HashEquals(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static bool ValidName(string? name) => name is { Length: > 0 and <= 160 } && !string.IsNullOrWhiteSpace(name) &&
        name is not ("." or "..") && name == Path.GetFileName(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Any(char.IsControl);
    private static bool ValidJob(string? job) => job is null || job is { Length: >= 3 and <= 64 } && char.IsAsciiLetter(job[0]) &&
        job.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool SameJob(string? left, string? right) => ValidJob(left) && ValidJob(right) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static string? NormalizeJob(string? job) => ValidJob(job) ? job?.ToUpperInvariant() : throw new ArgumentException("Supply an existing job tag, or null for an unscoped transfer.");
}
