using System.Text.Json;

namespace BetterRemoteDesktop;

internal static partial class NestCli
{
    internal static async Task<NestCollaborationReply> Collaborate(string sessionFile, NestCollaborationCommand command, CancellationToken ct)
    {
        var session = ReadSession(sessionFile);
        return await Collaborate(session, command, ct);
    }
    private static async Task<NestCollaborationReply> Collaborate(Session session, NestCollaborationCommand command, CancellationToken ct) =>
        (await Send(session.Relay, new NestCommand("collaboration", Collaboration: command), session.Login.Token, ct)).Collaboration
        ?? throw new IOException("Nest does not support agent collaboration.");

    internal sealed record AlertSession(Uri Nest, string Account);

    private static AlertSession AlertIdentity(Session session) =>
        new(NestProtocol.AccountUri(session.Relay), session.Login.Username.ToLowerInvariant());

    internal static AlertSession ReadAlertSession(string sessionFile) => AlertIdentity(ReadSession(sessionFile));

    internal static Task<NestCollaborationReply> CollaborateForAlert(string sessionFile, AlertSession expected,
        NestCollaborationCommand command, CancellationToken ct)
    {
        var session = ReadSession(sessionFile);
        if (AlertIdentity(session) != expected)
            throw new InvalidDataException("The protected Nest session changed accounts or servers.");
        return Collaborate(session, command, ct);
    }

    internal static Task<NestMessageReceipt> LookupMessageReceipt(string sessionFile, Guid agent, Guid messageId, string? jobTag, CancellationToken ct) =>
        LookupMessageReceipt(ReadSession(sessionFile), agent, messageId, jobTag, ct);

    private static async Task<NestMessageReceipt> LookupMessageReceipt(Session session, Guid agent, Guid messageId, string? jobTag, CancellationToken ct)
    {
        var reply = await Collaborate(session, new(NestCollaborationProtocol.MessageReceiptLookup, agent, Id: messageId, JobTag: jobTag), ct);
        if (reply.MessageReceipt is not { } receipt || receipt.MessageId != messageId)
            throw new IOException("Nest did not return a receipt for the requested message ID.");
        return receipt;
    }

    private static async Task CollaborationCli(string command, Options options, Session session, CancellationToken ct)
    {
        if (command == "nest-message-receipt")
        {
            string? job = options.Has("job-tag") ? options.Required("job-tag") : null;
            Program.Print(await LookupMessageReceipt(session, Guid.Parse(options.Required("agent-id")), Guid.Parse(options.Required("id")), job, ct));
            return;
        }
        if (command == "nest-custody")
        {
            string op = options.Required("op");
            if (op is not ("status" or "checkout" or "checkin")) throw new ArgumentException("Use status, checkout or checkin.");
            Guid agentId = options.Has("agent-id") ? Guid.Parse(options.Required("agent-id")) : Guid.Empty;
            Guid custodyId = op == "status" ? Guid.Empty : Guid.Parse(options.Required("id"));
            Program.Print(await Collaborate(session, new("custody-" + op, agentId, Id: custodyId, HostId: options.Required("machine")), ct));
            return;
        }
        if (command == "nest-agents")
        {
            string[] projects = options.Has("projects") ? options.Required("projects").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            Program.Print(await Collaborate(session, new("directory", Projects: projects), ct));
            return;
        }
        if (command is "nest-agent" or "nest-job")
        {
            // A bounded structured request covers the versioned protocol without
            // requiring agents to parse prose or shell-escape message bodies.
            var file = new FileInfo(options.Required("request-file"));
            if (file.Length > 15000) throw new ArgumentException("Collaboration request is too large.");
            var request = JsonSerializer.Deserialize<NestCollaborationCommand>(await File.ReadAllTextAsync(file.FullName, ct), Wire.Json)
                ?? throw new ArgumentException("Supply a collaboration request JSON object.");
            if (command == "nest-job" && !request.Op.StartsWith("job-", StringComparison.Ordinal)) throw new ArgumentException("nest-job requires a job operation.");
            Program.Print(await Collaborate(session, request, ct));
            return;
        }
        if (command == "nest-agent-watch")
        {
            long after = long.Parse(options.Get("after", "0"), System.Globalization.CultureInfo.InvariantCulture);
            do
            {
                var result = await Collaborate(session, new("events", After: after), ct);
                if (result.ResetCursor || result.Events is { Length: > 0 }) Program.Print(result);
                after = result.Cursor;
                await Task.Delay(1000, ct);
            } while (!ct.IsCancellationRequested);
            return;
        }
        Guid agent = Guid.Parse(options.Required("agent-id")), id = Guid.Parse(options.Required("id"));
        string? jobTag = options.Has("job-tag") ? options.Required("job-tag") : null;
        Task<NestCollaborationReply> Call(NestCollaborationCommand request, CancellationToken token) => Collaborate(session, request with { JobTag = jobTag }, token);
        if (command == "nest-agent-send-file")
        {
            string path = Path.GetFullPath(options.Required("path"));
            var artifact = await NestArtifactTransfer.Upload(Call, agent, Guid.Parse(options.Required("recipient")), id,
                path, new TransferProgress(id, new FileInfo(path).Length, true), ct);
            Program.Print(await Call(new("artifact-status", agent, Id: artifact.Id), ct));
        }
        else
        {
            string output = Path.GetFullPath(options.Required("out"));
            var metadata = (await Call(new("artifact-status", agent, Id: id), ct)).Artifacts?.SingleOrDefault()
                ?? throw new IOException("Nest returned no file metadata.");
            var artifact = await NestArtifactTransfer.Download(Call, agent, id, output, new TransferProgress(id, metadata.Length, false), ct);
            Program.Print(new { saved = true, id, path = output, sha256 = artifact.Sha256 });
        }
    }
    private sealed class TransferProgress(Guid id, long total, bool uploading) : IProgress<long>
    {
        public void Report(long bytes)
        {
            if (uploading) Program.Print(new { type = "artifact_progress", id, uploaded = bytes, total });
            else Program.Print(new { type = "artifact_progress", id, downloaded = bytes, total });
        }
    }
}
