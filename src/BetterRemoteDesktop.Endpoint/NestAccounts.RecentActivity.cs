using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    // Persisted with the existing protected, atomic account store. Baselines are
    // public participant IDs only; no commands, drafts, credentials or raw reports.
    private sealed record RecentMachineActivity(string HostId, DateTimeOffset? At, NestRecentTrigger[] Triggers,
        string[] ViewerIds, string? CodexIdentity, bool CodexConnected, bool Transferring, bool Online,
        NestRecentTrigger[]? CodexTriggers = null, string[]? ToolIds = null, Guid[]? SeenLiveViews = null);
    private const int MaximumRecentMachines = 1024;
    private const int MaximumRecentTriggers = 10;
    private readonly Dictionary<string, RecentMachineActivity> recentActivity = new(StringComparer.Ordinal);
    private const int MaximumSeenLiveViews = 32;
    private static readonly HashSet<string> RecentKinds = ["host-online", "viewer-joined", "transfer-started", "codex-connected", "codex-activity", "codex-tool", "mcp-live-view", "cli-live-view"];

    private static bool SafeActivityId(string? value, int limit = 256) => value is null || value.Length <= limit && !value.Any(char.IsControl);
    private static bool SafeTrigger(NestRecentTrigger? value) => value is not null && (RecentKinds.Contains(value.Kind) || value.Kind == "controller-changed") &&
        value.At >= DateTimeOffset.UnixEpoch && (value.Actor is null ||
        new NestHostReport("", "history", "version", "build", [], [], value.Actor).Valid()) &&
        (value.Kind == "codex-tool" ? NestHostReport.ValidToolActivity(value) : value.Source is null && value.Tool is null && value.Id is null);
    private void LoadRecentActivity(RecentMachineActivity[]? saved)
    {
        recentActivity.Clear();
        // Bad/unknown optional history must not prevent account access. Discard
        // that metadata rather than accepting it as an authoritative event.
        foreach (var value in saved?.Take(MaximumRecentMachines) ?? [])
        {
            if (value is null || value.HostId is not { Length: > 0 and <= 128 } || !SafeActivityId(value.HostId) ||
                value.Triggers is not { Length: <= MaximumRecentTriggers } ||
                value.CodexTriggers is { } codex && (codex.Length > NestRecentTrigger.MaximumCodexHistory || !codex.All(NestHostReport.ValidToolActivity)) ||
                value.ToolIds is { } ids && (ids.Length > 256 || ids.Any(id => !Guid.TryParse(id, out _))) ||
                value.ViewerIds is not { Length: <= 64 } || value.ViewerIds.Any(id => !SafeActivityId(id, 64)) ||
                !SafeActivityId(value.CodexIdentity) || value.SeenLiveViews is { Length: > MaximumSeenLiveViews }) continue;
            var triggers = value.Triggers.Where(trigger => trigger?.Kind != "controller-changed").ToArray();
            if (!triggers.All(SafeTrigger) || value.At is null && triggers.Length != 0 ||
                value.At is { } at && (at < DateTimeOffset.UnixEpoch || at == DateTimeOffset.MaxValue ||
                    triggers.Any(trigger => trigger.At > at) || value.CodexTriggers?.Any(trigger => trigger.At > at) == true)) continue;
            // Old control changes may be the newest entry. Recompute ordering
            // from retained history so they do not keep a machine at the top.
            recentActivity[value.HostId] = triggers.Length == value.Triggers.Length ? value : value with
            {
                Triggers = triggers,
                At = triggers.Concat(value.CodexTriggers ?? []).Max(trigger => (DateTimeOffset?)trigger.At)
            };
        }
    }
    private RecentMachineActivity[] SnapshotRecentActivity() => recentActivity.Values.OrderByDescending(value => value.At)
        .ThenBy(value => value.HostId, StringComparer.Ordinal).Take(MaximumRecentMachines).ToArray();
    private RecentMachineActivity? RecentActivity(string id) => recentActivity.GetValueOrDefault(id);

    // Persist an observed disconnect once so a restart cannot erase that edge.
    // Repeated ordinary polls do no work and never change activity time/history.
    private void ObserveOfflineRecentActivity()
    {
        var changed = new List<RecentMachineActivity>();
        foreach (var (id, value) in recentActivity.ToArray())
            if (value.Online && online?.Invoke(id) != true)
            {
                changed.Add(value);
                recentActivity[id] = value with { Online = false, ViewerIds = [], CodexConnected = false, Transferring = false };
            }
        if (changed.Count == 0) return;
        try { Save(Accounts); }
        catch { foreach (var previous in changed) recentActivity[previous.HostId] = previous; throw; }
    }

    private void RecordRecentActivity(string hostId, NestHostReport report)
    {
        _ = Accounts;
        ObserveOfflineRecentActivity();
        var previous = recentActivity.GetValueOrDefault(hostId);
        bool connected = online?.Invoke(hostId) == true;
        var viewers = connected ? (report.Viewers ?? []).Select(viewer => viewer.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() : [];
        var activity = connected && report.Activity?.Actor.ClientKind is "codex" or "cli" ? report.Activity : null;
        string? identity = activity is null ? previous?.CodexIdentity : activity.Actor.ClientKind + ":" + activity.Actor.Id + ":" + activity.Actor.AgentThread;
        bool codexConnected = activity?.Connected == true, transferring = activity?.Transferring == true;
        var seen = previous?.SeenLiveViews ?? [];
        var reportedViews = connected ? report.LiveViews ?? [] : [];
        var liveStarts = reportedViews.Where(view => !seen.Contains(view.Id)).OrderBy(view => view.StartedAt).ToArray();
        string? kind = null; ConnectedViewer? actor = null;
        if (activity is not null && (identity != previous?.CodexIdentity || codexConnected && previous?.CodexConnected != true) &&
            !liveStarts.Any(view => view.Actor.Id == activity.Actor.Id))
        { kind = codexConnected ? "codex-connected" : "codex-activity"; actor = activity.Actor; }
        else if (transferring && previous?.Transferring != true) { kind = "transfer-started"; actor = activity!.Actor; }
        else if (connected && (report.Viewers ?? []).FirstOrDefault(viewer =>
            previous?.ViewerIds.Contains(viewer.Id, StringComparer.Ordinal) != true &&
            !liveStarts.Any(view => view.Actor.Id == viewer.Id)) is { } joined)
        { kind = "viewer-joined"; actor = joined; }
        else if (connected && previous?.Online != true) kind = "host-online";

        DateTimeOffset? timestamp = previous?.At;
        var triggers = previous?.Triggers ?? [];
        var codexTriggers = previous?.CodexTriggers ?? [];
        var toolIds = previous?.ToolIds ?? [];
        var newTools = (report.CodexActivities ?? []).Where(item => !toolIds.Contains(item.Id!, StringComparer.Ordinal))
            .DistinctBy(item => item.Id).ToArray();
        // Server time is authoritative, including when a report contains several events.
        if (kind is not null) AddTrigger(kind, actor);
        foreach (var view in liveStarts) AddTrigger(view.Source == "MCP" ? "mcp-live-view" : "cli-live-view", view.Actor);

        void AddTrigger(string eventKind, ConnectedViewer? eventActor)
        {
            timestamp = NextActivityTime(timestamp);
            triggers = new[] { new NestRecentTrigger(eventKind, timestamp.Value, eventActor) }.Concat(triggers).Take(MaximumRecentTriggers).ToArray();
        }
        foreach (var item in newTools)
        {
            timestamp = NextActivityTime(timestamp);
            var recorded = item with { At = timestamp.Value };
            triggers = new[] { recorded }.Concat(triggers).Take(MaximumRecentTriggers).ToArray();
            codexTriggers = new[] { recorded }.Concat(codexTriggers).Take(NestRecentTrigger.MaximumCodexHistory).ToArray();
        }
        var nextIds = toolIds.Concat(newTools.Select(item => item.Id!)).Distinct(StringComparer.Ordinal).TakeLast(256).ToArray();
        var nextSeen = previous?.SeenLiveViews;
        if (liveStarts.Length != 0)
        {
            // A long-running stream stays in the baseline even as short views come and go.
            var reportedIds = reportedViews.Select(view => view.Id).ToArray();
            nextSeen = seen.Where(id => !reportedIds.Contains(id)).Concat(reportedIds).TakeLast(MaximumSeenLiveViews).ToArray();
        }
        var next = new RecentMachineActivity(hostId, timestamp, triggers, viewers, identity, codexConnected, transferring, connected, codexTriggers, nextIds, nextSeen);
        bool same = previous is not null && previous.At == next.At && previous.ViewerIds.SequenceEqual(viewers) &&
            previous.CodexIdentity == identity && previous.CodexConnected == codexConnected &&
            previous.Transferring == transferring && previous.Online == connected && newTools.Length == 0;
        if (same) return; // Ordinary check-ins/heartbeats do not write, reorder or add history.
        recentActivity[hostId] = next;
        RecentMachineActivity? evicted = null;
        if (recentActivity.Count > MaximumRecentMachines)
        {
            evicted = recentActivity.Values.Where(value => value.HostId != hostId).MinBy(value => value.At);
            if (evicted is not null) recentActivity.Remove(evicted.HostId);
        }
        try { Save(Accounts); }
        catch
        {
            if (previous is null) recentActivity.Remove(hostId); else recentActivity[hostId] = previous;
            if (evicted is not null) recentActivity[evicted.HostId] = evicted;
            throw;
        }
    }
}
