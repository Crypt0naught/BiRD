using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestCollaboration
{
    // This is an explicit local administration principal, never a Nest login or a Codex chat.
    internal const string LocalHumanOwner = "local Nest administrator";
    private bool IsHuman(Guid agent) => db.Number("SELECT COUNT(*) FROM human_senders WHERE agent=?", Id(agent)) != 0;
    private bool SenderAvailable(NestAgent agent, Func<string, bool> member, Func<string, bool> humanMember) =>
        agent.Kind == "human" ? humanMember(agent.Owner) : member(agent.Owner);

    internal NestMessageReceipt SendHumanReply(string owner, bool admin, NestHumanReply reply,
        Func<string, bool> member, Func<string, bool> humanMember)
    {
        lock (gate)
        {
            RequireId(reply.RequestId); RequireId(reply.OriginalMessage); RequireId(reply.Recipient);
            if (!Text(reply.Text, NestCollaborationProtocol.MaxMessageChars, multiline: true)) Reject(400, "Supply a reply of 1–4096 characters.");
            if (FindMessage(reply.RequestId) is { } previous)
            {
                var prior = db.Query("SELECT original,owner FROM human_replies WHERE message=?", Id(reply.RequestId)).SingleOrDefault();
                if (prior is null || prior[0] != Id(reply.OriginalMessage) || prior[1] != owner ||
                    previous.SenderOwner != owner || previous.Recipient != reply.Recipient || previous.Text != reply.Text)
                    Reject(409, "This request UUID already identifies different content or another sender.");
                return HumanReplyReceipt(owner, reply.RequestId);
            }
            var original = FindMessage(reply.OriginalMessage);
            if (original is null || original.JobTag is null && original.Updated < clock().AddMilliseconds(-UnscopedMessageRetentionMs))
                Reject(404, "The original message is unavailable.");
            var from = FindAgent(original!.Sender)!; var to = FindAgent(original.Recipient)!;
            if (!admin && from.Owner != owner && to.Owner != owner) Reject(404, "The original message is unavailable.");
            if (reply.Recipient != original.Sender && reply.Recipient != original.Recipient)
                Reject(403, "Choose a participant in the original message as the recipient.");
            var recipient = FindAgent(reply.Recipient);
            if (recipient is null || recipient.Revoked || !SenderAvailable(recipient, member, humanMember)) Reject(404, "Recipient is unavailable.");
            // Administrator feed visibility never grants job membership or changes scope.
            if (original.JobTag is { } job) { RequireWorkMember(job, owner); RequireWorkMember(job, recipient!.Owner); }
            return db.Transaction(() =>
            {
                if (db.Number("SELECT COUNT(*) FROM messages WHERE recipient=? AND state='queued'", Id(reply.Recipient)) >= NestCollaborationProtocol.MaxQueuedPerInbox)
                    Reject(409, NestCollaborationProtocol.InboxFull);
                if (db.Number("SELECT COUNT(*) FROM messages") >= NestCollaborationProtocol.MaxStoredMessages) Reject(409, NestCollaborationProtocol.MessageStoreFull);
                Guid human = HumanSender(owner);
                long now = clock().ToUnixTimeMilliseconds();
                db.Query("INSERT INTO messages VALUES(?,?,?,?,'queued','',?,?,?)", Id(reply.RequestId), Id(human), Id(reply.Recipient), reply.Text, now, now, original.JobTag);
                db.Query("INSERT INTO human_replies VALUES(?,?,?)", Id(reply.RequestId), Id(reply.OriginalMessage), owner);
                Event("message", reply.RequestId, owner, recipient!.Owner);
                return new NestMessageReceipt(reply.RequestId, "queued");
            });
        }
    }

    private Guid HumanSender(string owner)
    {
        var existing = db.Query("SELECT agent FROM human_senders WHERE owner=?", owner).SingleOrDefault();
        if (existing is not null) return Guid.Parse(existing[0]!);
        if (db.Number("SELECT COUNT(*) FROM agents") >= 4096 || db.Number("SELECT COUNT(*) FROM agents WHERE revoked=0") >= 256 ||
            db.Number("SELECT COUNT(*) FROM agents WHERE owner=? AND revoked=0", owner) >= 64) Reject(409, "Nest has reached its sender directory limit.");
        Guid agent = Guid.NewGuid();
        string name = owner == LocalHumanOwner ? "Human · local Nest administrator" : "Human · " + owner;
        db.Query("INSERT INTO agents VALUES(?,?,?,?,NULL,'Human account reply',?,'',0)", Id(agent), owner, name, "@human/" + Id(agent), clock().ToUnixTimeMilliseconds());
        db.Query("INSERT INTO human_senders VALUES(?,?)", Id(agent), owner);
        return agent;
    }

    // Only the author can resolve an uncertain request; this performs no pruning, receipt or other write.
    internal NestMessageReceipt HumanReplyReceipt(string owner, Guid requestId)
    {
        lock (gate)
        {
            RequireId(requestId);
            var row = db.Query("SELECT m.state,d.ack_id,m.job FROM human_replies r JOIN messages m ON m.id=r.message " +
                "LEFT JOIN message_delivery_acks d ON d.message_id=m.id WHERE r.message=? AND r.owner=? AND (m.job IS NOT NULL OR m.updated>=?)",
                Id(requestId), owner, clock().ToUnixTimeMilliseconds() - UnscopedMessageRetentionMs).SingleOrDefault();
            if (row is null || !WorkVisible(row[2], owner)) return new(requestId, "unknown");
            Guid? ack = row[1] is { } raw ? Guid.Parse(raw) : null;
            return new(requestId, ack is not null || row[0] is "accepted" or "completed" ? "delivered" : row[0] == "queued" ? "queued" : "unknown", ack);
        }
    }
}
