using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal sealed class WindowsAudio : IAudioCaptureSource
{
    private static readonly ConcurrentDictionary<string, byte> SlippingEndpoints = new(StringComparer.OrdinalIgnoreCase);
    private const uint Loopback = 0x00020000;
    private const uint EventCallback = 0x00040000;
    private const uint ConvertPcm = 0x88000000;
    private const int EndpointNotFound = unchecked((int)0x80070490);
    private static readonly Guid Enumerator = new("bcde0395-e52f-467c-8e3d-c4579291692e");
    private static readonly Guid PolicyConfig = new("870af99c-171d-4f9e-af0d-e63df40c2bc9");
    private static readonly PropertyKey FriendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
    private static readonly Guid Pcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid Float = new("00000003-0000-0010-8000-00aa00389b71");
    private IAudioClient? client;
    private ICaptureClient? capture;
    private IRenderClient? render;
    private IAudioClock? audioClock;
    private WaveFormat format;
    private bool floatSamples;
    private bool renderFloat;
    private bool eventDriven;
    private bool started;
    private long startedAt;
    public int SampleRate => format.Rate;
    public string? PlaybackName { get; }
    public string? EndpointId { get; }
    private uint capacity;
    private uint wasapiCapacity;
    private long? outputLatency;
    private AudioRenderClock? renderClock;
    private bool scheduledPrimed;
    private AudioCorrection.Filter errorFilter;
    private byte[] correctionScratch = [];
    // Event-driven WASAPI playback state (all post-start COM calls stay on pumpThread under ringLock).
    private readonly object ringLock = new();
    private byte[]? ringBuffer;
    private int ringReadFrame, ringWriteFrame, ringCount;
    private uint padAfterWrite;
    private long pumpAt, nextPumpProbe;
    private AudioRenderClock.Position? lastPumpClockSample;
    private long lastPumpClockObservedAt;
    private IntPtr wasapiEvent;
    private Thread? pumpThread;
    private bool pumpStopping;
    private Exception? pumpFailure;
    internal bool SupportsScheduledPlayback => outputLatency.HasValue;
    internal bool NeedsStreamReset { get; private set; }
    internal sealed record SyncSnapshot(
        bool DeviceClock, long SampleAgeMs, long RawExtraMs, long BaselineExtraMs,
        long OutputLatencyMs, long QueuedMs, long TailLeadMs, long TargetLeadMs, long DeltaMs,
        int DecodedQueueDepth, int StreamResets, long ClockRttMs, int DelayMs, bool EventDriven = false, bool PumpClock = false);
    private SyncSnapshot? lastSyncSnapshot;
    internal SyncSnapshot? LastSyncSnapshot => Volatile.Read(ref lastSyncSnapshot);

    internal sealed class NoPlaybackDeviceException() : InvalidOperationException("Windows has no active playback output on this computer.");

    internal WindowsAudio(int playbackRate = 0) : this(FindDefaultPlayback() ?? throw new NoPlaybackDeviceException(), playbackRate) { }

    internal static WindowsAudio OpenCapture(string endpoint, int captureRate = 0) => new(FindPlayback(endpoint), 0, captureRate);

    private WindowsAudio(IDevice device, int playbackRate, int captureRate = 0)
    {
        try
        {
            if (playbackRate == 0)
            {
                PlaybackName = ReadPlaybackName(device);
                EndpointId = ReadEndpointId(device);
            }
            else
            {
                try { EndpointId = ReadEndpointId(device); } catch { }
            }
            var iid = typeof(IAudioClient).GUID;
            Check(device.Activate(ref iid, 23, IntPtr.Zero, out var instance));
            client = (IAudioClient)instance;

            if (playbackRate == 0)
            {
                InitializeCapture(client, captureRate);
                capture = (ICaptureClient)GetService(typeof(ICaptureClient).GUID);
                Check(client.Start());
                started = true;
            }
            else
            {
                long defaultPeriod = 0;
                _ = client.GetDevicePeriod(out defaultPeriod, out _);
                if (!TryInitializeEventPlayback(playbackRate, defaultPeriod))
                {
                    if (wasapiEvent != IntPtr.Zero) { CloseHandle(wasapiEvent); wasapiEvent = IntPtr.Zero; }
                    Marshal.ReleaseComObject(client);
                    client = null;
                    Check(device.Activate(ref iid, 23, IntPtr.Zero, out var fallbackInstance));
                    client = (IAudioClient)fallbackInstance;
                    _ = client.GetDevicePeriod(out defaultPeriod, out _);
                    if (!TryInitializeNativeFloatPlayback(playbackRate, bufferDuration: 2_000_000, flags: 0))
                        InitializeStereoPcm(playbackRate, ConvertPcm, bufferDuration: 2_000_000);
                    Check(client.GetBufferSize(out capacity));
                }
                render = (IRenderClient)GetService(typeof(IRenderClient).GUID);
                try { audioClock = (IAudioClock)GetService(typeof(IAudioClock).GUID); } catch { }
                bool knownSlip = eventDriven && EndpointId is { Length: > 0 } epId && SlippingEndpoints.ContainsKey(epId);
                renderClock = new(playbackRate, eventDriven, knownSlip);
                if (client.GetStreamLatency(out long latency) >= 0 && latency is >= 0 and <= 300 * TimeSpan.TicksPerMillisecond)
                {
                    // Windows 11 shared-mode WASAPI commonly returns 0 from GetStreamLatency while the engine + driver
                    // pipeline still buffers ~2-3 engine periods before IAudioClock::GetPosition calibrates.
                    long floor = defaultPeriod is > 0 and <= 100 * TimeSpan.TicksPerMillisecond
                        ? defaultPeriod * 3 : 30 * TimeSpan.TicksPerMillisecond;
                    outputLatency = latency > 0 ? latency : floor;
                }
            }
        }
        catch { Dispose(); throw; }
        finally { Marshal.ReleaseComObject(device); }
    }

    private bool TryInitializeEventPlayback(int playbackRate, long defaultPeriod)
    {
        long eventBuffer = defaultPeriod is > 0 and <= 50 * TimeSpan.TicksPerMillisecond
            ? Math.Max(defaultPeriod * 2, 200_000) : 200_000;
        if (!TryInitializeNativeFloatPlayback(playbackRate, eventBuffer, EventCallback) &&
            !TryInitializeStereoPcm(playbackRate, ConvertPcm | EventCallback, eventBuffer))
            return false;
        if (client!.GetBufferSize(out uint hwCap) < 0 || hwCap == 0 || hwCap > (uint)playbackRate / 2)
            return false;
        IntPtr ev = CreateEventW(IntPtr.Zero, false, false, IntPtr.Zero);
        if (ev == IntPtr.Zero) return false;
        if (client.SetEventHandle(ev) < 0)
        {
            CloseHandle(ev);
            return false;
        }
        wasapiEvent = ev;
        wasapiCapacity = hwCap;
        capacity = (uint)(playbackRate / 2); // 500 ms software ring buffer (eliminates decodedQueue backpressure at 400 ms playout delay)
        ringBuffer = new byte[capacity * 4];
        eventDriven = true;
        return true;
    }

    private void InitializeCapture(IAudioClient audio, int captureRate)
    {
        Check(audio.GetMixFormat(out var mix));
        try
        {
            format = Marshal.PtrToStructure<WaveFormat>(mix);
            if (captureRate != 0 && format.Rate != captureRate)
            {
                InitializeStereoPcm(captureRate, Loopback | ConvertPcm);
                return;
            }
            Guid type = format.Tag switch
            {
                1 => Pcm,
                3 => Float,
                0xfffe when format.Extra >= 22 => Marshal.PtrToStructure<Guid>(mix + 24),
                _ => Guid.Empty
            };
            floatSamples = type == Float;
            if ((type != Pcm && !floatSamples) || (floatSamples ? format.Bits != 32 : format.Bits is not (16 or 24 or 32)) ||
                format.Rate is < 8000 or > 192000 || format.Channels is < 1 or > 32 ||
                format.Align != format.Channels * (format.Bits / 8))
                throw new InvalidOperationException("The host audio device uses an unsupported mix format.");
            Check(audio.Initialize(0, Loopback, 1_000_000, 0, mix, IntPtr.Zero));
        }
        finally { Marshal.FreeCoTaskMem(mix); }
    }

    private bool TryInitializeNativeFloatPlayback(int rate, long bufferDuration, uint flags = 0)
    {
        if (client!.GetMixFormat(out var mix) < 0 || mix == IntPtr.Zero) return false;
        try
        {
            var mixFmt = Marshal.PtrToStructure<WaveFormat>(mix);
            Guid type = mixFmt.Tag switch
            {
                3 => Float,
                0xfffe when mixFmt.Extra >= 22 => Marshal.PtrToStructure<Guid>(mix + 24),
                _ => Guid.Empty
            };
            if (type != Float || mixFmt.Rate != rate || mixFmt.Channels != 2 || mixFmt.Bits != 32 || mixFmt.Align != 8)
                return false;
            if (client.Initialize(0, flags, bufferDuration, 0, mix, IntPtr.Zero) < 0)
                return false;
            format = mixFmt;
            renderFloat = true;
            return true;
        }
        finally { Marshal.FreeCoTaskMem(mix); }
    }

    private bool TryInitializeStereoPcm(int rate, uint flags, long bufferDuration) =>
        InitializeStereoPcmHr(rate, flags, bufferDuration) >= 0;

    private void InitializeStereoPcm(int rate, uint flags, long bufferDuration = 1_000_000) =>
        Check(InitializeStereoPcmHr(rate, flags, bufferDuration));

    private int InitializeStereoPcmHr(int rate, uint flags, long bufferDuration)
    {
        var pcm = new WaveFormat { Tag = 1, Channels = 2, Rate = rate, Average = rate * 4, Align = 4, Bits = 16 };
        var wave = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormat>());
        try
        {
            Marshal.StructureToPtr(pcm, wave, false);
            int hr = client!.Initialize(0, flags, bufferDuration, 0, wave, IntPtr.Zero);
            if (hr >= 0)
            {
                format = pcm;
                renderFloat = false;
            }
            return hr;
        }
        finally { Marshal.FreeCoTaskMem(wave); }
    }

    internal static (bool Available, string? Name) DefaultPlayback()
    {
        var device = FindDefaultPlayback();
        if (device is null) return (false, null);
        try { return (true, ReadPlaybackName(device)); }
        finally { Marshal.ReleaseComObject(device); }
    }

    internal sealed record PlaybackEndpoint(string Id, string Name);

    internal static PlaybackEndpoint? FindVirtualPlayback()
    {
        var enumerator = CreateEnumerator();
        try
        {
            Check(enumerator.EnumAudioEndpoints(0, 1, out var devices));
            try
            {
                PlaybackEndpoint? steam = null;
                Check(devices.GetCount(out uint count));
                for (uint index = 0; index < count; index++)
                {
                    Check(devices.Item(index, out var device));
                    try
                    {
                        var name = ReadPlaybackName(device);
                        if (name is null) continue;
                        if (name.EndsWith("(VB-Audio Virtual Cable)", StringComparison.OrdinalIgnoreCase))
                            return new PlaybackEndpoint(ReadEndpointId(device), name);
                        if (steam is null && name.EndsWith("(Steam Streaming Speakers)", StringComparison.OrdinalIgnoreCase))
                            steam = new PlaybackEndpoint(ReadEndpointId(device), name);
                    }
                    finally { Marshal.ReleaseComObject(device); }
                }
                return steam;
            }
            finally { Marshal.ReleaseComObject(devices); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    internal static string? DefaultPlaybackId(int role = 1)
    {
        var device = FindDefaultPlayback(role);
        if (device is null) return null;
        try { return ReadEndpointId(device); }
        finally { Marshal.ReleaseComObject(device); }
    }

    internal static void SetDefaultPlayback(int role, string endpoint)
    {
        // Windows exposes this on the Sound control panel's private COM interface.
        var policy = (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(PolicyConfig, throwOnError: true)!)!;
        try { Check(policy.SetDefaultEndpoint(endpoint, role)); }
        finally { Marshal.ReleaseComObject(policy); }
    }

    private static IDeviceEnumerator CreateEnumerator() =>
        (IDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(Enumerator, throwOnError: true)!)!;

    private static IDevice? FindDefaultPlayback(int role = 1)
    {
        var enumerator = CreateEnumerator();
        try
        {
            int result = enumerator.GetDefaultAudioEndpoint(0, role, out var device);
            if (result == EndpointNotFound) return null;
            Check(result);
            return device;
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    private static IDevice FindPlayback(string endpoint)
    {
        var enumerator = CreateEnumerator();
        try { Check(enumerator.GetDevice(endpoint, out var device)); return device; }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    private static string ReadEndpointId(IDevice device)
    {
        Check(device.GetId(out var id));
        try { return Marshal.PtrToStringUni(id) ?? throw new InvalidOperationException("Windows returned no playback endpoint ID."); }
        finally { Marshal.FreeCoTaskMem(id); }
    }

    private static string? ReadPlaybackName(IDevice device)
    {
        if (device.OpenPropertyStore(0, out var properties) < 0) return null;
        try
        {
            int result = properties.GetValue(in FriendlyName, out var value);
            try { return result >= 0 && value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null; }
            finally { PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(properties); }
    }

    private object GetService(Guid iid)
    {
        Check(client!.GetService(ref iid, out var service));
        return service;
    }

    public (long Timestamp, byte[] Samples, bool Discontinuity)? Read()
    {
        Check(capture!.GetNextPacketSize(out uint available));
        if (available == 0) return null;
        Check(capture.GetBuffer(out var data, out uint frames, out uint flags, out _, out ulong timestamp));
        try
        {
            if (frames is 0 or > AudioStream.MaxFrames) throw new InvalidOperationException("The audio device returned an oversized packet.");
            var output = new byte[checked((int)frames * 4)];
            if ((flags & 2) == 0)
            {
                int sampleBytes = format.Bits / 8;
                var input = new byte[checked((int)frames * format.Align)];
                Marshal.Copy(data, input, 0, input.Length);
                for (int i = 0; i < frames; i++)
                {
                    int offset = i * format.Align;
                    short left = Sample(input.AsSpan(offset, sampleBytes), floatSamples);
                    short right = format.Channels == 1 ? left : Sample(input.AsSpan(offset + sampleBytes, sampleBytes), floatSamples);
                    BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 4), left);
                    BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 4 + 2), right);
                }
            }
            long stamp = AudioStream.SanitizeCaptureTimestamp(timestamp, flags, AudioStream.ClockNow);
            return (stamp, output, (flags & 1) != 0);
        }
        finally { Check(capture.ReleaseBuffer(frames)); }
    }

    internal static short Sample(ReadOnlySpan<byte> bytes, bool floating)
    {
        if (floating)
        {
            float value = BinaryPrimitives.ReadSingleLittleEndian(bytes);
            return float.IsFinite(value) ? (short)(Math.Clamp(value, -1, 1) * short.MaxValue) : (short)0;
        }
        return bytes.Length switch
        {
            2 => BinaryPrimitives.ReadInt16LittleEndian(bytes),
            3 => BinaryPrimitives.ReadInt16LittleEndian(bytes[1..]),
            _ => BinaryPrimitives.ReadInt16LittleEndian(bytes[2..])
        };
    }

    internal bool TryPlay(byte[] samples)
    {
        uint frames = (uint)(samples.Length / 4);
        if (frames > capacity) throw new InvalidOperationException("The local audio buffer is smaller than the received packet.");
        if (eventDriven)
        {
            lock (ringLock)
            {
                if (pumpFailure is { } err) throw err;
                if (frames > capacity - (uint)ringCount || (uint)ringCount + padAfterWrite > (uint)(SampleRate / 25))
                    return false;
                WriteFramesEventLocked(samples, 0, 0, (int)frames);
                return true;
            }
        }
        Check(client!.GetCurrentPadding(out uint queued));
        if (frames > capacity - queued || queued > SampleRate / 25) return false;
        WriteFrames(samples, 0, 0, (int)frames);
        return true;
    }

    internal bool TryPlayScheduled(byte[] samples, long target, int decodedQueueDepth = 0, long clockRttTicks = 0, int delayMs = AudioPlayout.DelayMs, int streamResets = 0)
    {
        int frames = samples.Length / 4;
        if (frames > capacity) throw new InvalidOperationException("The local audio buffer is smaller than the received packet.");
        if (eventDriven)
            return TryPlayScheduledEvent(samples, frames, target, decodedQueueDepth, clockRttTicks, delayMs, streamResets);

        Check(client!.GetCurrentPadding(out uint queued));
        long now = AudioStream.ClockNow;
        var timing = renderClock!.Read(now, queued, outputLatency!.Value, MeasureRenderPosition);
        long nowAfter = AudioStream.ClockNow;
        long queuedTicks = AudioPlayout.FrameTicks(queued, SampleRate);
        return TryCommitScheduled(samples, frames, target, timing, nowAfter, nowAfter + queuedTicks, queuedTicks,
            room: (int)(capacity - queued), decodedQueueDepth, clockRttTicks, delayMs, streamResets, isEventDriven: false);
    }

    private bool TryPlayScheduledEvent(byte[] samples, int frames, long target, int decodedQueueDepth, long clockRttTicks, int delayMs, int streamResets)
    {
        lock (ringLock)
        {
            if (pumpFailure is { } err) throw err;
            long now = AudioStream.ClockNow;
            long queuedTime = !started ? now : Math.Max(now, pumpAt + AudioPlayout.FrameTicks((long)padAfterWrite + ringCount, SampleRate));
            bool hasQueued = started && ((long)padAfterWrite + ringCount > 0);
            long pumpAge = started && pumpAt > 0 ? Math.Max(0, now - pumpAt) : 0;
            var timing = renderClock!.ReadAtQueuedTime(now, queuedTime, hasQueued, outputLatency!.Value,
                () => new(lastPumpClockSample, Math.Max(now, lastPumpClockObservedAt)), pumpSampleAge: pumpAge);
            long queuedTicks = Math.Max(0, queuedTime - now);
            return TryCommitScheduled(samples, frames, target, timing, now, queuedTime, queuedTicks,
                room: (int)capacity - ringCount, decodedQueueDepth, clockRttTicks, delayMs, streamResets, isEventDriven: true);
        }
    }

    private bool TryCommitScheduled(
        byte[] samples, int frames, long target, AudioRenderClock.Reading timing, long now, long queuedTime, long queuedTicks,
        int room, int decodedQueueDepth, long clockRttTicks, int delayMs, int streamResets, bool isEventDriven)
    {
        if (timing.StreamBloat) NeedsStreamReset = true;
        if ((timing.PumpClock || timing.StreamBloat) && isEventDriven && EndpointId is { Length: > 0 } epId)
            SlippingEndpoints[epId] = 1;
        Volatile.Write(ref lastSyncSnapshot, new SyncSnapshot(
            timing.DeviceClock,
            timing.SampleAge / TimeSpan.TicksPerMillisecond,
            (timing.Tail - queuedTime) / TimeSpan.TicksPerMillisecond,
            renderClock!.BaselineExtraTicks >= 0 ? renderClock.BaselineExtraTicks / TimeSpan.TicksPerMillisecond : -1,
            outputLatency!.Value / TimeSpan.TicksPerMillisecond,
            queuedTicks / TimeSpan.TicksPerMillisecond,
            (timing.Tail - now) / TimeSpan.TicksPerMillisecond,
            (target - now) / TimeSpan.TicksPerMillisecond,
            (target - timing.Tail) / TimeSpan.TicksPerMillisecond,
            decodedQueueDepth, streamResets,
            clockRttTicks / TimeSpan.TicksPerMillisecond, delayMs, EventDriven: isEventDriven, PumpClock: timing.PumpClock));
        if (scheduledPrimed)
        {
            long smoothedDelta = errorFilter.Smooth(target - timing.Tail);
            int correction = AudioCorrection.Frames(smoothedDelta, frames, SampleRate);
            if (correction != 0)
            {
                int correctedFrames = frames + correction;
                if (correctedFrames > room) return false;
                byte[] resampled = AudioCorrection.Resample(samples, correctedFrames, ref correctionScratch);
                if (isEventDriven) WriteFramesEventLocked(resampled, 0, 0, correctedFrames);
                else WriteFrames(resampled, 0, 0, correctedFrames);
                return true;
            }
        }
        var (silence, skip, wait) = AudioPlayout.Plan(target, timing.Tail, frames, room, SampleRate);
        if (wait) return false;
        if (silence != 0 || skip != 0) errorFilter.Reset();
        if (skip < frames)
        {
            if (isEventDriven) WriteFramesEventLocked(samples, silence, skip, frames - skip);
            else WriteFrames(samples, silence, skip, frames - skip);
            if (timing.DeviceClock || (startedAt != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(startedAt) >= TimeSpan.FromMilliseconds(500)))
                scheduledPrimed = true;
        }
        return true;
    }

    private void WriteFramesEventLocked(byte[] samples, int silence, int skip, int frames)
    {
        EnqueueRingLocked(samples, silence, skip, frames);
        if (!started)
        {
            DrainRingToWasapiLocked(wasapiCapacity);
            padAfterWrite = wasapiCapacity;
            pumpAt = AudioStream.ClockNow;
            nextPumpProbe = pumpAt + 20 * TimeSpan.TicksPerMillisecond;
            Check(client!.Start());
            started = true;
            startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            pumpThread = new Thread(EventPumpLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "BiRD WASAPI pump"
            };
            pumpThread.Start();
        }
    }

    private void EnqueueRingLocked(byte[] samples, int silence, int skip, int frames)
    {
        int cap = (int)capacity;
        byte[] ring = ringBuffer!;
        int remSilence = silence;
        while (remSilence > 0)
        {
            int chunk = Math.Min(remSilence, cap - ringWriteFrame);
            Array.Clear(ring, ringWriteFrame * 4, chunk * 4);
            ringWriteFrame = (ringWriteFrame + chunk) % cap;
            remSilence -= chunk;
        }
        int srcFrame = skip;
        int remFrames = frames;
        while (remFrames > 0)
        {
            int chunk = Math.Min(remFrames, cap - ringWriteFrame);
            Buffer.BlockCopy(samples, srcFrame * 4, ring, ringWriteFrame * 4, chunk * 4);
            ringWriteFrame = (ringWriteFrame + chunk) % cap;
            srcFrame += chunk;
            remFrames -= chunk;
        }
        int total = silence + frames;
        ringCount += total;
        renderClock!.Written(total);
    }

    private unsafe void DrainRingToWasapiLocked(uint frameCount)
    {
        Check(render!.GetBuffer(frameCount, out var buffer));
        int fillSilence = 0;
        try
        {
            int cap = (int)capacity;
            byte[] ring = ringBuffer!;
            int toTake = Math.Min((int)frameCount, ringCount);
            fillSilence = (int)frameCount - toTake;
            int written = 0;
            while (written < toTake)
            {
                int chunk = Math.Min(toTake - written, cap - ringReadFrame);
                if (renderFloat)
                {
                    float* dst = (float*)buffer + written * 2;
                    ReadOnlySpan<short> src = MemoryMarshal.Cast<byte, short>(ring.AsSpan(ringReadFrame * 4, chunk * 4));
                    const float scale = 1f / 32768f;
                    for (int i = 0; i < src.Length; i++) dst[i] = src[i] * scale;
                }
                else
                {
                    Marshal.Copy(ring, ringReadFrame * 4, buffer + written * 4, chunk * 4);
                }
                ringReadFrame = (ringReadFrame + chunk) % cap;
                written += chunk;
            }
            ringCount -= toTake;
            if (fillSilence > 0)
            {
                if (renderFloat) new Span<float>((float*)buffer + toTake * 2, fillSilence * 2).Clear();
                else new Span<byte>((byte*)buffer + toTake * 4, fillSilence * 4).Clear();
            }
        }
        finally { Check(render.ReleaseBuffer(frameCount, 0)); }
        if (fillSilence > 0) renderClock!.Written(fillSilence);
    }

    private void EventPumpLoop()
    {
        AudioThreadScheduling? scheduling = null;
        try
        {
            scheduling = AudioThreadScheduling.Enter(null);
            while (!Volatile.Read(ref pumpStopping))
            {
                WaitForSingleObject(wasapiEvent, 50);
                if (Volatile.Read(ref pumpStopping)) break;
                lock (ringLock)
                {
                    if (pumpStopping || client is null || render is null) break;
                    Check(client.GetCurrentPadding(out uint pad));
                    uint avail = pad < wasapiCapacity ? wasapiCapacity - pad : 0;
                    if (avail > 0)
                    {
                        DrainRingToWasapiLocked(avail);
                        padAfterWrite = pad + avail;
                        pumpAt = AudioStream.ClockNow;
                    }
                    else
                    {
                        padAfterWrite = pad;
                        if (pad == 0 && ringCount == 0) pumpAt = AudioStream.ClockNow;
                    }
                    long now = AudioStream.ClockNow;
                    if (!renderClock!.IsPumpClockLatched && now >= nextPumpProbe)
                    {
                        var probe = MeasureRenderPosition();
                        if (probe.Sample is not null)
                        {
                            lastPumpClockSample = probe.Sample;
                            lastPumpClockObservedAt = probe.ObservedAt;
                            nextPumpProbe = probe.ObservedAt + 40 * TimeSpan.TicksPerMillisecond;
                        }
                        else
                        {
                            nextPumpProbe = probe.ObservedAt + 20 * TimeSpan.TicksPerMillisecond;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lock (ringLock) { if (!pumpStopping) pumpFailure = ex; }
        }
        finally { scheduling?.Dispose(); }
    }

    private AudioRenderClock.Probe MeasureRenderPosition()
    {
        long observed = AudioStream.ClockNow;
        AudioRenderClock.Position? measured = null;
        if (audioClock is { } clock && clock.GetFrequency(out ulong frequency) == 0 && frequency != 0 &&
            clock.GetPosition(out ulong position, out ulong qpc) == 0 && position != 0 && qpc <= long.MaxValue)
        {
            long at = (long)qpc;
            if (at > observed && at - observed <= TimeSpan.TicksPerMillisecond / 2) at = observed;
            measured = new((long)Math.Round((double)position * SampleRate / frequency), at);
        }
        return new(measured, observed);
    }

    private unsafe void WriteFrames(byte[] samples, int silence, int skip, int frames)
    {
        uint total = (uint)(silence + frames);
        Check(render!.GetBuffer(total, out var buffer));
        try
        {
            if (renderFloat)
            {
                float* dst = (float*)buffer;
                int silentSamples = silence * 2;
                if (silentSamples != 0) new Span<float>(dst, silentSamples).Clear();
                ReadOnlySpan<short> src = MemoryMarshal.Cast<byte, short>(samples.AsSpan(skip * 4, frames * 4));
                dst += silentSamples;
                const float scale = 1f / 32768f;
                for (int i = 0; i < src.Length; i++) dst[i] = src[i] * scale;
            }
            else
            {
                if (silence != 0) new Span<byte>((byte*)buffer, silence * 4).Clear();
                Marshal.Copy(samples, skip * 4, buffer + silence * 4, frames * 4);
            }
        }
        finally { Check(render.ReleaseBuffer(total, 0)); }
        // Defer playback client.Start() until the first frames are queued so WaveRT/Realtek
        // endpoints cannot advance IAudioClock::GetPosition() through pre-write silence.
        if (!started)
        {
            Check(client!.Start());
            started = true;
            startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        renderClock!.Written((int)total);
    }

    private static void Check(int result)
    {
        if (result < 0) Marshal.ThrowExceptionForHR(result);
    }

    public void Dispose()
    {
        Thread? pump;
        lock (ringLock)
        {
            pumpStopping = true;
            pump = pumpThread;
            pumpThread = null;
        }
        if (wasapiEvent != IntPtr.Zero) SetEvent(wasapiEvent);
        if (pump is not null && !ReferenceEquals(pump, Thread.CurrentThread))
            try { pump.Join(TimeSpan.FromSeconds(1)); } catch { }
        if (started) client?.Stop();
        if (wasapiEvent != IntPtr.Zero) { CloseHandle(wasapiEvent); wasapiEvent = IntPtr.Zero; }
        if (audioClock is not null) Marshal.ReleaseComObject(audioClock);
        if (capture is not null) Marshal.ReleaseComObject(capture);
        if (render is not null) Marshal.ReleaseComObject(render);
        if (client is not null) Marshal.ReleaseComObject(client);
        started = false;
        audioClock = null;
        capture = null;
        render = null;
        client = null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateEventW(IntPtr attributes, bool manualReset, bool initialState, IntPtr name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetEvent(IntPtr handle);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        internal ushort Tag, Channels;
        internal int Rate, Average;
        internal ushort Align, Bits, Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid format, int id)
    {
        internal readonly Guid Format = format;
        internal readonly int Id = id;
    }

    // The native union includes a count plus pointer and is 16 bytes on x64.
    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyValue
    {
        internal ushort Type, Reserved1, Reserved2, Reserved3;
        internal IntPtr Pointer, UnionPadding;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropertyValue value);

    [ComImport, Guid("a95664d2-9614-4f35-a746-de8db63617e6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice endpoint);
    }

    [ComImport, Guid("0bd7a1be-7a1a-44db-8397-cc5392387b5e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IDevice endpoint);
    }

    [ComImport, Guid("d666063f-1587-4e43-81f1-b948e807363f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore properties);
        [PreserveSig] int GetId(out IntPtr id);
    }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        // Unused entries retain the native vtable order.
        void GetMixFormat();
        void GetDeviceFormat();
        void ResetDeviceFormat();
        void SetDeviceFormat();
        void GetProcessingPeriod();
        void SetProcessingPeriod();
        void GetShareMode();
        void SetShareMode();
        void GetPropertyValue();
        void SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(in PropertyKey key, out PropertyValue value);
    }

    [ComImport, Guid("1cb9ad4c-dbfa-4c32-b178-c2f568a703b2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int mode, uint flags, long duration, long periodicity, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int mode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("cd63314f-3fba-4a1b-812c-ef96358728e7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClock
    {
        [PreserveSig] int GetFrequency(out ulong frequency);
        [PreserveSig] int GetPosition(out ulong position, out ulong qpc);
        [PreserveSig] int GetCharacteristics(out uint characteristics);
    }

    [ComImport, Guid("c8adbd64-e71e-48a0-a4de-185c395cd317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong position, out ulong timestamp);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("f294acfc-3146-4483-a7bf-addca7c260e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr buffer);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }
}
