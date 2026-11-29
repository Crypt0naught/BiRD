using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

// Opt-in Nest GPU Media Hub: zero-capture, volatile in-memory + GPU VRAM fan-out and on-demand transcoding.
// - Never writes frames or audio to disk.
// - Exposes zero screenshot, recording, or snapshot endpoints.
// - Tier 0 forwards original Host H.264 bytes bit-for-bit (0% GPU encode, 1x Host upload).
// - Tier 1 (720p@30 @ 2.0 Mbps) & Tier 2 (480p@15 @ 1.0 Mbps) spin up lazily on the Nest host's hardware GPU
//   (e.g., RTX 4060 NVDEC -> NV12 scale -> NVENC) ONLY for slow/cellular viewers, leaving LAN viewers untouched
//   at full 1080p passthrough while preserving exact original Host A/V timestamps.
internal sealed partial class MediaHubServer : IDisposable
{
    private readonly ConcurrentDictionary<string, MediaHubChannel> channels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, MosaicSession> activeMosaics = new();
    private readonly SemaphoreSlim ingestSlots = new(32, 32);
    private readonly SemaphoreSlim viewerSlots = new(128, 128);
    private readonly SemaphoreSlim mosaicSlots = new(8, 8);
    private readonly NestDiagnostics diag;
    private readonly Func<bool> isEnabled;
    private volatile bool gpuProbed;
    private volatile bool hardwareTranscode;
    private volatile string? gpuName;
    private int disposed;

    internal MediaHubServer(NestDiagnostics diag, Func<bool> isEnabled)
    {
        this.diag = diag;
        this.isEnabled = isEnabled;
        _ = Task.Run(ProbeGpuCapabilitiesAsync);
    }

    private async Task ProbeGpuCapabilitiesAsync()
    {
        try
        {
            var encoders = await VideoCodecSupport.Encoders.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            bool hw = encoders.HardwareNames.Contains("h264");
            string? name = null;
            if (hw)
            {
                try
                {
                    using var probe = encoders.Open(1280, 720, encode: true, hevc: false, 30, 2_000_000);
                    name = probe.Backend.Name;
                    hw = probe.Backend.Hardware;
                }
                catch { hw = false; }
            }
            hardwareTranscode = hw;
            gpuName = name ?? (hw ? "Hardware H.264 GPU" : "Software Media Foundation");
            gpuProbed = true;
            diag.Info(NestDiagnostics.CatSystem, "mediahub.gpu.probed",
                $"Nest Media Hub GPU probe: hardware={hw} backend='{gpuName}'.");
        }
        catch
        {
            hardwareTranscode = false;
            gpuName = "Software Media Foundation";
            gpuProbed = true;
        }
    }

    internal MediaHubInfo GetInfo()
    {
        bool enabled = isEnabled() && Volatile.Read(ref disposed) == 0;
        if (!enabled)
            return new MediaHubInfo(false, false, null, 0, Mosaic: false);
        return new MediaHubInfo(true, hardwareTranscode, gpuProbed ? gpuName : "Detecting GPU…", 2, Mosaic: hardwareTranscode);
    }

    internal void StopAll(string reason)
    {
        foreach (var (id, mosaic) in activeMosaics.ToArray())
        {
            if (activeMosaics.TryRemove(KeyValuePair.Create(id, mosaic)))
            {
                try { mosaic.CancelAndDispose(); } catch { }
            }
        }
        foreach (var (hostId, channel) in channels.ToArray())
        {
            if (channels.TryRemove(KeyValuePair.Create(hostId, channel)))
            {
                try { channel.Dispose(); } catch { }
            }
        }
        diag.Info(NestDiagnostics.CatRelay, "mediahub.stopped", $"Nest GPU Media Hub stopped ({reason}).");
    }

    internal void DisconnectHost(string hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return;
        foreach (var mosaic in activeMosaics.Values)
            mosaic.RevokeHost(hostId);
        if (channels.TryRemove(hostId, out var channel))
        {
            try { channel.Dispose(); } catch { }
        }
    }

    internal void DisconnectUnpermittedHosts(Func<string, bool> isPermitted)
    {
        foreach (var mosaic in activeMosaics.Values)
            mosaic.RevokeUnpermittedHosts(isPermitted);
        foreach (var (hostId, channel) in channels.ToArray())
        {
            if (!isPermitted(hostId) && channels.TryRemove(KeyValuePair.Create(hostId, channel)))
            {
                try { channel.Dispose(); } catch { }
            }
        }
    }

    internal void DisconnectGrants(IReadOnlyCollection<Guid> grantIds)
    {
        if (grantIds.Count == 0) return;
        var revoked = grantIds is HashSet<Guid> set ? set : grantIds.ToHashSet();
        foreach (var mosaic in activeMosaics.Values)
            mosaic.DisconnectGrants(revoked);
        foreach (var channel in channels.Values)
            channel.DisconnectGrants(revoked);
    }

    private MediaHubChannel GetOrCreateChannel(string hostId)
    {
        while (true)
        {
            var channel = channels.GetOrAdd(hostId, id =>
            {
                MediaHubChannel? created = null;
                created = new MediaHubChannel(id, diag, () =>
                {
                    if (created is not null)
                        channels.TryRemove(KeyValuePair.Create(id, created));
                });
                return created;
            });
            if (!channel.IsDisposed) return channel;
            channels.TryRemove(KeyValuePair.Create(hostId, channel));
        }
    }

