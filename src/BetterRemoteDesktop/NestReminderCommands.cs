using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BetterRemoteDesktop;

internal sealed class NestReminderOutcomeUncertain(Guid id, Exception cause) : IOException(
    $"Reminder outcome is uncertain for {id:D}. Use reminder-list with this original ID to inspect it. No automatic retry was made.", cause);

internal static partial class NestReminderCommands
{
    private const long MaxRepeatSeconds = 366L * 24 * 60 * 60;
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetDate();

    internal static NestCollaborationCommand FromMcp(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Any(p =>
            p.Name is not ("agent" or "op" or "id" or "text" or "dueAt" or "repeatSeconds" or "job" or "after")))
            throw new ArgumentException("Use only reminder fields; the recipient is always your own registered agent.");
        string? Read(string key) => args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : args.TryGetProperty(key, out _) ? throw new ArgumentException("Invalid reminder field: " + key) : null;
        long? repeat = args.TryGetProperty("repeatSeconds", out var seconds)
            ? seconds.ValueKind == JsonValueKind.Number && seconds.TryGetInt64(out var number) ? number
                : throw new ArgumentException("Use an integer repeatSeconds.") : null;
        long? after = args.TryGetProperty("after", out var cursor)
            ? cursor.ValueKind == JsonValueKind.Number && cursor.TryGetInt64(out var cursorNumber) ? cursorNumber
                : throw new ArgumentException("Use an integer after cursor.") : null;
        return Create(Read("op"), Read("agent"), Read("id"), Read("text"), Read("dueAt"), repeat, Read("job"), after);
    }

    internal static NestCollaborationCommand FromCli(Options options)
    {
        if (options.Keys.Any(key => key is not ("session" or "timeout" or "codex-thread" or "agent-id" or "op" or
            "id" or "text-file" or "at" or "repeat-seconds" or "job-tag" or "after")))
            throw new ArgumentException("Unsupported reminder option; the recipient is always your own registered agent.");
        string? Read(string key) => options.Has(key) ? options.Required(key) : null;
        long? repeat = options.Has("repeat-seconds")
            ? long.TryParse(options.Required("repeat-seconds"), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value
                : throw new ArgumentException("Use integer --repeat-seconds.") : null;
        string? text = null;
        if (options.Has("text-file"))
        {
            string path = options.Required("text-file");
            if (new FileInfo(path).Length > 4L * NestCollaborationProtocol.MaxMessageChars)
                throw new ArgumentException("Reminder text is too long.");
            text = File.ReadAllText(path, new UTF8Encoding(false, true));
        }
        long? after = options.Has("after")
            ? long.TryParse(options.Required("after"), NumberStyles.None, CultureInfo.InvariantCulture, out var cursor) ? cursor
                : throw new ArgumentException("Use an integer --after cursor.") : null;
        return Create(Read("op"), Read("agent-id"), Read("id"), text, Read("at"), repeat, Read("job-tag"), after);
    }

    private static NestCollaborationCommand Create(string? op, string? agentValue, string? idValue,
        string? text, string? dueValue, long? repeat, string? job, long? after)
    {
        if (op is not ("create" or "list" or "pause" or "resume" or "cancel"))
            throw new ArgumentException("Use create, list, pause, resume or cancel.");
        if (!Guid.TryParse(agentValue, out var agent) || agent == Guid.Empty)
            throw new ArgumentException("Supply your existing registered agent UUID.");
        Guid id = Guid.Empty;
        if (idValue is not null && (!Guid.TryParse(idValue, out id) || id == Guid.Empty) || op != "list" && idValue is null)
            throw new ArgumentException("Supply the original reminder UUID, or a new UUID for create.");
        if (after is < 0 || after is not null && op != "list" || after is > 0 && id != Guid.Empty)
            throw new ArgumentException("Use a nonnegative after cursor only for a list without an exact ID.");
        if (op != "create")
        {
            if (text is not null || dueValue is not null || repeat is not null || job is not null)
                throw new ArgumentException("Date, text, recurrence and job belong only to create.");
            return new("reminder-" + op, agent, Id: id, After: after ?? 0);
        }
        if (string.IsNullOrWhiteSpace(text) || text.Length > NestCollaborationProtocol.MaxMessageChars || text.Contains('\0'))
            throw new ArgumentException("Supply reminder text of 1–4096 characters.");
        if (dueValue is null || !OffsetDate().IsMatch(dueValue) ||
            !DateTimeOffset.TryParse(dueValue, CultureInfo.InvariantCulture, DateTimeStyles.None, out var due))
            throw new ArgumentException("Supply an RFC3339 date with seconds and an explicit UTC Z or offset.");
        if (repeat is not null && (repeat < 60 || repeat > MaxRepeatSeconds))
            throw new ArgumentException("The repeat interval must be 60–31622400 seconds.");
        if (job is not null && (job.Length is < 3 or > 64 || !char.IsAsciiLetter(job[0]) || job.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))))
            throw new ArgumentException("Use an existing shared job tag, or omit it for an ordinary reminder.");
        return new("reminder-create", agent, Id: id, Text: text, JobTag: job,
            Reminder: new NestReminderInput(due.ToUniversalTime(), repeat));
    }
}
