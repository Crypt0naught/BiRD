using System.Security.Cryptography;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed class CollaborationRejected(int status, string message) : Exception(message)
{
    internal int Status { get; } = status;
}

internal sealed record CollaborationSnapshot(byte[] Database, Dictionary<Guid, byte[]> Files);

internal sealed partial class NestCollaboration : IDisposable
{
    private readonly NestSqlite db;
    private readonly string directory, boot = Guid.NewGuid().ToString("N");
    private readonly object gate = new();
    private readonly Func<DateTimeOffset> clock;
    private long nextPrune;
    internal string NestId { get; }
    private const string AgentColumns = "id,owner,name,thread,host,summary,seen,boot,revoked";
    private const string MessageColumns = "m.id,m.sender,a.owner,m.recipient,m.text,m.state,m.result,m.created,m.updated,m.job";
    private const string ArtifactColumns = "id,sender,recipient,name,length,hash,uploaded,complete,expires,job";
    private const long StorageLimit = NestCollaborationProtocol.MaxArtifactBytes;
    private const long UnscopedMessageRetentionMs = 7L * 86_400_000;

    internal NestCollaboration(string directory, Func<DateTimeOffset>? clock = null)
    {
        this.directory = Path.GetFullPath(directory);
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        Identity.ProtectDirectory(this.directory);
        db = new NestSqlite(Path.Combine(this.directory, "collaboration.db"));
        try
        {
            db.Query("PRAGMA journal_mode=WAL");
            db.Query("PRAGMA synchronous=FULL");
            db.Query("PRAGMA journal_size_limit=16777216");
            long version = db.Number("PRAGMA user_version");
            if (version is not (0 or 1 or 2)) throw new InvalidDataException("Unsupported Nest collaboration schema.");
            if (version == 0) db.Transaction(() =>
            {
                db.Query("CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL)");
                db.Query("INSERT INTO meta VALUES('nest',?)", Guid.NewGuid().ToString("N"));
                db.Query("CREATE TABLE agents(id TEXT PRIMARY KEY,owner TEXT NOT NULL,name TEXT NOT NULL,thread TEXT NOT NULL,host TEXT,summary TEXT NOT NULL,seen INTEGER NOT NULL,boot TEXT NOT NULL,revoked INTEGER NOT NULL,UNIQUE(owner,thread))");
                db.Query("CREATE TABLE projects(agent TEXT REFERENCES agents(id),tag TEXT NOT NULL,PRIMARY KEY(agent,tag))");
                db.Query("CREATE INDEX project_tag ON projects(tag)");
                db.Query("CREATE TABLE messages(id TEXT PRIMARY KEY,sender TEXT NOT NULL REFERENCES agents(id),recipient TEXT NOT NULL REFERENCES agents(id),text TEXT NOT NULL,state TEXT NOT NULL,result TEXT NOT NULL,created INTEGER NOT NULL,updated INTEGER NOT NULL)");
                db.Query("CREATE INDEX message_inbox ON messages(recipient,created)");
                db.Query("CREATE TABLE artifacts(id TEXT PRIMARY KEY,sender TEXT NOT NULL REFERENCES agents(id),recipient TEXT NOT NULL REFERENCES agents(id),name TEXT NOT NULL,length INTEGER NOT NULL,hash TEXT NOT NULL,uploaded INTEGER NOT NULL,complete INTEGER NOT NULL,expires INTEGER NOT NULL)");
                db.Query("CREATE TABLE events(cursor INTEGER PRIMARY KEY AUTOINCREMENT,kind TEXT NOT NULL,id TEXT NOT NULL,a TEXT,b TEXT,at INTEGER NOT NULL)");
                db.Query("PRAGMA user_version=1");
                return true;
            });
            if (version < 2) MigrateWork();
            InitializeMachineCustody();
            db.Query("CREATE TABLE IF NOT EXISTS message_delivery_acks(message_id TEXT PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE, ack_id TEXT NOT NULL UNIQUE)");
            db.Query("CREATE TABLE IF NOT EXISTS human_senders(agent TEXT PRIMARY KEY REFERENCES agents(id),owner TEXT NOT NULL UNIQUE)");
            db.Query("CREATE TABLE IF NOT EXISTS human_replies(message TEXT PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,original TEXT NOT NULL,owner TEXT NOT NULL)");
            InitializeReminders();
            NestId = db.Query("SELECT value FROM meta WHERE key='nest'")[0][0]!;
            RecoverWorkLeases();
        }
        catch { db.Dispose(); throw; }
    }

