using System.Diagnostics;

namespace BetterRemoteDesktop;

// Screenshot bytes retain their capture quality. Only competing live video yields.
internal sealed class ScreenshotVideoPriority
{
    internal const int VideoBitrate = 350_000, VideoFps = 3;
    private readonly object gate = new();
    private readonly List<Lease> leases = [];
    internal bool Active => IsActive(Stopwatch.GetTimestamp());
    internal bool IsActive(long now)
    {
        lock (gate) { leases.RemoveAll(lease => now >= lease.Expires); return leases.Count != 0; }
    }
    internal IDisposable Begin(long now)
    {
        var lease = new Lease(this, now + (long)(ClipboardWire.ScreenshotTransferTimeout.TotalSeconds * Stopwatch.Frequency));
        lock (gate) leases.Add(lease);
        return lease;
    }
    private sealed class Lease(ScreenshotVideoPriority owner, long expires) : IDisposable
    {
        internal long Expires => expires;
        public void Dispose() { lock (owner.gate) owner.leases.Remove(this); }
    }
}
