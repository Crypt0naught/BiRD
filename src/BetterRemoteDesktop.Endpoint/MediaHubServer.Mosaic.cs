using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Net.WebSockets;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal delegate bool AuthorizeMosaicSlot(string hostId, string key, out Guid? seedGrant);

internal sealed partial class MediaHubServer
{
    internal async Task HandleMosaicAsync(
        HttpContext context,
        string sourceIp,
        AuthorizeMosaicSlot authorizeSlot,
        Guid? primarySeedGrant,
        CancellationToken stop)
    {
        if (!isEnabled() || Volatile.Read(ref disposed) != 0)
        {
            context.Response.StatusCode = 403;
            return;
        }
        if (!mosaicSlots.Wait(0))
        {
            context.Response.StatusCode = 503;
            return;
        }
        try
        {
            using var ws = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            using var stream = new WebSocketStream(ws);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stop);

            MosaicRequest req;
            long reqReceivedTicks;
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(5));
                req = await Wire.Read<MosaicRequest>(stream, 16384, handshake.Token).ConfigureAwait(false);
                reqReceivedTicks = AudioStream.ClockNow;
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException or InvalidDataException or JsonException or ObjectDisposedException)
            {
                return;
            }

            if (req.Layout is not (4 or 9) || req.Slots is null || req.Slots.Length < 2 || req.Slots.Length > req.Layout)
            {
                await TryWriteMosaicErrorAsync(stream, "Invalid mosaic layout or slot count.", lifetime.Token).ConfigureAwait(false);
                return;
            }

            var grants = new HashSet<Guid>();
            if (primarySeedGrant is { } pg) grants.Add(pg);
            var authorizedHostIds = new string[req.Slots.Length];
            for (int i = 0; i < req.Slots.Length; i++)
            {
                var slot = req.Slots[i];
                if (slot is null || string.IsNullOrWhiteSpace(slot.HostId) || string.IsNullOrWhiteSpace(slot.Key) ||
                    !authorizeSlot(slot.HostId, slot.Key, out Guid? slotGrant))
                {
                    await TryWriteMosaicErrorAsync(stream, "Unauthorized mosaic slot.", lifetime.Token).ConfigureAwait(false);
                    return;
                }
                authorizedHostIds[i] = slot.HostId;
                if (slotGrant is { } sg) grants.Add(sg);
            }

            int cols = req.Layout == 9 ? 3 : 2;
            int reqW = req.Width > 0 ? req.Width : 1920;
            int reqH = req.Height > 0 ? req.Height : 1080;
            int alignW = cols * 16; // 32 for 2x2, 48 for 3x3 (guarantees 16-aligned width & even cell width)
            int alignH = cols * 2;  // 4 for 2x2, 6 for 3x3 (guarantees even cell height; 1080 is exact for both!)
            int canvasW = Math.Clamp((reqW / alignW) * alignW, 640, 1920);
            int canvasH = Math.Clamp((reqH / alignH) * alignH, 360, 1080);
            if (reqW == 1920 && reqH == 1080) { canvasW = 1920; canvasH = 1080; }
            int fps = Math.Clamp(req.Fps > 0 ? req.Fps : (req.Layout == 9 ? 20 : 30), 10, 30);
            int bitrate = Math.Clamp(req.Bitrate > 0 ? req.Bitrate : (req.Layout == 9 ? 5_000_000 : 6_000_000), 1_000_000, 10_000_000);

            D3D11Nv12Compositor? gpu = null;
            MediaFoundationVideoCodec? encoder = null;
            try
            {
                gpu = D3D11Nv12Compositor.TryCreate(canvasW, canvasH);
                var encoders = await VideoCodecSupport.Encoders.WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token).ConfigureAwait(false);
                encoder = encoders.Open(canvasW, canvasH, encode: true, hevc: false, fps, bitrate,
                    allowSoftwareEncoding: true, d3d11Device: gpu?.Device ?? 0);
                if (gpu is not null && !encoder.AcceptsGpuSurface)
                {
                    gpu.Dispose();
                    gpu = null;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                try { encoder?.Dispose(); } catch { }
                try { gpu?.Dispose(); } catch { }
                diag.Warn(NestDiagnostics.CatRelay, "mediahub.mosaic.encoder_failed",
                    $"Could not open Media Hub mosaic encoder ({canvasW}x{canvasH}@{fps}): {ex.Message}", sourceIp: sourceIp);
                await TryWriteMosaicErrorAsync(stream, "Media Hub mosaic encoder unavailable.", lifetime.Token).ConfigureAwait(false);
                return;
            }

            Guid mosaicId = Guid.NewGuid();
            using var session = new MosaicSession(
                this, req.Layout, cols, canvasW, canvasH, fps, bitrate,
                authorizedHostIds, grants, gpu, encoder, sourceIp, reqReceivedTicks, diag, lifetime.Token);
            activeMosaics[mosaicId] = session;
            try
            {
                await session.RunAsync(stream).ConfigureAwait(false);
            }
            finally
            {
                activeMosaics.TryRemove(KeyValuePair.Create(mosaicId, session));
            }
        }
        finally
        {
            try { mosaicSlots.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private static async Task TryWriteMosaicErrorAsync(WebSocketStream stream, string error, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await Wire.Write(stream, new MosaicHelloReply(false, Error: error), cts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private static Task StartReceiptReaderLoop(WebSocketStream stream, CancellationTokenSource cts, Action<long, int> onReceipt) =>
        Task.Run(async () =>
        {
            try
            {
                bool checkedZeroAck = false;
                byte[] rawAck = new byte[8];
                for (long expected = 1; !cts.Token.IsCancellationRequested;)
                {
                    long received;
                    int skipped;
                    if (!checkedZeroAck)
                    {
                        checkedZeroAck = true;
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(12));
                        await stream.ReadExactlyAsync(rawAck, deadline.Token).ConfigureAwait(false);
                        long value = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(rawAck);
                        if (value == 0) continue; // Standard BiRD initial ready ack before frame 1.
                        if (value < 0 || (value & VideoStream.ReceiptSequenceMask) != expected)
                            throw new InvalidDataException("Out-of-order video frame receipt.");
                        received = Stopwatch.GetTimestamp();
                        skipped = (int)(value >> VideoStream.ReceiptSequenceBits);
                    }
                    else
                    {
                        (received, skipped) = await VideoStream.ReadFrameReceipt(
                            stream, expected, cts.Token, TimeSpan.FromSeconds(12), frameFeedback: true).ConfigureAwait(false);
                    }
                    expected++;
                    onReceipt(received, skipped);
                }
            }
            catch { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
        }, CancellationToken.None);

    private static void EnqueueBoundedFrame(BlockingCollection<HubFrame> queue, HubFrame frame)
    {
        // Non-blocking enqueue: if the GPU worker is busy, drop stale queued frames when a random-access IDR arrives.
        try
        {
            if (!queue.TryAdd(frame) && frame.RandomAccess)
            {
                while (queue.TryTake(out _)) { }
                queue.TryAdd(frame);
            }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    // Volatile RAM/VRAM multi-view GPU mosaic compositor (2x2 or 3x3 -> single 1920x1080 H.264 stream).
    // Never writes frames to disk and exposes zero screenshot/recording endpoints.
    private sealed class MosaicSession : IDisposable
    {
        private readonly int layout, cols, canvasW, canvasH, cellW, cellH, targetFps, baseBitrate;
        private readonly HashSet<Guid> seedGrants;
        private readonly D3D11Nv12Compositor? gpu;
        private readonly MediaFoundationVideoCodec encoder;
        private readonly string sourceIp;
        private readonly long reqReceivedTicks;
        private readonly NestDiagnostics diag;
        private readonly CancellationTokenSource cts;
        private readonly MosaicTile[] tiles;
        private readonly SemaphoreSlim tileSignal = new(0, 1);
        private int disposed;

        internal MosaicSession(
            MediaHubServer owner,
            int layout,
            int cols,
            int canvasW,
            int canvasH,
            int targetFps,
            int baseBitrate,
            string[] hostIds,
            HashSet<Guid> seedGrants,
            D3D11Nv12Compositor? gpu,
            MediaFoundationVideoCodec encoder,
            string sourceIp,
            long reqReceivedTicks,
            NestDiagnostics diag,
            CancellationToken stop)
        {
            this.layout = layout;
            this.cols = cols;
            this.canvasW = canvasW;
            this.canvasH = canvasH;
            cellW = (canvasW / cols) & ~1;
            cellH = (canvasH / cols) & ~1;
            this.targetFps = targetFps;
            this.baseBitrate = baseBitrate;
            this.seedGrants = seedGrants;
            this.gpu = gpu;
            this.encoder = encoder;
            this.sourceIp = sourceIp;
            this.reqReceivedTicks = reqReceivedTicks;
            this.diag = diag;
            cts = CancellationTokenSource.CreateLinkedTokenSource(stop);

            tiles = new MosaicTile[hostIds.Length];
            for (int i = 0; i < hostIds.Length; i++)
                tiles[i] = new MosaicTile(owner, hostIds[i], i, cols, cellW, cellH, gpu, SignalTileChanged, cts.Token);
        }

        private void SignalTileChanged()
        {
            if (Volatile.Read(ref disposed) != 0) return;
            try
            {
                if (tileSignal.CurrentCount == 0) tileSignal.Release();
            }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        internal void RevokeHost(string hostId)
        {
            foreach (var tile in tiles)
                if (string.Equals(tile.HostId, hostId, StringComparison.Ordinal))
                    tile.RevokeAndBlank();
        }

        internal void RevokeUnpermittedHosts(Func<string, bool> isPermitted)
        {
            foreach (var tile in tiles)
                if (!isPermitted(tile.HostId))
                    tile.RevokeAndBlank();
        }

        internal void DisconnectGrants(HashSet<Guid> revoked)
        {
            foreach (var grant in seedGrants)
            {
                if (revoked.Contains(grant))
                {
                    CancelAndDispose();
                    return;
                }
            }
        }

        internal void CancelAndDispose()
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        internal async Task RunAsync(WebSocketStream stream)
        {
            var initialFormat = new VideoFormat(canvasW, canvasH, canvasW, canvasH, 0, 0)
            {
                FocusVideo = true,
                FrameRate = targetFps,
                Epoch = 1,
                FrameId = 0,
                Codec = "h264",
                Encoder = encoder.Backend,
                Timed = true,
                FrameFeedback = true,
                ExtendedBandwidth = true
            };

            try
            {
                using (var replyCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    replyCts.CancelAfter(TimeSpan.FromSeconds(5));
                    await Wire.Write(stream, new MosaicHelloReply(
                        Ok: true,
                        Format: initialFormat,
                        ReceivedTicks: reqReceivedTicks,
                        SentTicks: AudioStream.ClockNow,
                        PipelineLatencyMs: 20), replyCts.Token).ConfigureAwait(false);
                }

                diag.Info(NestDiagnostics.CatRelay, "mediahub.mosaic.started",
                    $"Nest GPU Media Hub mosaic ({layout}-up {canvasW}x{canvasH}@{targetFps}, {baseBitrate / 1000} kbps, {tiles.Length} tiles) started via {encoder.Backend.Name} (hw={encoder.Backend.Hardware}, zeroCopy={gpu is not null}).",
                    sourceIp: sourceIp);

                foreach (var tile in tiles)
                    tile.Start();

                // Concurrent 8-byte receipt reader (accepts optional leading 0L ready ack, 10 in-flight slots).
                var pendingSent = new ConcurrentQueue<long>();
                using var inFlightSlots = new SemaphoreSlim(10, 10);
                var health = new VideoPresentationHealth();
                int consecutiveSlow = 0;
                long initialGraceUntil = Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency;
                Task receiptLoop = StartReceiptReaderLoop(stream, cts, (received, skipped) =>
                {
                    if (pendingSent.TryDequeue(out long sentAt))
                    {
                        try { inFlightSlots.Release(); } catch (ObjectDisposedException) { }
                        if (received >= initialGraceUntil)
                        {
                            double rttMs = Stopwatch.GetElapsedTime(sentAt, received).TotalMilliseconds;
                            if (rttMs > 450) Interlocked.Increment(ref consecutiveSlow);
                            else Interlocked.Exchange(ref consecutiveSlow, 0);
                        }
                    }
                    health.Observe(received, skipped);
                });

                byte[]? canvas = null;
                if (gpu is null)
                {
                    canvas = new byte[canvasW * canvasH * 3 / 2];
                    MediaHubProtocol.FillNv12Rect(canvas, canvasW, canvasH, 0, 0, canvasW, canvasH);
                }

                using var highRes = HighResolutionTimer.Start();
                long[] lastBlittedVersion = new long[tiles.Length];
                Rectangle[] dirtyRects = new Rectangle[tiles.Length];
                var outRa = new H264RandomAccess();
                long frameSeq = 0;
                long tickInterval = Stopwatch.Frequency / targetFps;
                long nextTickAt = Stopwatch.GetTimestamp();
                long lastSentTicks = 0;
                int stillnessRefinements = 0;
                int currentBitrate = baseBitrate;
                long bitrateStepLockUntil = 0;

                // Brief startup wait (up to 150 ms) so already-streaming ingests populate frame 1.
                try { await tileSignal.WaitAsync(150, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) { throw; }

                while (!cts.Token.IsCancellationRequested)
                {
                    long now = Stopwatch.GetTimestamp();
                    if (now < nextTickAt)
                    {
                        int waitMs = Math.Clamp((int)Math.Ceiling(Stopwatch.GetElapsedTime(now, nextTickAt).TotalMilliseconds), 1, 50);
                        await Task.Delay(waitMs, cts.Token).ConfigureAwait(false);
                        now = Stopwatch.GetTimestamp();
                    }
                    nextTickAt = Math.Max(now + tickInterval, nextTickAt + tickInterval);

                    // Copy only tiles whose front buffer changed since last composite tick (in GPU zero-copy mode tiles blit directly to VRAM).
                    int dirtyCount = 0;
                    for (int i = 0; i < tiles.Length; i++)
                    {
                        if (tiles[i].TryCollectChanged(lastBlittedVersion[i], canvas, canvasW, canvasH, out long newVer, out Rectangle cellRect))
                        {
                            lastBlittedVersion[i] = newVer;
                            dirtyRects[dirtyCount++] = cellRect;
                        }
                    }

                    bool anyChanged = dirtyCount > 0;
                    bool needIdr = frameSeq == 0;
                    bool isStillnessPass = false;
                    bool isHeartbeat = false;
                    double sinceLastMs = lastSentTicks == 0 ? 10_000 : Stopwatch.GetElapsedTime(lastSentTicks, now).TotalMilliseconds;

                    if (anyChanged)
                    {
                        stillnessRefinements = 2;
                    }
                    else if (!needIdr)
                    {
                        if (stillnessRefinements > 0 && sinceLastMs >= 115)
                        {
                            isStillnessPass = true;
                            stillnessRefinements--;
                        }
                        else if (sinceLastMs >= 1800)
                        {
                            isHeartbeat = true;
                        }
                        else
                        {
                            int sleepMs = stillnessRefinements > 0
                                ? Math.Clamp((int)Math.Ceiling(120 - sinceLastMs), 10, 60)
                                : 40;
                            try { await tileSignal.WaitAsync(sleepMs, cts.Token).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) { break; }
                            continue;
                        }
                    }

                    // Isolated dynamic mosaic bitrate adaptation (never affects underlying Hosts).
                    if (now >= bitrateStepLockUntil && now >= initialGraceUntil)
                    {
                        int slow = Volatile.Read(ref consecutiveSlow);
                        int fb = health.FallbackLevel;
                        int desiredBitrate = currentBitrate;
                        if (slow >= 8 || fb >= 1)
                        {
                            desiredBitrate = Math.Max(1_500_000, (currentBitrate * 2) / 3);
                            bitrateStepLockUntil = now + 15 * Stopwatch.Frequency;
                            Interlocked.Exchange(ref consecutiveSlow, 0);
                        }
                        else if (currentBitrate < baseBitrate && slow == 0 && fb == 0)
                        {
                            desiredBitrate = Math.Min(baseBitrate, currentBitrate + 1_000_000);
                            bitrateStepLockUntil = now + 15 * Stopwatch.Frequency;
                        }
                        if (desiredBitrate != currentBitrate)
                        {
                            currentBitrate = desiredBitrate;
                            try { encoder.SetBitrate(currentBitrate); } catch { }
                        }
                    }

                    await inFlightSlots.WaitAsync(cts.Token).ConfigureAwait(false);
                    bool slotUsed = false;
                    try
                    {
                        if (needIdr) encoder.TryRequestKeyFrame();
                        // Pass dirty-rect hints only on sparse changed P-frames (never on IDR or stillness crisp-up).
                        ReadOnlySpan<Rectangle> hints = (anyChanged && !needIdr && !isStillnessPass && !isHeartbeat && dirtyCount < layout)
                            ? dirtyRects.AsSpan(0, dirtyCount)
                            : default;
                        byte[]? encoded;
                        if (gpu is not null)
                        {
                            gpu.SnapshotForEncode();
                            encoded = encoder.ConvertGpuTexture(gpu.EncodeTexture, ++frameSeq, hints);
                        }
                        else
                        {
                            encoded = encoder.ConvertFrame(canvas!, ++frameSeq, hints);
                        }
                        if (encoded is null || encoded.Length == 0) continue;

                        var (prepared, _) = outRa.Prepare(encoded);
                        long sentStopwatch = Stopwatch.GetTimestamp();
                        long frameTimestamp = AudioStream.ClockNow;
                        lastSentTicks = sentStopwatch;

                        var outFormat = initialFormat with { FrameId = frameSeq };
                        pendingSent.Enqueue(sentStopwatch);
                        slotUsed = true;
                        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                        writeCts.CancelAfter(TimeSpan.FromSeconds(5));
                        await VideoStream.WriteFormatAndPacket(stream, outFormat, prepared, currentBitrate, frameTimestamp, writeCts.Token).ConfigureAwait(false);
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
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or WebSocketException or InvalidDataException or ObjectDisposedException) { }
            finally
            {
                diag.Info(NestDiagnostics.CatRelay, "mediahub.mosaic.stopped",
                    $"Nest GPU Media Hub mosaic ({layout}-up) stopped.", sourceIp: sourceIp);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { cts.Cancel(); } catch { }
            foreach (var tile in tiles)
                try { tile.Dispose(); } catch { }
            try { encoder.Dispose(); } catch { }
            try { gpu?.Dispose(); } catch { }
            try { tileSignal.Dispose(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    private sealed class MosaicTile : IDisposable
    {
        private readonly MediaHubServer owner;
        private readonly int slotIndex, cellX, cellY, cellW, cellH;
        private readonly Rectangle cellRect;
        private readonly D3D11Nv12Compositor? gpu;
        private readonly Action onChanged;
        private readonly CancellationToken stop;
        private readonly Guid subscriberId = Guid.NewGuid();
        private readonly object bufGate = new();
        private readonly BlockingCollection<HubFrame> queue = new(boundedCapacity: 2);
        private byte[]? frontBuf;
        private byte[]? backBuf;
        private long version;
        private int revoked;
        private int disposed;
        private MediaHubChannel? attachedChannel;
        private Thread? worker;

        internal string HostId { get; }

        internal MosaicTile(MediaHubServer owner, string hostId, int slotIndex, int cols, int cellW, int cellH,
            D3D11Nv12Compositor? gpu, Action onChanged, CancellationToken stop)
        {
            this.owner = owner;
            HostId = hostId;
            this.slotIndex = slotIndex;
            this.cellW = cellW;
            this.cellH = cellH;
            cellX = (slotIndex % cols) * cellW;
            cellY = (slotIndex / cols) * cellH;
            cellRect = new Rectangle(cellX, cellY, cellW, cellH);
            this.gpu = gpu;
            this.onChanged = onChanged;
            this.stop = stop;
            if (gpu is null)
            {
                int bytes = cellW * cellH * 3 / 2;
                frontBuf = new byte[bytes];
                backBuf = new byte[bytes];
                MediaHubProtocol.FillNv12Rect(frontBuf, cellW, cellH, 0, 0, cellW, cellH);
                MediaHubProtocol.FillNv12Rect(backBuf, cellW, cellH, 0, 0, cellW, cellH);
            }
        }

        internal void Start()
        {
            worker = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = $"BiRD-MosaicTile-{slotIndex}-{HostId[..Math.Min(6, HostId.Length)]}"
            };
            worker.Start();
        }

        internal void RevokeAndBlank()
        {
            if (Interlocked.Exchange(ref revoked, 1) != 0) return;
            DetachChannel();
            if (gpu is not null)
            {
                gpu.ClearRect(cellRect);
                Interlocked.Increment(ref version);
            }
            else
            {
                lock (bufGate)
                {
                    MediaHubProtocol.FillNv12Rect(frontBuf!, cellW, cellH, 0, 0, cellW, cellH);
                    version++;
                }
            }
            onChanged();
        }

        internal bool TryCollectChanged(long lastVersion, Span<byte> canvas, int canvasW, int canvasH, out long newVersion, out Rectangle rect)
        {
            rect = cellRect;
            if (gpu is not null)
            {
                long v = Volatile.Read(ref version);
                newVersion = v;
                return v != lastVersion;
            }
            lock (bufGate)
            {
                if (version == lastVersion)
                {
                    newVersion = lastVersion;
                    return false;
                }
                MediaHubProtocol.CopyNv12TileIntoCanvas(frontBuf!, cellW, cellH, canvas, canvasW, canvasH, cellX, cellY);
                newVersion = version;
                return true;
            }
        }

        private void EnqueueFrame(HubFrame frame)
        {
            if (Volatile.Read(ref revoked) != 0 || Volatile.Read(ref disposed) != 0) return;
            EnqueueBoundedFrame(queue, frame);
        }

        private void EnsureAttached()
        {
            if (Volatile.Read(ref revoked) != 0 || Volatile.Read(ref disposed) != 0) return;
            var current = Volatile.Read(ref attachedChannel);
            if (current is not null && !current.IsDisposed) return;

            DetachChannel();
            for (int attempt = 0; attempt < 3 && !stop.IsCancellationRequested && Volatile.Read(ref revoked) == 0; attempt++)
            {
                var channel = owner.GetOrCreateChannel(HostId);
                if (channel.TryAttachInternalSubscriber(subscriberId, EnqueueFrame))
                {
                    Volatile.Write(ref attachedChannel, channel);
                    return;
                }
            }
        }

        private void DetachChannel()
        {
            var prev = Interlocked.Exchange(ref attachedChannel, null);
            if (prev is not null)
            {
                try { prev.DetachInternalSubscriber(subscriberId); } catch { }
            }
        }

        private void RunLoop()
        {
            MediaFoundationVideoCodec? decoder = null;
            long decEpoch = -1;
            int srcW = 0, srcH = 0;
            bool srcHevc = false;
            int lastFitX = -1, lastFitY = -1, lastFitW = -1, lastFitH = -1;
            int clearMarginsRemaining = 0;
            long decSeq = 0;
            bool syncedToIdr = false;

            try
            {
                var decoders = VideoCodecSupport.Decoders.GetAwaiter().GetResult();
                EnsureAttached();

                while (!stop.IsCancellationRequested && Volatile.Read(ref revoked) == 0)
                {
                    EnsureAttached();
                    if (!queue.TryTake(out var incoming, 250, stop))
                        continue;
                    if (Volatile.Read(ref revoked) != 0) break;

                    bool epochChanged = incoming.Format.Epoch != decEpoch ||
                        incoming.Format.Width != srcW || incoming.Format.Height != srcH ||
                        incoming.Format.IsHevc != srcHevc;
                    if (epochChanged)
                    {
                        decoder?.Dispose();
                        decoder = null;
                        decEpoch = incoming.Format.Epoch;
                        srcW = incoming.Format.Width;
                        srcH = incoming.Format.Height;
                        srcHevc = incoming.Format.IsHevc;
                        syncedToIdr = false;
                    }

                    if (!syncedToIdr)
                    {
                        if (!incoming.RandomAccess)
                        {
                            Volatile.Read(ref attachedChannel)?.RequestIngestKeyframe();
                            continue;
                        }
                        syncedToIdr = true;
                        decSeq = 0;
                        decoder = decoders.Open(srcW, srcH, encode: false, hevc: srcHevc, incoming.Format.FrameRate,
                            d3d11Device: gpu?.Device ?? 0);
                    }

                    var (offX, offY, fitW, fitH) = MediaHubProtocol.FitAspectEven(srcW, srcH, cellW, cellH);
                    bool fitChanged = offX != lastFitX || offY != lastFitY || fitW != lastFitW || fitH != lastFitH;
                    if (fitChanged)
                    {
                        clearMarginsRemaining = 2;
                        lastFitX = offX; lastFitY = offY; lastFitW = fitW; lastFitH = fitH;
                    }

                    if (gpu is not null)
                    {
                        var dstRect = new Rectangle(cellX + offX, cellY + offY, fitW, fitH);
                        Rectangle? clearCell = clearMarginsRemaining > 0 ? cellRect : null;
                        if (decoder!.CanDecodeToGpuSurface)
                        {
                            bool blitted = false;
                            bool produced = decoder.DecodeToGpuSurface(incoming.Data, ++decSeq, (tex, slice, crop) =>
                            {
                                if (Volatile.Read(ref revoked) != 0) return;
                                gpu.BlitGpuNv12(tex, slice, crop, dstRect, clearCell);
                                blitted = true;
                            });
                            if (!produced || !blitted) continue;
                        }
                        else
                        {
                            byte[]? decodedNv12 = decoder.ConvertFrame(incoming.Data, ++decSeq);
                            if (decodedNv12 is null || decodedNv12.Length < srcW * srcH * 3 / 2) continue;
                            if (Volatile.Read(ref revoked) != 0) break;
                            gpu.UploadCpuNv12AndBlit(decodedNv12, srcW, srcH, dstRect, clearCell);
                        }
                        if (clearMarginsRemaining > 0) clearMarginsRemaining--;
                        if (Volatile.Read(ref revoked) != 0) break;
                        Interlocked.Increment(ref version);
                        onChanged();
                        continue;
                    }

                    byte[]? cpuNv12 = decoder!.ConvertFrame(incoming.Data, ++decSeq);
                    if (cpuNv12 is null || cpuNv12.Length < srcW * srcH * 3 / 2) continue;

                    if (clearMarginsRemaining > 0)
                    {
                        MediaHubProtocol.FillNv12Rect(backBuf!, cellW, cellH, 0, 0, cellW, cellH);
                        clearMarginsRemaining--;
                    }
                    MediaHubProtocol.ScaleNv12IntoRect(cpuNv12, srcW, srcH, backBuf!, cellW, cellH, offX, offY, fitW, fitH);

                    lock (bufGate)
                    {
                        if (Volatile.Read(ref revoked) != 0) break;
                        (frontBuf, backBuf) = (backBuf, frontBuf);
                        version++;
                    }
                    onChanged();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (Volatile.Read(ref disposed) == 0 && !stop.IsCancellationRequested)
            {
                owner.diag.Warn(NestDiagnostics.CatRelay, "mediahub.mosaic.tile_error",
                    $"Media Hub mosaic tile '{HostId}' stopped ({ex.GetType().Name}: {ex.Message}).", target: HostId);
            }
            finally
            {
                DetachChannel();
                try { decoder?.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            DetachChannel();
            try { queue.CompleteAdding(); } catch { }
            try { worker?.Join(1500); } catch { }
            try { queue.Dispose(); } catch { }
        }
    }
}