    internal NestCollaborationReply Execute(string owner, NestCollaborationCommand command,
        Func<string, bool> member, Func<string, bool> canAssign, Func<string, bool>? canUseCustody = null, bool admin = false, Func<string, bool>? humanMember = null)
    {
        lock (gate)
        {
            if (command.Op == NestCollaborationProtocol.MessageReceiptLookup)
                return new(NestId, MessageReceipt: LookupMessageReceipt(owner, command));
            Prune();
            return db.Transaction(() => command.Op is "custody-status" or "custody-checkout" or "custody-checkin"
                ? MachineCustodyRequest(owner, command, canUseCustody ?? canAssign, admin)
                : Dispatch(owner, command, member, canAssign, humanMember ?? member));
        }
    }

    // Monitoring bypasses pruning, receipts and write transactions.
    internal NestCollaborationReply MessageFeed(string owner, bool admin)
    {
        lock (gate)
        {
            var rows = db.Query($"SELECT {MessageColumns},a.name,b.name,d.ack_id FROM messages m " +
                "JOIN agents a ON a.id=m.sender JOIN agents b ON b.id=m.recipient " +
                "LEFT JOIN message_delivery_acks d ON d.message_id=m.id " +
                "WHERE (?=1 OR a.owner=? OR b.owner=?) AND (?=1 OR m.job IS NULL OR m.job IN (SELECT job FROM job_members WHERE owner=?)) " +
                "AND (m.job IS NOT NULL OR m.updated>=?) " +
                "ORDER BY m.created DESC,m.id LIMIT 50", admin ? 1 : 0, owner, owner, admin ? 1 : 0, owner,
                clock().ToUnixTimeMilliseconds() - UnscopedMessageRetentionMs);
            return new(NestId, MessageFeed: rows.Select(r => new NestMessageFeedEntry(Message(r), CodexSessionDisplayName.Short(r[10]!), CodexSessionDisplayName.Short(r[11]!),
                r[12] is { } ack ? Guid.Parse(ack) : null)).ToArray());
        }
    }

    internal Dictionary<(string Owner, Guid Thread), string> RegisteredSessionNames(Func<string, bool> member)
    {
        lock (gate)
        {
            var names = new Dictionary<(string Owner, Guid Thread), string>();
            foreach (var row in db.Query("SELECT owner,thread,name FROM agents WHERE revoked=0 ORDER BY seen DESC,id"))
                if (Guid.TryParse(row[1], out var thread) && thread != Guid.Empty && member(row[0]!))
                    names.TryAdd((row[0]!.ToUpperInvariant(), thread), row[2]!);
            return names;
        }
    }

