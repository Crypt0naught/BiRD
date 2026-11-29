namespace BetterRemoteDesktop;

// Pause a single live decoder on its first usable frame. Adoption continues the
// same reader/decoder/receipt sequence, rather than restarting on a later packet.
internal sealed class PreparedVideo : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly IAsyncEnumerator<DecodedFrame> frames;
    private readonly Remote? remote;
    private bool warming, ready, playing, disposed;

    internal PreparedVideo(Remote remote, VideoFormat format) : this(ct => VideoStream.Frames(remote, format, ct)) => this.remote = remote;
    internal PreparedVideo(Func<CancellationToken, IAsyncEnumerable<DecodedFrame>> read) => frames = read(lifetime.Token).GetAsyncEnumerator(lifetime.Token);
    internal DecodedFrame FirstFrame => ready ? frames.Current : throw new InvalidOperationException("Video is not ready.");

    internal async Task Warm(CancellationToken ct)
    {
        if (warming || ready || disposed || playing) throw new InvalidOperationException("Video preparation has already started.");
        warming = true;
        Task<bool>? pending = null;
        try
        {
            pending = frames.MoveNextAsync().AsTask();
            if (!await pending.WaitAsync(ct)) throw new EndOfStreamException("The candidate video ended before a frame was decoded.");
            ct.ThrowIfCancellationRequested();
            ready = true;
        }
        catch
        {
            lifetime.Cancel();
            try { if (pending is not null) await pending; } catch (Exception) { }
            await DisposeAsync(); throw;
        }
        finally { warming = false; }
    }

    internal async Task Play(Action<DecodedFrame> present, CancellationToken ct)
    {
        if (!ready || playing || disposed) throw new InvalidOperationException("Prepared video cannot be adopted twice.");
        playing = true;
        using var canceled = ct.Register(lifetime.Cancel);
        ct.ThrowIfCancellationRequested();
        if (remote is not null) await VideoStream.PresentLatest(frames, present, remote, lifetime);
        else
        {
            present(frames.Current);
            while (await frames.MoveNextAsync()) { ct.ThrowIfCancellationRequested(); present(frames.Current); }
        }
        throw new EndOfStreamException("The prepared video ended.");
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true; lifetime.Cancel();
        try { await frames.DisposeAsync(); }
        finally { lifetime.Dispose(); }
    }
}
