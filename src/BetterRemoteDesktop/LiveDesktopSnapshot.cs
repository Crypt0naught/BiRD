namespace BetterRemoteDesktop;

internal sealed record LiveDesktopSnapshot(Guid Id, Frame? Frame, string? Error = null)
{
    internal const string Operation = "live-desktop-snapshot";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);
    internal object Metadata(Guid imageId) => new
    {
        snapshotId = Id, imageId, Frame!.Width, Frame.Height, Frame.SourceWidth, Frame.SourceHeight, Frame.OriginX, Frame.OriginY, Frame.CaptureMs
    };
}

internal sealed record LiveDesktopSnapshotRequest(Guid Id, int Width, bool Fullscreen, long Desktop);

// The observer's request socket and media socket share a one-item queue.
internal sealed class LiveDesktopSnapshotQueue
{
    private LiveDesktopSnapshotRequest? pending;

    internal void Enqueue(LiveDesktopSnapshotRequest request)
    {
        if (Interlocked.CompareExchange(ref pending, request, null) is not null)
            throw new InvalidOperationException("A live desktop snapshot is already queued.");
    }

    internal LiveDesktopSnapshotRequest? Take() => Interlocked.Exchange(ref pending, null);
}

public sealed partial class Host
{
    private object QueueLiveDesktopSnapshot(Request request, ControlLease.Session session)
    {
        if (!Guid.TryParseExact(request.Token, "N", out var id) || id == Guid.Empty ||
            request.Width is < 320 or > 3840 || request.Text is not ("snapshot" or "fullscreen"))
            throw new ArgumentException("Invalid live desktop snapshot request.");
        lock (inputGate)
        {
            if (session.ClientKind != "codex" || session.Agent is null || session.LiveSnapshots is not { } queue || codexExclusions.Count != 0)
                throw new InvalidOperationException("Start live desktop view before requesting a snapshot.");
            queue.Enqueue(new(id, request.Width, request.Text == "fullscreen", desktopGeneration));
        }
        return new { snapshotId = id };
    }

    private LiveDesktopSnapshot CaptureLiveDesktopSnapshot(LiveDesktopSnapshotRequest request)
    {
        try
        {
            var frame = OnDesktop(() =>
            {
                if (!synthetic) Desktop.CheckInteractive();
                return Desktop.Capture(90, request.Width, synthetic, focusedWindow: !request.Fullscreen && !synthetic);
            }, request.Desktop);
            OnDesktop(() => true, request.Desktop);
            return new(request.Id, frame);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.ExternalException)
        {
            return new(request.Id, null, "The requested desktop area is unavailable.");
        }
    }
}
