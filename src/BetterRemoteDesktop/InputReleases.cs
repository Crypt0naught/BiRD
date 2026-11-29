namespace BetterRemoteDesktop;

// SendInput can accept only a prefix. Remember the releases for that prefix
// so a transient desktop switch cannot leave synthetic inputs pressed.
internal sealed class InputReleases<T>(Func<T[], int> inject)
{
    private T[] pending = [];

    internal bool HasPending => pending.Length != 0;

    internal bool Tap(T[] downs, T[] ups)
    {
        var events = downs.Concat(ups).ToArray();
        int sent = inject(events);
        if (sent == events.Length) return true;
        int pressed = Math.Min(sent, downs.Length);
        int released = Math.Max(0, sent - downs.Length);
        var remaining = ups[(ups.Length - pressed + released)..];
        pending = [..pending, ..remaining];
        return false;
    }

    internal void Remember(T release) => pending = [..pending, release];

    internal bool Retry()
    {
        if (!HasPending) return true;
        int sent = inject(pending);
        if (sent > 0) pending = pending[sent..];
        return !HasPending;
    }
}