    private NestCollaborationReply Dispatch(string owner, NestCollaborationCommand c,
        Func<string, bool> member, Func<string, bool> canAssign, Func<string, bool> humanMember)
    {
        long now = clock().ToUnixTimeMilliseconds();
        if (c.Op == "directory")
        {
            if (c.Projects?.Any(p => !NestProtocol.ValidWorkerTag(p)) == true) Reject(400, "Invalid project tag.");
            var agents = db.Query($"SELECT {AgentColumns} FROM agents WHERE revoked=0 ORDER BY name,id").Select(Agent)
                .Where(a => SenderAvailable(a, member, humanMember) && (c.Projects is not { Length: > 0 } || c.Projects.Any(p => a.Projects.Contains(p, StringComparer.OrdinalIgnoreCase)))).ToArray();
            return new(NestId, Agents: agents, Cursor: Cursor());
        }
        if (c.Op == "events")
        {
            if (c.After < 0) Reject(400, "Invalid event cursor.");
            long current = Cursor(), first = db.Number("SELECT COALESCE(MIN(cursor),0) FROM events");
            bool reset = c.After > current || (c.After > 0 && c.After < first - 1);
            var events = db.Query("SELECT cursor,kind,id,at FROM events WHERE cursor>? AND (a IS NULL OR a=? OR b=?) ORDER BY cursor LIMIT 128",
                    reset ? 0 : c.After, owner, owner)
                .Select(r => new NestAgentEvent(Long(r[0]), r[1]!, Guid.Parse(r[2]!), Time(r[3]))).ToArray();
            return new(NestId, Events: events, Cursor: events.Length == 128 ? events[^1].Cursor : current, ResetCursor: reset);
        }
        if (c.Op == "register")
        {
            RequireId(c.Agent);
            if (c.Thread?.StartsWith("@human/", StringComparison.Ordinal) == true || IsHuman(c.Agent)) Reject(403, "Human senders are managed by the authenticated reply API.");
            if (!Text(c.Name, 80) || !Text(c.Thread, 128) || c.Projects is not { Length: <= 8 } ||
                c.Projects.Any(p => !NestProtocol.ValidWorkerTag(p))) Reject(400, "Supply an agent name, existing thread ID and up to eight project tags.");
            var previous = FindAgent(c.Agent);
            if (previous is not null && (previous.Owner != owner || previous.Thread != c.Thread || previous.Revoked)) Reject(403, "Agent identity is unavailable.");
            if (previous is null && (db.Number("SELECT COUNT(*) FROM agents") >= 4096 || db.Number("SELECT COUNT(*) FROM agents WHERE revoked=0") >= 256 ||
                db.Number("SELECT COUNT(*) FROM agents WHERE owner=? AND revoked=0", owner) >= 64))
                Reject(409, "Nest has reached its agent directory limit.");
            if (previous is null && db.Number("SELECT COUNT(*) FROM agents WHERE owner=? AND thread=?", owner, c.Thread) != 0)
                Reject(409, "This thread is already registered. Reuse its agent ID from the directory.");
            db.Query("INSERT INTO agents VALUES(?,?,?,?,NULL,'',?,?,0) ON CONFLICT(id) DO UPDATE SET name=excluded.name,seen=excluded.seen,boot=excluded.boot",
                Id(c.Agent), owner, c.Name, c.Thread, now, boot);
            db.Query("DELETE FROM projects WHERE agent=?", Id(c.Agent));
            foreach (string tag in c.Projects!.Select(p => p.ToLowerInvariant()).Distinct())
                db.Query("INSERT INTO projects VALUES(?,?)", Id(c.Agent), tag);
            Event("agent", c.Agent);
            return new(NestId, Agents: [FindAgent(c.Agent)!]);
        }
        var own = OwnAgent(owner, c.Agent);
        if (c.JobTag is not null) c = c with { JobTag = WorkTag(c.JobTag) };
        if (c.Op.StartsWith("job-", StringComparison.Ordinal)) return WorkRequest(owner, c, member);
        if (c.Op.StartsWith("reminder-", StringComparison.Ordinal)) return ReminderRequest(owner, c, member);
        if (c.JobTag is not null) RequireWorkMember(c.JobTag, owner);
        if (c.Op is "heartbeat" or "assign" or "revoke")
        {
            if (c.Op == "heartbeat")
            {
                if (c.Text is { Length: > 2048 } || c.Text?.Contains('\0') == true) Reject(400, "Published summary is too long.");
                bool changed = !own.Online || (c.Text is not null && c.Text != own.Summary);
                db.Query("UPDATE agents SET seen=?,boot=?,summary=? WHERE id=?", now, boot, c.Text ?? own.Summary, Id(c.Agent));
                if (changed) Event("agent", c.Agent);
            }
            else if (c.Op == "assign")
            {
                if (c.HostId is not null && !canAssign(c.HostId)) Reject(403, "This account has no assignment to that computer.");
                db.Query("UPDATE agents SET host=? WHERE id=?", c.HostId, Id(c.Agent)); Event("agent", c.Agent);
            }
            else
            {
                db.Query("UPDATE agents SET revoked=1 WHERE id=?", Id(c.Agent));
                db.Query("UPDATE reminders SET state='cancelled',next=NULL,updated=? WHERE agent=? AND state IN ('scheduled','paused')", now, Id(c.Agent));
                db.Query("UPDATE machine_custody SET checked_in=?,checked_in_by_thread='agent-revoked' WHERE agent=? AND checked_in IS NULL", now, Id(c.Agent));
                Event("agent", c.Agent);
            }
            return new(NestId, Agents: [FindAgent(c.Agent)!]);
        }
        if (c.Op == "send")
        {
            RequireId(c.Id);
            if (!NestCollaborationProtocol.ValidMessageText(c.Text)) Reject(400, "Supply a message of 1–4096 characters.");
            var recipient = FindAgent(c.Recipient);
            if (recipient is null || recipient.Revoked || !SenderAvailable(recipient, member, humanMember)) Reject(404, "Recipient is unavailable.");
            if (c.JobTag is not null) RequireWorkMember(c.JobTag, recipient!.Owner);
            var previous = FindMessage(c.Id);
            if (previous is not null)
            {
                if (previous.Sender != c.Agent || previous.Recipient != c.Recipient || previous.Text != c.Text || previous.JobTag != c.JobTag) Reject(409, "Message ID already has different content.");
                return new(NestId, Messages: [previous]);
            }
            if (db.Number("SELECT COUNT(*) FROM messages WHERE recipient=? AND state='queued'", Id(c.Recipient)) >= NestCollaborationProtocol.MaxQueuedPerInbox)
                Reject(409, NestCollaborationProtocol.InboxFull);
            if (db.Number("SELECT COUNT(*) FROM messages") >= NestCollaborationProtocol.MaxStoredMessages)
                Reject(409, NestCollaborationProtocol.MessageStoreFull);
            if (c.JobTag is not null &&
                db.Number("SELECT COUNT(*) FROM messages m JOIN agents a ON a.id=m.sender WHERE m.job IS NOT NULL AND a.owner=?", owner) >= NestCollaborationProtocol.MaxStoredMessages / 2)
                Reject(409, NestCollaborationProtocol.MessageStoreFull);
            db.Query("INSERT INTO messages VALUES(?,?,?,?,'queued','',?,?,?)", Id(c.Id), Id(c.Agent), Id(c.Recipient), c.Text, now, now, c.JobTag);
            Event("message", c.Id, owner, recipient.Owner);
            return new(NestId, Messages: [FindMessage(c.Id)!]);
        }
        if (c.Op == NestCollaborationProtocol.InboxStatusLookup)
        {
            var queued = db.Query("SELECT m.id,m.job,a.owner,m.sender FROM messages m JOIN agents a ON a.id=m.sender WHERE m.recipient=? AND m.state='queued'", Id(c.Agent));
            var waiting = queued.Where(row => (c.JobTag is null || string.Equals(row[1], c.JobTag, StringComparison.OrdinalIgnoreCase)) && WorkVisible(row[1], owner) && (IsHuman(Guid.Parse(row[3]!)) ? humanMember(row[2]!) : member(row[2]!)))
                .Select(row => Guid.Parse(row[0]!)).ToArray();
            return new(NestId, InboxStatus: new(waiting, queued.Count, NestCollaborationProtocol.MaxQueuedPerInbox));
        }
        if (c.Op is "inbox" or "conversation" or "message" or "receipt")
        {
            if (c.Op == "conversation")
                return new(NestId, Messages: db.Query($"SELECT {MessageColumns} FROM messages m JOIN agents a ON a.id=m.sender WHERE (m.sender=? AND m.recipient=?) OR (m.sender=? AND m.recipient=?) ORDER BY m.created DESC LIMIT 128",
                    Id(c.Agent), Id(c.Recipient), Id(c.Recipient), Id(c.Agent)).Select(Message).Where(m => WorkVisible(m.JobTag, owner) && (c.JobTag is null || string.Equals(m.JobTag, c.JobTag, StringComparison.OrdinalIgnoreCase))).ToArray());
            if (c.Op == "inbox")
                return new(NestId, Messages: db.Query($"SELECT {MessageColumns} FROM messages m JOIN agents a ON a.id=m.sender WHERE m.recipient=? AND (? IS NULL OR m.job=? COLLATE NOCASE) ORDER BY (m.state='queued') DESC,m.created DESC LIMIT 128",
                        Id(c.Agent), c.JobTag, c.JobTag)
                    .Select(Message).Where(m => WorkVisible(m.JobTag, owner) && (m.State != "queued" || (m.SenderKind == "human" ? humanMember(m.SenderOwner) : member(m.SenderOwner))))
                    .OrderByDescending(m => m.Created).ToArray());
            var message = FindMessage(c.Id);
            if (message is null || (message.Sender != c.Agent && message.Recipient != c.Agent)) Reject(404, "Message is unavailable.");
            RequireMessageJob(owner, message!.JobTag, c.JobTag);
            if (c.Op == "receipt")
            {
                if (message!.Recipient != c.Agent) Reject(403, "Only the recipient can acknowledge a message.");
                if (c.ExpectedState is not null && message.State != c.ExpectedState) Reject(409, "Message state changed; refresh before acting.");
                bool valid = c.State == message.State ||
                    (message.State == "queued" && c.State is "dispatching" or "accepted" or "failed" or "uncertain") ||
                    (message.State == "dispatching" && c.State is "accepted" or "failed" or "uncertain") ||
                    (message.State == "accepted" && c.State is "completed" or "failed" or "uncertain");
                if (!valid || c.Text is { Length: > 4096 } || c.Text?.Contains('\0') == true) Reject(409, "Invalid message state transition.");
                if (c.State == message.State && (c.Text ?? "") != message.Result) Reject(409, "A duplicate receipt must preserve its result.");
                if (c.State != message.State)
                {
                    db.Query("UPDATE messages SET state=?,result=?,updated=? WHERE id=?", c.State, c.Text ?? "", now, Id(c.Id));
                    if (c.State == "accepted")
                        db.Query("INSERT INTO message_delivery_acks(message_id,ack_id) VALUES(?,?)", Id(c.Id), Id(Guid.NewGuid()));
                    Event("message", c.Id, message.SenderOwner, owner);
                }
            }
            return new(NestId, Messages: [FindMessage(c.Id)!]);
        }
        return ArtifactRequest(owner, c, member);
    }

