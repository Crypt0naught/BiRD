namespace BetterRemoteDesktop;

internal sealed record ControlState(bool Granted, bool Waiting, string? Incoming, string? Notice, ViewerPresence? Presence = null,
    RemoteCursor? Cursor = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TextFocusState? TextFocus = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ConnectedViewer? Requester = null);

// The host serializes lease changes and native input under the same lock.
internal sealed class ControlLease(TimeProvider time)
{
    internal const string Claim = "control-claim", Release = "control-release";
    internal const string Poll = "control-state", RequestTransfer = "control-request";
    internal const string Approve = "control-approve", Decline = "control-decline";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    internal sealed class Session
    {
        internal string ScreenshotKey { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        internal string ViewerLink { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        internal string PublicId { get; } = Guid.NewGuid().ToString("N");
        internal string Credential = "", DisplayName = "Paired viewer";
        internal string? ClientKind;
        internal bool FollowDesktopControl;
        internal bool RequiresNewControl;
        internal bool FollowsDesktopWithControl => FollowDesktopControl && ClientKind is null && Agent is null;
        internal string? ActivityThread;
        internal string? ClientVersion, InteractionPlatform;
        internal string? ViewerPlatform;
        internal int MinPlayoutDelayMs = AudioPlayout.DelayMs;
        internal bool FileTransferring;
        internal DateTimeOffset? FileTransferExpires;
        internal Action? Disconnect;
        internal CancellationToken ConnectionStop;
        internal ControlAccount? Identity;
        internal Request? VideoProfile;
        internal LiveDesktopSnapshotQueue? LiveSnapshots;
        internal long Activity;
        internal readonly TextFocusReporter TextFocus = new();
        internal string? Notice;
        internal ControlAccount? Account;
        internal AgentConversation? Agent;
    }

    private sealed record Pending(Session Requester, ControlAccount? Account, string Id, long Created);
    private Pending? pending;
    private long lastInput;
    internal Session? Owner { get; private set; }

    internal void Touch(Session session) => session.Activity = time.GetTimestamp();

    internal void Heartbeat(Session session)
    {
        if (IsLive(session)) Touch(session);
    }

    private bool IsLive(Session session) => time.GetElapsedTime(session.Activity) < Timeout;

    internal void InputApplied(Session session)
    {
        if (Owner == session) lastInput = time.GetTimestamp();
    }

    internal void Take(Session session, ControlAccount? account = null)
    {
        if (Owner is not null && Owner != session) throw new InvalidOperationException("Another viewer has control.");
        if (Owner != session) Grant(session, account);
        Touch(session);
        session.Notice = null;
    }

    internal void Ask(Session session, ControlAccount? account, Action<Session> releaseInputs)
    {
        if (Owner is not { } owner || owner == session) { Take(session, account); return; }
        bool automated = session.ClientKind is "codex" or "cli";
        if (owner.Agent is not null && !automated)
        {
            releaseInputs(owner);
            ClearPending("Control changed hands. Request it again if you still need it.");
            Grant(session, account);
            owner.Notice = "Agent paused: a viewer requested control.";
            session.Notice = "The agent yielded control to you.";
            return;
        }
        if (account is not null && owner.Account == account && !automated)
        {
            releaseInputs(owner);
            ClearPending("Control changed hands. Request it again if you still need it.");
            Grant(session, account);
            owner.Notice = "Control moved to another viewer signed in to your Nest account.";
            session.Notice = "Control transferred from your other viewer.";
            return;
        }
        if (pending?.Requester == session) return;
        if (pending is not null) throw new InvalidOperationException("A control request is already waiting for a response.");
        pending = new Pending(session, account, Guid.NewGuid().ToString("N"), time.GetTimestamp());
        session.Notice = null;
    }

    internal void Decide(Session session, string requestId, bool approve, Action releaseInputs)
    {
        if (Owner != session || pending is not { } request || request.Id != requestId)
            throw new InvalidOperationException("This control request is no longer active.");
        if (approve)
        {
            releaseInputs();
            Grant(request.Requester, request.Account);
            session.Notice = "Control handed over.";
        }
        pending = null;
        request.Requester.Notice = approve ? "Control granted." : "Control request declined.";
    }

    internal ControlState State(Session session) => new(Owner == session, pending?.Requester == session,
        Owner == session ? pending?.Id : null, session.Notice,
        Requester: Owner == session && pending is { } request ? ViewerRegistry.Describe(request.Requester, Owner) : null);

    internal Session? Expire()
    {
        if (pending is { } request && (!IsLive(request.Requester) || time.GetElapsedTime(request.Created) >= RequestTimeout))
            ClearPending("Control request expired.");
        if (Owner is not { } owner) return null;
        bool idle = time.GetElapsedTime(lastInput) >= IdleTimeout;
        if (!idle && IsLive(owner)) return null;
        Drop(owner);
        if (idle) owner.Notice = "Control released after 15 minutes of inactivity.";
        return owner;
    }

    internal void Drop(Session session)
    {
        if (pending?.Requester == session) ClearPending(null);
        if (Owner != session) return;
        Owner = null;
        session.Notice = null;
        ClearPending("Control is available. Request it again to take over.");
    }

    private void ClearPending(string? notice)
    {
        if (pending is not { } request) return;
        request.Requester.Notice = notice;
        pending = null;
    }

    private void Grant(Session session, ControlAccount? account)
    {
        Owner = session;
        session.RequiresNewControl = false;
        if (session.Agent is { } agent) agent.HasControlled = true;
        session.Account = account;
        lastInput = time.GetTimestamp();
        Touch(session);
    }
}
