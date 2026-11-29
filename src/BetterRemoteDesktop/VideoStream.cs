using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

internal readonly record struct VideoBackend(string Name, bool Hardware)
{
    public override string ToString() => $"{Name} ({(Hardware ? "hardware" : "software")})";
}

internal sealed record VideoFormat(int Width, int Height, int SourceWidth, int SourceHeight, int OriginX, int OriginY)
{
    public bool FocusVideo { get; init; }
    public bool Focused { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long PictureZoomRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long DesktopGeneration { get; init; }
    public long Epoch { get; init; }
    public long FrameId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ObservationKeyframe { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? LiveSnapshotId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TypingPreview { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TypingFocusId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TypingCaretBounds? Caret { get; init; }
    public string? Monitor { get; init; }
    public RemoteMonitor[]? Monitors { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Codec { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VideoBackend? Encoder { get; init; }
    public int FrameRate { get; init; } = MediaFoundationVideoCodec.FramesPerSecond;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Timed { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExtendedBandwidth { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FrameFeedback { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RegionBatch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RegionReset { get; init; }
    internal const int StandardWidth = 960, StandardHeight = 720;
    internal const int RelayDetailWidth = 1600;
    internal const int RelayFrameRate = 30;
    internal const int DetailWidth = 1920, DetailHeight = 1088;
    internal bool IsHevc => Codec == VideoCodecSupport.HevcId;
    internal string CodecLabel => RegionBatch ? "Desktop regions" : IsHevc ? "H.265" : "H.264";
    internal Rectangle SourceBounds => new(OriginX, OriginY, SourceWidth, SourceHeight);

    public void Validate()
    {
        if (RegionReset && !RegionBatch || RegionBatch && (!FocusVideo || Focused || IsHevc || !DesktopRegions.Fits(Width, Height)))
            throw new InvalidDataException("Invalid desktop region metadata.");
        if (PictureZoomRevision < 0 || PictureZoomRevision > 0 && (!FocusVideo || !Focused || TypingPreview))
            throw new InvalidDataException("Invalid shared picture zoom.");
        if (TypingFocusId is not null && (!TypingPreview || !FocusVideo || !Focused ||
            TypingFocusId.Length != 36 || !Guid.TryParseExact(TypingFocusId, "D", out _)))
            throw new InvalidDataException("Invalid shared typing-focus scope.");
        if (FrameRate is not (MediaFoundationVideoCodec.FramesPerSecond or RelayFrameRate or 60))
            throw new InvalidDataException("Unknown video cadence.");
        if (Codec is not (null or "h264" or VideoCodecSupport.HevcId))
            throw new InvalidDataException("Unknown video codec.");
        if (Encoder is { } backend && (backend.Name is not { Length: > 0 and <= 128 } || backend.Name.Any(char.IsControl)))
            throw new InvalidDataException("Invalid video encoder description.");
        bool exactNative = !RegionBatch && Width == SourceWidth && Height == SourceHeight && Width % 2 == 0 && Height % 2 == 0;
        if (Width is < 48 or > DetailWidth || Height is < 48 or > DetailHeight ||
            (!exactNative && (Width % 16 != 0 || Height % 16 != 0)) ||
            SourceWidth < Width || SourceHeight < Height || (long)SourceWidth * SourceHeight > DisplayLayout.MaxPixels ||
            (long)OriginX + SourceWidth > int.MaxValue || (long)OriginY + SourceHeight > int.MaxValue)
            throw new InvalidDataException("Invalid video stream dimensions.");
        if (Monitors is { } monitors && (monitors.Length is < 1 or > 64 || monitors.Any(m => m is null ||
            string.IsNullOrEmpty(m.Id) || m.Id == DisplayLayout.All || m.Bounds.Width <= 0 || m.Bounds.Height <= 0 ||
            (long)m.Bounds.X + m.Bounds.Width > int.MaxValue || (long)m.Bounds.Y + m.Bounds.Height > int.MaxValue) ||
            monitors.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != monitors.Length ||
            (Monitor != DisplayLayout.All && !monitors.Any(m => m.Id == Monitor)) ||
            (Monitor == DisplayLayout.All && !DisplayLayout.CanCapture(DisplayLayout.AllBounds(monitors))) ||
            (!Focused && new DisplayLayout(monitors, Monitor).Bounds != SourceBounds) ||
            (Focused && (!FocusVideo || !DisplayLayout.AllBounds(monitors).Contains(SourceBounds)))))
            throw new InvalidDataException("Invalid video monitor layout.");
    }
}

internal readonly record struct DecodedFrame(byte[] Pixels, long Sequence, int Bitrate, int EncodedBytes, long Timestamp)
{
    internal VideoBackend Decoder { get; init; }
    internal VideoFormat? Format { get; init; }
}

internal static class VideoStream
{
    internal const string Operation = "h264-stream-v1";
    internal const string Busy = "All viewer slots are in use.";
    internal static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(8);

    internal static async Task Play(Remote remote, VideoFormat format, Action<DecodedFrame> present, CancellationToken stop)
    {
        using var playback = CancellationTokenSource.CreateLinkedTokenSource(stop);
        await using var frames = Frames(remote, format, playback.Token).GetAsyncEnumerator();
        if (!await frames.MoveNextAsync()) return;
        await PresentLatest(frames, present, remote, playback);
    }

    internal static async Task PresentLatest(IAsyncEnumerator<DecodedFrame> frames, Action<DecodedFrame> present,
        Remote remote, CancellationTokenSource playback)
    {
        var clock = remote.VideoPlayoutClock;
        if (clock is null) present(frames.Current);
        Task refresh = clock is null ? Task.CompletedTask : remote.RefreshPlayoutClock(clock, audio: false, playback.Token);
        try { await PresentQueue(frames, present, remote.SkipVideoFrame, playback, clock); }
        finally { playback.Cancel(); await refresh; }
    }

    internal static async Task PresentQueue(IAsyncEnumerator<DecodedFrame> frames, Action<DecodedFrame> present,
        Action skipped, CancellationTokenSource playback, AudioPlayout.Clock? clock)
    {
        // Request 1 ms Windows timer resolution during timed playout so Task.Delay
        // does not overshoot by 15.6 ms and falsely skip frames on 30/60 FPS streams.
        using var highResTimer = HighResolutionTimer.Start(clock is not null);
        // Decoder output is reused by Media Foundation. A queued picture owns its own buffer.
        var pool = ArrayPool<byte>.Shared;
        // 400 ms at 60 FPS is 24 frames, leaving room for short arrival bursts.
        var pending = Channel.CreateBounded<DecodedFrame>(new BoundedChannelOptions(clock is null ? 1 : 32)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleWriter = true, SingleReader = true
        }, dropped => { pool.Return(dropped.Pixels); skipped(); });
        {
            var decode = Task.Run(async () =>
            {
                try
                {
                    bool available = clock is not null || await frames.MoveNextAsync();
                    while (available)
                    {
                        var frame = frames.Current;
                        var pixels = pool.Rent(frame.Pixels.Length);
                        bool handedOff = false;
                        try
                        {
                            frame.Pixels.CopyTo(pixels, 0);
                            handedOff = pending.Writer.TryWrite(frame with { Pixels = pixels });
                        }
                        finally { if (!handedOff) pool.Return(pixels); }
                        available = await frames.MoveNextAsync();
                    }
                    pending.Writer.Complete();
                }
                catch (Exception ex) { pending.Writer.TryComplete(ex); }
            });
            try
            {
                while (await pending.Reader.WaitToReadAsync(playback.Token))
                    if (pending.Reader.TryRead(out var frame))
                        try
                        {
                            playback.Token.ThrowIfCancellationRequested();
                            if (clock is not null && !await OnTime(frame)) { skipped(); continue; }
                            present(frame);
                        }
                        finally { pool.Return(frame.Pixels); }
            }
            finally
            {
                try { playback.Cancel(); } catch (ObjectDisposedException) { }
                try { await decode; }
                finally { while (pending.Reader.TryRead(out var frame)) pool.Return(frame.Pixels); }
            }
        }

        async Task<bool> OnTime(DecodedFrame frame)
        {
            while (true)
            {
                long now = AudioStream.ClockNow;
                long remaining = VideoPlayout.TimeUntil(clock!, frame.Timestamp, now);
                long newer = pending.Reader.TryPeek(out var queued)
                    ? VideoPlayout.TimeUntil(clock!, queued.Timestamp, now) : long.MaxValue;
                var action = VideoPlayout.Decide(remaining, newer);
                if (action != VideoPlayout.Action.Wait) return action == VideoPlayout.Action.Present;
                // Trim 1.5 ms from multi-millisecond waits so Windows Task.Delay wakeup jitter does not
                // overshoot the target playout timestamp and slip a 60 Hz monitor refresh boundary.
                long sleepTicks = remaining >= 3 * TimeSpan.TicksPerMillisecond
                    ? remaining - 15_000
                    : TimeSpan.TicksPerMillisecond;
                await Task.Delay(TimeSpan.FromTicks(sleepTicks), playback.Token);
            }
        }
    }

    internal static async IAsyncEnumerable<DecodedFrame> Frames(Remote remote, VideoFormat format,
        [EnumeratorCancellation] CancellationToken stop, Action<LiveDesktopSnapshot>? snapshot = null,
        Func<long, CancellationToken, Task>? acknowledge = null)
    {
        acknowledge ??= remote.AcknowledgeVideo;
        if (format.FocusVideo)
        { await foreach (var frame in FocusVideo.Frames(remote, stop, snapshot, acknowledge)) yield return frame; yield break; }
        var decoders = await VideoCodecSupport.Decoders.WaitAsync(stop);
        using var decoder = OpenDecoder(format, decoders);
        var backend = decoder.Backend;
        long start = Stopwatch.GetTimestamp(), displayed = 0;
        for (long sequence = 1; ; sequence++)
        {
            using var receive = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var remaining = FirstFrameTimeout - Stopwatch.GetElapsedTime(start);
            receive.CancelAfter(displayed != 0 ? StallTimeout : remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            (byte[] packet, int bitrate, long timestamp) received;
            try { received = await remote.ReadVideoFrame(receive.Token); }
            catch (OperationCanceledException) when (displayed == 0 && !stop.IsCancellationRequested)
            { throw new VideoStartupTimeoutException(); }
            var (packet, bitrate, timestamp) = received;
            byte[]? pixels;
            try
            {
                pixels = decoder.ConvertFrame(packet, sequence);
                if (pixels is null && (!format.IsHevc || sequence != 1))
                    throw new InvalidDataException("The low-latency decoder buffered a frame.");
            }
            catch (Exception ex) when (format.IsHevc && VideoCodecSupport.IsCodecFailure(ex))
            { throw new HevcDecodeException(ex); }
            if (pixels is not null) yield return new DecodedFrame(pixels, ++displayed, bitrate, packet.Length, timestamp) { Decoder = backend };
            using var ack = CancellationTokenSource.CreateLinkedTokenSource(stop);
            ack.CancelAfter(StallTimeout);
            await acknowledge(sequence, ack.Token);
        }
    }

    private static MediaFoundationVideoCodec OpenDecoder(VideoFormat format, VideoCodecSupport decoders)
    {
        try { return decoders.Open(format.Width, format.Height, encode: false, format.IsHevc, format.FrameRate); }
        catch (Exception ex) when (format.IsHevc && VideoCodecSupport.IsCodecFailure(ex))
        { throw new HevcDecodeException(ex); }
    }

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? formatJsonScratch;

    internal static async Task WriteFormatAndPacket(Stream stream, VideoFormat format, byte[] packet, int bitrate, long timestamp, CancellationToken ct)
    {
        var writer = formatJsonScratch ??= new ArrayBufferWriter<byte>(512);
        writer.Clear();
        using (var json = new System.Text.Json.Utf8JsonWriter(writer))
            System.Text.Json.JsonSerializer.Serialize(json, format, Wire.Json);
        var jsonSpan = writer.WrittenSpan;
        int pktHeader = timestamp == 0 ? 8 : 16;
        int total = 4 + jsonSpan.Length + pktHeader + packet.Length;
        byte[] message = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(message, jsonSpan.Length);
            jsonSpan.CopyTo(message.AsSpan(4));
            int off = 4 + jsonSpan.Length;
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(off), packet.Length);
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(off + 4), bitrate);
            if (timestamp != 0) BinaryPrimitives.WriteInt64BigEndian(message.AsSpan(off + 8), timestamp);
            packet.CopyTo(message, off + pktHeader);
            await stream.WriteAsync(message.AsMemory(0, total), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(message, clearArray: false); }
    }

    internal static async Task WritePacket(Stream stream, byte[] packet, int bitrate, long timestamp, CancellationToken ct)
    {
        int header = timestamp == 0 ? 8 : 16;
        byte[] message = ArrayPool<byte>.Shared.Rent(header + packet.Length);
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(message, packet.Length);
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(4), bitrate);
            if (timestamp != 0) BinaryPrimitives.WriteInt64BigEndian(message.AsSpan(8), timestamp);
            packet.CopyTo(message, header);
            await stream.WriteAsync(message.AsMemory(0, header + packet.Length), ct);
        }
        finally { ArrayPool<byte>.Shared.Return(message, clearArray: false); }
    }

    internal static async Task<(byte[] Data, int Bitrate, long Timestamp)> ReadPacket(Stream stream, CancellationToken ct,
        bool fast = false, bool timed = false, bool extendedBandwidth = false)
    {
        int headerLen = timed ? 16 : 8;
        byte[] header = ArrayPool<byte>.Shared.Rent(headerLen);
        int length, bitrate;
        long timestamp;
        try
        {
            await stream.ReadExactlyAsync(header.AsMemory(0, headerLen), ct);
            length = BinaryPrimitives.ReadInt32BigEndian(header);
            bitrate = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
            timestamp = timed ? BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8)) : 0;
        }
        finally { ArrayPool<byte>.Shared.Return(header, clearArray: false); }
        int maximumBitrate = fast ? VideoRate.LegacyFastMaximumBitrate : extendedBandwidth ? VideoRate.MaximumSoloBitrate : 3_000_000;
        if (length is <= 0 or > MediaFoundationVideoCodec.MaxPacket || bitrate < 100_000 || bitrate > maximumBitrate)
            throw new InvalidDataException("Invalid video packet header.");
        byte[] packet = new byte[length];
        await stream.ReadExactlyAsync(packet, ct);
        if (timed && timestamp <= 0) throw new InvalidDataException("Invalid video timestamp.");
        return (packet, bitrate, timestamp);
    }

    internal static async Task Acknowledge(Stream stream, long sequence, CancellationToken ct)
    {
        byte[] bytes = ArrayPool<byte>.Shared.Rent(8);
        try
        {
            BinaryPrimitives.WriteInt64BigEndian(bytes, sequence);
            await stream.WriteAsync(bytes.AsMemory(0, 8), ct);
        }
        finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: false); }
    }