    private NestMessageReceipt LookupMessageReceipt(string owner, NestCollaborationCommand command)
    {
        OwnAgent(owner, command.Agent);
        RequireId(command.Id);
        string? job = command.JobTag is { } tag ? WorkTag(tag) : null;
        if (job is not null) RequireWorkMember(job, owner);
        var row = db.Query("SELECT m.state,m.job,a.ack_id FROM messages m LEFT JOIN message_delivery_acks a ON a.message_id=m.id " +
            "WHERE m.id=? AND (m.sender=? OR m.recipient=?) AND (m.job IS NOT NULL OR m.updated>=?)",
            Id(command.Id), Id(command.Agent), Id(command.Agent), clock().ToUnixTimeMilliseconds() - UnscopedMessageRetentionMs).SingleOrDefault();
        if (row is null) return new(command.Id, "unknown");
        RequireMessageJob(owner, row[1], job);
        Guid? ackId = row[2] is { } ack ? Guid.Parse(ack) : null;
        string state = ackId is not null || row[0] is "accepted" or "completed" ? "delivered" :
            row[0] == "queued" ? "queued" : "unknown";
        return new(command.Id, state, ackId);
    }

    private void RequireMessageJob(string owner, string? messageJob, string? requestedJob)
    {
        if (messageJob is null) return;
        RequireWorkMember(messageJob, owner);
        if (!string.Equals(messageJob, requestedJob, StringComparison.OrdinalIgnoreCase)) Reject(409, "Specify this message's job tag explicitly.");
    }

