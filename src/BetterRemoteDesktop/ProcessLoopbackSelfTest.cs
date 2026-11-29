using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal static class ProcessLoopbackSelfTest
{
    internal static void Run()
    {
        // 1. Clean multi-tone PCM at 44.1 kHz & 48 kHz must report 0% stale -2560 ring corruption.
        foreach (int rate in new[] { 44_100, 48_000 })
        {
            short[] clean = GenerateComplexSignal(rate, seconds: 2.0);
            var (staleClean, activeClean, pctClean, rmsClean) = WindowsProcessLoopback.AnalyzeStaleRing(clean, rate);
            if (activeClean < 100 || pctClean > 1.0 || rmsClean < 0.1)
                throw new InvalidOperationException($"Clean {rate} Hz signal misclassified (stale={staleClean}/{activeClean}, pct={pctClean}%, rms={rmsClean}).");

            // 2. Inject exact Senary Audio -2560-frame (53.333 ms) periodic stale splice (48 frames @ 48 kHz).
            short[] corrupted = (short[])clean.Clone();
            int lag = (int)Math.Round(2560.0 * rate / 48_000.0);
            int period = (int)Math.Round(480.0 * rate / 48_000.0);
            int spliceWidth = (int)Math.Round(48.0 * rate / 48_000.0);
            for (int pkt = (lag / period) + 1; pkt < corrupted.Length / period; pkt++)
            {
                int start = pkt * period + (period / 2);
                for (int k = 0; k < spliceWidth && start + k < corrupted.Length; k++)
                    corrupted[start + k] = corrupted[start + k - lag];
            }
            var (staleBad, activeBad, pctBad, _) = WindowsProcessLoopback.AnalyzeStaleRing(corrupted, rate);
            if (pctBad < 90.0)
                throw new InvalidOperationException($"Injected {rate} Hz -2560 ring corruption not detected (stale={staleBad}/{activeBad}, pct={pctBad}%).");
            Console.WriteLine($"PASS {rate} Hz stale-ring detector: clean={pctClean}%, injected(-2560)={pctBad}%");
        }

        // 3. Live Process Loopback + AAC-LC encode/decode roundtrip (on Windows 10 2004+ / Windows 11).
        // ActivateAudioInterfaceAsync returns an MTA-bound IAudioClient; run on an MTA worker thread as Host does.
        if (WindowsProcessLoopback.IsSupportedOs)
        {
            Task.Run(() =>
            {
                using var loopback = WindowsProcessLoopback.Open(AacAudio.Rate);
                using var encoder = new AacAudioEncoder();
                using var decoder = new AacAudioDecoder();
                int packets = 0, encoded = 0, decoded = 0, discontinuities = 0;
                var deadline = DateTimeOffset.UtcNow.AddMilliseconds(600);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    var chunk = loopback.Read();
                    if (chunk is null) { Thread.Sleep(4); continue; }
                    packets++;
                    if (chunk.Value.Discontinuity) discontinuities++;
                    foreach (var (ts, aac) in encoder.Encode(chunk.Value.Timestamp, chunk.Value.Samples, loopback.SampleRate))
                    {
                        encoded++;
                        if (decoder.Decode(aac, ts) is not null) decoded++;
                    }
                }
                if (packets < 30 || encoded < 10 || decoded < 8 || discontinuities != 0)
                    throw new InvalidOperationException($"Live Process Loopback + AAC roundtrip failed (pkts={packets}, enc={encoded}, dec={decoded}, disc={discontinuities}).");
                Console.WriteLine($"PASS live Process Loopback ({loopback.SampleRate} Hz) -> AAC-LC encode ({encoded}) -> decode ({decoded}), discontinuities={discontinuities}");
            }).GetAwaiter().GetResult();
        }
    }

    private static short[] GenerateComplexSignal(int rate, double seconds)
    {
        int n = (int)(rate * seconds);
        var buf = new short[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate;
            // Non-periodic chirp + incommensurate tones so natural autocorrelation at -53.333ms is near zero.
            double v = 0.25 * Math.Sin(2 * Math.PI * (211.0 * t + 180.0 * t * t))
                     + 0.20 * Math.Sin(2 * Math.PI * 523.7 * t)
                     + 0.15 * Math.Sin(2 * Math.PI * 1317.3 * t);
            buf[i] = (short)Math.Clamp(v * short.MaxValue, short.MinValue, short.MaxValue);
        }
        return buf;
    }
}
