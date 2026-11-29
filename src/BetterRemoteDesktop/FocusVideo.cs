using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    private readonly object focusStreamsGate = new();
    private SharedFocusStream? sharedVideo;
    private HostVideoCapacity? videoCapacity;
    private RecentVideoTiming? videoTiming;
    private sealed record RecentVideoTiming(long At, HostVideoTiming Value);
    private sealed record FocusStreamKey(int Width, int Height, int Bitrate, string? Monitor, long Desktop,
        int FrameRate = 15, bool Timed = false, bool Extended = false, bool Readability = false, bool Motion = false,
        int BitrateLimit = VideoRate.MaximumSoloBitrate, int BitrateFloor = 0, bool NativeSize = false);
    private sealed record FocusPacket(VideoFormat Format, byte[] Data, int Bitrate, long Timestamp,
        bool ScreenshotKeyframe = false, bool BoostedKeyframe = false, bool RandomAccess = false, long Desktop = 0, bool Replayed = false);

    private HostVideoTiming? CurrentVideoTiming() =>
        Volatile.Read(ref videoTiming) is { } timing && Stopwatch.GetElapsedTime(timing.At).TotalSeconds < 5 ? timing.Value : null;
    private HardwareEncoderStatus? hardwareEncoderStatus;
    private Action<string>? sharedEncoderFailureTest = null;

    private readonly object nativeTrialGate = new();
    private NativeVideoTrial? nativeTrial;
    private long nativeTrialReadAt;
    private bool nativeTrialHardwareFailed;
    private bool zeroCopyDisabled;
    private NativeVideoTrial? CurrentNativeTrial()
    {
        lock (nativeTrialGate)
        {
            if (nativeTrialReadAt == 0 || Stopwatch.GetElapsedTime(nativeTrialReadAt).TotalSeconds >= 1)
            {
                nativeTrial = NativeVideoTrial.Read(directory, DateTimeOffset.UtcNow);
                nativeTrialReadAt = Stopwatch.GetTimestamp();
            }
            return nativeTrial?.Active(DateTimeOffset.UtcNow) == true ? nativeTrial : null;
        }
    }

    private async Task MeasureStartupVideo(CancellationToken stop, Action<string>? log)
    {
        try
        {
            string hwKey = synthetic ? "" : HostVideoBenchmark.HardwareKey(encoders);
            var cached = synthetic ? null : HostVideoBenchmark.ReadCached(directory, hwKey);
            if (cached is not null)
            {
                Volatile.Write(ref videoCapacity, cached);
                var cachedCeiling = cached.BestFor(VideoFormat.DetailWidth, VideoFormat.DetailHeight);
                if (cachedCeiling is not null)
                    log?.Invoke($"Video benchmark (cached): {cachedCeiling.Width}×{cachedCeiling.Height} at 30 FPS qualified ({(cachedCeiling.Hardware ? "hardware" : "software")}).");
            }
            bool hasHardwareH264 = encoders.HardwareNames.Contains("h264");
            int attempts = hasHardwareH264 && !synthetic ? 3 : 1;
            HostVideoCapacity? best = cached;
            static int Score(HostVideoCapacity? c) => c is null || c.Profiles.Length == 0 ? 0 :
                c.Profiles.Max(p => p.Width * p.Height) + c.Profiles.Length;
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                if (attempt > 1) await Task.Delay(TimeSpan.FromSeconds(12), stop);
                var measured = await HostVideoBenchmark.Run(encoders, stop);
                if (Score(measured) > Score(best))
                {
                    best = measured;
                    Volatile.Write(ref videoCapacity, measured);
                    if (!synthetic) HostVideoBenchmark.WriteCached(directory, hwKey, measured);
                    var ceiling = measured.BestFor(VideoFormat.DetailWidth, VideoFormat.DetailHeight);
                    log?.Invoke(ceiling is null ? "Video benchmark: no 30 FPS profile qualified. Using 480p compatibility mode."
                        : $"Video benchmark: {ceiling.Width}×{ceiling.Height} at 30 FPS qualified ({(ceiling.Hardware ? "hardware" : "software")}).");
                }
                if (best is { Profiles.Length: >= 3 }) return;
                if (best is null && attempt == attempts)
                {
                    Volatile.Write(ref videoCapacity, measured);
                    log?.Invoke("Video benchmark: no 30 FPS profile qualified. Using 480p compatibility mode.");
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task ServeFocusedVideo(Stream stream, Request request, long desktop, CancellationToken setup, CancellationToken stop,
        HostConnectionTrace? trace = null, bool followsDesktop = false, Action? onFirstFrame = null,
        LiveDesktopSnapshotQueue? liveSnapshots = null, bool blockSecureDesktop = false)
    {
        bool viewerSupportsHevc = request.VideoCodecs?.Contains(VideoCodecSupport.HevcId) == true;
        if (request.VideoCodecs is not null && !request.VideoCodecs.Contains("h264") && !viewerSupportsHevc)
        {
            await Wire.Write(stream, new Reply(false, "The host and viewer have no usable video codec in common for FWZ."), setup);
            return;
        }
        SharedFocusStream shared;
        long cursor;
        VideoFormat initial;
        try
        {
            lock (focusStreamsGate)
            {
                bool created = sharedVideo is null;
                shared = sharedVideo ??= new SharedFocusStream(this, request, desktop);
                try { (cursor, initial) = shared.Join(request.LiveDesktopView, request.VideoRegionUpdates && !request.LiveDesktopView); }
                catch
                {
                    if (created && shared.Viewers == 0)
                    {
                        sharedVideo = null;
                        shared.Dispose();
                    }
                    throw;
                }
            }
        }
        catch (Exception ex) when (VideoCodecSupport.IsCodecFailure(ex))
        {
            trace?.Failure(HostFailurePhase.Capture, ex);
            await Wire.Write(stream, new Reply(false, "Cannot start video stream: " + ex.Message), setup);
            return;
        }
        var subscriber = new VideoSubscriber(request);
        bool watching = false;
        CancellationToken outerStop = stop;
        using var delivery = CancellationTokenSource.CreateLinkedTokenSource(stop);
        stop = delivery.Token;
        Task? receipts = null;
        try
        {
            try { await Wire.Write(stream, new Reply(true, Data: initial with { FrameFeedback = subscriber.SupportsFeedback }), setup); }
            catch (Exception ex) { trace?.Failure(HostFailurePhase.FormatWrite, ex, setup.IsCancellationRequested && !stop.IsCancellationRequested); throw; }
            await VideoStream.ReadReceiptWithTimeout(stream, 0, stop, trace: trace);
            Interlocked.Increment(ref viewers);
            watching = true;
            lock (focusStreamsGate) shared.AddSubscriber(subscriber);
            const int inFlight = 12;
            var acknowledgments = System.Threading.Channels.Channel.CreateBounded<(long Received, int Skipped)>(inFlight);
            var outstanding = new Queue<(long Sent, bool Boosted, int Skipped)?>();
            Exception? receiptError = null;
            long lastEpoch = 0;
            receipts = Receive();
            try
            {
                for (long sequence = 1; ;)
                {
                    CheckReceiptStream();
                    stop.ThrowIfCancellationRequested();
                    while (outstanding.Count != 0 && acknowledgments.Reader.TryRead(out var receipt)) Observe(receipt);
                    if (outstanding.Count >= inFlight)
                    {
                        try { Observe(await acknowledgments.Reader.ReadAsync(stop)); }
                        catch (System.Threading.Channels.ChannelClosedException ex)
                        {
                            CheckReceiptStream();
                            throw new IOException("Viewer receipt stream closed.", ex);
                        }
                    }
                    if (liveSnapshots?.Take() is { } snapshot)
                    {
                        if (blockSecureDesktop && IsSecureDesktopActive())
                            throw new InvalidOperationException("Automated agent sessions cannot capture Windows sign-in or UAC screens.");
                        using var capture = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        capture.CancelAfter(LiveDesktopSnapshot.Timeout);
                        await Wire.Write(stream, initial with { LiveSnapshotId = snapshot.Id }, capture.Token);
                        await Wire.Write(stream, CaptureLiveDesktopSnapshot(snapshot), capture.Token);
                        // An explicitly requested image is outside the adaptive video bitrate measurement.
                        outstanding.Enqueue(null);
                        sequence++;
                        continue;
                    }
                    FocusPacket? packet;
                    try
                    {
                        // Restricted presentation subscriptions stay pinned even when a full viewer
                        // advances the one shared encoder onto Winlogon/the secure desktop.
                        if (!followsDesktop) OnDesktop(() => true, desktop);
                        if (blockSecureDesktop && IsSecureDesktopActive())
                        {
                            lock (focusStreamsGate) packet = shared.DesktopInterrupted(cursor);
                        }
                        else
                        {
                            lock (focusStreamsGate) packet = shared.Next(cursor);
                            if (packet is not null) ValidateVideoDesktop(packet, desktop, followsDesktop);
                        }
                    }
                    catch (DesktopUnavailableException) when (followsDesktop)
                    { lock (focusStreamsGate) packet = shared.DesktopInterrupted(cursor); }
                    catch (DesktopChangedException) when (followsDesktop)
                    { lock (focusStreamsGate) packet = shared.DesktopInterrupted(cursor); }
                    catch (Exception ex) { trace?.Failure(HostFailurePhase.Capture, ex); throw; }
                    if (packet is null)
                    {
                        CheckReceiptStream();
                        bool fastPoll = Stopwatch.GetElapsedTime(Volatile.Read(ref lastInteractiveInput)).TotalMilliseconds < 150 ||
                            shared.TargetFrameRate >= 45;
                        await Task.Delay(shared.NextPollDelayMs(fastPoll), stop);
                        continue;
                    }
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    deadline.CancelAfter(VideoStream.StallTimeout);
                    long sent = Stopwatch.GetTimestamp();
                    try { await Wire.Write(stream, request.LiveDesktopView && packet.RandomAccess && !packet.Replayed
                        ? packet.Format with { ObservationKeyframe = true } : packet.Format, deadline.Token); }
                    catch (Exception ex)
                    {
                        if (outerStop.IsCancellationRequested || Volatile.Read(ref receiptError) is null)
                            trace?.Failure(HostFailurePhase.FormatWrite, ex, deadline.IsCancellationRequested && !stop.IsCancellationRequested);
                        throw;
                    }
                    try { await VideoStream.WritePacket(stream, packet.Data, packet.Bitrate, packet.Timestamp, deadline.Token); }
                    catch (Exception ex)
                    {
                        if (outerStop.IsCancellationRequested || Volatile.Read(ref receiptError) is null)
                            trace?.Failure(HostFailurePhase.PayloadWrite, ex, deadline.IsCancellationRequested && !stop.IsCancellationRequested);
                        throw;
                    }
                    int skipped = !packet.Replayed && lastEpoch == packet.Format.Epoch
                        ? (int)Math.Clamp(packet.Format.FrameId - cursor - 1, 0, 127) : 0;
                    outstanding.Enqueue((sent, packet.BoostedKeyframe || packet.Replayed, skipped));
                    lastEpoch = packet.Format.Epoch;
                    sequence++;
                    cursor = packet.Format.FrameId;
                }
            }
            catch (OperationCanceledException) when (!outerStop.IsCancellationRequested && Volatile.Read(ref receiptError) is not null)
            {
                CheckReceiptStream();
                throw;
            }

            void CheckReceiptStream()
            {
                if (!outerStop.IsCancellationRequested && Volatile.Read(ref receiptError) is { } error)
                    throw new IOException("Viewer receipt stream closed.", error);
            }

            void Observe((long Received, int Skipped) receipt)
            {
                if (outstanding.Dequeue() is not { } packet) return;
                var (sent, boosted, skipped) = packet;
                lock (focusStreamsGate)
                {
                    string? controller;
                    lock (inputGate) controller = control.Owner?.ViewerLink;
                    shared.ObserveSubscriber(subscriber, controller, receipt.Received, sent, boosted, skipped + receipt.Skipped);
                }
            }

            async Task Receive()
            {
                try
                {
                    for (long sequence = 1; ; sequence++)
                    {
                        var received = await VideoStream.ReadFrameReceipt(stream, sequence, stop,
                            liveSnapshots is not null ? LiveDesktopSnapshot.Timeout : sequence == 1 ? VideoStream.FirstFrameTimeout : null,
                            trace, subscriber.SupportsFeedback);
                        if (sequence == 1) onFirstFrame?.Invoke();
                        await acknowledgments.Writer.WriteAsync(received, stop);
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref receiptError, ex, null);
                    acknowledgments.Writer.TryComplete();
                    // Immediately wake the delivery loop even when outstanding.Count == 0
                    // (e.g., headless/stalled capture returning null frames) so videoSlot
                    // and viewerRegistry entries can never leak as zombie sessions.
                    try { delivery.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
        }
        finally
        {
            delivery.Cancel();
            if (receipts is not null) await receipts;
            if (watching) Interlocked.Decrement(ref viewers);
            lock (focusStreamsGate)
            {
                shared.RemoveSubscriber(subscriber);
                if (shared.Leave(request.LiveDesktopView, request.VideoRegionUpdates && !request.LiveDesktopView) == 0)
                {
                    sharedVideo = null;
                    shared.Dispose();
                }
            }
        }
    }

    private static void ValidateVideoDesktop(FocusPacket packet, long authenticatedDesktop, bool followsDesktop)
    {
        if (!followsDesktop && packet.Desktop != authenticatedDesktop)
            throw new DesktopChangedException();
    }

    private sealed class VideoSubscriber(Request request)
    {
        internal Request Request { get; } = request;
        internal bool SupportsFeedback => Request.VideoFrameFeedback && !Request.LiveDesktopView;
        internal VideoPresentationHealth Presentation { get; } = new();
    }

    // One encoder serves every viewer, using the controller profile and a shared cloud FPS cap. A bounded history
    // preserves reference frames; a lagging viewer resumes at a verified fresh IDR.
    private sealed partial class SharedFocusStream : IDisposable
    {
        private readonly Host host;
        private FocusStreamKey key = null!;
        private Request desired;
        private long desktop;
        private VideoRate rate = null!;
        private readonly FocusClarityBoost clarity = new();
        private int encoderBitrate;
        private bool screenshotPriority;
        private int fallbackLevel;
        private readonly List<VideoSubscriber> subscribers = [];
        private VideoSubscriber? bitrateSubscriber;
        private readonly Queue<FocusPacket> history = new();
        private VideoCapture? capture;
        private int captureMaxWidth, captureMaxHeight;
        private string? captureMonitor;
        private bool captureFast, captureNative;
        private MediaFoundationVideoCodec? encoder;
        private nint encoderD3D11Device;
        private bool zeroCopyFailed, zeroCopyUpgradePending;
        private long nextZeroCopyProbe, lastDxgiStallCheckAction;
        private VideoFormat format = null!;
        private long epoch, frameId, captureDue, lastFrame, profileSince, encoderSequence;
        private int captureCadence, consecutiveNoFrame;
        private volatile int targetFrameRate = 15;
        internal int TargetFrameRate => targetFrameRate;
        internal int NextPollDelayMs(bool fastPoll)
        {
            int maxDelay = fastPoll ? 2 : 4;
            long due = Volatile.Read(ref captureDue);
            if (due == 0) return maxDelay;
            double remainingMs = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due).TotalMilliseconds;
            if (remainingMs <= 1.0) return 1;
            return Math.Clamp((int)Math.Floor(remainingMs), 1, maxDelay);
        }
        private double smoothedWorkMs;
        private bool highFpsUnlocked, smoothPaceReduced;
        private int highFpsReadyFrames, highFpsSlowFrames, highFpsDropStreak;
        private long highFpsCooldownUntil;
        private long lastInputCaptureWake, lastMonitorRefresh;
        private long nextStillnessRefineAt;
        private int stillnessRefinementsRemaining;
        private RemoteMonitor[]? cachedMonitors;
        private HighResolutionTimer highResTimer;
        private bool restart, measuredLatency, screenshotKeyframe;
        private bool catchupRequested, joinKeyframePending;
        private bool catchupUnsupported;
        private long lastCatchupKeyframe, lastObservationKeyframe, lastObservationRequest;
        private int observationViewers;
        private bool observationKeyframePending;
        private static readonly TimeSpan ObservationKeyframeInterval = TimeSpan.FromSeconds(1);
        private readonly H264RandomAccess randomAccess = new();
        private readonly DesktopRegions.Changes regionChanges = new();
        private bool regionActive;
        private int regionViewers;
        // Shared FWZ streams always encode universal H.264: older Windows viewers advertise "h265"
        // in VideoCodecs even though their FocusVideo receiver rejects format.IsHevc.
        private long regionSparseSince;
        private int slowWorkFrames, slowCompatibilityFrames, slowDetailFrames, workLimitStreak;
        private long workLimitUntil, lowProfileLimitUntil, detailLimitUntil;
        private long volatile720Until, lowCadenceSince;
        private int? learnedVolatileBitrate;
        private FocusPacket? lastRandomAccessPacket, frozenDesktopPacket;
        private long lastFrozenDesktopFrame;
        private long desktopInterruptedAt;
        private long timingSince;
        private int timingFrames;
        private double captureTotal, encodeTotal;
        private long encoderRetryAt;
        private int encoderFailures, consecutiveEncoderFailures;
        internal int Viewers;
        internal void RequestPresentationKeyframe() => catchupRequested = true;
        internal FocusPacket? LastRandomAccessPacket => lastRandomAccessPacket;
        internal bool HasScreenshotKeyframe(string scope) => history.Any(packet => packet.Format.TypingFocusId == scope &&
            packet.ScreenshotKeyframe && packet.BoostedKeyframe && packet.RandomAccess);

        internal SharedFocusStream(Host host, Request request, long desktop)
        {
            this.host = host;
            desired = request;
            this.desktop = desktop;
            try { Refresh(); Next(0, prime: true); }
            catch { Dispose(); throw; }
        }

        private bool UpdateProfile(RemoteMonitor[] monitors)
        {
            // Caller holds inputGate. Losing control retains the last selected profile.
            if (host.control.Owner is { VideoProfile: { } profile } owner && host.viewerRegistry.IsWatching(owner))
                desired = profile;
            bool readability = host.focus.Enabled;
            bool detail = readability || desired.VideoDetail && desired.Width > VideoFormat.StandardWidth;
            bool cloud = host.viewerRegistry.HasCloudViewer;
            bool compatibleCloud = cloud && !host.viewerRegistry.SupportsHighBandwidthVideo;
            bool casting = host.viewerRegistry.HasCastViewer;
            bool android = host.viewerRegistry.HasAndroidViewer;
            // FWZ is a reading mode. Use the full detail budget on either route
            // and spend it on fewer, clearer frames rather than motion cadence.
            int width = readability ? VideoFormat.DetailWidth : Math.Clamp(desired.Width, HostVideoBenchmark.Profile480p.Width, detail ? VideoFormat.DetailWidth : VideoFormat.StandardWidth);
            int height = detail ? VideoFormat.DetailHeight : VideoFormat.StandardHeight;
            var capacity = Volatile.Read(ref host.videoCapacity);
            var hd = HostVideoBenchmark.Profile720p;
            var highest = capacity?.BestFor(VideoFormat.DetailWidth, VideoFormat.DetailHeight);
            bool already720 = compatibleCloud || width <= hd.Width && height <= hd.Height ||
                format is { Focused: false } && format.SourceWidth <= hd.Width && format.SourceHeight <= hd.Height ||
                highest is not null && highest.Width <= hd.Width && highest.Height <= hd.Height;
            // The phone also decodes the shared stream, even when it only draws a 5 FPS preview.
            long now = Stopwatch.GetTimestamp();
            bool workLimited = !readability && now < workLimitUntil;
            // Qualified desktop-only viewers keep readable pixels and a bitrate
            // floor while capture can sustain it. Once even 15 FPS overruns,
            // release that floor so the shared stream can reduce pixel work.
            // Explicit FWZ reading mode remains independent of these limits.
            var readableProfile = compatibleCloud ? capacity?.BestFor(hd.Width, hd.Height) : highest;
            bool desktopFloor = !android && (detail || host.viewerRegistry.HasDesktopViewer) && readableProfile is not null &&
                readableProfile.Width >= hd.Width && now >= detailLimitUntil && now >= lowProfileLimitUntil;
            if (desktopFloor)
            {
                detail = true;
                width = Math.Max(width, Math.Min(compatibleCloud ? hd.Width : VideoFormat.DetailWidth, readableProfile!.Width));
                height = Math.Max(height, readableProfile.Height);
            }
            bool retainDetail = !casting && detail && now >= detailLimitUntil &&
                readableProfile is not null && readableProfile.Width > HostVideoBenchmark.Profile480p.Width;
            bool volatile720 = !readability && now < volatile720Until;
            int startingLevel = now < lowProfileLimitUntil ? VideoPresentationHealth.MaximumFallbackLevel :
                workLimited && !retainDetail ? 2 : already720 ? 1 : 0;
            int resolutionLevel = readability ? 0 : Math.Min(VideoPresentationHealth.MaximumFallbackLevel, startingLevel + fallbackLevel);
            // Volatile lock enforces a 720p floor (level >= 1) without adding onto fallbackLevel
            // (so fallbackLevel=1 stays at 720p instead of double-stepping down to 480p).
            if (volatile720) resolutionLevel = Math.Max(resolutionLevel, 1);
            // Modern Cloud viewers may begin above 720p, but retain the existing
            // readable 720p floor when presentation feedback or volatility asks for fallback.
            if (desktopFloor) resolutionLevel = Math.Min(resolutionLevel, cloud || volatile720 ? 1 : 0);
            bool motion = !readability && (cloud || casting || !desired.VideoFast || desired.VideoRelay30 || desired.VideoFrameFeedback ||
                fallbackLevel != 0 || subscribers.Any(s => s.SupportsFeedback));
            bool fast = !readability && desired.VideoFast && !motion;
            var (maxWidth, maxHeight, bitrateLimit) = resolutionLevel switch
            {
                1 => hd,
                2 => HostVideoBenchmark.Profile480p,
                VideoPresentationHealth.MaximumFallbackLevel => HostVideoBenchmark.Profile480p,
                _ => (VideoFormat.DetailWidth, VideoFormat.DetailHeight, VideoRate.MaximumSoloBitrate)
            };
            if (!readability && (capacity is not null || !host.synthetic))
            {
                // Reconnecting viewers can start immediately with the compatibility profile.
                var tested = resolutionLevel == 0 ? highest : capacity?.BestFor(maxWidth, maxHeight);
                var low = HostVideoBenchmark.Profile480p;
                // A legacy smaller profile must not reduce resolution, but its
                // measured bitrate ceiling still constrains the shared stream.
                int? testedBitrate = tested?.Bitrate;
                if (tested is not null && (tested.Width < low.Width || tested.Height < low.Height)) tested = null;
                maxWidth = Math.Min(maxWidth, tested?.Width ?? low.Width);
                maxHeight = Math.Min(maxHeight, tested?.Height ?? low.Height);
                bitrateLimit = Math.Min(bitrateLimit, testedBitrate ?? low.Bitrate);
                motion = tested is not null;
                fast = false;
            }
            if (workLimited || desktopFloor && fallbackLevel > 0 || resolutionLevel == VideoPresentationHealth.MaximumFallbackLevel)
            { motion = false; fast = false; }
            int fps = readability ? 15 : motion ? 30 : fast ? 60 : 15;
            if (cloud) fps = Math.Min(fps, 30);
            var next = new FocusStreamKey(Math.Min(width, maxWidth), Math.Min(height, maxHeight),
                VideoRate.GetInitialBitrate(readability && desired.VideoBitrate <= 0 ? 3_000_000 : desired.VideoBitrate,
                    detail, fast, motion),
                desired.Monitor, desktop, fps, !host.synthetic, fps == 30 && !compatibleCloud &&
                    (desired.VideoHighBandwidth || desired.VideoFast || host.viewerRegistry.SupportsHighBandwidthVideo),
                readability, motion, bitrateLimit,
                Math.Min(bitrateLimit, Math.Max(VideoRate.MinimumSharedBitrate,
                    desktopFloor ? Math.Min(width, maxWidth) <= hd.Width ? 2_200_000 : 3_000_000 : 0)));
            // Qualified hardware uses native dimensions during ordinary playback,
            // without an expiring trial. Keep one encoder, its congestion feedback
            // and media clock. Legacy readers retain the compatible shared format.
            var nativeBounds = new DisplayLayout(monitors, desired.Monitor).Bounds;
            bool nonWorkLimited = now < detailLimitUntil || now < lowProfileLimitUntil || fallbackLevel > 0 || volatile720;
            bool nativeQualified = NativeVideoPolicy.CanUse(nativeBounds.Size, capacity, host.viewerRegistry.SupportsNativeVideo,
                host.encoders.HardwareNames.Contains("h264"), host.nativeTrialHardwareFailed,
                readability || host.pictureZoom.Region is not null, host.CurrentNativeTrial() is not null,
                runtimeLimited: nonWorkLimited);
            bool allowHighFps = !compatibleCloud && !cloud && !host.viewerRegistry.HasPhoneViewer;
            if (!nativeQualified || workLimited || !allowHighFps) highFpsUnlocked = false;
            if (nativeQualified && (!workLimited || Math.Min(width, maxWidth) >= nativeBounds.Width))
            {
                int nativeLimit = NativeVideoPolicy.BitrateLimit(nativeBounds.Size, capacity);
                if (subscribers.Count >= 3) nativeLimit = Math.Min(nativeLimit, 6_000_000);
                int nativeFps = workLimited ? 15 : highFpsUnlocked && allowHighFps ? 60 : 30;
                int nativeInitial = workLimited
                    ? Math.Min(3_000_000, nativeLimit)
                    : Math.Min(NativeVideoPolicy.InitialBitrate(nativeBounds.Size, capacity), nativeLimit);
                next = new(nativeBounds.Width, nativeBounds.Height, nativeInitial, desired.Monitor,
                    desktop, nativeFps, !host.synthetic, !workLimited, false, !workLimited, nativeLimit,
                    VideoRate.MinimumSharedBitrate, true);
            }
            if (next == key) return false;
            int previousBitrate = rate?.Bitrate ?? next.Bitrate;
            bool preserveBitrate = key is not null && key.Readability == next.Readability &&
                key.Bitrate == next.Bitrate && key.Monitor == next.Monitor && key.Desktop == next.Desktop &&
                (key.Width != next.Width || key.Height != next.Height || key.FrameRate != next.FrameRate);
            key = next;
            targetFrameRate = next.FrameRate;
            int? initialBitrate = preserveBitrate ? previousBitrate
                : learnedVolatileBitrate is { } capped ? Math.Min(next.Bitrate, capped)
                : null;
            rate = CreateRate(0, initialBitrate);
            restart = true;
            measuredLatency = false;
            slowWorkFrames = 0;
            slowDetailFrames = 0;
            lowCadenceSince = 0;
            highFpsReadyFrames = 0;
            highFpsSlowFrames = 0;
            smoothPaceReduced = false;
            profileSince = Stopwatch.GetTimestamp();
            timingSince = 0;
            return true;
        }

        private VideoRate CreateRate(double baselineMs, int? bitrate = null)
        {
            var selected = new VideoRate(baselineMs, bitrate ?? key.Bitrate, key.Width > VideoFormat.StandardWidth,
                key.FrameRate > 15 && !key.Motion && desired.VideoFast, key.Motion, key.Extended, key.FrameRate);
            selected.ConstrainBitrate(key.BitrateLimit);
            selected.ApplyVolatileCeiling(learnedVolatileBitrate);
            return selected;
        }

        internal void AddSubscriber(VideoSubscriber subscriber)
        {
            if (!subscriber.Request.LiveDesktopView) subscribers.Add(subscriber);
        }

        internal void RemoveSubscriber(VideoSubscriber subscriber)
        {
            if (!subscribers.Remove(subscriber)) return;
            bool wasFallbackDriver = subscriber.Presentation.FallbackLevel > 0 || subscriber.Presentation.OscillationCount > 0;
            if (ReferenceEquals(subscriber, bitrateSubscriber)) bitrateSubscriber = null;
            fallbackLevel = subscribers.Count == 0 ? 0 : subscribers.Max(s => s.Presentation.FallbackLevel);
            // Only release the volatility lock when the last viewer leaves, or when the specific viewer
            // that caused presentation fallback departs and all remaining viewers are clean.
            if (subscribers.Count == 0 || (wasFallbackDriver && subscribers.All(s => s.Presentation.FallbackLevel == 0 && s.Presentation.OscillationCount == 0)))
            {
                volatile720Until = 0;
                learnedVolatileBitrate = null;
                lowCadenceSince = 0;
            }
        }

        internal void ObserveSubscriber(VideoSubscriber subscriber, string? controller, long received, long sent, bool boosted, int skipped)
        {
            if (subscriber.Request.LiveDesktopView) return;
            double settleSeconds = fallbackLevel > 0 ? 3.0 : 1.5;
            bool pastResizeGrace = host.synthetic || Stopwatch.GetElapsedTime(profileSince, sent).TotalSeconds >= settleSeconds;
            if (!key.Readability && !screenshotPriority && !boosted && sent >= profileSince && pastResizeGrace &&
                subscriber.Presentation.Observe(received, skipped))
            {
                int nextFallback = subscribers.Max(s => s.Presentation.FallbackLevel);
                if (key.FrameRate >= 60 && highFpsUnlocked && nextFallback > fallbackLevel)
                {
                    // Prefer stepping down from 60 -> 30 FPS over dropping native 1080p to 720p,
                    // with exponential cooldown (60s -> 180s -> 300s) so a struggling viewer does not ping-pong.
                    int cooldownSeconds = highFpsDropStreak switch { 0 => 60, 1 => 180, _ => 300 };
                    highFpsDropStreak = Math.Min(highFpsDropStreak + 1, 2);
                    highFpsUnlocked = false;
                    highFpsReadyFrames = 0;
                    highFpsSlowFrames = 0;
                    highFpsCooldownUntil = received + cooldownSeconds * Stopwatch.Frequency;
                    foreach (var s in subscribers) s.Presentation.Reset();
                    fallbackLevel = 0;
                }
                else
                {
                    fallbackLevel = nextFallback;
                    // Once a subscriber proves flip-flop oscillation, also lock 720p and cap bitrate in the middle.
                    if (subscriber.Presentation.OscillationCount >= 1 && fallbackLevel >= 1)
                    {
                        volatile720Until = Math.Max(volatile720Until, received + 180 * Stopwatch.Frequency);
                        learnedVolatileBitrate = Math.Min(learnedVolatileBitrate ?? 3_000_000, 3_000_000);
                        rate?.ApplyVolatileCeiling(learnedVolatileBitrate);
                    }
                }
            }

            var selected = subscribers.FirstOrDefault(s => s.Request.VideoRelay30 && s.Request.ViewerLink == controller)
                ?? subscribers.FirstOrDefault(s => s.Request.VideoRelay30)
                ?? subscribers.FirstOrDefault(s => s.Request.ViewerLink == controller)
                ?? subscribers.FirstOrDefault();
            if (selected != subscriber) return;
            if (bitrateSubscriber != subscriber)
            {
                bitrateSubscriber = subscriber;
                measuredLatency = false;
            }
            Observe(Stopwatch.GetElapsedTime(sent, received).TotalMilliseconds, received, sent, boosted);
        }

        internal (long Cursor, VideoFormat Format) Join(bool observation = false, bool regions = false)
        {
            // Attach has already registered the new reader's capabilities. Refresh
            // before replying so a legacy reader never receives native 1080 metadata.
            Refresh();
            Viewers++;
            if (observation) observationViewers++;
            if (regions) regionViewers++;
            else EndRegions();
            // Start the new subscriber on an independently decodable access unit.
            // Prefer an in-band IDR keyframe on the live encoder instead of tearing down
            // and recreating the hardware MFT + D3D11 manager (which causes a stutter for existing viewers).
            if (encoder is not null && !regionActive && !restart && !host.focus.Enabled)
                joinKeyframePending = true;
            else
                restart = true;
            screenshotKeyframe = host.focus.Enabled && host.focus.HasTarget;
            return (frameId, format with { Codec = "h264" });
        }

        internal int Leave(bool observation, bool regions = false)
        {
            if (observation && --observationViewers == 0) observationKeyframePending = false;
            if (regions) regionViewers--;
            return --Viewers;
        }

        internal FocusPacket? FrozenDesktopFrame(long cursor)
        {
            if (frozenDesktopPacket is { } pending && pending.Format.FrameId > cursor) return pending;
            if (lastRandomAccessPacket is not { } saved ||
                lastFrozenDesktopFrame != 0 && Stopwatch.GetElapsedTime(lastFrozenDesktopFrame).TotalMilliseconds < 500) return null;
            // Valid independently decodable pictures keep existing viewers/receipt watchdogs alive
            // while Windows temporarily exposes no desktop. No new capture or stream is allocated.
            lastFrozenDesktopFrame = Stopwatch.GetTimestamp();
            return frozenDesktopPacket = saved with { Format = saved.Format with { FrameId = ++frameId },
                Timestamp = key.Timed ? AudioStream.ClockNow : 0, Replayed = true };
        }

        internal FocusPacket? DesktopInterrupted(long cursor)
        {
            desktopInterruptedAt = Stopwatch.GetTimestamp();
            if (regionActive) restart = true;
            return FrozenDesktopFrame(cursor);
        }

    }
}