    // The upper seven bits carry the number of discarded pictures since the last receipt.
    internal const int ReceiptSequenceBits = 56;
    internal const long ReceiptSequenceMask = (1L << ReceiptSequenceBits) - 1;
    internal static long WithFrameFeedback(long sequence, int skipped) => sequence | (long)Math.Min(127, skipped) << ReceiptSequenceBits;

    internal static async Task<long> ReadReceiptWithTimeout(Stream stream, long expected, CancellationToken stop, TimeSpan? timeout = null, HostConnectionTrace? trace = null)
        => (await ReadFrameReceipt(stream, expected, stop, timeout, trace)).Received;

    internal static async Task<(long Received, int Skipped)> ReadFrameReceipt(Stream stream, long expected, CancellationToken stop,
        TimeSpan? timeout = null, HostConnectionTrace? trace = null, bool frameFeedback = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(timeout ?? StallTimeout);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(8);
        try
        {
            await stream.ReadExactlyAsync(bytes.AsMemory(0, 8), deadline.Token);
            long value = BinaryPrimitives.ReadInt64BigEndian(bytes);
            if (value < 0 || (frameFeedback ? value & ReceiptSequenceMask : value) != expected)
                throw new InvalidDataException("Out-of-order video frame receipt.");
            return (Stopwatch.GetTimestamp(), frameFeedback ? (int)(value >> ReceiptSequenceBits) : 0);
        }
        catch (Exception ex)
        {
            trace?.Failure(HostFailurePhase.ReceiptRead, ex, deadline.IsCancellationRequested && !stop.IsCancellationRequested);
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: false); }
    }
}

