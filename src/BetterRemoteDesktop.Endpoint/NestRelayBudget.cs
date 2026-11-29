using System.Diagnostics;

namespace BetterRemoteDesktop.Endpoint;

// Each ready tunnel direction queues at most one chunk. Nest schedules opaque
// TLS bytes and external downloads share one rate limit. Foreground tunnels
// take precedence over downloads; audio has bounded preference within tunnels.
internal sealed class NestRelayBudget(Func<int> uploadBudgetKbps, Func<int?>? downloadBudgetKbps = null)
{
    private sealed record Waiter(int Bytes, TaskCompletionSource Ready);
    private readonly object gate = new();
    private readonly SemaphoreSlim changed = new(0, 1);
    private readonly Queue<Waiter> ordinary = new(), audio = new(), downloads = new();
    private bool draining;
    private int priorityBytes;
    private int foregroundBytes;
    private long next;
    private long nextDownload;
    private double BytesPerSecond => Math.Clamp(uploadBudgetKbps(), 128, 10_000_000) * 1000.0 / 8;
    private double DownloadBytesPerSecond => Math.Min(BytesPerSecond,
        Math.Clamp(downloadBudgetKbps?.Invoke() ?? 10_000_000, 128, 10_000_000) * 1000.0 / 8);
    // Cap one bulk grant at 40 ms at low rates so it cannot block audio for a full TLS record.
    internal int ChunkSize => Math.Clamp((int)(BytesPerSecond * .04), 256, 16384);
    internal int DownloadChunkSize => Math.Clamp((int)(DownloadBytesPerSecond * .04), 256, 16384);
    internal ValueTask Wait(int bytes, CancellationToken ct) => Enqueue(bytes, ct, ordinary, isDownload: false);
    internal ValueTask WaitAudio(int bytes, CancellationToken ct) => Enqueue(bytes, ct, audio, isDownload: false);
    internal ValueTask WaitDownload(int bytes, CancellationToken ct) => Enqueue(bytes, ct, downloads, isDownload: true);

    private ValueTask Enqueue(int bytes, CancellationToken ct, Queue<Waiter> queue, bool isDownload)
    {
        if (bytes is <= 0 or > 16384) throw new ArgumentOutOfRangeException(nameof(bytes));
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled(ct);
        lock (gate)
        {
            // Zero-allocation synchronous fast path when no contention exists and budget is immediately available.
            if (!draining && ordinary.Count == 0 && audio.Count == 0 && downloads.Count == 0)
            {
                long now = Stopwatch.GetTimestamp();
                bool sharedReady = Stopwatch.GetElapsedTime(now, next) <= TimeSpan.FromMilliseconds(1);
                bool downloadReady = !isDownload || Stopwatch.GetElapsedTime(now, nextDownload) <= TimeSpan.FromMilliseconds(1);
                if (sharedReady && downloadReady)
                {
                    long earliest = now - Stopwatch.Frequency / 60;
                    next = Math.Max(next, earliest) + (long)(bytes / BytesPerSecond * Stopwatch.Frequency);
                    if (isDownload)
                        nextDownload = Math.Max(nextDownload, earliest) + (long)(bytes / DownloadBytesPerSecond * Stopwatch.Frequency);
                    return ValueTask.CompletedTask;
                }
            }
        }
        return EnqueueSlow(bytes, ct, queue);
    }

    private async ValueTask EnqueueSlow(int bytes, CancellationToken ct, Queue<Waiter> queue)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var canceled = ct.Register(() => ready.TrySetCanceled(ct));
        lock (gate)
        {
            queue.Enqueue(new(bytes, ready));
            if (changed.CurrentCount == 0) changed.Release();
            if (!draining)
            {
                draining = true;
                _ = Drain();
            }
        }
        await ready.Task;
    }

    private async Task Drain()
    {
        while (true)
        {
            TimeSpan delay;
            lock (gate)
            {
                RemoveCanceled(ordinary);
                RemoveCanceled(audio);
                RemoveCanceled(downloads);
                if (ordinary.Count == 0 && audio.Count == 0 && downloads.Count == 0)
                {
                    draining = false;
                    priorityBytes = 0;
                    foregroundBytes = 0;
                    return;
                }
                long now = Stopwatch.GetTimestamp();
                delay = Stopwatch.GetElapsedTime(now, next);
                bool downloadReady = Stopwatch.GetElapsedTime(now, nextDownload) <= TimeSpan.FromMilliseconds(1);
                if (ordinary.Count == 0 && audio.Count == 0 && !downloadReady)
                    delay = Stopwatch.GetElapsedTime(now, Math.Max(next, nextDownload));
                if (delay <= TimeSpan.FromMilliseconds(1))
                {
                    // An eligible download gets a turn after at most sixteen
                    // foreground chunk sizes. Its separate cap, if set, applies
                    // within the shared total and cannot delay foreground work.
                    bool background = downloads.Count != 0 && downloadReady &&
                        (ordinary.Count == 0 && audio.Count == 0 || foregroundBytes >= 16 * ChunkSize);
                    bool preferAudio = !background && audio.Count != 0 && (ordinary.Count == 0 || priorityBytes < 2 * ChunkSize);
                    var waiter = (background ? downloads : preferAudio ? audio : ordinary).Dequeue();
                    if (waiter.Ready.TrySetResult())
                    {
                        priorityBytes = preferAudio && ordinary.Count != 0 ? priorityBytes + waiter.Bytes : 0;
                        foregroundBytes = !background && downloads.Count != 0 ? foregroundBytes + waiter.Bytes : 0;
                        // Carry timer overshoot into the next grant without banking
                        // idle bandwidth. This avoids an extra timer tick per short write.
                        long earliest = now - Stopwatch.Frequency / 60;
                        next = Math.Max(next, earliest) + (long)(waiter.Bytes / BytesPerSecond * Stopwatch.Frequency);
                        if (background)
                            nextDownload = Math.Max(nextDownload, earliest) + (long)(waiter.Bytes / DownloadBytesPerSecond * Stopwatch.Frequency);
                    }
                    continue;
                }
            }
            // A slow download's separate clock must not hold up a newly ready
            // viewer/audio chunk while the shared clock has capacity.
            await changed.WaitAsync(delay);
        }
    }

    private static void RemoveCanceled(Queue<Waiter> queue)
    {
        while (queue.TryPeek(out var waiter) && waiter.Ready.Task.IsCanceled) queue.Dequeue();
    }
}
