using System.Diagnostics;

namespace BetterRemoteDesktop;

// A provider may never return. Keep exactly one outstanding query and age its
// result from request time, never from the time somebody collects the task.
internal sealed class TypingCaretCache(Func<long>? clock = null)
{
    internal readonly record struct Context(nint Window, nint Focus, long Revision);
    private readonly Func<long> clock = clock ?? Stopwatch.GetTimestamp;
    private readonly object gate = new();
    private Task<TypingCaret?>? pending;
    private Context requested, cachedContext;
    private long requestedAt, cachedAt;
    private TypingCaret? cached;
    private bool started;
    private long invalidation, requestedInvalidation, cachedInvalidation;

    internal TypingCaret? Read(Context context, Func<Task<TypingCaret?>> query)
    {
        lock (gate)
        {
            long now = clock();
            if (pending is { IsCompleted: true })
            {
                try { cached = pending.GetAwaiter().GetResult() is { } result ? result with { ObservedAt = requestedAt } : null; }
                catch { cached = null; }
                cachedContext = requested; cachedAt = requestedAt; cachedInvalidation = requestedInvalidation; pending = null;
            }
            if (pending is null && (!started || requested != context || requestedInvalidation != invalidation ||
                Stopwatch.GetElapsedTime(requestedAt, now) >= TimeSpan.FromMilliseconds(150)))
            {
                started = true; requested = context; requestedAt = now; requestedInvalidation = invalidation;
                pending = query();
            }
            return cachedInvalidation == invalidation && cachedContext == context && cached?.Window == context.Window &&
                Stopwatch.GetElapsedTime(cachedAt, now) < TimeSpan.FromMilliseconds(500) ? cached : null;
        }
    }

    internal void Invalidate()
    {
        lock (gate) { cached = null; cachedContext = default; invalidation++; }
    }
}
