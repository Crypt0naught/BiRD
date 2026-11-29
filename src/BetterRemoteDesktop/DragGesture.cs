using System.Text.Json;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

internal sealed class DragGesture
{
    internal const string Start = "drag-start", Move = "drag-move", End = "drag-end", Cancel = "drag-cancel";
    internal static readonly TimeSpan Lease = TimeSpan.FromSeconds(3);

    internal static async Task<JsonElement> Send(Request start, Point end, Func<Request, Task<JsonElement>> call)
    {
        await call(start);
        try
        {
            int middleX = (int)(((long)start.X + end.X) / 2);
            int middleY = (int)(((long)start.Y + end.Y) / 2);
            await call(start with { Op = Move, X = middleX, Y = middleY });
            return await call(start with { Op = End, X = end.X, Y = end.Y });
        }
        catch (InvalidOperationException)
        {
            // A Host rejection leaves the socket usable. A transport failure
            // closes it instead and the Host releases its held input.
            try { await call(new Request(Cancel)); }
            catch (InvalidOperationException) { }
            throw;
        }
    }

    private readonly Channel<Point> moves = Channel.CreateBounded<Point>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });

    internal bool Finished { get; private set; }
    internal Point? EndPoint { get; private set; }
    internal void Update(Point point) => moves.Writer.TryWrite(point);

    internal void Finish(Point? point)
    {
        if (Finished) return;
        EndPoint = point;
        Finished = true;
        moves.Writer.TryComplete();
    }

    internal async Task<Point?> Next(CancellationToken ct)
    {
        if (Finished) return null;
        using var keepAlive = CancellationTokenSource.CreateLinkedTokenSource(ct);
        keepAlive.CancelAfter(TimeSpan.FromMilliseconds(600));
        try { return await moves.Reader.ReadAsync(keepAlive.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (ChannelClosedException) { return null; }
    }
}
