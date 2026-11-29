using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

internal struct HighResolutionTimer : IDisposable
{
    private bool active;

    internal static HighResolutionTimer Start(bool enabled = true)
    {
        var timer = new HighResolutionTimer();
        if (enabled) timer.Acquire();
        return timer;
    }

    internal void Acquire()
    {
        if (!active) active = NativeTimeBeginPeriod(1) == 0;
    }

    public void Dispose()
    {
        if (active)
        {
            active = false;
            NativeTimeEndPeriod(1);
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod", ExactSpelling = true)]
    private static extern uint NativeTimeBeginPeriod(uint period);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod", ExactSpelling = true)]
    private static extern uint NativeTimeEndPeriod(uint period);
}

internal static class AudioStream
{
    internal const string Operation = "audio-v1";
    internal const int MaxFrames = 4096;
    internal static long ClockNow => Stopwatch.GetElapsedTime(0).Ticks;
    internal static readonly TimeSpan MaxQueuedAudioAge = TimeSpan.FromMilliseconds(400);

    internal static bool IsStale(long capture, long now) => now - capture > MaxQueuedAudioAge.Ticks;

    // A valid 100 ms WASAPI capture packet was captured at most ~200 ms in the past and never in the future
    // beyond minor cross-thread QPC skew (20 ms). Rejecting drifted driver QPCs (e.g. Win11 26H1 Realtek
    // EndpointLoopback drifting +1744 ms ahead of Stopwatch) prevents AacAudioEncoder from slewing Audio
    // out of sync with Video before snapping.
    internal static long SanitizeCaptureTimestamp(ulong timestamp, uint flags, long now)
    {
        if ((flags & 4) != 0 || timestamp == 0 || timestamp > (ulong)long.MaxValue) return now;
        long delta = now - (long)timestamp;
        return delta is >= -20 * TimeSpan.TicksPerMillisecond and <= 200 * TimeSpan.TicksPerMillisecond
            ? (long)timestamp : now;
    }

    private static async Task<(long Timestamp, byte[] Samples)?> ReadDecodedAudio(
        Remote remote, string? codec, OpusAudio.Decoder? opus, AacAudioDecoder? aac, CancellationToken ct)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        read.CancelAfter(TimeSpan.FromSeconds(4));
        var (timestamp, samples) = await remote.ReadAudio(read.Token, codec);
        if (samples.Length == 0) return null;
        if (opus is not null) samples = opus.Decode(samples);
        if (aac is not null)
        {
            if (aac.Decode(samples, timestamp) is not { } decoded) return null;
            (timestamp, samples) = decoded;
        }
        return (timestamp, samples);
    }

    private sealed class OutputSlot(WindowsAudio current) : IDisposable
    {
        internal WindowsAudio Current = current;
        public void Dispose() => Current.Dispose();
    }

    internal static async Task Play(Remote remote, int sampleRate, string? codec, VideoAudioClock clock, CancellationToken stop,
        AudioPlayout.Clock? synchronized, Action<bool> ready, Action<WindowsAudio.SyncSnapshot?>? onTelemetry = null)
    {
        using var outputSlot = new OutputSlot(new WindowsAudio(sampleRate));
        using var opus = codec == OpusAudio.Codec ? new OpusAudio.Decoder() : null;
        using var aac = codec == AacAudio.Codec ? new AacAudioDecoder(sampleRate) : null;
        bool scheduled = synchronized is not null && outputSlot.Current.SupportsScheduledPlayback;
        ready(scheduled);
        if (scheduled && synchronized is not null)
        {
            await PlayScheduled(remote, sampleRate, codec, outputSlot, opus, aac, synchronized, stop, onTelemetry);
            return;
        }
        var output = outputSlot.Current;
        while (!stop.IsCancellationRequested)
        {
            if (await ReadDecodedAudio(remote, codec, opus, aac, stop) is not { } item) continue;
            var (timestamp, samples) = item;
            long lead = TimeSpan.FromMilliseconds(20).Ticks;
            long maxLag = TimeSpan.FromMilliseconds(remote.UsesRelay ? 170 : 100).Ticks;
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                long videoTime = clock.Estimate;
                long skew = timestamp - videoTime;
                // An audio-enabled inactive tab can reconnect before video is
                // visible. Play on the audio device's clock until video returns.
                if (videoTime == 0)
                {
                    if (output.TryPlay(samples)) break;
                    await Task.Delay(5, stop);
                    continue;
                }
                if (skew < -maxLag || skew > TimeSpan.TicksPerSecond) break;
                if (skew <= lead && output.TryPlay(samples)) break;
                await Task.Delay(5, stop);
            }
        }
    }

