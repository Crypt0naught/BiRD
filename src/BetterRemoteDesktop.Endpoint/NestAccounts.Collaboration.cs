using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private NestCollaboration? collaboration;
    private string CollaborationDirectory => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "Collaboration");
    private bool HasCollaborationStore => collaboration is not null || File.Exists(Path.Combine(CollaborationDirectory, "collaboration.db"));
    private NestCollaboration Collaboration => collaboration ??= new NestCollaboration(CollaborationDirectory, sessionClock);

    private sealed record ActivitySessionLookup(
        Dictionary<(string Owner, Guid Thread), string> Names,
        Dictionary<Guid, string> UniqueThreads,
        Dictionary<(string Owner, Guid Call, string Source, string Tool), Guid> Calls);

    private ActivitySessionLookup ActivitySessionNames(Account? viewer)
    {
        if (viewer is { Role: not "Admin", Collaboration: false } ||
            collaboration is null && !File.Exists(Path.Combine(CollaborationDirectory, "collaboration.db"))) return new([], [], []);
        try
        {
            var names = Collaboration.RegisteredSessionNames(owner => FindAccount(owner) is { Collaboration: true, Banned: false, MustChange: false })
                .ToDictionary(pair => pair.Key, pair => CodexSessionDisplayName.Short(pair.Value));
            // A thread can move between Nest accounts. The exact recorded UUID
            // can still identify its display name when one registration owns it.
            var unique = names.GroupBy(pair => pair.Key.Thread).Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single().Value);
            var records = recentActivity.Values.SelectMany(value => value.Triggers.Concat(value.CodexTriggers ?? []))
                .Concat(accountToolHistory.Values.SelectMany(value => value.Triggers));
            var calls = records.Where(item => NestHostReport.ValidToolActivity(item) &&
                    item.Actor is { Verified: true, AgentThread: not null } && Guid.TryParse(item.Actor.AgentThread, out var thread) && thread != Guid.Empty)
                .GroupBy(item => (item.Actor!.Name.ToUpperInvariant(), Guid.Parse(item.Id!), item.Source!, item.Tool!))
                .Where(group => group.Select(item => Guid.Parse(item.Actor!.AgentThread!)).Distinct().Count() == 1)
                .ToDictionary(group => group.Key, group => Guid.Parse(group.First().Actor!.AgentThread!));
            return new(names, unique, calls);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("Nest could not read registered session names: " + ex.GetType().Name);
            return new([], [], []);
        }
    }

    private static NestRecentTrigger[]? WithActivitySessionNames(NestRecentTrigger[]? activity,
        ActivitySessionLookup names)
    {
        if (activity is null || names.Names.Count == 0) return activity;
        return activity.Select(item =>
        {
            if (item.Actor is not { Verified: true, ClientKind: "codex" or "cli" } actor) return item;
            Guid thread;
            if (actor.AgentThread is { } raw)
            {
                if (!Guid.TryParse(raw, out thread) || thread == Guid.Empty) return item;
            }
            else if (item.Id is not { } id || !Guid.TryParse(id, out var call) || item.Source is null || item.Tool is null ||
                !names.Calls.TryGetValue((actor.Name.ToUpperInvariant(), call, item.Source, item.Tool), out thread)) return item;
            return names.Names.TryGetValue((actor.Name.ToUpperInvariant(), thread), out var name) ||
                names.UniqueThreads.TryGetValue(thread, out name)
                ? item with { SessionName = name } : item;
        }).ToArray();
    }

    private NestRecentTrigger[] WorkspaceActivity(Account? account)
    {
        var names = ActivitySessionNames(account);
        var machines = recentActivity.Values.SelectMany(machine => (machine.CodexTriggers ?? [])
            .Where(e => account is null || account.Role == "Admin" || e.Actor is { Verified: true } actor && SameName(actor.Name, account.Username))
            .Select(e => e with { MachineName = findHost?.Invoke(machine.HostId)?.Name ?? e.MachineName }));
        return WorkspaceFeedPanel.LatestActivity(WithActivitySessionNames(machines.ToArray(), names)!.Concat(AccountToolHistory(account, names)));
    }

    private bool ActiveHumanSender(string owner) => owner == NestCollaboration.LocalHumanOwner ||
        FindAccount(owner) is { Banned: false, MustChange: false };

    private (int, NestReply) HumanReply(NestCommand command, Account? account)
    {
        if (account is { Role: not ("User" or "Admin") }) return Error(403, "Sign in with a human Nest User or Admin account to reply.");
        string owner = account?.Username ?? NestCollaboration.LocalHumanOwner;
        try
        {
            var receipt = command.Op == "message-reply-receipt" ? Collaboration.HumanReplyReceipt(owner, command.Id) :
                command.HumanReply is { } request ? Collaboration.SendHumanReply(owner, account?.Role == "Admin" || account is null, request,
                    name => FindAccount(name) is { Banned: false, MustChange: false, Collaboration: true }, ActiveHumanSender) :
                throw new CollaborationRejected(400, "Supply the original message, explicit recipient and caller-generated request UUID.");
            return (200, new NestReply(Collaboration: new NestCollaborationReply(Collaboration.NestId, MessageReceipt: receipt)));
        }
        catch (CollaborationRejected ex) { return Error(ex.Status, ex.Message); }
    }

    internal bool CanCollaborate(string? token)
    {
        lock (gate) return FindSession(token) is { Collaboration: true, MustChange: false };
    }

    internal CollaborationSnapshot? BackupCollaboration()
    {
        lock (gate)
            return collaboration is not null || File.Exists(Path.Combine(CollaborationDirectory, "collaboration.db"))
                ? Collaboration.Backup() : null;
    }

    internal (System.Text.Json.JsonElement Accounts, CollaborationSnapshot? Collaboration) BackupAll()
    {
        lock (gate) return (Backup(), BackupCollaboration());
    }
}
