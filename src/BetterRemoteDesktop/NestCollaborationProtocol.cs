namespace BetterRemoteDesktop;

public sealed record NestCollaborationCommand(string Op, Guid Agent = default, Guid Recipient = default,
    Guid Id = default, string? Name = null, string? Thread = null, string[]? Projects = null,
    string? Text = null, string? State = null, string? HostId = null, long After = 0,
    string? FileName = null, long Length = 0, string? Sha256 = null, long Offset = 0, byte[]? Data = null,
    string? ExpectedState = null, string? JobTag = null, NestWorkChange? Work = null,
    NestReminderInput? Reminder = null);
public sealed record NestReminderInput(DateTimeOffset DueAt, long? RepeatSeconds = null);
public sealed record NestReminder(Guid Id, Guid Agent, string Text, string? JobTag, DateTimeOffset DueAt,
    long? RepeatSeconds, string State, DateTimeOffset? NextDueAt, Guid? LastMessageId,
    DateTimeOffset? LastDeliveredAt, DateTimeOffset Created, DateTimeOffset Updated);
public sealed record NestHumanReply(Guid OriginalMessage, Guid Recipient, Guid RequestId, string Text);
public sealed record NestAgent(Guid Id, string Owner, string Name, string Thread, string[] Projects,
    string? HostId, string Summary, bool Online, bool Revoked, DateTimeOffset Seen, string? Kind = null);
public sealed record NestAgentMessage(Guid Id, Guid Sender, string SenderOwner, Guid Recipient,
    string Text, string State, string Result, DateTimeOffset Created, DateTimeOffset Updated, string? JobTag = null, string? SenderKind = null, Guid? InReplyTo = null);
public sealed record NestMessageFeedEntry(NestAgentMessage Message, string SenderName, string RecipientName, Guid? AckId);
public sealed record NestMessageReceipt(Guid MessageId, string DeliveryState, Guid? AckId = null);
public sealed record NestInboxStatus(Guid[] Waiting, int Queued, int Capacity);
public sealed record NestAgentEvent(long Cursor, string Kind, Guid Id, DateTimeOffset At);
public sealed record NestAgentArtifact(Guid Id, Guid Sender, Guid Recipient, string Name, long Length,
    string Sha256, long Uploaded, bool Complete, DateTimeOffset Expires, string? JobTag = null);
public sealed record NestMachineCustody(Guid Id, string HostId, Guid Agent, string Thread, string Name, string Owner,
    DateTimeOffset CheckedOut, DateTimeOffset? CheckedIn, string? CheckedInByThread);
public sealed record NestCollaborationReply(string NestId, NestAgent[]? Agents = null,
    NestAgentMessage[]? Messages = null, NestAgentEvent[]? Events = null, long Cursor = 0,
    bool ResetCursor = false, NestAgentArtifact[]? Artifacts = null, byte[]? Data = null,
    NestDevelopmentJob[]? Jobs = null, NestWorkSlice[]? Slices = null, NestWorkRecord[]? Records = null, NestWorkAudit[]? Audit = null,
    NestMachineCustody? Custody = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    NestMessageReceipt? MessageReceipt = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    NestInboxStatus? InboxStatus = null,
    NestMessageFeedEntry[]? MessageFeed = null, NestReminder[]? Reminders = null);

public static class NestCollaborationProtocol
{
    public const string MessageReceiptLookup = "message-receipt";
    public const string InboxStatusLookup = "inbox-status";
    public const int MaxQueuedPerInbox = 128;
    public const int MaxStoredMessages = 2048;
    public static readonly string InboxFull = $"The recipient inbox is full ({MaxQueuedPerInbox} queued messages).";
    public static readonly string MessageStoreFull = $"Nest has reached its stored message limit ({MaxStoredMessages} messages).";
    public const int ChunkBytes = 192 * 1024;
    public const string Header = "X-BiRD-Collaboration";
    public const long MaxArtifactBytes = 64L * 1024 * 1024;
    public const int MaxMessageChars = 4096;
    // String.Length counts UTF-16 code units. Do not trim or normalize the body.
    public static bool ValidMessageText(string? value) => value is { Length: > 0 } &&
        value.Length <= MaxMessageChars && !string.IsNullOrWhiteSpace(value) &&
        !value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'));
    public const int PresenceSeconds = 90;
    public const int MaxRemindersPerAgent = 64;
    public const int MaxRemindersPerAccount = 256;
    public const int MaxActiveReminders = 4096;
    public const int MaxStoredReminders = 8192;
    public const int ReminderRetentionDays = 30;
    public const int MaxStoredReminderTextBytes = 8 * 1024 * 1024;
    public const long MinReminderRepeatSeconds = 60;
    public const long MaxReminderRepeatSeconds = 366L * 24 * 60 * 60;
}
