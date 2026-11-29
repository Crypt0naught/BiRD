using System.Diagnostics;

namespace BetterRemoteDesktop.Endpoint;

/// <summary>
/// Thread-safe, memory-bounded partitioned token bucket rate limiter with zero timer allocations.
/// Refills lazily on access and evicts stale/oldest partitions once <see cref="maxEntries"/> is reached.
/// </summary>
internal sealed class BoundedPartitionedRateLimiter : IDisposable
{
    internal readonly struct Lease(bool isAcquired) : IDisposable
    {
        public bool IsAcquired { get; } = isAcquired;
        public void Dispose() { }
    }

    private sealed class Entry(double tokens, long nowTicks)
    {
        public double Tokens = tokens;
        public long LastRefillTicks = nowTicks;
        public long LastSeenTicks = nowTicks;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries;
    private readonly int tokenLimit;
    private readonly double ratePerTick;
    private readonly int maxEntries;

    public BoundedPartitionedRateLimiter(int tokenLimit, TimeSpan replenishmentPeriod, int maxEntries = 16_384)
    {
        if (tokenLimit <= 0) throw new ArgumentOutOfRangeException(nameof(tokenLimit));
        if (replenishmentPeriod <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(replenishmentPeriod));
        if (maxEntries < 8) throw new ArgumentOutOfRangeException(nameof(maxEntries));

        this.tokenLimit = tokenLimit;
        this.maxEntries = maxEntries;
        ratePerTick = tokenLimit / (replenishmentPeriod.TotalSeconds * Stopwatch.Frequency);
        entries = new Dictionary<string, Entry>(Math.Min(256, maxEntries), StringComparer.Ordinal);
    }

    internal int EntryCount
    {
        get { lock (gate) return entries.Count; }
    }

    public Lease AttemptAcquire(string key)
    {
        key ??= "unknown";
        long now = Stopwatch.GetTimestamp();
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var entry))
            {
                if (entries.Count >= maxEntries)
                    EvictLocked(now);
                entry = new Entry(tokenLimit, now);
                entries[key] = entry;
            }
            else
            {
                long elapsed = Math.Max(0, now - entry.LastRefillTicks);
                entry.Tokens = Math.Min(tokenLimit, entry.Tokens + elapsed * ratePerTick);
                entry.LastRefillTicks = now;
            }

            entry.LastSeenTicks = now;
            if (entry.Tokens >= 1.0)
            {
                entry.Tokens -= 1.0;
                return new Lease(true);
            }
            return new Lease(false);
        }
    }

    private void EvictLocked(long now)
    {
        // First pass: drop partitions that have refilled to full capacity (identical to a fresh bucket).
        List<string>? toRemove = null;
        foreach (var (k, e) in entries)
        {
            long elapsed = Math.Max(0, now - e.LastRefillTicks);
            if (e.Tokens + elapsed * ratePerTick >= tokenLimit)
                (toRemove ??= []).Add(k);
        }
        if (toRemove is not null)
        {
            foreach (string k in toRemove) entries.Remove(k);
        }

        int target = (maxEntries * 3) / 4;
        if (entries.Count <= target) return;

        // Second pass: evict least-recently-seen partitions down to 75% capacity.
        var ordered = entries.OrderBy(kv => kv.Value.LastSeenTicks).Select(kv => kv.Key).ToArray();
        int removeCount = entries.Count - target;
        for (int i = 0; i < removeCount && i < ordered.Length; i++)
            entries.Remove(ordered[i]);
    }

    public void Dispose()
    {
        lock (gate) entries.Clear();
    }
}