    // Decouple network read + AAC decode from the scheduled WASAPI render loop on a dedicated
    // MMCSS Pro-Audio thread with 1 ms Windows timer resolution (matching Android/Perch TV's
    // decoupled ScheduledOutput renderer so network reads never stall on playout deadlines).
    private static async Task PlayScheduled(Remote remote, int sampleRate, string? codec, OutputSlot outputSlot,
        OpusAudio.Decoder? opus, AacAudioDecoder? aac, AudioPlayout.Clock synchronized, CancellationToken stop,
        Action<WindowsAudio.SyncSnapshot?>? onTelemetry)
    {
        using var highResTimer = HighResolutionTimer.Start();
        var decodedQueue = Channel.CreateBounded<(long Timestamp, byte[] Samples)>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = true,
            SingleReader = true
        });
        using var renderStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Exception? renderFailure = null;
        var renderTask = Task.Factory.StartNew(() =>
        {
            AudioThreadScheduling? scheduling = null;
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
                scheduling = AudioThreadScheduling.Enter(null);
                var token = renderStop.Token;
                var wake = token.WaitHandle;
                var reader = decodedQueue.Reader;
                long lastTelemetryAt = 0;
                long lastResetAt = 0;
                int streamResets = 0;
                while (reader.WaitToReadAsync(token).AsTask().GetAwaiter().GetResult())
                {
                    while (reader.TryRead(out var item))
                    {
                        var output = outputSlot.Current;
                        if (output.NeedsStreamReset &&
                            (lastResetAt == 0 || Stopwatch.GetElapsedTime(lastResetAt) >= TimeSpan.FromSeconds(10)))
                        {
                            lastResetAt = Stopwatch.GetTimestamp();
                            WindowsAudio? replacement = null;
                            try
                            {
                                replacement = new WindowsAudio(sampleRate);
                                if (replacement.SupportsScheduledPlayback)
                                {
                                    output.Dispose();
                                    outputSlot.Current = output = replacement;
                                    replacement = null;
                                    streamResets++;
                                }
                            }
                            catch { }
                            finally { replacement?.Dispose(); }
                        }
                        long target = synchronized.Target(item.Timestamp);
                        while (!output.TryPlayScheduled(item.Samples, target, reader.Count, synchronized.BestTripTicks, synchronized.DelayMs, streamResets))
                        {
                            if (wake.WaitOne(2)) return;
                        }
                        if (onTelemetry is not null)
                        {
                            long now = Stopwatch.GetTimestamp();
                            if (lastTelemetryAt == 0 || Stopwatch.GetElapsedTime(lastTelemetryAt, now) >= TimeSpan.FromMilliseconds(500))
                            {
                                lastTelemetryAt = now;
                                onTelemetry(output.LastSyncSnapshot);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (renderStop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                renderFailure = ex;
                renderStop.Cancel();
            }
            finally
            {
                onTelemetry?.Invoke(null);
                scheduling?.Dispose();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            while (!renderStop.Token.IsCancellationRequested)
            {
                if (await ReadDecodedAudio(remote, codec, opus, aac, renderStop.Token) is { } item)
                    decodedQueue.Writer.TryWrite(item);
            }
        }
        catch (OperationCanceledException) when (renderStop.IsCancellationRequested && !stop.IsCancellationRequested) { }
        finally
        {
            decodedQueue.Writer.TryComplete();
            renderStop.Cancel();
            try { await renderTask; } catch { }
        }
        if (renderFailure is not null && !stop.IsCancellationRequested)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(renderFailure).Throw();
    }

    internal static async Task Write(Stream stream, long timestamp, byte[] samples, CancellationToken ct)
    {
        var packet = new byte[12 + samples.Length];
        BinaryPrimitives.WriteInt64BigEndian(packet, timestamp);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8), samples.Length);
        samples.CopyTo(packet, 12);
        await stream.WriteAsync(packet, ct);
    }

    internal static Task<(long Timestamp, byte[] Samples)> Read(Stream stream, CancellationToken ct, bool opus = false) =>
        Read(stream, ct, opus ? OpusAudio.Codec : null);

    internal static async Task<(long Timestamp, byte[] Samples)> Read(Stream stream, CancellationToken ct, string? codec)
    {
        byte[] header = new byte[12];
        await stream.ReadExactlyAsync(header, ct);
        long stamp = BinaryPrimitives.ReadInt64BigEndian(header);
        int bytes = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
        bool validLength = codec switch
        {
            AacAudio.Codec => bytes <= AacAudio.MaxPacket,
            OpusAudio.Codec => bytes <= OpusAudio.MaxPacket,
            _ => bytes <= MaxFrames * 4 && bytes % 4 == 0
        };
        if (stamp <= 0 || bytes < 0 || !validLength)
            throw new InvalidDataException("Invalid audio packet.");
        byte[] samples = new byte[bytes];
        await stream.ReadExactlyAsync(samples, ct);
        return (stamp, samples);
    }
}

internal sealed class VideoAudioClock
{
    private sealed record Anchor(long Remote, long Local);
    private Anchor? current;
    internal long Estimate
    {
        get
        {
            var value = Volatile.Read(ref current);
            return value is null ? 0 : value.Remote + Stopwatch.GetElapsedTime(value.Local).Ticks;
        }
    }

    internal void Show(long timestamp)
    {
        if (timestamp > 0) Volatile.Write(ref current, new Anchor(timestamp, Stopwatch.GetTimestamp()));
    }
    internal void Reset() => Volatile.Write(ref current, null);
}

public sealed partial class Remote
{
    internal bool SupportsAudio { get; private set; }
    internal bool SupportsAudioPlayout { get; private set; }
    internal bool SupportsAudioRestart { get; private set; }
    internal bool SupportsAacLcAudio { get; private set; }
    internal int AudioPlayoutDelayMs { get; private set; } = AudioPlayout.DelayMs;

    internal async Task<(int SampleRate, string? Output, bool FollowsOutput, string? Codec, MediaClockSample? Clock)> BeginAudio(CancellationToken ct)
    {
        if (!SupportsAudio) throw new InvalidOperationException("This host needs an update for audio.");
        MediaClockSample? clock = null;
        if (SupportsAudioPlayout)
            try { clock = await CheckMediaClock(ct); }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException) { }
        string requestedCodec = SupportsAacLcAudio ? AacAudio.Codec : OpusAudio.Codec;
        var format = await Call(new Request(AudioStream.Operation, AudioCodec: requestedCodec), ct);
        var (rate, output, follows, codec) = ParseAudioFormat(format, requestedCodec);
        AudioPlayoutDelayMs = ReadPlayoutDelayMs(format) ?? AudioPlayout.DelayMs;
        return (rate, output, follows, codec, codec is not null && SupportsSynchronizedAudio(format, codec) &&
            clock is { RoundTripTicks: <= AudioPlayout.MaxClockRoundTrip } ? clock : null);
    }

    internal static int? ReadPlayoutDelayMs(JsonElement format) =>
        format.TryGetProperty("playoutDelayMs", out var number) && number.ValueKind == JsonValueKind.Number &&
        number.TryGetInt32(out int value) && AudioPlayout.IsSupportedDelay(value) ? value : null;

    internal static bool SupportsSynchronizedAudio(JsonElement format, string codec = OpusAudio.Codec) =>
        format.TryGetProperty(codec == AacAudio.Codec ? "sharedAudio" : "sharedOpus", out var shared) &&
        shared.ValueKind == JsonValueKind.True && ReadPlayoutDelayMs(format) is not null;

    internal static (int SampleRate, string? Output, bool FollowsOutput, bool Opus) ParseAudioFormat(JsonElement format)
    {
        var (rate, output, follows, codec) = ParseAudioFormat(format, OpusAudio.Codec);
        return (rate, output, follows, codec == OpusAudio.Codec);
    }

    internal static (int SampleRate, string? Output, bool FollowsOutput, string? Codec) ParseAudioFormat(JsonElement format, string requestedCodec)
    {
        if (!format.TryGetProperty("sampleRate", out var rate) || rate.ValueKind != JsonValueKind.Number ||
            !rate.TryGetInt32(out int sampleRate) || sampleRate is < 8000 or > 192000)
            throw new InvalidDataException("Invalid host audio format.");
        string? output = format.TryGetProperty("output", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
        if (output is { Length: > 160 } || output?.Any(char.IsControl) == true) output = null;
        bool hasCodec = format.TryGetProperty("codec", out var codec);
        string? negotiated = codec.ValueKind == JsonValueKind.String ? codec.GetString() : null;
        if (requestedCodec == AacAudio.Codec)
        {
            if (negotiated != AacAudio.Codec || !AacAudio.IsSupportedRate(sampleRate) ||
                !AudioNumberEquals(format, "channels", AacAudio.Channels) ||
                !AudioNumberEquals(format, "frameSamples", AacAudio.Frames) ||
                !AudioNumberEquals(format, "bitrate", AacAudio.Bitrate) ||
                !SupportsSynchronizedAudio(format, AacAudio.Codec))
                throw new InvalidDataException("The Host did not negotiate shared 48 kHz/44.1 kHz stereo AAC-LC.");
        }
        else if (hasCodec && (negotiated != OpusAudio.Codec || sampleRate != OpusAudio.Rate ||
            !AudioNumberEquals(format, "channels", OpusAudio.Channels) || !AudioNumberEquals(format, "frameMs", 20)))
            throw new InvalidDataException("Unsupported host audio codec.");
        return (sampleRate, output, format.TryGetProperty("followsOutput", out var follows) && follows.ValueKind == JsonValueKind.True, negotiated);
    }

    private static bool AudioNumberEquals(JsonElement format, string property, int expected) =>
        format.TryGetProperty(property, out var number) && number.ValueKind == JsonValueKind.Number &&
        number.TryGetInt32(out int value) && value == expected;

    internal Task<(long Timestamp, byte[] Samples)> ReadAudio(CancellationToken ct, string? codec) => AudioStream.Read(ssl!, ct, codec);
}

public sealed partial class Host
{
    private readonly object audioGate = new();
    private AudioCapture? sharedAudio;
    private long sharedAudioDesktop;

    private async Task ServeAudio(Stream stream, string? codec, long generation, CancellationToken setup, CancellationToken stop, Action<string>? log,
        string diagnosticId, int playoutDelayMs = AudioPlayout.DelayMs)
    {
        if (synthetic)
        {
            await Wire.Write(stream, new Reply(false, "Remote audio is unavailable."), setup);
            return;
        }
        if (codec != AacAudio.Codec)
        {
            await Wire.Write(stream, new Reply(false, "Update this Viewer to play the Host's AAC-LC audio."), setup);
            return;
        }
        AudioCapture capture;
        AudioCapture.Subscription? subscriber;
        try
        {
            subscriber = SubscribeSharedAudio(generation, diagnosticId, log, out capture);
        }
        catch (WindowsAudio.NoPlaybackDeviceException)
        {
            await Wire.Write(stream, new Reply(false, "Windows has no active playback output on the host. Open Server → Audio setup on the host to set up a virtual output."), setup);
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ExternalException)
        {
            await Wire.Write(stream, new Reply(false, "Could not open the host audio output."), setup);
            return;
        }
        if (subscriber is null)
        {
            await Wire.Write(stream, new Reply(false, "Remote audio is unavailable."), setup);
            return;
        }
        using (subscriber)
        {
            if (!await capture.Ready.WaitAsync(setup))
            {
                await Wire.Write(stream, new Reply(false, "The Host could not start its Windows AAC-LC encoder."), setup);
                return;
            }
            var format = new
            {
                sampleRate = AacAudio.Rate, output = capture.Output, followsOutput = true, codec = AacAudio.Codec,
                channels = AacAudio.Channels, frameSamples = AacAudio.Frames, bitrate = AacAudio.Bitrate,
                sharedAudio = true, playoutDelayMs
            };
            await Wire.Write(stream, new Reply(true, Data: format), setup);
            await subscriber.Send(stream, stop);
        }
    }

    private AudioCapture.Subscription? SubscribeSharedAudio(long generation, string diagnosticId, Action<string>? log, out AudioCapture capture)
    {
        CheckAudioDesktop(generation);
        lock (audioGate)
        {
            if (sharedAudio is null || sharedAudio.Closed || sharedAudioDesktop != generation)
            {
                sharedAudio?.Stop();
                sharedAudio = OpenSharedAudioCapture(generation, log);
                sharedAudioDesktop = generation;
            }
            capture = sharedAudio;
            var subscriber = capture.Subscribe(diagnosticId);
            if (subscriber is null && capture.Closed)
            {
                capture = sharedAudio = OpenSharedAudioCapture(generation, log);
                subscriber = capture.Subscribe(diagnosticId);
            }
            return subscriber;
        }
    }

    private AudioCapture OpenSharedAudioCapture(long generation, Action<string>? log)
    {
        string? SelectedOutput() => Volatile.Read(ref controlledPlayback)?.Id ?? WindowsAudio.DefaultPlaybackId();
        string? endpoint = SelectedOutput();
        IAudioCaptureSource source = endpoint is not null
            ? AudioCapture.OpenPreferredCapture(endpoint, log: log)
            : WindowsProcessLoopback.TryOpen(AacAudio.Rate, null, null, out var headless, log)
                ? headless!
                : throw new WindowsAudio.NoPlaybackDeviceException();
        return new AudioCapture(source, SelectedOutput, () => CheckAudioDesktop(generation), log,
            ConnectionDiagnostics is { } sink ? sink.ReportAudio : null,
            comparisonDirectory: consoleDesktop is not null ? WindowsHostService.StateDirectory : null);
    }

    internal bool TrySubscribePresentationAudio(out AudioCapture.Subscription? subscription, out Task<bool>? ready, Action<string>? log = null)
    {
        subscription = null;
        ready = null;
        if (synthetic) return false;
        try
        {
            Action<string>? sinkLog = log ?? (consoleDesktop is not null ? WindowsHostService.Log : null);
            long generation = OnDesktop(() => desktopGeneration);
            subscription = SubscribeSharedAudio(generation, "local-presentation", sinkLog, out var capture);
            if (subscription is null) return false;
            ready = capture.Ready;
            return true;
        }
        catch { return false; }
    }

    private void CheckAudioDesktop(long generation)
    {
        if (consoleDesktop is { } desktop)
        {
            VerifyAudioDesktop(generation, desktop.RequireNormalInputDesktop);
            return;
        }
        OnDesktop(() => { NativeClipboard.RequireNormalDesktop(); return true; }, generation);
    }

    private void VerifyAudioDesktop(long generation, Action verify)
    {
        if (Volatile.Read(ref audioDesktopInvalidation) != Volatile.Read(ref audioDesktopReconciled) || Volatile.Read(ref desktopGeneration) != generation)
            throw new DesktopChangedException();
        try { verify(); }
        catch (InvalidOperationException ex)
        {
            Interlocked.Increment(ref audioDesktopInvalidation);
            // Desktop denial must stop capture, including when a restart is pending.
            // It is not a recoverable failure to open a replacement audio device.
            throw new IOException("The audio desktop is unavailable.", ex);
        }
        catch (ConsoleSessionChangedException)
        {
            Interlocked.Increment(ref audioDesktopInvalidation);
            throw;
        }
        if (Volatile.Read(ref audioDesktopInvalidation) != Volatile.Read(ref audioDesktopReconciled) || Volatile.Read(ref desktopGeneration) != generation)
            throw new DesktopChangedException();
    }
}