    private NestCollaborationReply ArtifactRequest(string owner, NestCollaborationCommand c, Func<string, bool> member)
    {
        long now = clock().ToUnixTimeMilliseconds();
        if (c.Op == "artifacts") return new(NestId, Artifacts: db.Query($"SELECT {ArtifactColumns} FROM artifacts WHERE sender=? OR recipient=? ORDER BY expires,id", Id(c.Agent), Id(c.Agent)).Select(Artifact)
            .Where(a => WorkVisible(a.JobTag, owner) && (c.JobTag is null || a.JobTag == c.JobTag)).ToArray());
        RequireId(c.Id);
        var artifact = FindArtifact(c.Id);
        if (c.Op == "artifact-begin")
        {
            var recipient = FindAgent(c.Recipient);
            if (recipient is null || recipient.Revoked || !member(recipient.Owner)) Reject(404, "Recipient is unavailable.");
            if (c.JobTag is not null) RequireWorkMember(c.JobTag, recipient!.Owner);
            if (!Text(c.FileName, 160) || c.FileName != Path.GetFileName(c.FileName) || c.FileName!.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                c.Length is < 0 or > NestCollaborationProtocol.MaxArtifactBytes || c.Sha256 is not { Length: 64 } || !c.Sha256.All(Uri.IsHexDigit))
                Reject(400, "Supply a plain filename, bounded length and SHA-256.");
            if (artifact is not null)
            {
                if (artifact.Sender != c.Agent || artifact.Recipient != c.Recipient || artifact.Length != c.Length || artifact.Name != c.FileName || artifact.JobTag != c.JobTag || !artifact.Sha256.Equals(c.Sha256, StringComparison.OrdinalIgnoreCase))
                    Reject(409, "Artifact ID already has different content.");
                return new(NestId, Artifacts: [artifact]);
            }
            if (db.Number("SELECT COUNT(*) FROM artifacts") >= 128 || db.Number("SELECT COALESCE(SUM(length),0) FROM artifacts") + c.Length > StorageLimit ||
                db.Number("SELECT COUNT(*) FROM artifacts r JOIN agents a ON a.id=r.sender WHERE a.owner=?", owner) >= 32 ||
                db.Number("SELECT COALESCE(SUM(r.length),0) FROM artifacts r JOIN agents a ON a.id=r.sender WHERE a.owner=?", owner) + c.Length > StorageLimit / 2)
                Reject(409, "Nest artifact storage is full; remove completed transfers or wait for expiry.");
            // A crash can leave an unreferenced generated file; never append to it.
            using (var file = new FileStream(ArtifactPath(c.Id), FileMode.Create, FileAccess.Write, FileShare.None)) file.Flush(true);
            db.Query("INSERT INTO artifacts VALUES(?,?,?,?,?,?,0,0,?,?)", Id(c.Id), Id(c.Agent), Id(c.Recipient), c.FileName, c.Length, c.Sha256!.ToUpperInvariant(),
                c.JobTag is null ? now + 86_400_000 : DateTimeOffset.MaxValue.ToUnixTimeMilliseconds(), c.JobTag);
            Event("artifact", c.Id, owner, recipient.Owner);
            return new(NestId, Artifacts: [FindArtifact(c.Id)!]);
        }
        if (artifact is null || (artifact.Sender != c.Agent && artifact.Recipient != c.Agent)) Reject(404, "Artifact is unavailable.");
        if (artifact!.JobTag is { } artifactJob) { RequireWorkMember(artifactJob, owner); if (artifactJob != c.JobTag) Reject(409, "Specify this artifact's job tag explicitly."); }
        if (c.Op == "artifact-status") return new(NestId, Artifacts: [artifact!]);
        if (c.Op == "artifact-write")
        {
            if (artifact!.Sender != c.Agent) Reject(403, "Only the sender can upload this artifact.");
            if (c.Data is not { Length: > 0 and <= NestCollaborationProtocol.ChunkBytes } || c.Offset < 0 || c.Offset > artifact.Length - c.Data.Length)
                Reject(400, "Invalid artifact chunk.");
            using var file = new FileStream(ArtifactPath(c.Id), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (c.Offset < artifact.Uploaded)
            {
                if (c.Offset + c.Data!.Length > artifact.Uploaded) Reject(409, "Chunk overlaps the upload cursor.");
                byte[] previous = new byte[c.Data!.Length]; file.Position = c.Offset; file.ReadExactly(previous);
                if (!previous.AsSpan().SequenceEqual(c.Data)) Reject(409, "A duplicate chunk must have identical bytes.");
            }
            else
            {
                if (artifact.Complete || c.Offset != artifact.Uploaded) Reject(409, "Resume from the uploaded byte cursor.");
                file.SetLength(artifact.Uploaded); file.Position = artifact.Uploaded; file.Write(c.Data!); file.Flush(true);
                db.Query("UPDATE artifacts SET uploaded=? WHERE id=?", c.Offset + c.Data!.Length, Id(c.Id));
            }
        }
        else if (c.Op == "artifact-finish")
        {
            if (artifact!.Sender != c.Agent) Reject(403, "Only the sender can finish this artifact.");
            if (artifact.Uploaded != artifact.Length) Reject(409, "Upload is incomplete.");
            using var file = File.OpenRead(ArtifactPath(c.Id));
            if (file.Length != artifact.Length || Convert.ToHexString(SHA256.HashData(file)) != artifact.Sha256) Reject(409, "Artifact integrity verification failed.");
            if (!artifact.Complete)
            {
                db.Query("UPDATE artifacts SET complete=1 WHERE id=?", Id(c.Id));
                Event("artifact", c.Id, owner, FindAgent(artifact.Recipient)!.Owner);
            }
        }
        else if (c.Op == "artifact-read")
        {
            if (!artifact!.Complete || c.Offset < 0 || c.Offset > artifact.Length) Reject(409, "Artifact is incomplete or offset is invalid.");
            byte[] data = new byte[(int)Math.Min(NestCollaborationProtocol.ChunkBytes, artifact.Length - c.Offset)];
            using var file = File.OpenRead(ArtifactPath(c.Id)); file.Position = c.Offset; file.ReadExactly(data);
            return new(NestId, Artifacts: [artifact], Data: data);
        }
        else if (c.Op == "artifact-delete")
        {
            if (artifact!.Sender != c.Agent) Reject(403, "Only the sender can delete this artifact.");
            db.Query("DELETE FROM artifacts WHERE id=?", Id(c.Id));
            // Metadata deletion is authoritative; orphan files are removed by Prune.
            Event("artifact", c.Id, owner, FindAgent(artifact.Recipient)!.Owner);
            return new(NestId, Artifacts: []);
        }
        else Reject(400, "Unknown collaboration operation.");
        return new(NestId, Artifacts: [FindArtifact(c.Id)!]);
    }

    private void Prune()
    {
        long now = clock().ToUnixTimeMilliseconds();
        if (now < nextPrune) return;
        db.Transaction(() =>
        {
            var offline = db.Query("SELECT id FROM agents WHERE boot=? AND revoked=0 AND seen<=?", boot,
                clock().AddSeconds(-NestCollaborationProtocol.PresenceSeconds).ToUnixTimeMilliseconds());
            foreach (var row in offline) Event("agent", Guid.Parse(row[0]!));
            db.Query("UPDATE agents SET boot='' WHERE boot=? AND seen<=?", boot,
                clock().AddSeconds(-NestCollaborationProtocol.PresenceSeconds).ToUnixTimeMilliseconds());
            db.Query("DELETE FROM artifacts WHERE expires<=?", now);
            foreach (var row in db.Query("SELECT id FROM artifacts WHERE complete=0 AND job IS NOT NULL"))
            {
                string payloadFile = Path.Combine(directory, row[0]! + ".payload");
                if (!File.Exists(payloadFile) || File.GetLastWriteTimeUtc(payloadFile) <= DateTimeOffset.UtcNow.AddHours(-24))
                    db.Query("DELETE FROM artifacts WHERE id=? AND complete=0", row[0]!);
            }
            db.Query("DELETE FROM messages WHERE job IS NULL AND updated<?", now - UnscopedMessageRetentionMs);
            db.Query("DELETE FROM reminders WHERE state IN ('completed','cancelled') AND updated<?", now - NestCollaborationProtocol.ReminderRetentionDays * 86_400_000L);
            db.Query("DELETE FROM machine_custody WHERE checked_in IS NOT NULL AND checked_in<? AND rowid NOT IN (SELECT MAX(rowid) FROM machine_custody GROUP BY host)",
                now - 30L * 86_400_000L);
            db.Query("DELETE FROM events WHERE cursor <= (SELECT COALESCE(MAX(cursor),0)-4096 FROM events)");
            return true;
        });
        var retained = db.Query("SELECT id FROM artifacts").Select(r => r[0]!).ToHashSet(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(directory, "*.payload"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _) && !retained.Contains(Path.GetFileNameWithoutExtension(file))) File.Delete(file);
        nextPrune = now + 30_000;
    }

    private NestAgent OwnAgent(string owner, Guid id)
    {
        var agent = FindAgent(id);
        if (agent is null || agent.Owner != owner || agent.Revoked || IsHuman(id)) Reject(403, "This agent does not belong to the signed-in account or was revoked.");
        return agent!;
    }
    private NestAgent? FindAgent(Guid id) => db.Query($"SELECT {AgentColumns} FROM agents WHERE id=?", Id(id)).Select(Agent).SingleOrDefault();
    internal string? OwnedThread(string owner, Guid id)
    {
        if (id == Guid.Empty) return null;
        lock (gate)
            return FindAgent(id) is { Revoked: false } agent && agent.Owner == owner ? agent.Thread : null;
    }
    private NestAgent Agent(string?[] r) => new(Guid.Parse(r[0]!), r[1]!, r[2]!, r[3]!,
        db.Query("SELECT tag FROM projects WHERE agent=? ORDER BY tag", r[0]).Select(t => t[0]!).ToArray(),
        r[4], r[5]!, r[7] == boot && r[8] == "0" && Long(r[6]) > clock().AddSeconds(-NestCollaborationProtocol.PresenceSeconds).ToUnixTimeMilliseconds(), r[8] != "0", Time(r[6]), IsHuman(Guid.Parse(r[0]!)) ? "human" : null);
    private NestAgentMessage? FindMessage(Guid id) => db.Query($"SELECT {MessageColumns} FROM messages m JOIN agents a ON a.id=m.sender WHERE m.id=?", Id(id)).Select(Message).SingleOrDefault();
    private NestAgentMessage Message(string?[] r) => new(Guid.Parse(r[0]!), Guid.Parse(r[1]!), r[2]!, Guid.Parse(r[3]!), r[4]!, r[5]!, r[6]!, Time(r[7]), Time(r[8]), r[9], IsHuman(Guid.Parse(r[1]!)) ? "human" : null,
        db.Query("SELECT original FROM human_replies WHERE message=?", r[0]).SingleOrDefault() is { } reply ? Guid.Parse(reply[0]!) : null);
    private NestAgentArtifact? FindArtifact(Guid id) => db.Query($"SELECT {ArtifactColumns} FROM artifacts WHERE id=? AND expires>?", Id(id), clock().ToUnixTimeMilliseconds()).Select(Artifact).SingleOrDefault();
    private static NestAgentArtifact Artifact(string?[] r) => new(Guid.Parse(r[0]!), Guid.Parse(r[1]!), Guid.Parse(r[2]!), r[3]!, Long(r[4]), r[5]!, Long(r[6]), r[7] == "1", Time(r[8]), r[9]);
    private void Event(string kind, Guid id, string? a = null, string? b = null) => db.Query("INSERT INTO events(kind,id,a,b,at) VALUES(?,?,?,?,?)", kind, Id(id), a, b, clock().ToUnixTimeMilliseconds());
    private long Cursor() => db.Number("SELECT COALESCE(MAX(seq),0) FROM sqlite_sequence WHERE name='events'");
    private string ArtifactPath(Guid id) => Path.Combine(directory, Id(id) + ".payload");
    private static string Id(Guid id) => id.ToString("N");
    private static long Long(string? value) => long.Parse(value!, System.Globalization.CultureInfo.InvariantCulture);
    private static DateTimeOffset Time(string? value) => DateTimeOffset.FromUnixTimeMilliseconds(Long(value));
    private static bool Text(string? value, int max, bool multiline = false) => value is { Length: > 0 } && value.Length <= max && !string.IsNullOrWhiteSpace(value) &&
        !value.Any(c => char.IsControl(c) && !(multiline && c is '\r' or '\n' or '\t'));
    private static void RequireId(Guid id) { if (id == Guid.Empty) Reject(400, "Supply a nonempty idempotency or agent ID."); }
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Reject(int status, string message) => throw new CollaborationRejected(status, message);

    internal CollaborationSnapshot Backup()
    {
        lock (gate)
        {
            Prune();
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".snapshot");
            try
            {
                db.Snapshot(temporary);
                var files = new Dictionary<Guid, byte[]>();
                foreach (var row in db.Query($"SELECT {ArtifactColumns} FROM artifacts"))
                {
                    var artifact = Artifact(row);
                    byte[] bytes = new byte[checked((int)artifact.Uploaded)];
                    using var file = File.OpenRead(ArtifactPath(artifact.Id)); file.ReadExactly(bytes);
                    files.Add(artifact.Id, bytes);
                }
                return new(File.ReadAllBytes(temporary), files);
            }
            finally { File.Delete(temporary); }
        }
    }

