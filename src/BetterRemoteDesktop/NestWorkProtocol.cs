namespace BetterRemoteDesktop;

public sealed record NestGitHubReference(string Repository, string Kind, string Value, string? Path = null, int? Line = null);
public sealed record NestWorkEvidence(string Kind, string Summary, string? Command = null, int? ExitCode = null,
    string? Commit = null, Guid? Artifact = null, string? Sha256 = null, string? Environment = null);
public sealed record NestWorkDetails(string Title, string Description = "", string? Acceptance = null,
    string Priority = "normal", string[]? Labels = null, string? Repository = null, string? Branch = null,
    string? BaseCommit = null, string? HeadCommit = null, string? Worktree = null, string? HostId = null,
    string? Outcome = null, NestGitHubReference[]? References = null, NestWorkEvidence[]? Evidence = null);
public sealed record NestWorkChange(Guid RequestId, long? ExpectedRevision = null, NestWorkDetails? Details = null,
    string? Project = null, string[]? Participants = null, Guid Slice = default, Guid Dependency = default,
    Guid Lease = default, int LeaseMinutes = 15, string? Kind = null, string? Status = null);
public sealed record NestDevelopmentJob(Guid Id, string Tag, string Project, string Owner, string State,
    long Revision, NestWorkDetails Details, string[] Participants, DateTimeOffset Created, DateTimeOffset Updated);
public sealed record NestWorkSlice(Guid Id, string JobTag, string State, long Revision, NestWorkDetails Details,
    Guid? Agent, Guid? Lease, DateTimeOffset? LeaseUntil, Guid[] Dependencies, DateTimeOffset Created, DateTimeOffset Updated);
public sealed record NestWorkRecord(Guid Id, string JobTag, Guid? Slice, string Kind, string Status, Guid Author,
    long Revision, long? SubjectRevision, NestWorkDetails Details, DateTimeOffset Created, DateTimeOffset Updated);
public sealed record NestWorkAudit(long Cursor, string JobTag, Guid? Agent, string Owner, string Operation,
    Guid ObjectId, Guid RequestId, DateTimeOffset At);
