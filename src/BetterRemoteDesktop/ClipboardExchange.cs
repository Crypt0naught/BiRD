namespace BetterRemoteDesktop;

// One local Windows clipboard is shared by every viewer tab in this process.
// Explicit Copy/Print Screen operations must finish before another tab sends Paste.
internal static class ClipboardExchange
{
    internal sealed class Copy(uint revision)
    {
        internal uint Revision { get; } = revision;
        internal TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private static Copy? pending;
    internal static bool CopyInProgress => Volatile.Read(ref pending) is { Finished.Task.IsCompleted: false };
    internal static Copy Begin(uint revision)
    {
        var next = new Copy(revision);
        Interlocked.Exchange(ref pending, next)?.Finished.TrySetResult(false);
        return next;
    }
    internal static bool IsCurrent(Copy copy) => ReferenceEquals(Volatile.Read(ref pending), copy);
    internal static void Finish(Copy? copy, bool success)
    {
        if (copy is null) return;
        copy.Finished.TrySetResult(success);
    }
    internal static void Abandon(Copy? copy)
    {
        if (copy is null) return;
        Interlocked.CompareExchange(ref pending, null, copy);
        copy.Finished.TrySetResult(false);
    }
    internal static async Task BeforePaste(Func<uint> revision, CancellationToken ct)
    {
        while (Volatile.Read(ref pending) is { } copy)
        {
            if (revision() != copy.Revision) return; // A newer local copy wins.
            bool success;
            try { success = await copy.Finished.Task.WaitAsync(TimeSpan.FromSeconds(45), ct); }
            catch (TimeoutException) { throw new InvalidOperationException("The remote copy is still pending. Wait for the transfer to finish, then paste again."); }
            if (!IsCurrent(copy)) continue;
            if (!success) throw new InvalidOperationException("The remote copy did not finish. Copy again before pasting.");
            return;
        }
    }
}