internal sealed class VideoStartupTimeoutException() : IOException("Timed out waiting for the first video frame.");
internal sealed class VideoDetailUnavailableException(Exception inner) : IOException("The host could not start high-detail video.", inner);
internal sealed class HevcDecodeException(Exception inner) : IOException("The H.265 decoder could not play this stream.", inner);
internal sealed class VideoCodecFallbackException(string message, Exception inner) : IOException(message, inner);

internal static class VideoReconnect
{
    internal static readonly TimeSpan RecoveryWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FinalAttemptTimeout = TimeSpan.FromSeconds(6);
    internal static async Task Run(Func<Action, CancellationToken, Task> session, Action<TimeSpan> retrying,
        CancellationToken stop, TimeSpan? recoveryWindow = null, Action<Exception>? failed = null)
    {
        var budget = recoveryWindow ?? RecoveryWindow;
        var outage = Stopwatch.StartNew();
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var remaining = budget - outage.Elapsed;
            bool finalAttempt = remaining <= TimeSpan.Zero;
            if (finalAttempt) retrying(TimeSpan.Zero);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
            attempt.CancelAfter(finalAttempt
                ? (budget < FinalAttemptTimeout ? budget : FinalAttemptTimeout)
                : remaining);
            bool presented = false;
            try
            {
                await session(() =>
                {
                    presented = true;
                    attempt.CancelAfter(Timeout.InfiniteTimeSpan);
                }, attempt.Token);
                return;
            }
            catch (Exception ex) when (!stop.IsCancellationRequested && ex is not (ProxyDeniedException or CloudConnectionException { Retryable: false }) &&
                ex is IOException or SocketException or OperationCanceledException)
            {
                failed?.Invoke(ex);
                if (presented) outage.Restart();
                else if (finalAttempt)
                    throw new TimeoutException($"Connection did not recover after {budget.TotalSeconds:g} seconds and a final attempt.", ex);
                remaining = budget - outage.Elapsed;
                if (remaining > TimeSpan.Zero)
                {
                    retrying(remaining);
                    await Task.Delay(remaining < TimeSpan.FromMilliseconds(750) ? remaining : TimeSpan.FromMilliseconds(750), stop);
                }
            }
        }
    }
}

