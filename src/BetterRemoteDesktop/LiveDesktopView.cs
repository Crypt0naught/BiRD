using System.Drawing.Imaging;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed class LiveDesktopView : IAsyncDisposable
{
    internal sealed record Observation(DecodedFrame Frame, VideoFormat Format, DateTimeOffset ReceivedAt)
    {
        private Size OutputSize(int maxWidth)
        {
            int width = Math.Min(Format.Width, maxWidth);
            return new(width, Math.Max(1, Format.Height * width / Format.Width));
        }

        internal object Metadata => MetadataFor(Format.Width);

        internal DesktopImageGeometry ImageGeometry(int maxWidth)
        {
            var size = OutputSize(maxWidth);
            return new(size.Width, size.Height, Format.SourceWidth, Format.SourceHeight, Format.OriginX, Format.OriginY, Format.PictureZoomRevision);
        }

        internal object MetadataFor(int maxWidth, Guid? imageId = null)
        {
            var image = ImageGeometry(maxWidth);
            return new
            {
                Frame.Sequence, keyframe = true, ReceivedAt, image.Width, image.Height, image.SourceWidth,
                image.SourceHeight, image.OriginX, image.OriginY, Format.Focused, imageId, image.PictureZoomRevision
            };
        }

        internal byte[] Jpeg(int maxWidth = int.MaxValue, int quality = 65)
        {
            using var bitmap = new Bitmap(Format.Width, Format.Height, PixelFormat.Format32bppRgb);
            VideoPixels.RenderNv12(Frame.Pixels, bitmap);
            using var output = new MemoryStream();
            var size = OutputSize(maxWidth);
            if (bitmap.Size == size) Desktop.WriteJpeg(bitmap, output, quality);
            else
            {
                using var preview = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
                using (var graphics = Graphics.FromImage(preview))
                {
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                    graphics.DrawImage(bitmap, 0, 0, size.Width, size.Height);
                }
                Desktop.WriteJpeg(preview, output, quality);
            }
            return output.ToArray();
        }
    }

    private readonly CancellationTokenSource lifetime;
    private readonly Task receive;
    private readonly object gate = new();
    private TaskCompletionSource? updated;
    private Observation? latest;
    private long lastSequence;
    private Guid snapshotId;
    private TaskCompletionSource<LiveDesktopSnapshot>? snapshotReady;
    private Exception? ended;
    internal bool Ended { get { lock (gate) return ended is not null; } }

    internal LiveDesktopView(Connection connection, string? viewerLink, int width, CancellationToken stop,
        Func<Remote, CancellationToken, Task>? register = null)
    {
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        receive = Receive(connection, viewerLink, width, register, lifetime.Token);
    }

    private async Task Receive(Connection connection, string? viewerLink, int width,
        Func<Remote, CancellationToken, Task>? register, CancellationToken stop)
    {
        Exception? failure = null;
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(stop);
            setup.CancelAfter(TimeSpan.FromSeconds(10));
            var codecs = await VideoCodecSupport.Decoders.WaitAsync(setup.Token);
            if (!codecs.Names.Contains("h264")) throw new NotSupportedException("An H.264 decoder is required for BiRD live view.");
            await using var remote = await Remote.Open(connection, setup.Token);
            if (!remote.SupportsLiveDesktopKeyframes) throw new NotSupportedException("Update the BiRD host to use live desktop keyframes.");
            if (register is not null) await register(remote, setup.Token);
            var format = await remote.BeginVideo(setup.Token, width, codecs: ["h264"], viewerLink: viewerLink, liveDesktopView: true);
            await foreach (var frame in VideoStream.Frames(remote, format, stop, ObserveSnapshot))
            {
                lock (gate)
                {
                    lastSequence = frame.Sequence;
                    var current = frame.Format ?? format;
                    if (latest is { } previous && previous.Format.Epoch != current.Epoch) latest = null;
                    if (!current.ObservationKeyframe) continue;
                    // The decoder reuses its pixel buffer on the next frame.
                    var pixels = latest?.Frame.Pixels;
                    if (pixels is null || pixels.Length != frame.Pixels.Length) pixels = new byte[frame.Pixels.Length];
                    frame.Pixels.CopyTo(pixels, 0);
                    latest = new(frame with { Pixels = pixels }, current, DateTimeOffset.UtcNow);
                    updated?.TrySetResult();
                    updated = null;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { failure = ex; }
        finally
        {
            lock (gate)
            {
                latest = null;
                ended = failure ?? new IOException("The live desktop view ended.");
                updated?.TrySetResult();
                snapshotReady?.TrySetException(ended);
            }
        }
    }

    internal async Task<Observation> ReadKeyframeAfter(long sequence, CancellationToken ct, bool fresh = false)
    {
        if (fresh) lock (gate) sequence = Math.Max(sequence, lastSequence);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task changed;
            lock (gate)
            {
                if (ended is { } failure) ExceptionDispatchInfo.Throw(failure);
                if (latest is { } frame && frame.Frame.Sequence > sequence)
                    return frame with { Frame = frame.Frame with { Pixels = (byte[])frame.Frame.Pixels.Clone() } };
                changed = (updated ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await changed.WaitAsync(ct);
        }
    }

    internal async Task<LiveDesktopSnapshot> CaptureSnapshot(string mode, int width, Func<Request, CancellationToken, Task> send,
        CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var ready = new TaskCompletionSource<LiveDesktopSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (ended is { } failure) ExceptionDispatchInfo.Throw(failure);
            if (snapshotReady is not null) throw new InvalidOperationException("A live desktop snapshot is already in progress.");
            snapshotId = id;
            snapshotReady = ready;
        }
        try
        {
            await send(new Request(LiveDesktopSnapshot.Operation, Token: id.ToString("N"), Width: width, Text: mode), ct);
            return await ready.Task.WaitAsync(ct);
        }
        finally
        {
            lock (gate) { snapshotId = Guid.Empty; snapshotReady = null; }
        }
    }

    private void ObserveSnapshot(LiveDesktopSnapshot snapshot)
    {
        lock (gate)
            if (snapshot.Id == snapshotId) snapshotReady?.TrySetResult(snapshot);
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        try { await receive; }
        finally { lifetime.Dispose(); }
    }
}

public static partial class Program
{
    private static async Task<int> RunLiveDesktop(Options options)
    {
        string path = Path.GetFullPath(options.Required("out"));
        if (!Directory.Exists(Path.GetDirectoryName(path))) throw new DirectoryNotFoundException("Choose an existing output folder.");
        int width = options.Int("width", 960), timeout = options.Int("timeout", 15), duration = options.Int("duration", 0);
        if (width is < 320 or > 1920 || timeout is < 1 or > 60 || duration is < 0 or > 86400)
            throw new ArgumentException("Use width 320–1920, timeout 1–60 seconds and duration 0–86400 seconds.");

        using var stop = new CancellationTokenSource();
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        setup.CancelAfter(TimeSpan.FromSeconds(timeout));
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        object? published = null;
        var focusPreview = new TextFocusPreview();
        Remote? textObserver = null;
        try
        {
            var connection = await ResolveRemoteConnection(options, setup.Token);
            if (options.Flag("text-focus"))
            {
                textObserver = await Remote.Open(connection, setup.Token);
                await RegisterCli(textObserver, options, "cli", setup.Token);
            }
            await using var view = new LiveDesktopView(connection, textObserver?.ViewerLink, width, stop.Token,
                textObserver is null ? (remote, ct) => RegisterCli(remote, options, "cli", ct) : null);
            var frame = await view.ReadKeyframeAfter(0, setup.Token);
            await Publish(frame, setup.Token);
            if (duration > 0) stop.CancelAfter(TimeSpan.FromSeconds(duration));
            long sequence = frame.Frame.Sequence;
            while (true)
            {
                await Task.Delay(250, stop.Token);
                frame = await view.ReadKeyframeAfter(sequence, stop.Token);
                try { await Publish(frame, stop.Token); }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
                { /* A local reader can hold the previous image briefly. Try the next frame. */ }
                sequence = frame.Frame.Sequence;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            Console.CancelKeyPress -= cancel;
            if (textObserver is not null) await textObserver.DisposeAsync();
        }
        Print(new { path, frame = published });
        return 0;

        async Task Publish(LiveDesktopView.Observation frame, CancellationToken ct)
        {
            byte[] jpeg;
            object metadata;
            if (textObserver is not null)
            {
                var focused = await focusPreview.Capture(width, token => textObserver.InspectTextFocus(token, minimumValidityMs: 350), async token =>
                    (await textObserver.Call(new Request("screenshot-focused", Width: 3840, Quality: 90), token))
                        .Deserialize<Frame>(Wire.Json), ct);
                var geometry = focused.Frame is { } crop ? DesktopImageGeometry.From(crop) : frame.ImageGeometry(width);
                jpeg = focused.Frame is { } image ? Convert.FromBase64String(image.Jpeg) : frame.Jpeg(width, quality: 75);
                metadata = focused.Metadata(geometry, frame.Frame.Sequence,
                    receivedAt: focused.Frame is null ? frame.ReceivedAt : DateTimeOffset.UtcNow);
            }
            else { jpeg = frame.Jpeg(); metadata = frame.Metadata; }
            string pending = FileTransfer.TemporaryPath(Path.GetDirectoryName(path)!);
            try
            {
                await File.WriteAllBytesAsync(pending, jpeg, ct);
                File.Move(pending, path, overwrite: true);
                published = metadata;
            }
            finally { File.Delete(pending); }
        }
    }
}
