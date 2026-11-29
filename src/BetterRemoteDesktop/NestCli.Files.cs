using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static partial class NestCli
{
    internal static async Task<object> FileTool(Options options, string name, JsonElement args, CancellationToken ct)
    {
        var input = NestFileCommands.FromMcp(name, args);
        bool attempted = false;
        try
        {
            string? protectedSession = options.Has("session") ? options.Required("session") : null;
            if (name == "bird_local_file_info")
            {
                using var local = NestLocalFileGuard.ForRead(input.Path!, protectedSession);
                var file = local.Source ?? throw new IOException("No source stream.");
                if (file.Length > NestCollaborationProtocol.MaxArtifactBytes) throw new ArgumentException("Nest files are limited to 64 MiB.");
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
                return new { adapterHost = Environment.MachineName, path = local.Path, name = System.IO.Path.GetFileName(local.Path), length = file.Length, sha256 = hash };
            }
            // The existing protected identity is read only by the normal Nest client.
            var session = ReadSession(options.Required("session"));
            NestAgentMessage? notification = null;
            async Task<NestCollaborationReply> Call(NestCollaborationCommand command, CancellationToken token)
            {
                attempted = true;
                var reply = await Collaborate(session, command with { JobTag = input.JobTag }, token);
                if (command.Op == "send") notification = reply.Messages is [var message] ? message : null;
                return reply;
            }
            if (name == "bird_file_status")
            {
                var reply = await Call(new("artifact-status", input.Agent, Id: input.Id), ct);
                return new { artifact = ValidateFileStatus(reply, input) };
            }
            if (name == "bird_send_file")
            {
                using var source = NestLocalFileGuard.ForRead(input.Path!, protectedSession);
                var artifact = await NestArtifactTransfer.UploadPinned(Call, input.Agent, input.Recipient, input.Id,
                    source.Path, input.Length, input.Sha256!, input.JobTag, null, ct);
                if (notification is null) throw new IOException("Missing file notice result.");
                return new { stored = true, checksumVerified = true, artifact,
                    notification = new { id = notification.Id, state = notification.State } };
            }
            using var destination = NestLocalFileGuard.ForWrite(input.Path!, protectedSession);
            var saved = await NestArtifactTransfer.DownloadPinned(Call, input.Agent, input.Id,
                destination.Path, input.Length, input.Sha256!, input.JobTag, null, ct,
                (temporary, output) => destination.Publish(temporary, output, input.Length, input.Sha256!));
            return new { saved = true, checksumVerified = true, adapterHost = Environment.MachineName,
                path = destination.Path, length = saved.Length, sha256 = saved.Sha256, artifact = saved };
        }
        catch (NestSessionProblem) { throw; }
        catch (ArgumentException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or
            OperationCanceledException or JsonException)
        { throw new NestFileToolFailure(name, input.Id, attempted, ex); }
    }

    private static NestAgentArtifact ValidateFileStatus(NestCollaborationReply reply, NestFileCommand input)
    {
        if (string.IsNullOrWhiteSpace(reply.NestId) || reply.NestId.Length > 128 || reply.NestId.Any(char.IsControl) || reply.Artifacts is not [var a] ||
            a.Id != input.Id || a.Sender == Guid.Empty || a.Recipient == Guid.Empty || a.Sender != input.Agent && a.Recipient != input.Agent ||
            a.Length is < 0 or > NestCollaborationProtocol.MaxArtifactBytes || a.Uploaded < 0 || a.Uploaded > a.Length ||
            a.Complete && a.Uploaded != a.Length || a.Sha256 is not { Length: 64 } || !a.Sha256.All(Uri.IsHexDigit) ||
            !string.Equals(a.JobTag, input.JobTag, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(a.Name) || a.Name.Length > 160 || a.Name is "." or ".." ||
            System.IO.Path.GetFileName(a.Name) != a.Name || a.Name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || a.Name.Any(char.IsControl))
            throw new IOException("Invalid artifact status response.");
        return a;
    }
}