internal sealed class VideoPresentationHealth
{
    internal const int MaximumFallbackLevel = 3;
    private long windowStart, lastReceipt, cleanSince, lastRecoveryAt, stableAtZeroSince;
    private int receipts, skippedFrames, skipReports, oscillationCount;
    internal int FallbackLevel { get; private set; }
    internal int OscillationCount => oscillationCount;

    internal bool Observe(long now, int skipped)
    {
        if (lastReceipt == 0 || Stopwatch.GetElapsedTime(lastReceipt, now).TotalMilliseconds > 2500)
        {
            ResetWindow(now);
            if (lastReceipt == 0) cleanSince = 0;
        }
        lastReceipt = now;
        receipts++;
        skippedFrames += skipped;
        if (skipped != 0) skipReports++;
        if (Stopwatch.GetElapsedTime(windowStart, now).TotalSeconds < 1) return false;

        int total = receipts + skippedFrames;
        int windowSkipped = skippedFrames;
        bool sustained = receipts >= 8 && skipReports >= 2 && windowSkipped * 4 >= total;
        bool clean = receipts >= 12 && windowSkipped * 10 <= total;
        // FPS backoff can deliver fewer than eight receipts in a second. Keep
        // collecting evidence rather than discarding every low-cadence window.
        if (!sustained && receipts < 12) return false;
        ResetWindow(now);
        if (sustained)
        {
            cleanSince = 0;
            stableAtZeroSince = 0;
            // A fresh drop within 3 minutes of stepping back up proves a flip-flopping/volatile link;
            // escalate recovery hold-off so the stream stays locked steady instead of ping-ponging.
            if (lastRecoveryAt != 0 && Stopwatch.GetElapsedTime(lastRecoveryAt, now).TotalSeconds < 180)
            {
                oscillationCount = Math.Min(oscillationCount + 1, 3);
                lastRecoveryAt = 0;
            }
            if (FallbackLevel == MaximumFallbackLevel) return false;
            FallbackLevel++;
            return true;
        }
        if (FallbackLevel == 0)
        {
            if (oscillationCount > 0)
            {
                if (!clean) stableAtZeroSince = 0;
                else if (stableAtZeroSince == 0) stableAtZeroSince = now;
                else if (Stopwatch.GetElapsedTime(stableAtZeroSince, now).TotalSeconds >= 300)
                {
                    oscillationCount = 0;
                    stableAtZeroSince = 0;
                }
            }
            return false;
        }
        if (!clean)
        {
            // Only reset recovery progress on meaningful skip pressure (>= 20%),
            // rather than wiping an entire recovery window over a single brief jitter blip.
            if (windowSkipped * 5 >= total) cleanSince = 0;
            return false;
        }
        if (cleanSince == 0) cleanSince = now;
        double requiredCleanSeconds = oscillationCount switch
        {
            0 => 8,
            1 => 120,
            _ => 300
        };
        if (Stopwatch.GetElapsedTime(cleanSince, now).TotalSeconds < requiredCleanSeconds) return false;
        FallbackLevel--;
        cleanSince = 0;
        lastRecoveryAt = now;
        return true;
    }

