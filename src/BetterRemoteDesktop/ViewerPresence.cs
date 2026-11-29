using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record ConnectedViewer(string Id, string Name, bool Verified, bool Controlling, string? ClientKind = null, string? AgentThread = null,
    string? Version = null, string? InteractionPlatform = null);
public sealed record ViewerActivity(ConnectedViewer Actor, DateTimeOffset At, bool Connected, bool Transferring = false)
{
    public bool Persistent => Actor is { ClientKind: "codex", AgentThread: not null };
    public string Description => Transferring ? "Agentic transferring files" : Persistent && Connected ? $"Active Agentic connection · {Actor.Name}" :
        Connected ? $"CLI activity · {Actor.Name}" : $"Recent CLI activity · {Actor.Name} (connection closed)";
}
public sealed record LiveDesktopActivity(Guid Id, ConnectedViewer Actor, DateTimeOffset StartedAt, bool Connected)
{
    public string? Source => Actor?.ClientKind switch
    {
        "cli" => "CLI",
        "codex" when Actor.AgentThread is not null => "MCP",
        _ => null
    };

    internal const int ReportLimit = 16;
    internal static bool Valid(LiveDesktopActivity[]? entries, Func<ConnectedViewer?, bool> validActor) =>
        entries is null || entries.Length <= ReportLimit && entries.All(entry => entry is not null && entry.Id != Guid.Empty &&
            entry.StartedAt >= DateTimeOffset.UnixEpoch && validActor(entry.Actor) && entry.Source is not null) &&
            entries.Select(entry => entry.Id).Distinct().Count() == entries.Length;
}

