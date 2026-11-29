using System.Diagnostics;

namespace BetterRemoteDesktop;

internal sealed class VideoSession(Remote input, Remote? video, VideoFormat? format, VideoSessionSetup setup, Connection connection) : IAsyncDisposable
{
    internal Remote Input { get; } = input;
    internal bool HasVideo => video is not null;
    internal Remote Video => video ?? throw new InvalidOperationException("Video has not been subscribed.");
    internal VideoFormat Format => format ?? throw new InvalidOperationException("Video has not been subscribed.");
    internal VideoSessionSetup Setup { get; } = setup;
    internal Connection Connection { get; } = connection;
    private PreparedVideo? prepared;
    internal async Task PrepareVideo(CancellationToken ct)
    {
        prepared = new(Video, Format);
        await prepared.Warm(ct);
    }
    internal PreparedVideo? TakePreparedVideo() { var result = prepared; prepared = null; return result; }

    public async ValueTask DisposeAsync()
    {
        try { if (prepared is not null) await prepared.DisposeAsync(); }
        finally { try { if (video is not null) await video.DisposeAsync(); } finally { await Input.DisposeAsync(); } }
    }
}

internal sealed class DirectVideoFallback
{
    private int frames;
    private long windowStart;
    internal bool Active { get; private set; }

    internal bool Observe(bool direct, VideoFormat format, int bitrate, long now)
    {
        if (Active || !direct || format.FrameRate != 60 || bitrate > VideoRate.FastMinimumBitrate)
        {
            frames = 0;
            return false;
        }
        if (frames++ == 0) windowStart = now;
        if (Stopwatch.GetElapsedTime(windowStart, now) < TimeSpan.FromSeconds(8)) return false;
        if (frames >= 24)
        {
            Active = true;
            return true;
        }
        // A mostly unchanged desktop sends sparse heartbeats. Leave its detail profile in place.
        frames = 1;
        windowStart = now;
        return false;
    }
}

// A dead tunnel can otherwise consume the full setup timeout on every retry.
// Keep the first timeout generous and use recent handshake time to shorten it.
internal sealed class VideoSessionSetup
{
    private const double MinSetupMs = 1200, MaxSetupMs = 12000;
    private double timeoutMs = MaxSetupMs;
    private string? viewerLink;
    internal bool AllowHevc { get; set; } = true;
    internal bool EnableFocusVideo { get; set; }
    internal bool ForceMediaHubForTest { get; set; }
    // The host selects the full detail budget automatically while FWZ is active.
    private static int VideoWidth(Remote remote, int width) => remote.UsesRelay ? Math.Min(width, VideoFormat.RelayDetailWidth) : width;

    private async Task<string[]> OfferCodecs(CancellationToken ct)
    {
        var support = await VideoCodecSupport.Decoders.WaitAsync(ct);
        var codecs = (support with { Hevc = support.Hevc && AllowHevc }).Names;
        if (codecs.Length == 0) throw new InvalidOperationException("No compatible low-latency video decoder is available.");
        return codecs;
    }

    internal async Task<VideoSession> OpenInput(Connection connection, CancellationToken ct, Action<string>? progress = null)
    {
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        var input = await Remote.Open(connection, setup.Token, progress);
        viewerLink = input.ViewerLink;
        return new VideoSession(input, null, null, this, connection);
    }

