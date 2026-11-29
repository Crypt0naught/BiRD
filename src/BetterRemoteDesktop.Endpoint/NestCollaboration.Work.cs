using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestCollaboration
{
    private const string JobColumns = "id,tag,project,owner,state,revision,details,created,updated";
    private const string SliceColumns = "id,job,state,revision,details,agent,lease,expires,created,updated";
    private const string RecordColumns = "id,job,slice,kind,state,author,revision,subject_revision,details,created,updated";
    private void MigrateWork() => db.Transaction(() =>
    {
        db.Query("CREATE TABLE development_jobs(id TEXT PRIMARY KEY,tag TEXT UNIQUE COLLATE NOCASE NOT NULL,project TEXT NOT NULL,owner TEXT NOT NULL,state TEXT NOT NULL,revision INTEGER NOT NULL,details TEXT NOT NULL,created INTEGER NOT NULL,updated INTEGER NOT NULL)");
        db.Query("CREATE TABLE job_members(job TEXT REFERENCES development_jobs(tag),owner TEXT COLLATE NOCASE NOT NULL,PRIMARY KEY(job,owner))");
        db.Query("CREATE TABLE work_slices(id TEXT PRIMARY KEY,job TEXT NOT NULL REFERENCES development_jobs(tag),state TEXT NOT NULL,revision INTEGER NOT NULL,details TEXT NOT NULL,agent TEXT REFERENCES agents(id),lease TEXT,expires INTEGER,created INTEGER NOT NULL,updated INTEGER NOT NULL)");
        db.Query("CREATE TABLE work_dependencies(slice TEXT REFERENCES work_slices(id),dependency TEXT REFERENCES work_slices(id),PRIMARY KEY(slice,dependency))");
        db.Query("CREATE TABLE work_records(id TEXT PRIMARY KEY,job TEXT NOT NULL REFERENCES development_jobs(tag),slice TEXT REFERENCES work_slices(id),kind TEXT NOT NULL,state TEXT NOT NULL,author TEXT NOT NULL REFERENCES agents(id),revision INTEGER NOT NULL,subject_revision INTEGER,details TEXT NOT NULL,created INTEGER NOT NULL,updated INTEGER NOT NULL)");
        db.Query("CREATE TABLE work_audit(cursor INTEGER PRIMARY KEY AUTOINCREMENT,job TEXT NOT NULL REFERENCES development_jobs(tag),agent TEXT REFERENCES agents(id),owner TEXT NOT NULL,op TEXT NOT NULL,object TEXT NOT NULL,request TEXT UNIQUE NOT NULL,hash TEXT NOT NULL,response TEXT NOT NULL,at INTEGER NOT NULL)");
        db.Query("CREATE INDEX work_slice_job ON work_slices(job)");
        db.Query("CREATE INDEX work_record_job ON work_records(job,slice)");
        db.Query("CREATE INDEX work_audit_job ON work_audit(job,cursor)");
        db.Query("ALTER TABLE messages ADD COLUMN job TEXT REFERENCES development_jobs(tag)");
        db.Query("ALTER TABLE artifacts ADD COLUMN job TEXT REFERENCES development_jobs(tag)");
        db.Query("PRAGMA user_version=2");
        return true;
    });

    private void RecoverWorkLeases() => db.Transaction(() =>
    {
        foreach (var row in db.Query("SELECT id,job FROM work_slices WHERE lease IS NOT NULL"))
        {
            db.Query("UPDATE work_slices SET state='interrupted',lease=NULL,expires=NULL,revision=revision+1,updated=? WHERE id=?", clock().ToUnixTimeMilliseconds(), row[0]);
            db.Query("INSERT INTO work_audit(job,agent,owner,op,object,request,hash,response,at) VALUES(?,NULL,'Nest','job-restart-interrupted',?,?,?,'{}',?)",
                row[1], row[0], Id(Guid.NewGuid()), "system", clock().ToUnixTimeMilliseconds());
        }
        return true;
    });

    private static string WorkTag(string? tag)
    {
        if (tag is not { Length: >= 3 and <= 64 } || !char.IsAsciiLetter(tag[0]) ||
            tag.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')) Reject(400, "An explicit job tag is required (3–64 letters, digits, hyphens or underscores).");
        return tag!.ToUpperInvariant();
    }

    private bool WorkVisible(string? tag, string owner) => tag is null || db.Number("SELECT COUNT(*) FROM job_members WHERE job=? COLLATE NOCASE AND owner=?", tag, owner) != 0;
    private NestDevelopmentJob RequireWorkMember(string tag, string owner)
    {
        var job = db.Query($"SELECT {JobColumns} FROM development_jobs WHERE tag=?", WorkTag(tag)).Select(Job).SingleOrDefault();
        if (job is null || !WorkVisible(job.Tag, owner)) Reject(404, "Job is unavailable to this account.");
        return job!;
    }
    private NestDevelopmentJob Job(string?[] r) => new(Guid.Parse(r[0]!), r[1]!, r[2]!, r[3]!, r[4]!, Long(r[5]), Details(r[6]),
        db.Query("SELECT owner FROM job_members WHERE job=? ORDER BY owner", r[1]).Select(m => m[0]!).ToArray(), Time(r[7]), Time(r[8]));
    private NestWorkSlice Slice(string?[] r) => new(Guid.Parse(r[0]!), r[1]!, r[2]!, Long(r[3]), Details(r[4]),
        OptionalId(r[5]), OptionalId(r[6]), r[7] is null ? null : Time(r[7]),
        db.Query("SELECT dependency FROM work_dependencies WHERE slice=? ORDER BY dependency", r[0]).Select(d => Guid.Parse(d[0]!)).ToArray(), Time(r[8]), Time(r[9]));
    private static NestWorkRecord WorkRecord(string?[] r) => new(Guid.Parse(r[0]!), r[1]!, OptionalId(r[2]), r[3]!, r[4]!, Guid.Parse(r[5]!),
        Long(r[6]), r[7] is null ? null : Long(r[7]), Details(r[8]), Time(r[9]), Time(r[10]));
    private static NestWorkDetails Details(string? json) => JsonSerializer.Deserialize<NestWorkDetails>(json!, Wire.Json)!;
    private static Guid? OptionalId(string? value) => value is null ? null : Guid.Parse(value);
    private NestWorkSlice RequireSlice(string tag, Guid id)
    {
        var slice = db.Query($"SELECT {SliceColumns} FROM work_slices WHERE id=? AND job=?", Id(id), tag).Select(Slice).SingleOrDefault();
        if (slice is null) Reject(404, "Slice does not belong to this job.");
        return slice!;
    }
    private static void Revision(long current, long? expected)
    { if (expected != current) Reject(409, "The job record changed. Refresh its revision before acting."); }

    private NestCollaborationReply WorkRequest(string owner, NestCollaborationCommand c, Func<string, bool> member)
    {
        if (c.After < 0) Reject(400, "Invalid job cursor.");
        if (c.Op == "job-list")
        {
            var rows = db.Query($"SELECT {JobColumns},rowid FROM development_jobs WHERE rowid>? AND tag IN (SELECT job FROM job_members WHERE owner=?) ORDER BY rowid LIMIT 32", c.After, owner);
            return new(NestId, Jobs: rows.Select(Job).ToArray(), Cursor: rows.Count == 0 ? c.After : Long(rows[^1][9]));
        }
        string tag = WorkTag(c.JobTag); c = c with { JobTag = tag };
        NestDevelopmentJob? job = c.Op == "job-create" ? null : RequireWorkMember(tag, owner);
        if (c.Op == "job-read") return new(NestId, Jobs: [job!]);
        if (c.Op is "job-slices" or "job-records")
        {
            bool slices = c.Op == "job-slices";
            var rows = db.Query($"SELECT {(slices ? SliceColumns : RecordColumns)},rowid FROM {(slices ? "work_slices" : "work_records")} WHERE job=? AND rowid>? ORDER BY rowid LIMIT 32", tag, c.After);
            return new(NestId, Slices: slices ? rows.Select(Slice).ToArray() : null, Records: slices ? null : rows.Select(WorkRecord).ToArray(),
                Cursor: rows.Count == 0 ? c.After : Long(rows[^1][^1]));
        }
        if (c.Op == "job-audit")
        {
            var rows = db.Query("SELECT cursor,job,agent,owner,op,object,request,at FROM work_audit WHERE job=? AND cursor>? ORDER BY cursor LIMIT 128", tag, c.After);
            return new(NestId, Audit: rows.Select(r => new NestWorkAudit(Long(r[0]), r[1]!, OptionalId(r[2]), r[3]!, r[4]!, Guid.Parse(r[5]!), Guid.Parse(r[6]!), Time(r[7]))).ToArray(),
                Cursor: rows.Count == 0 ? c.After : Long(rows[^1][0]));
        }
        if (c.Work is not { } change) Reject(400, "Supply structured work details and a request ID.");
        change = c.Work!; RequireId(change.RequestId); RequireId(c.Id);
        string hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(c, Wire.Json)));
        var cached = db.Query("SELECT job,agent,owner,hash,response FROM work_audit WHERE request=?", Id(change.RequestId)).SingleOrDefault();
        if (cached is not null)
        {
            if (cached[0] != tag || cached[1] != Id(c.Agent) || cached[2] != owner || cached[3] != hash) Reject(409, "Request ID belongs to different job work.");
            return JsonSerializer.Deserialize<NestCollaborationReply>(cached[4]!, Wire.Json)!;
        }
        if (db.Number("PRAGMA page_count") * db.Number("PRAGMA page_size") > 24L * 1024 * 1024)
            Reject(409, "Development records have reached the current database storage limit. Export records before increasing the limit.");
        if (job is { State: "closed" } && c.Op != "job-reopen") Reject(409, "Reopen this job before changing it.");
        long now = clock().ToUnixTimeMilliseconds();
        var result = MutateWork(owner, c, change, job, member, now);
        db.Query("INSERT INTO work_audit(job,agent,owner,op,object,request,hash,response,at) VALUES(?,?,?,?,?,?,?,?,?)",
            tag, Id(c.Agent), owner, c.Op, Id(c.Id), Id(change.RequestId), hash, JsonSerializer.Serialize(result, Wire.Json), now);
        foreach (string participant in RequireWorkMember(tag, owner).Participants) Event("job", c.Id, participant, participant);
        return result;
    }

    private NestCollaborationReply MutateWork(string owner, NestCollaborationCommand c, NestWorkChange w,
        NestDevelopmentJob? job, Func<string, bool> member, long now)
    {
        string tag = c.JobTag!;
        if (c.Op == "job-create")
        {
            if (!NestProtocol.ValidWorkerTag(w.Project ?? "")) Reject(400, "Supply one project tag for the job.");
            string data = ValidateDetails(w.Details, owner, tag, creating: true);
            if (db.Number("SELECT COUNT(*) FROM development_jobs WHERE id=? OR tag=?", Id(c.Id), tag) != 0) Reject(409, "Job ID or tag already exists. Reuse the original request ID to retry.");
            db.Query("INSERT INTO development_jobs VALUES(?,?,?,?,'open',1,?,?,?)", Id(c.Id), tag, w.Project!.ToLowerInvariant(), owner, data, now, now);
            SetMembers(tag, owner, w.Participants ?? [], member);
            return new(NestId, Jobs: [RequireWorkMember(tag, owner)]);
        }
        if (c.Op is "job-update" or "job-members" or "job-close" or "job-reopen")
        {
            if (job!.Id != c.Id || job.Owner != owner) Reject(403, "Only this job's owner may change its definition or participants.");
            Revision(job.Revision, w.ExpectedRevision);
            if (c.Op == "job-members") SetMembers(tag, owner, w.Participants ?? [], member);
            if (c.Op == "job-close" && (db.Number("SELECT COUNT(*) FROM work_slices WHERE job=? AND state NOT IN ('done','canceled')", tag) != 0 ||
                db.Number("SELECT COUNT(*) FROM work_records WHERE job=? AND kind='blocker' AND state='open'", tag) != 0)) Reject(409, "Resolve unfinished slices and blockers before closing this job.");
            db.Query("UPDATE development_jobs SET state=?,revision=revision+1,details=?,updated=? WHERE tag=?",
                c.Op == "job-close" ? "closed" : c.Op == "job-reopen" ? "open" : job.State,
                c.Op == "job-update" ? ValidateDetails(w.Details, owner, tag) : JsonSerializer.Serialize(job.Details, Wire.Json), now, tag);
            return new(NestId, Jobs: [RequireWorkMember(tag, owner)]);
        }
        if (c.Op == "job-slice-create")
        {
            string data = ValidateDetails(w.Details, owner, tag);
            if (db.Number("SELECT COUNT(*) FROM work_slices WHERE id=?", Id(c.Id)) != 0) Reject(409, "Slice ID already exists.");
            db.Query("INSERT INTO work_slices VALUES(?,?,'todo',1,?,NULL,NULL,NULL,?,?)", Id(c.Id), tag, data, now, now);
            return new(NestId, Slices: [RequireSlice(tag, c.Id)]);
        }
        if (c.Op.StartsWith("job-record-", StringComparison.Ordinal)) return ChangeWorkRecord(owner, c, w, job!, now);
        var slice = RequireSlice(tag, c.Id); Revision(slice.Revision, w.ExpectedRevision);
        bool active = slice.Lease is not null && slice.LeaseUntil > clock();
        if (c.Op == "job-checkout")
        {
            if (active || slice.State is "done" or "canceled") Reject(409, "This slice is already checked out or finished.");
            RequireDependencies(slice);
            if (w.LeaseMinutes is < 1 or > 120) Reject(400, "Checkout duration must be 1–120 minutes.");
            db.Query("UPDATE work_slices SET state='claimed',agent=?,lease=?,expires=?,revision=revision+1,updated=? WHERE id=?",
                Id(c.Agent), Id(Guid.NewGuid()), now + w.LeaseMinutes * 60_000L, now, Id(c.Id));
        }
        else if (c.Op is "job-renew" or "job-checkin")
        {
            if (!active || slice.Agent != c.Agent || slice.Lease != w.Lease) Reject(409, "Checkout expired or belongs to another agent. Do not replay old work.");
            if (c.Op == "job-renew")
            {
                if (w.LeaseMinutes is < 1 or > 120) Reject(400, "Checkout duration must be 1–120 minutes.");
                db.Query("UPDATE work_slices SET expires=?,revision=revision+1,updated=? WHERE id=?", now + w.LeaseMinutes * 60_000L, now, Id(c.Id));
            }
            else
            {
                if (w.Status is not ("ready" or "todo")) Reject(400, "Check in as ready for review or todo for a handoff.");
                db.Query("UPDATE work_slices SET state=?,details=?,lease=NULL,expires=NULL,revision=revision+1,updated=? WHERE id=?",
                    w.Status, ValidateDetails(w.Details, owner, tag), now, Id(c.Id));
            }
        }
        else if (c.Op == "job-dependency")
        {
            if (active || slice.State is "done" or "canceled") Reject(409, "Change dependencies only while work is not checked out or finished.");
            RequireSlice(tag, w.Dependency);
            if (w.Dependency == c.Id || db.Number("WITH RECURSIVE chain(id) AS (SELECT dependency FROM work_dependencies WHERE slice=? UNION SELECT d.dependency FROM work_dependencies d JOIN chain c ON d.slice=c.id) SELECT COUNT(*) FROM chain WHERE id=?", Id(w.Dependency), Id(c.Id)) != 0)
                Reject(409, "A dependency cannot create a cycle or cross jobs.");
            if (w.Status == "remove") db.Query("DELETE FROM work_dependencies WHERE slice=? AND dependency=?", Id(c.Id), Id(w.Dependency));
            else if (w.Status == "add") db.Query("INSERT OR IGNORE INTO work_dependencies VALUES(?,?)", Id(c.Id), Id(w.Dependency));
            else Reject(400, "Choose add or remove for a dependency.");
            db.Query("UPDATE work_slices SET revision=revision+1,updated=? WHERE id=?", now, Id(c.Id));
        }
        else if (c.Op == "job-complete")
        {
            RequireDependencies(slice);
            if (slice.State != "ready" || active) Reject(409, "Check in this slice for review before completion.");
            if (db.Number("SELECT COUNT(*) FROM work_records WHERE job=? AND kind='blocker' AND state='open' AND (slice IS NULL OR slice=?)", tag, Id(c.Id)) != 0)
                Reject(409, "Resolve the job or slice blockers before completion.");
            var review = db.Query("SELECT state FROM work_records WHERE job=? AND slice=? AND kind='review' AND subject_revision=? ORDER BY rowid DESC LIMIT 1", tag, Id(c.Id), slice.Revision).SingleOrDefault();
            if (review is null || review[0] != "approved") Reject(409, "The current checked-in revision needs an approved review by another agent.");
            db.Query("UPDATE work_slices SET state='done',revision=revision+1,updated=? WHERE id=?", now, Id(c.Id));
        }
        else if (c.Op == "job-cancel")
        {
            if (job!.Owner != owner) Reject(403, "Only the job owner may cancel a slice.");
            db.Query("UPDATE work_slices SET state='canceled',lease=NULL,expires=NULL,revision=revision+1,updated=? WHERE id=?", now, Id(c.Id));
        }
        else Reject(400, "Unknown development job operation.");
        return new(NestId, Slices: [RequireSlice(tag, c.Id)]);
    }

    private void RequireDependencies(NestWorkSlice slice)
    {
        if (db.Number("SELECT COUNT(*) FROM work_dependencies d JOIN work_slices s ON s.id=d.dependency WHERE d.slice=? AND s.state!='done'", Id(slice.Id)) != 0)
            Reject(409, "A prerequisite slice is not complete.");
    }

    private void SetMembers(string tag, string owner, string[] participants, Func<string, bool> member)
    {
        if (participants.Length > 31 || participants.Any(p => string.IsNullOrWhiteSpace(p) || !member(p))) Reject(400, "Participants must be enabled Nest collaboration users (up to 32 including the owner).");
        db.Query("DELETE FROM job_members WHERE job=?", tag);
        foreach (string user in participants.Append(owner).Distinct(StringComparer.OrdinalIgnoreCase)) db.Query("INSERT INTO job_members VALUES(?,?)", tag, user);
    }

    private NestCollaborationReply ChangeWorkRecord(string owner, NestCollaborationCommand c, NestWorkChange w, NestDevelopmentJob job, long now)
    {
        string tag = job.Tag;
        var old = db.Query($"SELECT {RecordColumns} FROM work_records WHERE id=?", Id(c.Id)).Select(WorkRecord).SingleOrDefault();
        NestWorkSlice? slice = w.Slice == Guid.Empty ? null : RequireSlice(tag, w.Slice);
        if (c.Op == "job-record-update")
        {
            if (old is null || old.JobTag != tag) Reject(404, "Record does not belong to this job.");
            if (old!.Author != c.Agent && (old.Kind == "review" || job.Owner != owner)) Reject(403, "Only the author may revise a review; other records also allow the job owner.");
            Revision(old.Revision, w.ExpectedRevision);
            if (old.Slice != (w.Slice == Guid.Empty ? null : w.Slice) || w.Kind != old.Kind) Reject(409, "A record cannot move between jobs, slices or kinds.");
        }
        else if (c.Op != "job-record-add" || old is not null) Reject(409, "Use a new record ID or the original request ID to retry.");
        bool statusValid = w.Kind switch
        {
            "review" => w.Status is "approved" or "changes-requested" or "comment",
            "blocker" => w.Status is "open" or "resolved",
            "report" or "evidence" => w.Status is "pass" or "fail" or "info" or "uncertain",
            "reference" => w.Status == "linked",
            _ => false
        };
        if (!statusValid) Reject(400, "Supply a supported record kind and status.");
        long? subject = old?.SubjectRevision;
        if (w.Kind == "review")
        {
            if (slice is null || slice.State != "ready" || slice.Agent == c.Agent) Reject(409, "Review a checked-in slice as a different agent.");
            if (old is null) Revision(slice.Revision, w.ExpectedRevision);
            else if (old.SubjectRevision != slice.Revision) Reject(409, "This review belongs to older work. Create a new review for the current slice revision.");
            if (w.Details?.HeadCommit != slice.Details.HeadCommit) Reject(409, "Review must identify the exact checked-in commit.");
            subject = slice.Revision;
        }
        string data = ValidateDetails(w.Details, owner, tag);
        if (old is null) db.Query("INSERT INTO work_records VALUES(?,?,?,?,?,?,1,?,?,?,?)", Id(c.Id), tag,
            slice is null ? null : Id(slice.Id), w.Kind, w.Status, Id(c.Agent), subject, data, now, now);
        else db.Query("UPDATE work_records SET state=?,details=?,revision=revision+1,updated=? WHERE id=?", w.Status, data, now, Id(c.Id));
        return new(NestId, Records: db.Query($"SELECT {RecordColumns} FROM work_records WHERE id=?", Id(c.Id)).Select(WorkRecord).ToArray());
    }

    private string ValidateDetails(NestWorkDetails? d, string owner, string tag, bool creating = false)
    {
        if (d is null || !Text(d.Title, 160) || d.Description is not { Length: <= 4096 } || d.Description.Contains('\0') ||
            d.Priority is not ("low" or "normal" or "high" or "urgent") || d.Acceptance?.Length > 4096 || d.Outcome?.Length > 4096 ||
            d.Labels is { Length: > 16 } || d.Labels?.Any(p => !NestProtocol.ValidWorkerTag(p)) == true ||
            d.Worktree?.Length > 1024 || d.Branch?.Length > 256 || d.HostId?.Length > 128) Reject(400, "Invalid or oversized development details.");
        if (d!.BaseCommit is not null && !Commit(d.BaseCommit) || d.HeadCommit is not null && !Commit(d.HeadCommit)) Reject(400, "Use complete 40- or 64-character commit hashes.");
        if (d.Repository is not null && !Repository(d.Repository)) Reject(400, "Use a GitHub repository HTTPS URL without credentials or query parameters.");
        if (d.References is { Length: > 16 } || d.Evidence is { Length: > 16 }) Reject(400, "A record supports up to 16 references and evidence items.");
        foreach (var reference in d.References ?? [])
        {
            if (reference is null || !Repository(reference.Repository) || reference.Value is not { Length: > 0 and <= 256 } || reference.Value.Any(char.IsControl) ||
                reference.Kind is not ("issue" or "pull" or "branch" or "commit") || reference.Path?.Length > 1024 || reference.Line is < 1 ||
                ((reference.Kind is "issue" or "pull") && (!long.TryParse(reference.Value, out long number) || number < 1)) ||
                reference.Kind == "commit" && !Commit(reference.Value)) Reject(400, "Invalid structured GitHub reference.");
        }
        foreach (var evidence in d.Evidence ?? [])
        {
            if (evidence is null || !Text(evidence.Kind, 40) || !Text(evidence.Summary, 2048, true) || evidence.Command?.Length > 2048 || evidence.Environment?.Length > 1024 ||
                evidence.Commit is not null && !Commit(evidence.Commit) || evidence.Sha256 is not null && (evidence.Sha256.Length != 64 || !evidence.Sha256.All(Uri.IsHexDigit)))
                Reject(400, "Invalid verification evidence.");
            if (evidence.Artifact is { } artifactId)
            {
                var artifact = FindArtifact(artifactId);
                if (creating || artifact is null || !artifact.Complete || artifact.JobTag != tag ||
                    (FindAgent(artifact.Sender)?.Owner != owner && FindAgent(artifact.Recipient)?.Owner != owner) ||
                    evidence.Sha256 is not null && !evidence.Sha256.Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase))
                    Reject(404, "Evidence must refer to your completed artifact under this exact job tag.");
            }
        }
        string json = JsonSerializer.Serialize(d, Wire.Json);
        if (Encoding.UTF8.GetByteCount(json) > 12288) Reject(400, "Development details exceed 12 KiB. Link supporting artifacts instead.");
        return json;
    }
    private static bool Commit(string value) => value.Length is 40 or 64 && value.All(Uri.IsHexDigit);
    private static bool Repository(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        uri.AbsolutePath.Trim('/').Split('/') is [var owner, var repo] && owner.Length > 0 && repo.Length > 0;
}
