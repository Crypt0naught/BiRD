using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

// Windows 10 2004+ (Build 19041) / Windows 11 Process Loopback capture source.
// Captures the pre-hardware software mix inside Windows Audio Engine (audiodg.exe),
// excluding only BiRD's own process tree. This completely bypasses hardware WaveRT
// driver DMA ring buffers and APOs (e.g., Senary Audio's 2,560-frame stale-read race).
internal sealed class WindowsProcessLoopback : IAudioCaptureSource
{
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";
    private const uint AudclntStreamFlagsLoopback = 0x00020000;
    private const uint AudclntStreamFlagsAutoConvertPcm = 0x80000000;
    private const uint AudclntStreamFlagsSrcDefaultQuality = 0x08000000;
    private const int AudioClientActivationTypeProcessLoopback = 1;
    private const int ProcessLoopbackModeExcludeTargetProcessTree = 1;
    private const ushort VtBlob = 65;

    private IAudioClient? client;
    private ICaptureClient? capture;
    private bool started;
    public int SampleRate { get; }
    public string? PlaybackName { get; }
    public string? EndpointId { get; }

    internal static bool IsSupportedOs => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

    private WindowsProcessLoopback(IAudioClient client, int sampleRate, string? endpointId, string? playbackName)
    {
        this.client = client;
        SampleRate = sampleRate;
        EndpointId = endpointId;
        PlaybackName = string.IsNullOrWhiteSpace(playbackName)
            ? "System Audio (Process Loopback)"
            : playbackName + " (Process Loopback)";
        try
        {
            InitializePcm16(client, sampleRate);
            var iid = typeof(ICaptureClient).GUID;
            Check(client.GetService(ref iid, out var svc));
            capture = (ICaptureClient)svc;
            Check(client.Start());
            started = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static bool TryOpen(int preferredRate, string? endpointId, string? playbackName,
        out IAudioCaptureSource? source, Action<string>? log = null)
    {
        source = null;
        if (!IsSupportedOs) return false;
        int rate = preferredRate > 0 ? preferredRate : AacAudio.Rate;
        try
        {
            source = Open(rate, endpointId, playbackName);
            return true;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or TimeoutException)
        {
            // Retry at alternate standard rate if preferred rate wasn't accepted directly; AacAudioEncoder resamples cleanly.
            int fallbackRate = rate == AacAudio.Rate ? AacAudio.LegacyRate : AacAudio.Rate;
            try
            {
                source = Open(fallbackRate, endpointId, playbackName);
                return true;
            }
            catch (Exception exAlt) when (exAlt is ExternalException or InvalidOperationException or TimeoutException)
            {
                log?.Invoke($"Process loopback unavailable ({rate}Hz: 0x{ex.HResult:X8}, {fallbackRate}Hz: 0x{exAlt.HResult:X8}); falling back to endpoint loopback.");
                return false;
            }
        }
    }

    internal static WindowsProcessLoopback Open(int sampleRate = AacAudio.Rate, string? endpointId = null, string? playbackName = null)
    {
        if (!IsSupportedOs)
            throw new PlatformNotSupportedException("Process loopback requires Windows 10 Build 19041 or newer.");

        var activation = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationTypeProcessLoopback,
            TargetProcessId = (uint)Environment.ProcessId,
            ProcessLoopbackMode = ProcessLoopbackModeExcludeTargetProcessTree
        };

        IntPtr paramsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<AudioClientActivationParams>());
        try
        {
            Marshal.StructureToPtr(activation, paramsPtr, false);
            var variant = new BlobPropVariant
            {
                Vt = VtBlob,
                CbSize = (uint)Marshal.SizeOf<AudioClientActivationParams>(),
                BlobData = paramsPtr
            };

            var handler = new CompletionHandler();
            var iid = typeof(IAudioClient).GUID;
            Check(ActivateAudioInterfaceAsync(VirtualAudioDeviceProcessLoopback, ref iid, ref variant, handler, out var op));
            try
            {
                if (!handler.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Timed out activating Windows Process Loopback audio interface.");
                Check(handler.ActivateHr);
                if (handler.AudioClient is not IAudioClient audioClient)
                    throw new InvalidOperationException($"Windows did not return an IAudioClient for process loopback (hr=0x{handler.ActivateHr:X8}, obj={handler.AudioClient?.GetType().FullName ?? "null"}, apt={Thread.CurrentThread.GetApartmentState()}).");
                return new WindowsProcessLoopback(audioClient, sampleRate, endpointId, playbackName);
            }
            finally
            {
                if (op is not null) Marshal.ReleaseComObject(op);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(paramsPtr);
        }
    }

    private static void InitializePcm16(IAudioClient audio, int rate)
    {
        var fmt = new WaveFormat
        {
            Tag = 1,
            Channels = 2,
            Rate = rate,
            Average = rate * 4,
            Align = 4,
            Bits = 16,
            Extra = 0
        };
        IntPtr wave = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormat>());
        try
        {
            Marshal.StructureToPtr(fmt, wave, false);
            // Process loopback accepts stereo 16-bit PCM directly with LOOPBACK;
            // fall back to adding AUTOCONVERTPCM if Windows asks for explicit conversion.
            int hr = audio.Initialize(0, AudclntStreamFlagsLoopback, 1_000_000, 0, wave, IntPtr.Zero);
            if (hr < 0)
            {
                hr = audio.Initialize(0, AudclntStreamFlagsLoopback | AudclntStreamFlagsAutoConvertPcm | AudclntStreamFlagsSrcDefaultQuality,
                    1_000_000, 0, wave, IntPtr.Zero);
            }
            Check(hr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(wave);
        }
    }

    public (long Timestamp, byte[] Samples, bool Discontinuity)? Read()
    {
        Check(capture!.GetNextPacketSize(out uint available));
        if (available == 0) return null;
        Check(capture.GetBuffer(out var data, out uint frames, out uint flags, out _, out ulong timestamp));
        byte[] output;
        try
        {
            if (frames == 0) return null;
            if (frames > AudioStream.MaxFrames)
                throw new InvalidOperationException("Process loopback returned an oversized packet.");
            output = new byte[checked((int)frames * 4)];
            if ((flags & 2) == 0) // Not AUDCLNT_BUFFERFLAGS_SILENT
                Marshal.Copy(data, output, 0, output.Length);
        }
        finally
        {
            Check(capture.ReleaseBuffer(frames));
        }
        long stamp = AudioStream.SanitizeCaptureTimestamp(timestamp, flags, AudioStream.ClockNow);
        return (stamp, output, (flags & 1) != 0);
    }

    public void Dispose()
    {
        if (started)
        {
            try { client?.Stop(); } catch { }
            started = false;
        }
        if (capture is not null) { Marshal.ReleaseComObject(capture); capture = null; }
        if (client is not null) { Marshal.ReleaseComObject(client); client = null; }
    }

    private static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    // Detects cyclic stale-ring-buffer reads (e.g., Senary Audio's 2,560-frame @ 48 kHz = 53.333 ms wrap).
    internal static (int StalePackets, int ActivePackets, double StalePercent, double Rms) AnalyzeStaleRing(
        IReadOnlyList<short> leftChannel, int sampleRate)
    {
        int lag = (int)Math.Round(2560.0 * sampleRate / 48000.0);
        int period = (int)Math.Round(480.0 * sampleRate / 48000.0);
        int n = leftChannel.Count;
        if (n < lag + period * 2) return (0, 0, 0, 0);

        double sumSq = 0;
        for (int i = 0; i < n; i++) sumSq += (double)leftChannel[i] * leftChannel[i];
        double rms = Math.Sqrt(sumSq / n) / 32768.0;

        int stale = 0, active = 0;
        int totalPackets = n / period;
        for (int pkt = (lag / period) + 2; pkt < totalPackets; pkt++)
        {
            int b = pkt * period;
            long pktAbs = 0;
            for (int k = 0; k < period; k++) pktAbs += Math.Abs(leftChannel[b + k]);
            if (pktAbs / period < 400) continue;
            active++;

            bool hit = false;
            for (int off = 0; off <= period - 32; off += 16)
            {
                int t = b + off;
                long wAbs = 0, err = 0;
                for (int k = 0; k < 32; k++)
                {
                    int cur = leftChannel[t + k];
                    wAbs += Math.Abs(cur);
                    err += Math.Abs(cur - leftChannel[t - lag + k]);
                }
                double wMean = wAbs / 32.0;
                double eMean = err / 32.0;
                if (wMean >= 400 && eMean < 180 && eMean < wMean * 0.15)
                {
                    hit = true;
                    break;
                }
            }
            if (hit) stale++;
        }
        double pct = active == 0 ? 0 : 100.0 * stale / active;
        return (stale, active, Math.Round(pct, 2), Math.Round(rms, 5));
    }

    // Read-only side-by-side probe comparing Process Loopback vs Endpoint Loopback without modifying Host state.
    internal static object RunComparisonProbe(int seconds)
    {
        seconds = Math.Clamp(seconds, 2, 20);
        var (avail, defaultName) = WindowsAudio.DefaultPlayback();
        string? endpointId = WindowsAudio.DefaultPlaybackId();

        static object CaptureOne(string mode, Func<IAudioCaptureSource> opener, int durationSec)
        {
            var left = new List<short>(durationSec * 48000);
            int packets = 0, discontinuities = 0, rate = 0;
            string? playbackName = null;
            try
            {
                using var src = opener();
                rate = src.SampleRate;
                playbackName = src.PlaybackName;
                var deadline = DateTimeOffset.UtcNow.AddSeconds(durationSec);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    var chunk = src.Read();
                    if (chunk is null) { Thread.Sleep(4); continue; }
                    packets++;
                    if (chunk.Value.Discontinuity) discontinuities++;
                    var samples = MemoryMarshal.Cast<byte, short>(chunk.Value.Samples.AsSpan());
                    for (int i = 0; i < samples.Length; i += 2) left.Add(samples[i]);
                }
                var (stale, active, pct, rms) = AnalyzeStaleRing(left, rate);
                return new
                {
                    ok = true, mode, playbackName, sampleRate = rate, packets, frames = left.Count,
                    discontinuities, rms, activePackets = active, stale2560Packets = stale, stale2560Percent = pct
                };
            }
            catch (Exception ex)
            {
                return new { ok = false, mode, error = $"{ex.GetType().Name}: {ex.Message} (0x{ex.HResult:X8})" };
            }
        }

        object? procResult = null, endpResult = null;
        var t1 = new Thread(() => procResult = CaptureOne("process-loopback", () => Open(AacAudio.Rate, endpointId, defaultName), seconds));
        var t2 = new Thread(() => endpResult = avail && endpointId is not null
            ? CaptureOne("endpoint-loopback", () => AudioCapture.OpenEndpointCapture(endpointId), seconds)
            : new { ok = false, mode = "endpoint-loopback", error = "No active playback endpoint." });
        t1.Start(); t2.Start();
        t1.Join(); t2.Join();
        return new { machine = Environment.MachineName, osSupported = IsSupportedOs, defaultPlayback = defaultName, durationSeconds = seconds, processLoopback = procResult, endpointLoopback = endpResult };
    }

    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly ManualResetEventSlim done = new(false);
        internal int ActivateHr { get; private set; } = unchecked((int)0x80004005);
        internal object? AudioClient { get; private set; }

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                int hr = operation.GetActivateResult(out int activateHr, out object? activated);
                ActivateHr = hr < 0 ? hr : activateHr;
                AudioClient = activated;
            }
            catch (Exception ex)
            {
                ActivateHr = ex.HResult;
            }
            finally
            {
                done.Set();
            }
            return 0;
        }

        internal bool Wait(TimeSpan timeout)
        {
            try { return done.Wait(timeout); }
            finally { done.Dispose(); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        internal int ActivationType;
        internal uint TargetProcessId;
        internal int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct BlobPropVariant
    {
        [FieldOffset(0)] internal ushort Vt;
        [FieldOffset(8)] internal uint CbSize;
        [FieldOffset(16)] internal IntPtr BlobData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        internal ushort Tag, Channels;
        internal int Rate, Average;
        internal ushort Align, Bits, Extra;
    }

    [DllImport("mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        ref BlobPropVariant activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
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

    [ComImport, Guid("c8adbd64-e71e-48a0-a4de-185c395cd317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong position, out ulong timestamp);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