    internal async Task<VideoSession> Open(Connection connection, int width, int bitrate, CancellationToken ct, string? monitor = null,
        Action<string>? progress = null)
    {
        progress?.Invoke("Preparing the video decoder…");
        var codecs = await OfferCodecs(ct);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        var watch = Stopwatch.StartNew();
        try
        {
            if (Remote.CanUseMediaHub(connection, EnableFocusVideo, codecs, ForceMediaHubForTest, requireCloudRoute: false))
            {
                var inputOnly = await Remote.Open(connection, setup.Token, progress);
                viewerLink = inputOnly.ViewerLink;
                bool opened = false;
                try
                {
                    var pinnedRoute = inputOnly.PinnedRoute;
                    var hub = inputOnly.UsesRelay
                        ? await Remote.TryOpenMediaHubVideo(pinnedRoute, inputSession: null, width, bitrate, monitor, codecs,
                            EnableFocusVideo, viewerLink, setup.Token, ForceMediaHubForTest, optInVerified: true)
                        : null;
                    if (hub is { } h)
                    {
                        progress?.Invoke("Connected via Nest GPU Media Hub…");
                        timeoutMs = Math.Clamp(3 * watch.Elapsed.TotalMilliseconds + 500, MinSetupMs, MaxSetupMs);
                        opened = true;
                        return new VideoSession(inputOnly, h.Video, h.Format, this, connection);
                    }
                    var fallbackVideo = await Remote.Open(pinnedRoute, setup.Token);
                    try
                    {
                        var fallbackFormat = await fallbackVideo.BeginVideo(setup.Token, VideoWidth(fallbackVideo, width), bitrate, monitor, codecs, EnableFocusVideo && codecs.Contains("h264"), viewerLink);
                        timeoutMs = Math.Clamp(3 * watch.Elapsed.TotalMilliseconds + 500, MinSetupMs, MaxSetupMs);
                        opened = true;
                        return new VideoSession(inputOnly, fallbackVideo, fallbackFormat, this, connection);
                    }
                    catch { await fallbackVideo.DisposeAsync(); throw; }
                }
                finally
                {
                    if (!opened) await inputOnly.DisposeAsync();
                }
            }
            var input = Remote.Open(connection, setup.Token, progress);
            var video = Remote.Open(connection, setup.Token);
            bool directOpened = false;
            try
            {
                await Task.WhenAll(input, video);
                progress?.Invoke("Access verified. Starting remote video…");
                viewerLink = input.Result.ViewerLink;
                var format = await video.Result.BeginVideo(setup.Token, VideoWidth(video.Result, width), bitrate, monitor, codecs, EnableFocusVideo && codecs.Contains("h264"), viewerLink);
                timeoutMs = Math.Clamp(3 * watch.Elapsed.TotalMilliseconds + 500, MinSetupMs, MaxSetupMs);
                directOpened = true;
                return new VideoSession(input.Result, video.Result, format, this, connection);
            }
            finally
            {
                if (!directOpened)
                {
                    try { if (video.IsCompletedSuccessfully) await video.Result.DisposeAsync(); }
                    finally { if (input.IsCompletedSuccessfully) await input.Result.DisposeAsync(); }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timeoutMs = Math.Min(MaxSetupMs, timeoutMs * 1.5);
            throw;
        }
    }

    internal async Task<VideoSession> OpenPrepared(Connection connection, int width, int bitrate, CancellationToken ct, string? monitor = null)
    {
        while (true)
        {
            var candidate = await Open(connection, width, bitrate, ct, monitor);
            try { await candidate.PrepareVideo(ct); return candidate; }
            catch (HevcDecodeException) when (AllowHevc) { AllowHevc = false; }
            catch { await candidate.DisposeAsync(); throw; }
            await candidate.DisposeAsync();
        }
    }

    internal async Task<(Remote Video, VideoFormat Format)> OpenVideo(Connection connection, int width, int bitrate,
        string? monitor, CancellationToken ct)
    {
        var codecs = await OfferCodecs(ct);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(TimeSpan.FromMilliseconds(MaxSetupMs));
        if (Remote.CanUseMediaHub(connection, EnableFocusVideo, codecs, ForceMediaHubForTest))
        {
            // Never share an active InputLoop SslStream here; TryOpenMediaHubVideo opens its own short-lived bootstrap RPC.
            var hub = await Remote.TryOpenMediaHubVideo(connection, inputSession: null, width, bitrate, monitor, codecs,
                EnableFocusVideo, viewerLink, setup.Token, ForceMediaHubForTest, optInVerified: true);
            if (hub is { } h) return h;
        }
        // The server may still be closing the previous stream's slot.
        while (true)
        {
            var video = await Remote.Open(connection, setup.Token);
            try { return (video, await video.BeginVideo(setup.Token, VideoWidth(video, width), bitrate, monitor, codecs, EnableFocusVideo && codecs.Contains("h264"), viewerLink)); }
            catch (IOException ex) when (ex.Message == VideoStream.Busy && !setup.IsCancellationRequested)
            {
                await video.DisposeAsync();
                await Task.Delay(200, setup.Token);
            }
            catch { await video.DisposeAsync(); throw; }
        }
    }
}
