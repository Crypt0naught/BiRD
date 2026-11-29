namespace BetterRemoteDesktop;

// A one-keyframe encoder budget, separate from the adaptive steady-state profile.
internal sealed class FocusClarityBoost
{
    private bool enabled, active;
    private long revision;
    private int target;

    internal bool Update(bool focused, bool hasTarget, long targetRevision, int bitrate)
    {
        bool trigger = focused && (!enabled || targetRevision != revision && hasTarget);
        if (!focused || enabled && targetRevision != revision && !hasTarget) active = false;
        enabled = focused;
        revision = targetRevision;
        if (!trigger) return false;
        target = (int)Math.Min(6_000_000L, 2L * bitrate);
        active = target > bitrate;
        return active;
    }

    internal int Bitrate(int normal) => active ? Math.Max(normal, target) : normal;
    internal bool Active => active;
    internal void CompleteKeyframe() => active = false;
    internal void Cancel() => active = false;
}