    internal static void Restore(string directory, CollaborationSnapshot snapshot)
    {
        if (snapshot.Database.Length is < 100 or > 32 * 1024 * 1024 || snapshot.Files.Count > 128 || snapshot.Files.Sum(p => (long)p.Value.Length) > StorageLimit)
            throw new InvalidDataException("Invalid collaboration backup size.");
        directory = Path.GetFullPath(directory);
        string fingerprint = Convert.ToHexString(SHA256.HashData(snapshot.Database));
        string marker = Path.Combine(directory, "restore-receipt");
        // Startup may repeat after a crash between committing the directory and
        // removing Nest's pending-import record. Never overwrite an open DB/WAL.
        if (File.Exists(marker) && File.ReadAllText(marker) == fingerprint) return;
        if (Directory.Exists(directory)) throw new InvalidDataException("Restore collaboration into a fresh Nest state directory.");
        string staged = directory + ".restore-" + Guid.NewGuid().ToString("N");
        Identity.ProtectDirectory(staged);
        try
        {
            File.WriteAllBytes(Path.Combine(staged, "collaboration.db"), snapshot.Database);
            using (var restored = new NestCollaboration(staged))
            {
                if (restored.db.Query("PRAGMA integrity_check")[0][0] != "ok" || restored.db.Query("PRAGMA foreign_key_check").Count != 0 ||
                    restored.db.Number("SELECT COUNT(*) FROM agents") > 4096 || restored.db.Number("SELECT COUNT(*) FROM agents WHERE revoked=0") > 256 ||
                    restored.db.Number("SELECT COUNT(*) FROM messages") > NestCollaborationProtocol.MaxStoredMessages ||
                    restored.db.Number("SELECT COUNT(*) FROM reminders") > NestCollaborationProtocol.MaxStoredReminders ||
                    restored.db.Number("SELECT COUNT(*) FROM reminders WHERE state IN ('scheduled','paused')") > NestCollaborationProtocol.MaxActiveReminders ||
                    restored.db.Number("SELECT COALESCE(SUM(length(CAST(text AS BLOB))),0) FROM reminders") > NestCollaborationProtocol.MaxStoredReminderTextBytes ||
                    restored.db.Number("SELECT COUNT(*) FROM machine_custody") > 4096 ||
                    restored.db.Number("SELECT COUNT(*) FROM artifacts") > 128)
                    throw new InvalidDataException("Invalid collaboration backup database.");
                var artifacts = restored.db.Query($"SELECT {ArtifactColumns} FROM artifacts").Select(Artifact).ToArray();
                if (artifacts.Length != snapshot.Files.Count) throw new InvalidDataException("Incomplete collaboration backup.");
                foreach (var artifact in artifacts)
                {
                    if (artifact.Length < 0 || artifact.Uploaded > artifact.Length || !snapshot.Files.TryGetValue(artifact.Id, out var bytes) || bytes.Length != artifact.Uploaded ||
                        (artifact.Complete && (artifact.Length != bytes.Length || Convert.ToHexString(SHA256.HashData(bytes)) != artifact.Sha256)))
                        throw new InvalidDataException("Invalid collaboration artifact backup.");
                    File.WriteAllBytes(restored.ArtifactPath(artifact.Id), bytes);
                }
            }
            File.WriteAllText(Path.Combine(staged, "restore-receipt"), fingerprint);
            Directory.Move(staged, directory);
        }
        finally { if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true); }
    }

    public void Dispose() { lock (gate) db.Dispose(); }
}
