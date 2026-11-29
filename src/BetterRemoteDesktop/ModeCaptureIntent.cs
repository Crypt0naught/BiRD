namespace BetterRemoteDesktop;

// Owned by one viewer. Only explicit mode actions create tickets; projected video/UI
// state (including reconnect and workspace fullscreen mirroring) never does.
internal sealed class ModeCaptureIntent
{
    private long revision;
    internal sealed record Ticket(long Revision, string Operation);

    internal Ticket? Change(string operation, bool before, bool after)
    {
        if (before == after) return null;
        long next = Interlocked.Increment(ref revision);
        return after ? new Ticket(next, operation) : null;
    }

    internal bool IsCurrent(Ticket ticket) => Volatile.Read(ref revision) == ticket.Revision;
    internal void Cancel() => Interlocked.Increment(ref revision);
}