public sealed record ViewerPresence(ConnectedViewer[] Viewers, ConnectedViewer? Controller, ViewerActivity? Activity = null,
    LiveDesktopActivity[]? LiveViews = null)
{
    public int Count => Viewers.Length;
    public ConnectedViewer? BadgeActor => Activity?.Actor ?? (Controller?.ClientKind is "codex" or "cli" ? Controller : null);
    public bool BadgeActive => Activity is { Persistent: true, Connected: true } || Controller is { ClientKind: "codex", AgentThread: not null };
    public bool CodexTransferring => Activity is { Connected: true, Transferring: true };
    public string BadgeDescription => (LiveViews?.FirstOrDefault(view => view.Connected && view.Actor.Id == BadgeActor?.Id) is { } live
        ? $"{live.Source} live view · {live.Actor.Name}" : Activity?.Description ?? "Agentic CLI activity") +
        (BadgeActor is { ClientKind: "codex" or "agentic", InteractionPlatform: "android" } ? " · Android link" : "");
    public string Description => Controller is { } person ? $"Controlled by {(person.ClientKind is "codex" or "agentic" ? "Agentic · " : "")}{person.Name}{(person.Verified ? "" : " (device-reported)")}" : "No active controller";
    public static ViewerPresence? Read(JsonElement data)
    {
        if (!data.TryGetProperty("presence", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        var result = value.Deserialize<ViewerPresence>(Wire.Json);
        if (result?.Viewers is null || result.Viewers.Length > 64 ||
            result.Viewers.Any(v => !Valid(v)) || (result.Controller is { } owner && !Valid(owner)) ||
            (result.Activity is { } activity && (!Valid(activity.Actor) || activity.Actor.ClientKind is not ("cli" or "codex"))) ||
            !LiveDesktopActivity.Valid(result.LiveViews, Valid))
            throw new InvalidDataException("Invalid viewer presence.");
        return result;
    }
    private static bool Valid(ConnectedViewer? v) => v is not null && v.Id is { Length: > 0 and <= 64 } &&
        v.Name is { Length: > 0 and <= 80 } && !v.Name.Any(char.IsControl) &&
        (v.AgentThread is null || Guid.TryParse(v.AgentThread, out _)) &&
        ViewerClientMetadata.ValidVersion(v.Version) && ViewerClientMetadata.ValidPlatform(v.InteractionPlatform);
}

// All access uses the host input gate. Only video subscriptions count as viewers.
internal sealed class ViewerRegistry(TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private ControlLease.Session? lastActivity;
    private DateTimeOffset lastActivityAt;
    private readonly List<NestRecentTrigger> tools = [];
    internal NestRecentTrigger[] ToolActivities => tools.ToArray();
    internal void RecordTool(ControlLease.Session session, CodexToolCall? call)
    {
        if (call is null) return;
        if (!call.Valid() || session.ClientKind is not ("codex" or "cli")) throw new ArgumentException("Invalid tool activity.");
        if (tools.Any(value => value.Id == call.Id)) return;
        if (session.ClientKind == "cli" && call.Thread is not null) session.ActivityThread = call.Thread;
        var actor = Describe(session, null);
        if (call.Thread is not null && actor.AgentThread is null) actor = actor with { AgentThread = call.Thread };
        tools.Add(new("codex-tool", time.GetUtcNow(), actor, call.Source, call.Tool, call.Id));
        if (tools.Count > 64) tools.RemoveAt(0);
    }
    internal const string Register = "viewer-register";
    private readonly Dictionary<string, ControlLease.Session> sessions = [];
    private readonly Dictionary<ControlLease.Session, int> watching = [];
    private readonly Dictionary<ControlLease.Session, int> listeningAudio = [];
    private readonly Dictionary<Guid, (LiveDesktopActivity View, DateTimeOffset? ClosedAt)> liveViews = [];
    private (string Actor, string Action, DateTimeOffset Expires)? recentObservation;

    internal Guid StartLiveView(ControlLease.Session session)
    {
        var view = new LiveDesktopActivity(Guid.NewGuid(), Describe(session, null), time.GetUtcNow(), true);
        liveViews.Add(view.Id, (view, null));
        if (view.Source == "MCP") RecordTool(session, new(view.Id.ToString("N"), "mcp", "bird_live_view", view.Actor.AgentThread));
        return view.Id;
    }

    internal void EndLiveView(Guid id)
    {
        var (view, _) = liveViews[id];
        liveViews[id] = (view with { Connected = false }, time.GetUtcNow());
        // Keep short views through the host's next Nest report.
        foreach (var extra in liveViews.Values.Where(entry => !entry.View.Connected).OrderByDescending(entry => entry.ClosedAt)
            .Skip(LiveDesktopActivity.ReportLimit).ToArray()) liveViews.Remove(extra.View.Id);
    }
    internal void Add(ControlLease.Session session, string credential)
    {
        session.Credential = credential;
        sessions.Add(session.ViewerLink, session);
    }
    internal int WatchingMinPlayoutDelayMs() =>
        watching.Count == 0 ? AudioPlayout.MinDelayMs : watching.Keys.Max(s => s.MinPlayoutDelayMs);
    internal void Remove(ControlLease.Session session) { RecordActivity(session); sessions.Remove(session.ViewerLink); }
    internal void RecordActivity(ControlLease.Session session)
    {
        if (session.ClientKind is not ("codex" or "cli")) return;
        lastActivity = session; lastActivityAt = time.GetUtcNow();
    }
    internal void DisconnectCodex()
    {
        foreach (var session in sessions.Values.Where(s => s.ClientKind == "codex").ToArray())
            try { session.Disconnect?.Invoke(); } catch (ObjectDisposedException) { }
    }
    internal void DisconnectAll()
    {
        foreach (var session in sessions.Values.ToArray())
            try { session.Disconnect?.Invoke(); } catch (ObjectDisposedException) { }
    }
    internal void AttachAudio(ControlLease.Session session) =>
        listeningAudio[session] = listeningAudio.GetValueOrDefault(session) + 1;
    internal void DetachAudio(ControlLease.Session session)
    {
        if (listeningAudio.GetValueOrDefault(session) <= 1) listeningAudio.Remove(session);
        else listeningAudio[session]--;
    }
    internal void RecordObservation(ControlLease.Session session, string action)
    {
        if (string.IsNullOrWhiteSpace(action)) return;
        recentObservation = (Describe(session, null).Name, action, time.GetUtcNow().AddSeconds(15));
    }
    internal ControlLease.Session Attach(string? link, string credential)
    {
        if (link is null || !sessions.TryGetValue(link, out var session) || session.Credential != credential)
            throw new InvalidOperationException("The viewer session expired. Reconnect to the host.");
        watching[session] = watching.GetValueOrDefault(session) + 1;
        return session;
    }
    internal void Detach(ControlLease.Session session)
    {
        if (watching.GetValueOrDefault(session) <= 1) watching.Remove(session);
        else watching[session]--;
    }
    internal static void Identify(ControlLease.Session session, string name, ControlAccount? account, string? clientKind = null,
        string? clientVersion = null, string? interactionPlatform = null)
    {
        if (name.Length > 80 || name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new ArgumentException("Invalid viewer name.");
        if (clientKind is not (null or "codex" or "cli")) throw new ArgumentException("Invalid viewer client kind.");
        if (!ViewerClientMetadata.ValidVersion(clientVersion) || !ViewerClientMetadata.ValidPlatform(interactionPlatform))
            throw new ArgumentException("Invalid viewer metadata.");
        session.DisplayName = string.IsNullOrWhiteSpace(name) ? "Paired viewer" : name.Trim();
        session.Identity = account;
        session.ClientKind = clientKind;
        session.ClientVersion = string.IsNullOrWhiteSpace(clientVersion) ? null : clientVersion.Trim();
        session.InteractionPlatform = clientKind == "codex" ? interactionPlatform : null;
    }
    internal static ConnectedViewer Describe(ControlLease.Session session, ControlLease.Session? owner) =>
        new(session.PublicId, session.Identity?.Name ?? session.Account?.Name ?? session.DisplayName,
            session.Identity is not null || session.Account is not null, session == owner, session.ClientKind, session.Agent?.ThreadId ?? session.ActivityThread,
            Version: session.ClientVersion, InteractionPlatform: session.InteractionPlatform);
    internal ControlLease.Session? FindAgent(string id) => sessions.Values.FirstOrDefault(s => s.PublicId == id && s.Agent is not null);
    internal bool HasCloudViewer => watching.Keys.Any(s => s.VideoProfile?.VideoRelay30 == true);
    internal bool HasCastViewer => watching.Keys.Any(s => s.VideoProfile?.VideoCast == true);
    private static bool IsPhone(ControlLease.Session s) => s.ViewerPlatform == "android" ||
        s.DisplayName.EndsWith(" · BiRD Watcher", StringComparison.Ordinal) ||
        s.DisplayName.EndsWith(" · Android", StringComparison.Ordinal);
    private static bool IsAndroid(ControlLease.Session s) => IsPhone(s) || s.ViewerPlatform == "android-tv" ||
        s.VideoProfile?.VideoCast == true || s.DisplayName.EndsWith(" · Perch", StringComparison.Ordinal);
    internal bool HasPhoneViewer => watching.Keys.Any(IsPhone);
    internal bool HasAndroidViewer => watching.Keys.Any(IsAndroid);
    // Current Android video readers already accept even native dimensions.
    // Windows/MCP readers explicitly advertise the updated validator.
    internal bool SupportsNativeVideo => watching.Count > 0 && watching.Keys.All(s =>
        IsAndroid(s) || s.VideoProfile?.VideoNativeSize == true);
    // Android readers already accept the shared extended format. Windows readers
    // negotiate it explicitly; one legacy reader keeps the whole encoder compatible.
    internal bool SupportsHighBandwidthVideo => watching.Count > 0 && watching.Keys.All(s =>
        IsAndroid(s) || s.VideoProfile is { VideoHighBandwidth: true } or { VideoNativeSize: true });
    internal bool HasDesktopViewer => watching.Keys.Any(s => s.ClientKind is null && (s.ViewerPlatform == "windows" ||
        s.ViewerPlatform is null && s.ClientVersion?.StartsWith("1.", StringComparison.Ordinal) == true));
    internal bool IsWatching(ControlLease.Session session) => watching.ContainsKey(session);
    internal string TrayActivity(ControlLease.Session? owner)
    {
        static bool IsCodex(ControlLease.Session session) => session.ClientKind is "codex" or "agentic" ||
            session is { ClientKind: "cli", ActivityThread: not null };

        if (owner is not null)
        {
            var actor = Describe(owner, owner);
            string action = IsCodex(owner) ? "Agentic has control" : "Remote control";
            return watching.Count > 1 ? $"{action} · {actor.Name} ({watching.Count} viewers)" : $"{action} · {actor.Name}";
        }
        if (sessions.Values.FirstOrDefault(IsCodex) is { } codex)
            return $"Agentic connected · {Describe(codex, null).Name}";
        if (watching.Count > 1) return $"BiRD · {watching.Count} remote viewers";
        if (watching.Count == 1) return $"Remote viewer · {Describe(watching.Keys.First(), null).Name}";
        if (listeningAudio.Count > 1) return $"BiRD · {listeningAudio.Count} remote audio listeners";
        if (listeningAudio.Count == 1) return $"Remote audio · {Describe(listeningAudio.Keys.First(), null).Name}";
        if (lastActivity is { ClientKind: "cli", ActivityThread: not null } cli &&
            time.GetUtcNow() - lastActivityAt <= TimeSpan.FromSeconds(10))
            return $"Recent Agentic CLI activity · {Describe(cli, null).Name}";
        if (recentObservation is { } obs && time.GetUtcNow() <= obs.Expires)
            return $"Remote {obs.Action} · {obs.Actor}";
        return "";
    }

    internal ViewerPresence Snapshot(ControlLease.Session? owner)
    {
        // A live persistent connection keeps its glow even during another CLI's one-shot call.
        var active = owner is { ClientKind: "codex", Agent: not null } && sessions.ContainsKey(owner.ViewerLink) ? owner :
            sessions.Values.LastOrDefault(s => s.Agent is not null && s.ClientKind == "codex") ??
            (owner is { ClientKind: "codex" or "cli" } && sessions.ContainsKey(owner.ViewerLink) ? owner :
                sessions.Values.LastOrDefault(s => s.ClientKind is "codex" or "cli"));
        var transferring = sessions.Values.Any(s => s.FileTransferring && (s.FileTransferExpires is null || s.FileTransferExpires > time.GetUtcNow()) && s.ClientKind is "codex" or "cli");
        var activity = active is not null ? new ViewerActivity(Describe(active, owner), time.GetUtcNow(), true, transferring) :
            lastActivity?.ClientKind is ("codex" or "cli") && time.GetUtcNow() - lastActivityAt <= TimeSpan.FromSeconds(10)
                ? new ViewerActivity(Describe(lastActivity, owner), lastActivityAt, false) : null;
        var now = time.GetUtcNow();
        foreach (var entry in liveViews.Values.Where(entry => now - entry.ClosedAt >= TimeSpan.FromMinutes(1)).ToArray())
            liveViews.Remove(entry.View.Id);
        var recentViews = liveViews.Values.Select(entry => entry.View).OrderByDescending(view => view.Connected)
            .ThenByDescending(view => view.StartedAt).Take(LiveDesktopActivity.ReportLimit).ToArray();
        return new(watching.Keys.Select(s => Describe(s, owner)).OrderByDescending(v => v.Controlling).ThenBy(v => v.Name).ToArray(),
            owner is null ? null : Describe(owner, owner), activity, recentViews.Length == 0 ? null : recentViews);
    }
}
