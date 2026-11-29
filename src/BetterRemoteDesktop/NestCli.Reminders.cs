namespace BetterRemoteDesktop;

internal static partial class NestCli
{
    internal static async Task<NestCollaborationReply> Reminder(string sessionFile,
        NestCollaborationCommand command, CancellationToken ct)
    {
        var session = ReadSession(sessionFile);
        bool mutation = command.Op != "reminder-list";
        try
        {
            var reply = await Collaborate(session, command, ct);
            if (reply.Reminders is not { } reminders || reminders.Any(r => r.Agent != command.Agent) ||
                command.Id != Guid.Empty && (reminders.Any(r => r.Id != command.Id) || mutation && reminders.Length != 1))
                throw new IOException("Nest did not return the expected reminder result.");
            return reply;
        }
        catch (NestSessionProblem) { throw; }
        catch (NestRequestFailed ex) when ((int)ex.Status is >= 400 and < 500 && (int)ex.Status is not (408 or 429)) { throw; }
        catch (Exception ex) when (mutation && ex is (IOException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException))
        { throw new NestReminderOutcomeUncertain(command.Id, ex); }
    }
}