    internal async Task HandleIngestAsync(HttpContext context, CloudHello hello, string sourceIp, CancellationToken stop)
    {
        if (!isEnabled())
        {
            context.Response.StatusCode = 403;
            return;
        }
        if (!ingestSlots.Wait(0))
        {
            context.Response.StatusCode = 503;
            return;
        }
        try
        {
            using var ws = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            using var stream = new WebSocketStream(ws);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stop);

            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(5));
                var framedHello = await Wire.Read<CloudHello>(stream, CloudTransport.MaxHelloSize, handshake.Token).ConfigureAwait(false);
                if (framedHello.HostId != hello.HostId || framedHello.Role != "host" ||
                    framedHello.Traffic != MediaHubProtocol.IngestTraffic || !Wire.SecretEquals(framedHello.Key, hello.Key))
                    return;
                await Wire.Write(stream, new Reply(true), handshake.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException or InvalidDataException or JsonException or ObjectDisposedException)
            {
                return;
            }

            var channel = GetOrCreateChannel(hello.HostId);
            diag.Info(NestDiagnostics.CatRelay, "mediahub.ingest.connected",
                $"Host '{hello.HostId}' connected Media Hub video ingest.", sourceIp: sourceIp, target: hello.HostId);
            try
            {
                await channel.RunIngestAsync(stream, lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                diag.Info(NestDiagnostics.CatRelay, "mediahub.ingest.closed",
                    $"Host '{hello.HostId}' closed Media Hub video ingest.", sourceIp: sourceIp, target: hello.HostId);
            }
        }
        finally
        {
            try { ingestSlots.Release(); } catch (ObjectDisposedException) { }
        }
    }

    internal async Task HandleViewerAsync(HttpContext context, CloudHello hello, string sourceIp, CancellationToken stop, Guid? seedGrant = null)
    {
        if (!isEnabled())
        {
            context.Response.StatusCode = 403;
            return;
        }
        if (!viewerSlots.Wait(0))
        {
            context.Response.StatusCode = 503;
            return;
        }
        try
        {
            using var ws = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            using var stream = new WebSocketStream(ws);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stop);

            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(6));
                var framedHello = await Wire.Read<CloudHello>(stream, CloudTransport.MaxHelloSize, handshake.Token).ConfigureAwait(false);
                if (framedHello.HostId != hello.HostId || framedHello.Role != "viewer" ||
                    framedHello.Traffic != MediaHubProtocol.ViewerTraffic || !Wire.SecretEquals(framedHello.Key, hello.Key))
                    return;
                await Wire.Write(stream, new Reply(true), handshake.Token).ConfigureAwait(false);
                var videoRequest = await Wire.Read<Request>(stream, 8192, handshake.Token).ConfigureAwait(false);
                if (videoRequest.Op != VideoStream.Operation)
                {
                    await Wire.Write(stream, new Reply(false, "Expected video stream request."), handshake.Token).ConfigureAwait(false);
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException or InvalidDataException or JsonException or ObjectDisposedException)
            {
                return;
            }

            for (int attempt = 0; attempt < 3 && !lifetime.Token.IsCancellationRequested; attempt++)
            {
                var channel = GetOrCreateChannel(hello.HostId);
                if (await channel.RunViewerAsync(stream, sourceIp, seedGrant, lifetime.Token).ConfigureAwait(false))
                    break;
            }
        }
        finally
        {
            try { viewerSlots.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        StopAll("shutdown");
        try { ingestSlots.Dispose(); } catch { }
        try { viewerSlots.Dispose(); } catch { }
        try { mosaicSlots.Dispose(); } catch { }
    }

    internal const int Tier0HistoryCapacity = 180;
    internal const int TranscodeHistoryCapacity = 90;

    internal sealed record HubFrame(VideoFormat Format, byte[] Data, int Bitrate, long Timestamp, bool RandomAccess, long Sequence);

    // Maps arbitrary source/tier epochs (e.g. Host Tier 0 epoch=4 <-> Tier 1 epoch=1_000_001 <-> Tier 2 epoch=2_000_001)
    // into a strictly monotonic per-viewer epoch (1, 2, 3, ...) so Windows FocusVideo (format.Epoch >= epoch)
    // never drops the viewer with InvalidDataException ("Connection interrupted") when stepping back up a tier.
    internal struct ViewerEpochMapper
    {
        private long outEpoch;
        private int lastTierGen;
        private long lastSourceEpoch;
        private int lastWidth;
        private int lastHeight;
        private bool lastRegionBatch;
        private bool lastIsHevc;

        internal long Next(int tierGen, VideoFormat format)
        {
            if (outEpoch == 0 || tierGen != lastTierGen || format.Epoch != lastSourceEpoch ||
                format.Width != lastWidth || format.Height != lastHeight ||
                format.RegionBatch != lastRegionBatch || format.IsHevc != lastIsHevc)
            {
                outEpoch++;
                lastTierGen = tierGen;
                lastSourceEpoch = format.Epoch;
                lastWidth = format.Width;
                lastHeight = format.Height;
                lastRegionBatch = format.RegionBatch;
                lastIsHevc = format.IsHevc;
            }
            return outEpoch;
        }
    }

    // O(1) fixed-capacity circular ring buffer for contiguous-sequence HubFrames.
    // Tracks latestIdr directly so both sequential P-frame reads and IDR resyncs run in O(1) time.
    internal sealed class FrameRingBuffer(int capacity)
    {
        private readonly HubFrame[] slots = new HubFrame[capacity];
        private int head, count;
        private HubFrame? latestIdr;

        internal int Count => count;
        internal HubFrame? LatestIdr => latestIdr;

        internal void Enqueue(HubFrame frame)
        {
            if (count == slots.Length)
            {
                if (ReferenceEquals(slots[head], latestIdr)) latestIdr = null;
                slots[head] = frame;
                head = (head + 1) % slots.Length;
            }
            else
            {
                slots[(head + count) % slots.Length] = frame;
                count++;
            }
            if (frame.RandomAccess) latestIdr = frame;
        }

        internal void Clear()
        {
            Array.Clear(slots);
            head = 0;
            count = 0;
            latestIdr = null;
        }

        internal List<HubFrame>? CopyFromLatestIdr()
        {
            if (count == 0 || latestIdr is null) return null;
            long firstSeq = slots[head].Sequence;
            long idrSeq = latestIdr.Sequence;
            if (idrSeq < firstSeq) return null;
            int offset = (int)(idrSeq - firstSeq);
            if (offset < 0 || offset >= count) return null;
            var replay = new List<HubFrame>(count - offset);
            for (int i = offset; i < count; i++)
                replay.Add(slots[(head + i) % slots.Length]);
            return replay;
        }

        internal HubFrame? SelectNext(long latestSeq, long cursor, bool needRandomAccess, bool requireFreshIdr, out bool needsKeyframe)
        {
            needsKeyframe = false;
            if (count == 0)
            {
                needsKeyframe = needRandomAccess;
                return null;
            }
            long firstSeq = slots[head].Sequence;
            // Require an IDR keyframe on join/tier-switch or if cursor fell behind history — never emit an orphaned P-frame.
            if (needRandomAccess || (cursor > 0 && firstSeq > cursor + 1))
            {
                long minSeq = (needRandomAccess && requireFreshIdr) ? Math.Max(cursor + 1, latestSeq - 4) : cursor + 1;
                if (latestIdr is { } idr && idr.Sequence >= minSeq) return idr;
                needsKeyframe = true;
                return null;
            }
            long nextSeq = cursor < firstSeq ? firstSeq : cursor + 1;
            int index = (int)(nextSeq - firstSeq);
            if (index >= count) return null;
            return slots[(head + index) % slots.Length];
        }
    }

    internal static HubFrame? SelectNextFrame(
        FrameRingBuffer history, long latestSeq, long cursor, bool needRandomAccess, bool requireFreshIdr, out bool needsKeyframe) =>
        history.SelectNext(latestSeq, cursor, needRandomAccess, requireFreshIdr, out needsKeyframe);

    private sealed class MediaHubChannel : IDisposable
    {
        private readonly string hostId;
        private readonly NestDiagnostics diag;
        private readonly Action onEmptyDispose;
        private readonly object gate = new();
        private readonly SemaphoreSlim ingestWriteGate = new(1, 1);
        private readonly H264RandomAccess ingestRa = new();
        private readonly FrameRingBuffer tier0History = new(Tier0HistoryCapacity);
        private readonly ConcurrentDictionary<Guid, (Guid? SeedGrant, CancellationTokenSource Cts)> activeViewerSessions = new();
        private readonly ConcurrentDictionary<Guid, Action<HubFrame>> internalSubscribers = new();
        private readonly TaskCompletionSource<VideoFormat> firstFormatReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource channelCts = new();
        private CancellationTokenSource? ingestCts;
        private WebSocketStream? activeIngestStream;
        private long lastKeyframeRequestTicks;
        private TaskCompletionSource tier0Signal = NewSignal();
        private long tier0Seq;
        private long hostEpochSeen = -1;
        private int activeViewers;
        private long emptySinceTicks;
        private TranscodeTier? tier1;
        private TranscodeTier? tier2;
        private int disposed;
        internal bool IsDisposed => Volatile.Read(ref disposed) != 0;

        internal MediaHubChannel(string hostId, NestDiagnostics diag, Action onEmptyDispose)
        {
            this.hostId = hostId;
            this.diag = diag;
            this.onEmptyDispose = onEmptyDispose;
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void DisconnectGrants(HashSet<Guid> revoked)
        {
            foreach (var entry in activeViewerSessions.Values)
            {
                if (entry.SeedGrant is { } grant && revoked.Contains(grant))
                {
                    try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
        }

        internal bool TryAttachInternalSubscriber(Guid subscriberId, Action<HubFrame> onFrame)
        {
            List<HubFrame>? replay = null;
            bool needKey = false;
            lock (gate)
            {
                if (disposed != 0) return false;
                activeViewers++;
                emptySinceTicks = 0;
                internalSubscribers[subscriberId] = onFrame;
                replay = tier0History.CopyFromLatestIdr();
                needKey = replay is null;
            }
            if (replay is not null)
            {
                foreach (var f in replay)
                    onFrame(f);
            }
            else if (needKey)
            {
                RequestIngestKeyframe();
            }
            return true;
        }

        internal void DetachInternalSubscriber(Guid subscriberId)
        {
            if (!internalSubscribers.TryRemove(subscriberId, out _)) return;
            DecrementViewerAndMaybeScheduleClose();
        }

        private void DecrementViewerAndMaybeScheduleClose()
        {
            bool nowEmpty = false;
            lock (gate)
            {
                activeViewers = Math.Max(0, activeViewers - 1);
                if (activeViewers == 0 && disposed == 0)
                {
                    emptySinceTicks = Environment.TickCount64;
                    nowEmpty = true;
                }
            }
            if (nowEmpty)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                    bool shouldClose = false;
                    lock (gate)
                    {
                        if (activeViewers == 0 && disposed == 0)
                        {
                            Interlocked.Exchange(ref disposed, 1);
                            shouldClose = true;
                        }
                    }
                    if (shouldClose)
                    {
                        onEmptyDispose();
                        DisposeCore();
                    }
                });
            }
        }

        internal void RequestIngestKeyframe()
        {
            WebSocketStream? target;
            long now = Environment.TickCount64;
            lock (gate)
            {
                if (disposed != 0 || activeIngestStream is null || (now - lastKeyframeRequestTicks) < 500)
                    return;
                lastKeyframeRequestTicks = now;
                target = activeIngestStream;
            }
            _ = Task.Run(async () =>
            {
                bool locked = false;
                try
                {
                    locked = await ingestWriteGate.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                    if (!locked) return;
                    byte[] buf = new byte[8];
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(buf, MediaHubProtocol.KeyframeRequestSignal);
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await target.WriteAsync(buf, cts.Token).ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    if (locked)
                    {
                        try { ingestWriteGate.Release(); } catch (ObjectDisposedException) { }
                    }
                }
            });
        }

        internal async Task RunIngestAsync(WebSocketStream stream, CancellationToken stop)
        {
            CancellationTokenSource linked;
            lock (gate)
            {
                if (disposed != 0) return;
                try { ingestCts?.Cancel(); } catch { }
                ingestCts = CancellationTokenSource.CreateLinkedTokenSource(stop, channelCts.Token);
                activeIngestStream = stream;
                // Give a freshly connected ingest a full grace window before any idle-empty check fires.
                if (activeViewers == 0) emptySinceTicks = Environment.TickCount64;
                linked = ingestCts;
            }

            try
            {
                while (!linked.Token.IsCancellationRequested)
                {
                    VideoFormat format;
                    using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
                    {
                        readCts.CancelAfter(TimeSpan.FromSeconds(15));
                        format = await Wire.Read<VideoFormat>(stream, 8192, readCts.Token).ConfigureAwait(false);
                    }
                    format.Validate();
                    var (data, bitrate, timestamp) = await VideoStream.ReadPacket(
                        stream, linked.Token, fast: false, timed: format.Timed, extendedBandwidth: format.ExtendedBandwidth).ConfigureAwait(false);

                    if (format.Epoch != hostEpochSeen)
                    {
                        hostEpochSeen = format.Epoch;
                        ingestRa.Reset();
                    }
                    var (preparedData, randomAccess) = ingestRa.Prepare(data, format.IsHevc);
                    data = preparedData;
                    HubFrame frame;
                    TranscodeTier? t1;
                    TranscodeTier? t2;
                    lock (gate)
                    {
                        long seq = ++tier0Seq;
                        frame = new HubFrame(format, data, bitrate, timestamp, randomAccess, seq);
                        tier0History.Enqueue(frame);
                        firstFormatReady.TrySetResult(format);
                        tier0Signal.TrySetResult();
                        tier0Signal = NewSignal();
                        t1 = tier1;
                        t2 = tier2;
                        if (activeViewers == 0 && emptySinceTicks != 0 && (Environment.TickCount64 - emptySinceTicks) >= 4000)
                        {
                            // No opted-in viewers remain: close ingest cleanly so Host stops pushing immediately.
                            break;
                        }
                    }
                    t1?.Enqueue(frame);
                    t2?.Enqueue(frame);
                    foreach (var sub in internalSubscribers.Values)
                    {
                        try { sub(frame); } catch { }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or WebSocketException or InvalidDataException or JsonException or ObjectDisposedException) { }
            finally
            {
                lock (gate)
                {
                    if (ReferenceEquals(ingestCts, linked)) ingestCts = null;
                    if (ReferenceEquals(activeIngestStream, stream)) activeIngestStream = null;
                }
                linked.Dispose();
            }
        }

        internal async Task<bool> RunViewerAsync(WebSocketStream stream, string sourceIp, Guid? seedGrant, CancellationToken stop)
        {
            CancellationTokenSource viewerCts;
            Guid viewerKey = Guid.NewGuid();
            lock (gate)
            {
                if (disposed != 0) return false;
                viewerCts = CancellationTokenSource.CreateLinkedTokenSource(stop, channelCts.Token);
                activeViewers++;
                emptySinceTicks = 0;
                activeViewerSessions[viewerKey] = (seedGrant, viewerCts);
            }
            int currentTier = 0;
            try
            {
                using (viewerCts)
                {
                    // Wait up to 4 seconds for Host ingest to deliver its first frame format.
                VideoFormat initialFormat;
                using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(viewerCts.Token))
                {
                    waitCts.CancelAfter(TimeSpan.FromSeconds(4));
                    initialFormat = await firstFormatReady.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
                }

                await Wire.Write(stream, new Reply(true, Data: initialFormat with { FrameFeedback = true, Epoch = 1 }), viewerCts.Token).ConfigureAwait(false);

                diag.InfoThrottled($"mediahub.viewer.joined|{sourceIp}|{hostId}", TimeSpan.FromSeconds(30),
                    NestDiagnostics.CatRelay, "mediahub.viewer.joined",
                    $"Viewer attached to Nest GPU Media Hub for host '{hostId}' (tier 0 passthrough).",
                    sourceIp: sourceIp, target: hostId);

                // Per-viewer independent health & latency state (never affects other viewers!).
                var health = new VideoPresentationHealth();
                var epochMapper = new ViewerEpochMapper();
                long tierCursor = 0;
                long outFrameId = 0;
                int consecutiveSlowFrames = 0;
                int activeTierGen = 0;
                long tierLockUntil = 0;
                long tierGraceUntil = 0;
                // Ignore RTT-based downgrades during the first 4s while cold Windows/TV hardware decoders initialize;
                // actual frame skips (health.FallbackLevel) remain active so genuinely struggling viewers still step down.
                long initialRttGraceUntil = Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency;
                bool needRandomAccess = true;

                // Reader loop for 8-byte viewer frame receipts (accepts optional leading 0L ready ack used by Windows/Android/TV).
                // Event-driven flow control (10 in-flight slots) avoids 15.6 ms Windows Task.Delay stalls.
                var pendingSent = new ConcurrentQueue<(long SentAt, int TierGen)>();
                using var inFlightSlots = new SemaphoreSlim(10, 10);
                Task receiptLoop = StartReceiptReaderLoop(stream, viewerCts, (received, skipped) =>
                {
                    if (pendingSent.TryDequeue(out var sent))
                    {
                        try { inFlightSlots.Release(); } catch (ObjectDisposedException) { }
                        // Ignore receipts belonging to an earlier tier or during a post-switch grace window
                        // so decoder-reopen / IDR-lock transitions never cascade Tier 0 -> Tier 1 -> Tier 2.
                        int curGen = Volatile.Read(ref activeTierGen);
                        long graceUntil = Volatile.Read(ref tierGraceUntil);
                        if (sent.TierGen != curGen || received < graceUntil)
                            return;

                        if (received >= initialRttGraceUntil)
                        {
                            double rttMs = Stopwatch.GetElapsedTime(sent.SentAt, received).TotalMilliseconds;
                            bool slow = rttMs > (Volatile.Read(ref currentTier) == 0 ? 500 : 650);
                            if (slow) Interlocked.Increment(ref consecutiveSlowFrames);
                            else Interlocked.Exchange(ref consecutiveSlowFrames, 0);
                        }
                    }
                    if (received >= Volatile.Read(ref tierGraceUntil))
                        Volatile.Read(ref health).Observe(received, skipped);
                });

                while (!viewerCts.Token.IsCancellationRequested)
                {
                    // Decide if THIS viewer alone should step down to a GPU-transcoded tier (or back up after hold-off).
                    long now = Stopwatch.GetTimestamp();
                    int slowStreak = Volatile.Read(ref consecutiveSlowFrames);
                    int curTier = Volatile.Read(ref currentTier);
                    int fallbackLevel = Volatile.Read(ref health).FallbackLevel;
                    int desiredTier = curTier;
                    if (now >= Volatile.Read(ref tierGraceUntil))
                    {
                        if (curTier == 0 && (fallbackLevel >= 1 || slowStreak >= 8))
                        {
                            desiredTier = 1;
                            tierLockUntil = now + 180 * Stopwatch.Frequency;
                        }
                        else if (curTier == 1 && (fallbackLevel >= 2 || slowStreak >= 10))
                        {
                            desiredTier = 2;
                            tierLockUntil = now + 180 * Stopwatch.Frequency;
                        }
                        else if (curTier > 0 && now >= tierLockUntil && fallbackLevel == 0 && slowStreak == 0)
                        {
                            desiredTier = curTier - 1;
                        }
                    }

                    if (desiredTier != curTier)
                    {
                        int prevTier = curTier;
                        UpdateTierSubscription(prevTier, desiredTier);
                        Volatile.Write(ref currentTier, desiredTier);
                        Interlocked.Increment(ref activeTierGen);
                        Volatile.Write(ref health, new VideoPresentationHealth());
                        Interlocked.Exchange(ref consecutiveSlowFrames, 0);
                        Volatile.Write(ref tierGraceUntil, now + 8 * Stopwatch.Frequency);
                        tierCursor = 0;
                        needRandomAccess = true;
                        diag.Info(NestDiagnostics.CatRelay, "mediahub.viewer.tier",
                            $"Media Hub viewer for host '{hostId}' switched tier {prevTier} -> {desiredTier} (isolated; other viewers untouched).",
                            sourceIp: sourceIp, target: hostId);
                    }

                    // Wait for an in-flight receipt slot without Timer/Task.Delay quantization stalls.
                    await inFlightSlots.WaitAsync(viewerCts.Token).ConfigureAwait(false);
                    bool slotUsed = false;
                    try
                    {
                        int activeTier = Volatile.Read(ref currentTier);
                        var (frame, waitSignal, needsKeyframe) = TryReadNextFrame(activeTier, tierCursor, needRandomAccess,
                            requireFreshIdr: outFrameId > 0 && now < Volatile.Read(ref tierGraceUntil) - 6 * Stopwatch.Frequency);
                        if (frame is null)
                        {
                            if (needsKeyframe && activeTier == 0)
                                RequestIngestKeyframe();
                            // If a newly activated transcode tier hasn't emitted its first fresh IDR yet, wait briefly for it.
                            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(viewerCts.Token);
                            waitCts.CancelAfter(TimeSpan.FromMilliseconds(250));
                            try { await waitSignal.WaitAsync(waitCts.Token).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (!viewerCts.Token.IsCancellationRequested) { }
                            continue;
                        }

                        tierCursor = frame.Sequence;
                        needRandomAccess = false;

                        int sendTierGen = Volatile.Read(ref activeTierGen);
                        long mappedEpoch = epochMapper.Next(sendTierGen, frame.Format);
                        var outFormat = frame.Format with { FrameId = ++outFrameId, Epoch = mappedEpoch };
                        pendingSent.Enqueue((Stopwatch.GetTimestamp(), sendTierGen));
                        slotUsed = true;
                        using (var writeCts = CancellationTokenSource.CreateLinkedTokenSource(viewerCts.Token))
                        {
                            writeCts.CancelAfter(TimeSpan.FromSeconds(5));
                            await VideoStream.WriteFormatAndPacket(stream, outFormat, frame.Data, frame.Bitrate, frame.Timestamp, writeCts.Token).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        if (!slotUsed)
                        {
                            try { inFlightSlots.Release(); } catch (ObjectDisposedException) { }
                        }
                    }
                }

                try { await receiptLoop.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or WebSocketException or InvalidDataException or ObjectDisposedException) { }
            finally
            {
                activeViewerSessions.TryRemove(viewerKey, out _);
                if (currentTier > 0) UpdateTierSubscription(currentTier, 0);
                DecrementViewerAndMaybeScheduleClose();
            }
            return true;
        }

        private void UpdateTierSubscription(int oldTier, int newTier)
        {
            lock (gate)
            {
                if (oldTier == 1 && tier1 is not null) tier1.RemoveViewer();
                if (oldTier == 2 && tier2 is not null) tier2.RemoveViewer();
                if (newTier == 1)
                {
                    tier1 ??= new TranscodeTier(hostId, tierIndex: 1, maxWidth: 1280, maxHeight: 720, targetFps: 30, targetBitrate: 2_000_000, epochBase: 1_000_000, diag, RequestIngestKeyframe);
                    tier1.AddViewer();
                }
                else if (newTier == 2)
                {
                    tier2 ??= new TranscodeTier(hostId, tierIndex: 2, maxWidth: 848, maxHeight: 480, targetFps: 15, targetBitrate: 1_000_000, epochBase: 2_000_000, diag, RequestIngestKeyframe);
                    tier2.AddViewer();
                }
            }
        }

        private (HubFrame? Frame, Task Signal, bool NeedsKeyframe) TryReadNextFrame(int tier, long cursor, bool needRandomAccess, bool requireFreshIdr = false)
        {
            if (tier == 1)
            {
                TranscodeTier? t1;
                lock (gate) t1 = tier1;
                if (t1 is not null) return t1.TryReadNext(cursor, needRandomAccess, requireFreshIdr);
            }
            else if (tier == 2)
            {
                TranscodeTier? t2;
                lock (gate) t2 = tier2;
                if (t2 is not null) return t2.TryReadNext(cursor, needRandomAccess, requireFreshIdr);
            }

            lock (gate)
            {
                var frame = SelectNextFrame(tier0History, tier0Seq, cursor, needRandomAccess, requireFreshIdr, out bool needsKeyframe);
                return (frame, tier0Signal.Task, needsKeyframe);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            DisposeCore();
        }

        private void DisposeCore()
        {
            try { channelCts.Cancel(); } catch { }
            foreach (var entry in activeViewerSessions.Values)
            {
                try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            lock (gate)
            {
                try { ingestCts?.Cancel(); } catch { }
                try { tier1?.Dispose(); } catch { }
                try { tier2?.Dispose(); } catch { }
                tier1 = null;
                tier2 = null;
                tier0History.Clear();
                tier0Signal.TrySetCanceled();
                firstFormatReady.TrySetCanceled();
            }
            try { channelCts.Dispose(); } catch { }
            try { ingestWriteGate.Dispose(); } catch { }
        }
    }

    // Dedicated on-demand GPU transcode tier (NVDEC decode -> NV12 downscale -> NVENC H.264 encode).
    // Lives strictly in RAM/VRAM and tears down automatically when viewerCount hits 0.
    private sealed class TranscodeTier : IDisposable
    {
        private readonly string hostId;
        private readonly int tierIndex, maxWidth, maxHeight, targetFps, targetBitrate;
        private readonly long epochBase;
        private readonly NestDiagnostics diag;
        private readonly Action requestIngestKeyframe;
        private readonly object gate = new();
        private readonly FrameRingBuffer outHistory = new(TranscodeHistoryCapacity);
        private int keyframeRequested;
        private readonly H264RandomAccess outRa = new();
        private readonly BlockingCollection<HubFrame> inputQueue = new(boundedCapacity: 4);
        private readonly CancellationTokenSource cts = new();
        private TaskCompletionSource outSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long outSeq;
        private long tierEpoch;
        private int viewerCount;
        private Thread? worker;
        private int disposed;

        internal TranscodeTier(string hostId, int tierIndex, int maxWidth, int maxHeight, int targetFps, int targetBitrate, long epochBase, NestDiagnostics diag, Action requestIngestKeyframe)
        {
            this.hostId = hostId;
            this.tierIndex = tierIndex;
            this.maxWidth = maxWidth;
            this.maxHeight = maxHeight;
            this.targetFps = targetFps;
            this.targetBitrate = targetBitrate;
            this.epochBase = epochBase;
            this.diag = diag;
            this.requestIngestKeyframe = requestIngestKeyframe;
        }

        internal void AddViewer()
        {
            lock (gate)
            {
                if (disposed != 0) return;
                viewerCount++;
                if (worker is null)
                {
                    worker = new Thread(RunTranscodeLoop)
                    {
                        IsBackground = true,
                        Name = $"BiRD-MediaHub-T{tierIndex}-{hostId[..Math.Min(6, hostId.Length)]}"
                    };
                    worker.Start();
                }
            }
        }

        internal void RemoveViewer()
        {
            lock (gate)
            {
                viewerCount = Math.Max(0, viewerCount - 1);
            }
        }

        internal void Enqueue(HubFrame frame)
        {
            if (Volatile.Read(ref viewerCount) <= 0 || Volatile.Read(ref disposed) != 0) return;
            EnqueueBoundedFrame(inputQueue, frame);
        }

        internal (HubFrame? Frame, Task Signal, bool NeedsKeyframe) TryReadNext(long cursor, bool needRandomAccess, bool requireFreshIdr = false)
        {
            lock (gate)
            {
                var frame = SelectNextFrame(outHistory, outSeq, cursor, needRandomAccess, requireFreshIdr, out bool needsKeyframe);
                if (needsKeyframe) Interlocked.Exchange(ref keyframeRequested, 1);
                return (frame, outSignal.Task, needsKeyframe);
            }
        }

        private void RunTranscodeLoop()
        {
            D3D11Nv12Compositor? gpu = null;
            MediaFoundationVideoCodec? decoder = null;
            MediaFoundationVideoCodec? encoder = null;
            byte[]? scaledNv12 = null;
            long decEpoch = -1;
            int srcW = 0, srcH = 0, dstW = 0, dstH = 0;
            bool srcHevc = false;
            long decSeq = 0, encSeq = 0;
            bool syncedToIdr = false;
            long lastEmitTicks = 0;
            long minIntervalTicks = Stopwatch.Frequency / targetFps;

            void ReleaseCodecs()
            {
                try { decoder?.Dispose(); } catch { }
                decoder = null;
                try { encoder?.Dispose(); } catch { }
                encoder = null;
                try { gpu?.Dispose(); } catch { }
                gpu = null;
                syncedToIdr = false;
            }

            try
            {
                var decoders = VideoCodecSupport.Decoders.GetAwaiter().GetResult();
                var encoders = VideoCodecSupport.Encoders.GetAwaiter().GetResult();

                while (!cts.Token.IsCancellationRequested)
                {
                    if (!inputQueue.TryTake(out var incoming, 1000, cts.Token))
                    {
                        if (Volatile.Read(ref viewerCount) <= 0 && (encoder is not null || decoder is not null || gpu is not null))
                            ReleaseCodecs();
                        continue;
                    }
                    if (Volatile.Read(ref viewerCount) <= 0)
                    {
                        // Release GPU sessions promptly when no viewers are using this tier.
                        if (encoder is not null || decoder is not null || gpu is not null)
                            ReleaseCodecs();
                        continue;
                    }

                    bool epochChanged = incoming.Format.Epoch != decEpoch ||
                        incoming.Format.Width != srcW || incoming.Format.Height != srcH ||
                        incoming.Format.IsHevc != srcHevc;
                    if (epochChanged)
                    {
                        ReleaseCodecs();
                        decEpoch = incoming.Format.Epoch;
                        srcW = incoming.Format.Width;
                        srcH = incoming.Format.Height;
                        srcHevc = incoming.Format.IsHevc;
                    }

                    if (!syncedToIdr)
                    {
                        if (!incoming.RandomAccess)
                        {
                            requestIngestKeyframe();
                            continue;
                        }
                        syncedToIdr = true;
                        decSeq = 0;
                        encSeq = 0;

                        // Compute aspect-preserving 16-aligned target dimensions (never upscale).
                        double scale = Math.Min(1.0, Math.Min((double)maxWidth / srcW, (double)maxHeight / srcH));
                        dstW = Math.Max(96, ((int)Math.Round(srcW * scale) / 16) * 16);
                        dstH = Math.Max(96, ((int)Math.Round(srcH * scale) / 16) * 16);
                        if (dstW > srcW) dstW = (srcW / 16) * 16;
                        if (dstH > srcH) dstH = (srcH / 16) * 16;

                        gpu = D3D11Nv12Compositor.TryCreate(dstW, dstH);
                        encoder = encoders.Open(dstW, dstH, encode: true, hevc: false, targetFps, targetBitrate,
                            allowSoftwareEncoding: true, d3d11Device: gpu?.Device ?? 0);
                        if (gpu is not null && !encoder.AcceptsGpuSurface)
                        {
                            gpu.Dispose();
                            gpu = null;
                        }
                        decoder = decoders.Open(srcW, srcH, encode: false, hevc: incoming.Format.IsHevc, incoming.Format.FrameRate,
                            d3d11Device: gpu?.Device ?? 0);
                        scaledNv12 = gpu is null ? new byte[dstW * dstH * 3 / 2] : null;
                        tierEpoch++;
                        outRa.Reset();
                        diag.Info(NestDiagnostics.CatRelay, "mediahub.transcode.started",
                            $"Media Hub tier {tierIndex} transcoding {srcW}x{srcH} -> {dstW}x{dstH}@{targetFps} ({targetBitrate / 1000} kbps) via {encoder.Backend.Name} (hw={encoder.Backend.Hardware}, zeroCopy={gpu is not null && decoder.CanDecodeToGpuSurface}).",
                            target: hostId);
                    }

                    // Pace tier output (e.g. 15 FPS for Tier 2), always emitting IDRs immediately.
                    // Note: every incoming frame must still be decoded to preserve H.264 DPB references.
                    long now = Stopwatch.GetTimestamp();
                    bool emit = incoming.RandomAccess || lastEmitTicks == 0 || (now - lastEmitTicks) >= (minIntervalTicks * 85 / 100);
                    bool needIdr = emit && (encSeq == 0 || Interlocked.Exchange(ref keyframeRequested, 0) != 0 || (encSeq % (targetFps * 30)) == 0);
                    byte[]? encoded = null;

                    if (gpu is not null && decoder!.CanDecodeToGpuSurface)
                    {
                        bool blitted = false;
                        bool produced = decoder.DecodeToGpuSurface(incoming.Data, ++decSeq, (tex, slice, crop) =>
                        {
                            if (!emit) return;
                            gpu.BlitGpuNv12(tex, slice, crop, new System.Drawing.Rectangle(0, 0, dstW, dstH));
                            blitted = true;
                        });
                        if (!produced || !emit || !blitted) continue;
                        lastEmitTicks = now;
                        if (needIdr) encoder!.TryRequestKeyFrame();
                        gpu.SnapshotForEncode();
                        encoded = encoder!.ConvertGpuTexture(gpu.EncodeTexture, ++encSeq);
                    }
                    else
                    {
                        byte[]? decodedNv12 = decoder!.ConvertFrame(incoming.Data, ++decSeq);
                        if (decodedNv12 is null || !emit) continue;
                        lastEmitTicks = now;
                        if (needIdr) encoder!.TryRequestKeyFrame();
                        if (gpu is not null)
                        {
                            gpu.UploadCpuNv12AndBlit(decodedNv12, srcW, srcH, new System.Drawing.Rectangle(0, 0, dstW, dstH));
                            gpu.SnapshotForEncode();
                            encoded = encoder!.ConvertGpuTexture(gpu.EncodeTexture, ++encSeq);
                        }
                        else
                        {
                            MediaHubProtocol.ScaleNv12(decodedNv12, srcW, srcH, scaledNv12!, dstW, dstH);
                            encoded = encoder!.ConvertFrame(scaledNv12!, ++encSeq);
                        }
                    }
                    if (encoded is null || encoded.Length == 0) continue;

                    var (preparedEncoded, isIdr) = outRa.Prepare(encoded);
                    encoded = preparedEncoded;
                    var outFormat = incoming.Format with
                    {
                        Width = dstW,
                        Height = dstH,
                        FrameRate = targetFps,
                        Epoch = epochBase + tierEpoch,
                        Codec = "h264",
                        Encoder = encoder.Backend,
                        ExtendedBandwidth = true
                    };

                    lock (gate)
                    {
                        long seq = ++outSeq;
                        var hubOut = new HubFrame(outFormat, encoded, targetBitrate, incoming.Timestamp, isIdr, seq);
                        outHistory.Enqueue(hubOut);
                        outSignal.TrySetResult();
                        outSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                diag.Warn(NestDiagnostics.CatRelay, "mediahub.transcode.error",
                    $"Media Hub tier {tierIndex} transcode stopped: {ex.GetType().Name}: {ex.Message}",
                    target: hostId);
            }
            finally
            {
                ReleaseCodecs();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { cts.Cancel(); } catch { }
            try { inputQueue.CompleteAdding(); } catch { }
            try { worker?.Join(TimeSpan.FromSeconds(2)); } catch { }
            lock (gate)
            {
                outHistory.Clear();
                outSignal.TrySetCanceled();
            }
            inputQueue.Dispose();
            cts.Dispose();
        }
    }
}
