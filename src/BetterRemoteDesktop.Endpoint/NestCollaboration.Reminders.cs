using BetterRemoteDesktop;
using System.Text;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestCollaboration
{
    private const string ReminderColumns = "id,agent,text,job,due,repeat,state,next,last_message,last_delivered,created,updated";
    private void InitializeReminders()
    {
        // last_message deliberately has no FK: normal message retention must not erase
        // schedule identity, history or create-idempotency after a restart.
        db.Query("CREATE TABLE IF NOT EXISTS reminders(id TEXT PRIMARY KEY,agent TEXT NOT NULL REFERENCES agents(id),text TEXT NOT NULL,job TEXT REFERENCES development_jobs(tag),due INTEGER NOT NULL,repeat INTEGER,state TEXT NOT NULL,next INTEGER,last_message TEXT,last_delivered INTEGER,created INTEGER NOT NULL,updated INTEGER NOT NULL,attempt INTEGER NOT NULL)");
        db.Query("CREATE INDEX IF NOT EXISTS reminder_due ON reminders(state,attempt,next)");
        db.Query("CREATE INDEX IF NOT EXISTS reminder_agent ON reminders(agent)");
    }

    private NestCollaborationReply ReminderRequest(string owner, NestCollaborationCommand c, Func<string, bool> member)
    {
        if (!member(owner)) Reject(403, "Collaboration is unavailable to this account.");
        if (c.Recipient != Guid.Empty && c.Recipient != c.Agent) Reject(400, "Reminders can only address their own registered agent.");
        long now = clock().ToUnixTimeMilliseconds();
        if (c.Op == "reminder-list")
        {
            if (c.After < 0 || c.Id != Guid.Empty && c.After != 0) Reject(400, "Use a nonnegative reminder cursor, or an exact ID without a cursor.");
            var rows = db.Query($"SELECT {ReminderColumns},rowid FROM reminders WHERE agent=? AND rowid>? AND (? IS NULL OR id=?) AND (? IS NULL OR job=?) AND (job IS NULL OR job IN (SELECT job FROM job_members WHERE owner=?)) ORDER BY rowid LIMIT 128",
                Id(c.Agent), c.Id == Guid.Empty ? c.After : 0, c.Id == Guid.Empty ? null : Id(c.Id), Id(c.Id), c.JobTag, c.JobTag, owner);
            return new(NestId, Reminders: rows.Select(Reminder).ToArray(), Cursor: rows.Count == 0 ? 0 : Long(rows[^1][12]));
        }
        if (c.After != 0) Reject(400, "Only reminder-list accepts a cursor.");
        RequireId(c.Id);
        var previous = FindReminder(c.Id);
        if (c.Op == "reminder-create")
        {
            if (!Text(c.Text, NestCollaborationProtocol.MaxMessageChars, multiline: true) || c.Reminder is null)
                Reject(400, "Supply reminder text (1–4096 characters) and a due time.");
            long due = c.Reminder!.DueAt.ToUnixTimeMilliseconds();
            long? repeat = c.Reminder.RepeatSeconds;
            if (repeat is not null && (repeat < NestCollaborationProtocol.MinReminderRepeatSeconds || repeat > NestCollaborationProtocol.MaxReminderRepeatSeconds))
                Reject(400, "Recurring reminders require a fixed interval of 60 seconds to 366 days.");
            if (previous is not null)
            {
                if (previous.Agent != c.Agent || previous.Text != c.Text || previous.JobTag != c.JobTag ||
                    previous.DueAt.ToUnixTimeMilliseconds() != due || previous.RepeatSeconds != repeat)
                    Reject(409, "Reminder ID already has different content.");
                if (previous.JobTag is not null) RequireWorkMember(previous.JobTag, owner);
                return new(NestId, Reminders: [previous]);
            }
            if (due <= now || due > now + NestCollaborationProtocol.MaxReminderRepeatSeconds * 1000)
                Reject(400, "The first reminder must be in the future, within 366 days.");
            if (c.JobTag is not null) RequireWorkMember(c.JobTag, owner);
            if (db.Number("SELECT COUNT(*) FROM reminders") >= NestCollaborationProtocol.MaxStoredReminders ||
                db.Number("SELECT COALESCE(SUM(length(CAST(text AS BLOB))),0) FROM reminders") + Encoding.UTF8.GetByteCount(c.Text!) > NestCollaborationProtocol.MaxStoredReminderTextBytes ||
                db.Number("SELECT COUNT(*) FROM reminders r JOIN agents a ON a.id=r.agent WHERE a.owner=?", owner) >= NestCollaborationProtocol.MaxStoredReminders / 4 ||
                db.Number("SELECT COALESCE(SUM(length(CAST(r.text AS BLOB))),0) FROM reminders r JOIN agents a ON a.id=r.agent WHERE a.owner=?", owner) + Encoding.UTF8.GetByteCount(c.Text!) > NestCollaborationProtocol.MaxStoredReminderTextBytes / 4 ||
                db.Number("SELECT COUNT(*) FROM reminders WHERE state IN ('scheduled','paused')") >= NestCollaborationProtocol.MaxActiveReminders ||
                db.Number("SELECT COUNT(*) FROM reminders WHERE agent=? AND state IN ('scheduled','paused')", Id(c.Agent)) >= NestCollaborationProtocol.MaxRemindersPerAgent ||
                db.Number("SELECT COUNT(*) FROM reminders r JOIN agents a ON a.id=r.agent WHERE a.owner=? AND r.state IN ('scheduled','paused')", owner) >= NestCollaborationProtocol.MaxRemindersPerAccount)
                Reject(409, "Nest has reached its active, retained or text-storage reminder limit for this agent, account or server.");
            db.Query("INSERT INTO reminders VALUES(?,?,?,?,?,?,'scheduled',?,NULL,NULL,?,?,?)",
                Id(c.Id), Id(c.Agent), c.Text, c.JobTag, due, repeat, due, now, now, due);
        }
        else
        {
            if (previous is null || previous.Agent != c.Agent) Reject(404, "Reminder is unavailable to this agent.");
            if (previous!.JobTag is not null) RequireWorkMember(previous.JobTag, owner);
            if (c.JobTag is not null && c.JobTag != previous.JobTag) Reject(404, "Reminder does not belong to this job.");
            if (c.Op == "reminder-cancel")
            {
                if (previous.State != "cancelled")
                    db.Query("UPDATE reminders SET state='cancelled',next=NULL,updated=? WHERE id=?", now, Id(c.Id));
            }
            else if (c.Op == "reminder-pause")
            {
                if (previous.State is "completed" or "cancelled") Reject(409, "A terminal reminder cannot be paused.");
                if (previous.State != "paused") db.Query("UPDATE reminders SET state='paused',updated=? WHERE id=?", now, Id(c.Id));
            }
            else if (c.Op == "reminder-resume")
            {
                if (previous.State is "completed" or "cancelled") Reject(409, "A terminal reminder cannot be resumed. Create a new reminder ID.");
                // Preserve an overdue occurrence: deliver once, then advance the original phase.
                if (previous.State == "paused") db.Query("UPDATE reminders SET state='scheduled',attempt=?,updated=? WHERE id=?", now, now, Id(c.Id));
            }
            else Reject(400, "Unknown reminder operation.");
        }
        return new(NestId, Reminders: [FindReminder(c.Id)!]);
    }

    // The account gate is held by the production caller, then this collaboration gate.
    // Commands and due delivery share one serialized transaction, including cancellation.
    internal int TickReminders(Func<string, bool> member)
    {
        lock (gate)
        {
            Prune();
            return db.Transaction(() =>
            {
                long now = clock().ToUnixTimeMilliseconds();
                // Reconcile older/restored stores too, including paused or not-yet-due
                // timers. Agent revocation is permanent, so these must release quota.
                db.Query("UPDATE reminders SET state='cancelled',next=NULL,updated=? WHERE state IN ('scheduled','paused') AND agent IN (SELECT id FROM agents WHERE revoked=1)", now);
                int delivered = 0;
                var due = db.Query($"SELECT {ReminderColumns} FROM reminders WHERE state='scheduled' AND next<=? AND attempt<=? ORDER BY attempt,next,id LIMIT 32", now, now).Select(Reminder).ToArray();
                foreach (var reminder in due)
                {
                    var agent = FindAgent(reminder.Agent);
                    bool pending = reminder.LastMessageId is { } last && db.Number("SELECT COUNT(*) FROM messages WHERE id=? AND state IN ('queued','dispatching','uncertain')", Id(last)) != 0;
                    if (agent is null || agent.Revoked || IsHuman(agent.Id) || !member(agent.Owner) || !WorkVisible(reminder.JobTag, agent.Owner) || pending ||
                        db.Number("SELECT COUNT(*) FROM messages WHERE recipient=? AND state='queued'", Id(reminder.Agent)) >= NestCollaborationProtocol.MaxQueuedPerInbox ||
                        db.Number("SELECT COUNT(*) FROM messages") >= NestCollaborationProtocol.MaxStoredMessages)
                    {
                        // Persist backoff, including across restart. Do not busy-loop a full
                        // inbox, revoked identity, uncertain occurrence or failed disk target.
                        db.Query("UPDATE reminders SET attempt=? WHERE id=?", now + 60_000, Id(reminder.Id));
                        continue;
                    }
                    Guid message = Guid.NewGuid();
                    db.Query("INSERT INTO messages VALUES(?,?,?,?,'queued','',?,?,?)", Id(message), Id(agent.Id), Id(agent.Id), reminder.Text, now, now, reminder.JobTag);
                    long? next = reminder.RepeatSeconds is { } seconds ? NextReminderPhase(reminder.DueAt.ToUnixTimeMilliseconds(), seconds, now) : null;
                    db.Query("UPDATE reminders SET state=?,next=?,last_message=?,last_delivered=?,updated=?,attempt=? WHERE id=?",
                        next is null ? "completed" : "scheduled", next, Id(message), now, now, next ?? now, Id(reminder.Id));
                    Event("message", message, agent.Owner, agent.Owner);
                    delivered++;
                }
                return delivered;
            });
        }
    }

    private static long? NextReminderPhase(long due, long seconds, long now)
    {
        long interval = checked(seconds * 1000);
        long next = checked(due + (Math.Max(0, now - due) / interval + 1) * interval);
        return next > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() ? null : next;
    }
    private NestReminder? FindReminder(Guid id) => db.Query($"SELECT {ReminderColumns} FROM reminders WHERE id=?", Id(id)).Select(Reminder).SingleOrDefault();
    private static NestReminder Reminder(string?[] r) => new(Guid.Parse(r[0]!), Guid.Parse(r[1]!), r[2]!, r[3], Time(r[4]),
        r[5] is null ? null : Long(r[5]), r[6]!, r[7] is null ? null : Time(r[7]), OptionalId(r[8]), r[9] is null ? null : Time(r[9]), Time(r[10]), Time(r[11]));
}
