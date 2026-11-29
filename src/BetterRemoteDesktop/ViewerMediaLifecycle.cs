namespace BetterRemoteDesktop;

internal sealed class ViewerMediaSuspendedException() : OperationCanceledException("The viewer video is intentionally suspended.");

// Owns video activity only. The authenticated command wire, its lease heartbeat,
// clipboard, and the user's audio choice have independent lifetimes.
internal sealed class ViewerMediaLifecycle : IDisposable
{
    private readonly object gate = new();
    private bool visible, disposed;
    private CancellationTokenSource generation = new();
    private TaskCompletionSource changed = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool Visible { get { lock (gate) return visible; } }
    internal bool HostPollDue(bool cursorTracking, bool supportsHeartbeat, TimeSpan elapsed) =>
        (Visible && cursorTracking) || elapsed >= TimeSpan.FromSeconds(supportsHeartbeat ? 2 : 8);
    internal void SetVisible(bool value)
    {
        lock (gate)
        {
            if (disposed || visible == value) return;
            visible = value;
            if (!value) generation.Cancel();
            else { generation.Dispose(); generation = new(); }
            var signal = changed; changed = NewSignal(); signal.TrySetResult();
        }
    }

    internal CancellationTokenSource Activity(CancellationToken ct)
    {
        lock (gate)
        {
            var activity = CancellationTokenSource.CreateLinkedTokenSource(ct,
                disposed ? new CancellationToken(canceled: true) : generation.Token);
            if (!visible) activity.Cancel();
            return activity;
        }
    }

    internal async Task Run(Func<CancellationToken, Task> stream, CancellationToken ct, Action? paused = null)
    {
        while (true)
        {
            Task wait;
            lock (gate)
            {
                if (disposed) return;
                wait = visible ? Task.CompletedTask : changed.Task;
            }
            if (!wait.IsCompleted) paused?.Invoke();
            await wait.WaitAsync(ct);
            using var activity = Activity(ct);
            try
            {
                activity.Token.ThrowIfCancellationRequested();
                await stream(activity.Token);
                // A video stream ending without cancellation is a real failure.
                throw new EndOfStreamException("Remote video ended.");
            }
            catch (OperationCanceledException) when (activity.IsCancellationRequested && !ct.IsCancellationRequested) { }
            ct.ThrowIfCancellationRequested();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            visible = false;
            generation.Cancel();
            generation.Dispose();
            changed.TrySetResult();
        }
    }
}
