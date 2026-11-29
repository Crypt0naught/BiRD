using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestCollaboration
{
    private const string CustodyColumns = "id,host,agent,thread,name,owner,checked_out,checked_in,checked_in_by_thread";

    private void InitializeMachineCustody() => db.Transaction(() =>
    {
        // This is additive so earlier Nest builds can still open the collaboration database.
        db.Query("CREATE TABLE IF NOT EXISTS machine_custody(id TEXT PRIMARY KEY,host TEXT NOT NULL,agent TEXT NOT NULL REFERENCES agents(id),thread TEXT NOT NULL,name TEXT NOT NULL,owner TEXT NOT NULL,checked_out INTEGER NOT NULL,checked_in INTEGER,checked_in_by_thread TEXT)");
        db.Query("CREATE UNIQUE INDEX IF NOT EXISTS custody_one_open_per_host ON machine_custody(host) WHERE checked_in IS NULL");
        db.Query("CREATE INDEX IF NOT EXISTS custody_host_history ON machine_custody(host)");
        return true;
    });

    internal NestMachineCustody? LastMachineCustody(string hostId)
    {
        lock (gate)
            return db.Query($"SELECT {CustodyColumns} FROM machine_custody WHERE host=? ORDER BY rowid DESC LIMIT 1", hostId)
                .Select(ReadCustody).SingleOrDefault();
    }

    private NestCollaborationReply MachineCustodyRequest(string owner, NestCollaborationCommand command,
        Func<string, bool> canUse, bool admin)
    {
        string host = command.HostId ?? "";
        if (!Text(host, 128) || !canUse(host)) Reject(404, "Machine custody is unavailable for this account.");
        if (command.Op == "custody-status") return new(NestId, Custody: LastMachineCustody(host));

        var agent = OwnAgent(owner, command.Agent);
        if (!Guid.TryParse(agent.Thread, out Guid thread) || thread == Guid.Empty)
            Reject(400, "Machine custody requires a registered Codex chat UUID.");
        RequireId(command.Id);
        var saved = FindCustody(command.Id);
        long now = clock().ToUnixTimeMilliseconds();
        if (command.Op == "custody-checkout")
        {
            if (saved is not null)
            {
                if (saved.HostId != host || saved.Agent != agent.Id) Reject(409, "Custody ID is already in use.");
                return new(NestId, Custody: saved);
            }
            if (LastMachineCustody(host) is { CheckedIn: null })
                Reject(409, "This machine is already checked out. Read its custody status to find the current custodian.");
            if (db.Number("SELECT COUNT(*) FROM machine_custody") >= 4096)
            {
                db.Query("DELETE FROM machine_custody WHERE rowid IN (SELECT rowid FROM machine_custody WHERE checked_in IS NOT NULL AND rowid NOT IN (SELECT MAX(rowid) FROM machine_custody GROUP BY host) ORDER BY checked_in ASC LIMIT 256)");
                if (db.Number("SELECT COUNT(*) FROM machine_custody") >= 4096)
                    Reject(409, "Machine custody history has reached its storage limit.");
            }
            if (db.Number("PRAGMA page_count") * db.Number("PRAGMA page_size") >= 24L * 1024 * 1024)
                Reject(409, "Collaboration database storage limit reached.");
            db.Query("INSERT INTO machine_custody(id,host,agent,thread,name,owner,checked_out) VALUES(?,?,?,?,?,?,?)",
                Id(command.Id), host, Id(agent.Id), thread.ToString("D"), agent.Name, owner, now);
        }
        else
        {
            if (saved is null || saved.HostId != host || (saved.Agent != agent.Id && !admin))
                Reject(404, "No matching machine check-out for this session.");
            if (saved!.CheckedIn is not null) return new(NestId, Custody: saved);
            db.Query("UPDATE machine_custody SET checked_in=?,checked_in_by_thread=? WHERE id=? AND checked_in IS NULL",
                Math.Max(now, saved.CheckedOut.ToUnixTimeMilliseconds()), thread.ToString("D"), Id(command.Id));
        }
        return new(NestId, Custody: FindCustody(command.Id));
    }

    private NestMachineCustody? FindCustody(Guid id) =>
        db.Query($"SELECT {CustodyColumns} FROM machine_custody WHERE id=?", Id(id)).Select(ReadCustody).SingleOrDefault();

    private static NestMachineCustody ReadCustody(string?[] row) => new(Guid.Parse(row[0]!), row[1]!, Guid.Parse(row[2]!),
        row[3]!, row[4]!, row[5]!, Time(row[6]), row[7] is { } checkedIn ? Time(checkedIn) : null, row[8]);
}