    internal void Reset()
    {
        FallbackLevel = 0;
        windowStart = lastReceipt = cleanSince = lastRecoveryAt = stableAtZeroSince = 0;
        receipts = skippedFrames = skipReports = oscillationCount = 0;
    }

    private void ResetWindow(long now)
    {
        windowStart = now;
        receipts = skippedFrames = skipReports = 0;
    }
}

internal sealed class VideoRate(double baselineMs, int initialBitrate, bool detail = false, bool fastProfile = false,
    bool relay30 = false, bool extendedBandwidth = false, int maxFrameRate = 60)
{
    private static readonly (int Bitrate, int Fps)[] StandardLevels =
        [(120_000, 4), (220_000, 6), (350_000, 9), (550_000, 12), (900_000, 15), (1_400_000, 15)];
    // Trade frame cadence for more detail in each frame on the higher-resolution stream.
    private static readonly (int Bitrate, int Fps)[] DetailLevels =
        [(350_000, 3), (550_000, 4), (900_000, 6), (1_400_000, 9), (2_200_000, 12), (3_000_000, 15)];
    private static readonly (int Bitrate, int Fps)[] RelayLevels =
        [(120_000, 4), (220_000, 6), (350_000, 9), (550_000, 12), (900_000, 18), (1_400_000, 24),
         (2_200_000, VideoFormat.RelayFrameRate), (3_000_000, VideoFormat.RelayFrameRate)];
    internal const int InitialBitrate = 550_000;
    // Shared encoded video keeps detail while congestion still lowers capture FPS.
    internal const int MinimumSharedBitrate = 1_000_000;
    internal const int FastMinimumBitrate = 350_000;
    internal const int MaximumSoloBitrate = 10_000_000;
    internal const int LegacyFastMaximumBitrate = 48_000_000;
    private const int FastInitialLevel = 4;
    private static readonly (int Bitrate, int Fps)[] FastLevels =
        [(FastMinimumBitrate, 6), (900_000, 12), (1_800_000, 20), (3_000_000, 30), (5_000_000, 30),
         (8_000_000, 45), (MaximumSoloBitrate, 60)];
    private static readonly (int Bitrate, int Fps)[] ExtendedRelayLevels =
        [.. RelayLevels, (4_500_000, 45), (6_000_000, 60),
         (8_000_000, 60), (MaximumSoloBitrate, 60)];
    private readonly (int Bitrate, int Fps)[] levels = GetLevels(detail, fastProfile, relay30, extendedBandwidth);
    private int level = InitialLevel(initialBitrate, detail, fastProfile, relay30, extendedBandwidth), slow, fast;
    private int limit = GetLevels(detail, fastProfile, relay30, extendedBandwidth).Length - 1;
    private int volatileCeiling = GetLevels(detail, fastProfile, relay30, extendedBandwidth).Length - 1;
    private int peakLevelBeforeDrop, troughLevel, congestionEvents;
    private bool climbedSinceDrop;
    private long lastCongestionAt, cleanCeilingSince;
    private readonly int sharedLimit = fastProfile ? FastInitialLevel : GetLevels(detail, false, relay30).Length - 1;
    private readonly double initialReceiptMs = baselineMs;
    private double receiptBaselineMs = baselineMs, smoothedExcess;
    private long fastSince, lastReceipt, lastChange, lastDecrease;
    internal int Bitrate => levels[level].Bitrate;
    internal int Fps => Math.Min(levels[level].Fps, maxFrameRate);
    internal bool IsVolatile => volatileCeiling < limit;
    internal int? LearnedBitrateCeiling => volatileCeiling < limit ? levels[volatileCeiling].Bitrate : null;

    internal static int GetInitialBitrate(int requested, bool detail = false, bool fast = false, bool relay30 = false) =>
        GetLevels(detail, fast, relay30)[InitialLevel(requested, detail, fast, relay30)].Bitrate;

    private static (int Bitrate, int Fps)[] GetLevels(bool detail, bool fast, bool relay30, bool extendedBandwidth = false) =>
        fast ? FastLevels : relay30 ? extendedBandwidth ? ExtendedRelayLevels : RelayLevels : detail ? DetailLevels : StandardLevels;

    private static int InitialLevel(int requested, bool detail, bool fast, bool relay30, bool extendedBandwidth = false)
    {
        if (fast || relay30)
        {
            int initial = fast ? FastInitialLevel : RelayLevels.Length - 2;
            if (requested <= 0) return initial;
            var available = GetLevels(detail, fast, relay30, extendedBandwidth);
            return Math.Max(0, Array.FindLastIndex(available, fast ? initial : available.Length - 1, level => level.Bitrate <= requested));
        }
        return detail ? requested switch
        {
            <= 0 => 4,
            >= 3_000_000 => 5,
            >= 2_200_000 => 4,
            >= 1_400_000 => 3,
            >= 900_000 => 2,
            >= 550_000 => 1,
            _ => 0
        } : requested switch
        {
            <= 0 or >= InitialBitrate => 3,
            >= 350_000 => 2,
            >= 220_000 => 1,
            _ => 0
        };
    }

    internal bool SetSharing(bool shared, long observed)
    {
        int ceiling = shared ? sharedLimit : levels.Length - 1;
        if (limit == ceiling) return false;
        limit = ceiling;
        volatileCeiling = Math.Min(volatileCeiling, limit);
        fast = 0;
        return level > limit && ChangeLevel(limit, observed);
    }

    internal void ConstrainBitrate(int bitrate)
    {
        limit = Math.Min(limit, Math.Max(0, Array.FindLastIndex(levels, item => item.Bitrate <= bitrate)));
        volatileCeiling = Math.Min(volatileCeiling, limit);
        level = Math.Min(level, limit);
    }

    internal void ApplyVolatileCeiling(int? bitrateCeiling)
    {
        if (bitrateCeiling is not { } ceiling || ceiling <= 0) return;
        int idx = Math.Max(0, Array.FindLastIndex(levels, item => item.Bitrate <= ceiling));
        volatileCeiling = Math.Min(volatileCeiling, Math.Min(limit, idx));
        level = Math.Min(level, volatileCeiling);
    }

    internal bool Observe(double receiptMs, long observed, long sent)
    {
        // Receipts for frames sent at the previous rate cannot evaluate this rate.
        if (sent < lastChange) return false;
        if (lastReceipt != 0 && Stopwatch.GetElapsedTime(lastReceipt, observed).TotalMilliseconds > Math.Max(250, 2_000.0 / Fps))
        {
            slow = fast = 0;
            smoothedExcess = 0;
        }
        lastReceipt = observed;
        double soft = fastProfile ? 45 : 95;
        double hard = fastProfile ? 110 : 230;
        double excess = Math.Max(0, receiptMs - receiptBaselineMs);
        smoothedExcess += (excess - smoothedExcess) * 0.35;
        // Learn clean delivery time without treating a sustained queue as the new baseline.
        if (excess <= soft / 2)
        {
            double weight = receiptMs < receiptBaselineMs ? 0.25 : 0.04;
            receiptBaselineMs = Math.Min(initialReceiptMs + soft / 2, receiptBaselineMs + (receiptMs - receiptBaselineMs) * weight);
        }
        slow = excess > soft ? slow + 1 : 0;
        if (excess > hard || (slow > 0 && (slow >= 2 || smoothedExcess > soft)))
        {
            cleanCeilingSince = 0;
            int next = Math.Max(0, level - (excess > (fastProfile ? 165 : 350) ? 2 : 1));
            RecordCongestionDrop(level, next, observed);
            return ChangeLevel(next, observed);
        }

        int effectiveLimit = Math.Min(limit, volatileCeiling);
        double headroom = fastProfile ? 30 : 55;
        if (excess >= headroom || smoothedExcess >= headroom)
        {
            fast = 0;
            cleanCeilingSince = 0;
            return false;
        }

        // Only gently relax a volatility-learned midpoint ceiling after 60s of uninterrupted clean delivery.
        if (volatileCeiling < limit && level >= effectiveLimit)
        {
            if (cleanCeilingSince == 0) cleanCeilingSince = observed;
            else if (Stopwatch.GetElapsedTime(cleanCeilingSince, observed).TotalSeconds >= 60)
            {
                volatileCeiling = Math.Min(limit, volatileCeiling + 1);
                cleanCeilingSince = 0;
                effectiveLimit = Math.Min(limit, volatileCeiling);
            }
        }

        if (level >= effectiveLimit)
        {
            fast = 0;
            return false;
        }
        if (fast++ == 0) fastSince = observed;
        bool damped = volatileCeiling < limit || congestionEvents >= 2;
        double probeDelay = (damped ? 2_500 : fastProfile ? 650 : relay30 ? 900 : 1_200) + Math.Min(400, smoothedExcess * 6);
        double decreaseCooldown = damped ? 3_500 : 1_200;
        if (fast >= 6 && Stopwatch.GetElapsedTime(fastSince, observed).TotalMilliseconds >= probeDelay &&
            (lastDecrease == 0 || Stopwatch.GetElapsedTime(lastDecrease, observed).TotalMilliseconds >= decreaseCooldown))
        {
            climbedSinceDrop = true;
            return ChangeLevel(level + 1, observed);
        }
        return false;
    }

    private void RecordCongestionDrop(int previousLevel, int nextLevel, long observed)
    {
        if (nextLevel >= previousLevel) return;
        bool sameWindow = lastCongestionAt != 0 && Stopwatch.GetElapsedTime(lastCongestionAt, observed).TotalSeconds <= 90;
        if (!sameWindow)
        {
            congestionEvents = 1;
            peakLevelBeforeDrop = previousLevel;
            troughLevel = nextLevel;
            climbedSinceDrop = false;
        }
        else
        {
            congestionEvents++;
            peakLevelBeforeDrop = Math.Max(peakLevelBeforeDrop, previousLevel);
            troughLevel = Math.Min(troughLevel, nextLevel);
            // Once congestion recurs after probing upward (or repeats 3+ times in 90s), cap the ceiling
            // at the midpoint between the stable trough and the failed peak instead of chasing the highest peak.
            if (climbedSinceDrop || congestionEvents >= 3)
            {
                int floorIndex = relay30 ? Math.Min(limit, 5) : Math.Min(limit, 2); // 1.4 Mbps@24 minimum midpoint ceiling on relay30
                int effectiveTrough = Math.Max(troughLevel, floorIndex);
                int midpoint = (effectiveTrough + peakLevelBeforeDrop) / 2;
                if (midpoint >= peakLevelBeforeDrop && peakLevelBeforeDrop > floorIndex)
                    midpoint = peakLevelBeforeDrop - 1;
                volatileCeiling = Math.Min(volatileCeiling, Math.Clamp(midpoint, floorIndex, limit));
                climbedSinceDrop = false;
            }
        }
        lastCongestionAt = observed;
    }

    private bool ChangeLevel(int next, long observed)
    {
        slow = fast = 0;
        smoothedExcess = 0;
        if (next == level) return false;
        if (next < level) lastDecrease = observed;
        level = next;
        lastChange = observed;
        return true;
    }
}
