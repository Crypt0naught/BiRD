using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using static BetterRemoteDesktop.HostConnectionDiagnostics;

namespace BetterRemoteDesktop;

internal interface IAudioCaptureSource : IDisposable
{
    int SampleRate { get; }
    string? PlaybackName { get; }
    string? EndpointId { get; }
    (long Timestamp, byte[] Samples, bool Discontinuity)? Read();
}

// One capture clock and AAC encoder feed every viewer of the current desktop.
// Each viewer owns its bounded queue and network writer.
internal sealed class AudioCapture(IAudioCaptureSource initial, Func<string?> selectedOutput, Action checkDesktop, Action<string>? log,
    Action<AudioEvent, AudioSnapshot?, int, string?>? diagnostics = null, Func<string, int, IAudioCaptureSource>? openCapture = null,
    string? comparisonDirectory = null)
{
    private static readonly long ReportInterval = TimeSpan.FromSeconds(10).Ticks;
    private readonly object gate = new();
    private readonly HashSet<Subscription> viewers = [];
    private readonly CancellationTokenSource stopped = new();
    private readonly TaskCompletionSource<bool> encoderReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<string>? report = log;
    private readonly string captureId = Guid.NewGuid().ToString("N");
    private bool started, closed;
    private int sourceGeneration;
    private TaskCompletionSource<RestartResult>? restart;
    private long? lastRestart;
    private long publishedThrough;
    private bool trimRestartOverlap;
    internal const string RestartOperation = "audio-restart";
    internal sealed record RestartResult(bool Restarted, string CaptureId, int SourceGeneration, int Subscribers, string? Output);
    private volatile string? output = initial.PlaybackName;
    internal string? Output => output;
    internal Task<bool> Ready => encoderReady.Task;
    internal bool Closed { get { lock (gate) return closed; } }

    // Coalesce concurrent requests. A failed open leaves the current source and subscribers intact.
    internal Task<RestartResult> Restart()
    {
        lock (gate)
        {
            if (closed || !started) throw new InvalidOperationException("There is no active shared audio capture to restart.");
            if (restart is not null) return restart.Task;
            long now = AudioStream.ClockNow;
            if (lastRestart is { } last && now - last < TimeSpan.FromSeconds(5).Ticks)
                throw new InvalidOperationException("Audio was restarted recently. Wait five seconds before trying again.");
            lastRestart = now;
            restart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return restart.Task;
        }
    }

    internal Subscription? Subscribe(string? diagnosticId = null)
    {
        lock (gate)
        {
            if (closed || viewers.Count >= 16) return null;
            var viewer = new Subscription(this, stopped.Token, diagnosticId);
            viewers.Add(viewer);
            if (!started)
            {
                started = true;
                // Keep the capture cadence independent of video jobs and network continuations.
                _ = Task.Factory.StartNew(Capture, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            return viewer;
        }
    }

    internal void Stop()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            restart?.TrySetException(new InvalidOperationException("Shared audio stopped before the restart completed."));
            restart = null;
            stopped.Cancel();
            foreach (var viewer in viewers) viewer.Complete();
        }
    }

    private void Leave(Subscription viewer)
    {
        lock (gate)
        {
            viewers.Remove(viewer);
            viewer.Complete();
            if (viewers.Count == 0) Stop();
        }
    }

    private void Capture()
    {
        IAudioCaptureSource? source = initial;
        AudioComparison? comparison = null;
        AudioThreadScheduling? scheduling = null;
        var recovery = new DiscontinuityRecovery();
        long? lastReport = null, lastReadFailure = null;
        int discontinuities = 0, reportedDiscontinuities = 0;
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            scheduling = AudioThreadScheduling.Enter(report);
            using var encoder = new AacAudioEncoder();
            encoderReady.TrySetResult(true);
            var ct = stopped.Token;
            var wake = ct.WaitHandle;
            long lastCheck = 0;
            Report(AudioEvent.CaptureOpened);
            while (!ct.IsCancellationRequested)
            {
                TaskCompletionSource<RestartResult>? requested;
                lock (gate) requested = restart;
                if (requested is not null)
                {
                    IAudioCaptureSource? replacement = null;
                    try
                    {
                        checkDesktop();
                        string endpoint = selectedOutput() ?? throw new InvalidOperationException("Windows has no active playback output.");
                        replacement = OpenPreferredCapture(endpoint, openCapture);
                        // Open/start first: opening failure must never dispose a working source.
                        if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                        encoder.ResetCapture();
                        var previous = source;
                        source = replacement;
                        replacement = null;
                        Volatile.Write(ref sourceGeneration, sourceGeneration + 1);
                        output = source.PlaybackName;
                        trimRestartOverlap = true;
                        recovery.SourceChanged();
                        previous?.Dispose();
                        Report(AudioEvent.CaptureRestarted);
                        lock (gate)
                            requested.TrySetResult(new(true, captureId, sourceGeneration, viewers.Count, output));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or ExternalException or OperationCanceledException)
                    {
                        replacement?.Dispose();
                        Report(AudioEvent.CaptureRestartFailed, hresult: ex.HResult);
                        requested.TrySetException(new InvalidOperationException("The shared audio restart failed. The previous capture was kept when replacement could not be opened.", ex));
                    }
                    catch (Exception ex)
                    {
                        replacement?.Dispose();
                        requested.TrySetException(new InvalidOperationException("Shared audio stopped before the restart completed.", ex));
                        throw;
                    }
                    finally { lock (gate) { if (ReferenceEquals(restart, requested)) restart = null; } }
                }
                if (comparison is { Expired: true })
                {
                    _ = comparison.Finish(endedEarly: false);
                    comparison = null;
                }
                if (Stopwatch.GetElapsedTime(lastCheck) >= TimeSpan.FromMilliseconds(500))
                {
                    checkDesktop();
                    if (comparisonDirectory is not null)
                        comparison ??= AudioComparison.TakeRequest(comparisonDirectory, AacAudio.Codec);
                    var replacement = FollowOutput(source);
                    if (!ReferenceEquals(replacement, source))
                    {
                        source?.Dispose();
                        source = replacement;
                        OutputChanged(source, encoder);
                        recovery.SourceChanged();
                        if (source is not null) Report(AudioEvent.CaptureOpened);
                    }
                    lastCheck = Stopwatch.GetTimestamp();
                    ReportDiscontinuities(AudioStream.ClockNow);
                }
                (long Timestamp, byte[] Samples, bool Discontinuity)? audio = null;
                try { audio = source?.Read(); }
                catch (ExternalException ex)
                {
                    source?.Dispose();
                    source = null;
                    OutputChanged(source, encoder);
                    recovery.SourceChanged();
                    long now = AudioStream.ClockNow;
                    if (lastReadFailure is null || now - lastReadFailure.Value >= ReportInterval)
                    {
                        Report(AudioEvent.CaptureReadFailed, hresult: ex.ErrorCode);
                        lastReadFailure = now;
                    }
                }
                if (audio is not { } captured)
                {
                    if (wake.WaitOne(5)) break;
                    continue;
                }
                // A fresh WASAPI client can initially return samples from before Start.
                // Preserve the Host clock; trim overlap instead of moving its timestamps backward.
                if (trimRestartOverlap)
                {
                    int rate = source!.SampleRate;
                    long overlap = publishedThrough - captured.Timestamp;
                    if (overlap > 0)
                    {
                        if (overlap >= AudioPlayout.FrameTicks(captured.Samples.Length / 4, rate)) continue;
                        long skip = (overlap * rate + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond;
                        if (skip >= captured.Samples.Length / 4) continue;
                        captured = (captured.Timestamp + AudioPlayout.FrameTicks(skip, rate), captured.Samples[(int)(skip * 4)..], captured.Discontinuity);
                    }
                    trimRestartOverlap = false;
                }
                comparison?.Capture(captured.Timestamp, source!.SampleRate, captured.Samples, captured.Discontinuity, sourceGeneration);
                if (captured.Discontinuity)
                {
                    discontinuities++;
                    encoder.ResetCapture();
                    long now = AudioStream.ClockNow;
                    ReportDiscontinuities(now);
                    if (recovery.ShouldReopen(now))
                    {
                        var replacement = FollowOutput(source, reopen: true);
                        if (!ReferenceEquals(replacement, source))
                        {
                            source?.Dispose();
                            source = replacement;
                            OutputChanged(source, encoder);
                            Report(AudioEvent.CaptureReopened, new AudioSnapshot(DiscontinuityRecovery.Threshold));
                            continue;
                        }
                    }
                }
                foreach (var (timestamp, packet) in encoder.Encode(captured.Timestamp, captured.Samples, source!.SampleRate, comparison))
                    Publish(timestamp, packet);
            }
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        catch (Exception ex) { report?.Invoke($"Audio capture stopped: {ex.GetType().Name}."); }
        finally
        {
            encoderReady.TrySetResult(false);
            if (comparison is not null) _ = comparison.Finish(endedEarly: true);
            Stop();
            source?.Dispose();
            scheduling?.Dispose();
            stopped.Dispose();
            ReportDiscontinuities(AudioStream.ClockNow, final: true);
            if (discontinuities != 0) report?.Invoke($"Audio capture discontinuities={discontinuities}.");
        }

        void ReportDiscontinuities(long now, bool final = false)
        {
            if (discontinuities == reportedDiscontinuities || !final && lastReport is { } last && now - last < ReportInterval) return;
            Report(AudioEvent.CaptureDiscontinuity, new AudioSnapshot(discontinuities - reportedDiscontinuities));
            reportedDiscontinuities = discontinuities;
            lastReport = now;
        }
    }

    private IAudioCaptureSource? FollowOutput(IAudioCaptureSource? source, bool reopen = false)
    {
        try
        {
            // Process loopback captures the pre-hardware software mix across all active
            // playback devices; only reopen it on explicit recovery, not default-device hops.
            if (!reopen && source is WindowsProcessLoopback) return source;
            string? selected = selectedOutput();
            if (!reopen && selected == source?.EndpointId) return source;
            if (selected is null) return reopen ? source : null;
            return OpenPreferredCapture(selected, openCapture);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ExternalException)
        {
            if (reopen) Report(AudioEvent.CaptureReopenFailed, new AudioSnapshot(DiscontinuityRecovery.Threshold), ex.HResult);
            return source;
        }
    }

    internal static IAudioCaptureSource OpenPreferredCapture(string endpoint, Func<string, int, IAudioCaptureSource>? open = null, Action<string>? log = null)
    {
        if (open is null)
        {
            var (_, playbackName) = WindowsAudio.DefaultPlayback();
            if (WindowsProcessLoopback.TryOpen(AacAudio.Rate, endpoint, playbackName, out var loopback, log))
                return loopback!;
        }
        return OpenEndpointCapture(endpoint, open);
    }

    internal static IAudioCaptureSource OpenEndpointCapture(string endpoint, Func<string, int, IAudioCaptureSource>? open = null)
    {
        const int unsupportedFormat = unchecked((int)0x88890008), invalidArgument = unchecked((int)0x80070057);
        open ??= WindowsAudio.OpenCapture;
        try { return open(endpoint, AacAudio.Rate); }
        catch (ExternalException ex) when (ex.ErrorCode is unsupportedFormat or invalidArgument)
        {
            // Some WASAPI endpoints accept only their mix format for loopback. Encode still resamples to AacAudio.Rate (48 kHz).
            return open(endpoint, 0);
        }
    }

    private void Report(AudioEvent reason, AudioSnapshot? timing = null, int hresult = 0, string? diagnosticId = null) =>
        diagnostics?.Invoke(reason, timing, hresult, diagnosticId ?? captureId);

    private void OutputChanged(IAudioCaptureSource? source, AacAudioEncoder encoder)
    {
        Volatile.Write(ref sourceGeneration, sourceGeneration + 1);
        output = source?.PlaybackName;
        encoder.ResetCapture();
    }

    private void Publish(long timestamp, byte[] samples)
    {
        publishedThrough = timestamp + AudioPlayout.FrameTicks(AacAudio.Frames, AacAudio.Rate);
        var packet = new Packet(timestamp, samples, sourceGeneration);
        lock (gate)
            foreach (var viewer in viewers) viewer.Write(packet);
    }

    internal readonly record struct Packet(long Timestamp, byte[] Samples, int Source);

    internal sealed class DiscontinuityRecovery
    {
        internal const int Threshold = 4;
        private static readonly long Window = TimeSpan.FromSeconds(2).Ticks;
        private static readonly long Cooldown = TimeSpan.FromSeconds(30).Ticks;
        private readonly Queue<long> recent = new(Threshold);
        private long? lastAttempt;

        internal void SourceChanged() => recent.Clear();

        internal bool ShouldReopen(long now)
        {
            if (lastAttempt is { } last && now - last < Cooldown) return false;
            while (recent.TryPeek(out long oldest) && now - oldest > Window) recent.Dequeue();
            recent.Enqueue(now);
            if (recent.Count < Threshold) return false;
            recent.Clear();
            lastAttempt = now;
            return true;
        }
    }

    internal sealed class Subscription : IDisposable
    {
        private readonly AudioCapture capture;
        private readonly CancellationToken captureStopped;
        private readonly string? diagnosticId;
        private readonly Channel<Packet> queue;
        private int overruns, disposed;
        internal Subscription(AudioCapture capture, CancellationToken captureStopped, string? diagnosticId)
        {
            this.capture = capture;
            this.captureStopped = captureStopped;
            this.diagnosticId = diagnosticId;
            queue = Channel.CreateBounded<Packet>(new BoundedChannelOptions(16)
            {
                SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
            }, _ => Interlocked.Increment(ref overruns));
        }

        internal void Write(Packet packet) => queue.Writer.TryWrite(packet);
        internal void Complete() => queue.Writer.TryComplete();

        internal async Task Send(Stream stream, CancellationToken ct)
        {
            int stale = 0, reportedStale = 0, reportedOverruns = 0;
            long? lastReport = null;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, captureStopped);
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    if (!queue.Reader.TryRead(out var packet))
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        idle.CancelAfter(TimeSpan.FromSeconds(1));
                        try { packet = await queue.Reader.ReadAsync(idle.Token); }
                        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                        { packet = new(AudioStream.ClockNow, [], Volatile.Read(ref capture.sourceGeneration)); }
                    }
                    if (packet.Source != Volatile.Read(ref capture.sourceGeneration)) continue;
                    long now = AudioStream.ClockNow;
                    bool expired = AudioStream.IsStale(packet.Timestamp, now);
                    if (expired) stale++;
                    ReportDrops(now);
                    if (expired) continue;
                    using var write = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    write.CancelAfter(TimeSpan.FromSeconds(2));
                    await AudioStream.Write(stream, packet.Timestamp, packet.Samples, write.Token);
                }
            }
            catch (OperationCanceledException) when (captureStopped.IsCancellationRequested) { }
            catch (ChannelClosedException) when (lifetime.IsCancellationRequested) { }
            finally
            {
                ReportDrops(AudioStream.ClockNow, final: true);
                if (overruns != 0 || stale != 0) capture.report?.Invoke($"Audio viewer timing: queue overruns={overruns}, stale packets={stale}.");
            }

            void ReportDrops(long now, bool final = false)
            {
                if (!final && lastReport is { } last && now - last < ReportInterval) return;
                int totalOverruns = Volatile.Read(ref overruns);
                if (totalOverruns == reportedOverruns && stale == reportedStale) return;
                capture.Report(AudioEvent.ViewerQueueDrops,
                    new AudioSnapshot(QueueOverruns: totalOverruns - reportedOverruns, StalePackets: stale - reportedStale,
                        CaptureId: capture.captureId), diagnosticId: diagnosticId);
                reportedOverruns = totalOverruns;
                reportedStale = stale;
                lastReport = now;
            }
        }

        internal async IAsyncEnumerable<(long Timestamp, byte[] Samples)> ReadPackets([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, captureStopped);
            while (!lifetime.IsCancellationRequested)
            {
                Packet packet;
                try { packet = await queue.Reader.ReadAsync(lifetime.Token); }
                catch (OperationCanceledException) { yield break; }
                catch (ChannelClosedException) { yield break; }
                if (packet.Source != Volatile.Read(ref capture.sourceGeneration)) continue;
                if (packet.Samples.Length == 0) continue;
                if (AudioStream.IsStale(packet.Timestamp, AudioStream.ClockNow)) continue;
                yield return (packet.Timestamp, packet.Samples);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) capture.Leave(this);
        }
    }
}
