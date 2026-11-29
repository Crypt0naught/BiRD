using System.Net;

namespace BetterRemoteDesktop;

// Fixed public diagnostics only. Never echo an arbitrary remote error body,
// message text, account identifier, job tag, path, credential or HTTP detail.
internal sealed record NestCollaborationDiagnostic(HttpStatusCode Status, string Code, string Message, string Action)
{
    internal string Description => $"{Code} (HTTP {(int)Status}): {Message} {Action} No automatic retry was made.";

    internal static NestCollaborationDiagnostic? Classify(HttpStatusCode status, string? serverMessage)
    {
        if ((int)status < 400 || status == HttpStatusCode.Unauthorized) return null;
        if (status == HttpStatusCode.BadRequest && serverMessage == "Unknown collaboration operation.") return null;
        if (status == HttpStatusCode.Conflict && (serverMessage == NestCollaborationProtocol.InboxFull ||
            serverMessage == NestCollaborationProtocol.MessageStoreFull || serverMessage == "The message inbox is full.")) return null;
        return (status, serverMessage) switch
        {
            (HttpStatusCode.BadRequest, "An explicit job tag is required (3–64 letters, digits, hyphens or underscores).") => new(status,
                "job-tag-invalid", "The job tag must contain 3–64 ASCII letters, digits, hyphens or underscores and start with a letter.",
                "Use the existing job tag; do not shorten, substitute or infer it from message prose."),
            (HttpStatusCode.NotFound, "Job is unavailable to this account.") => new(status,
                "job-unavailable", "The job is unavailable to the requesting account or a required participant.",
                "Verify the existing job and both participants with its owner. This does not establish whether the job exists; do not switch identities or broaden grants."),
            (HttpStatusCode.Conflict, "Specify this message's job tag explicitly.") => new(status,
                "message-job-tag-required", "The original message's actual job scope is missing or different.",
                "Read its actual envelope and use that exact jobTag with the original message UUID; omit job for an unscoped envelope. Do not infer scope from prose."),
            (HttpStatusCode.Conflict, "Message ID already has different content.") => new(status,
                "message-id-conflict", "This UUID already identifies different message content or scope.",
                "Reconcile the original UUID without resending or reusing it with modified content."),
            (HttpStatusCode.NotFound, "Recipient is unavailable.") => new(status,
                "recipient-unavailable", "The selected recipient is unavailable to this operation.",
                "Verify the existing recipient registration and account access without changing the message UUID or scope."),
            (HttpStatusCode.Conflict, "Message state changed; refresh before acting.") => new(status,
                "message-state-conflict", "The message no longer has the expected prior state.",
                "Read its current envelope and receipt before deciding whether any acknowledgement remains necessary."),
            (HttpStatusCode.BadRequest, _) => new(status, "collaboration-invalid-request", "Nest rejected the collaboration request as invalid.",
                "Check the original UUID, actual envelope scope and supported fields before another action."),
            (HttpStatusCode.Forbidden, _) => new(status, "collaboration-forbidden", "Nest rejected this collaboration operation for the current account.",
                "Verify its existing agent registration and permissions; do not switch identities or broaden access."),
            (HttpStatusCode.NotFound, _) => new(status, "collaboration-unavailable", "The requested collaboration object is unavailable to this operation.",
                "Verify the original UUID, recipient and actual job scope. Unavailability does not prove an earlier send was absent."),
            (HttpStatusCode.Conflict, _) => new(status, "collaboration-conflict", "Nest rejected a conflicting collaboration operation.",
                "Read the current object and exact-ID receipt before retrying; do not resend or change scope to bypass the conflict."),
            _ => new(status, "collaboration-outcome-uncertain", "Nest did not confirm the collaboration result.",
                "Inspect the original UUID and its actual scope before any further mutation; do not resend an uncertain message.")
        };
    }
}
