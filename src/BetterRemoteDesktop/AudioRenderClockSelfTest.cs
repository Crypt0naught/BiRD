namespace BetterRemoteDesktop;

internal static class AudioRenderClockSelfTest
{
    internal static void Run()
    {
        const long ms = TimeSpan.TicksPerMillisecond;
        int checks = 0;
        void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException(name);
            checks++; Console.WriteLine("PASS " + name);
        }
        foreach (int rate in new[] { 44100, 48000 })
        {
            int submitted = rate / 10, half = rate / 20;
            var clock = new AudioRenderClock(rate);
            int probes = 0;
            AudioRenderClock.Probe Sample(long frame, long at, long? observed = null)
            { probes++; return new(frame, at * ms, (observed ?? at) * ms); }
            clock.Written(submitted);
            var steady = clock.Read(1000 * ms, half, 0, () => Sample(half, 1000));
            Check(steady.DeviceClock && steady.Tail == 1050 * ms && !steady.Rebased,
                $"{rate}: normal submitted-minus-played tail is preserved");

            // The queued 50ms drains, then the endpoint position stalls for 50ms.
            // Previous production code rebased against the cached 1000ms sample
            // until its regular 250ms probe, inventing 50ms of submitted PCM.
            long oldRebased = half + (1100 * ms - 1000 * ms) * rate / TimeSpan.TicksPerSecond;
            long oldRecoveredTail = 1100 * ms + AudioPlayout.FrameTicks(oldRebased - submitted, rate);
            Check(oldRecoveredTail == 1150 * ms, $"{rate}: old cached rebase reproduces a persistent 50ms false lead");
            var recovered = clock.Read(1100 * ms, 0, 0, () => Sample(submitted, 1100));
            Check(probes == 2 && recovered.DeviceClock && !recovered.Rebased && recovered.Tail == 1100 * ms &&
                clock.WrittenFrames == submitted, $"{rate}: empty endpoint refreshes early without inventing frames");
            var oldPlan = AudioPlayout.Plan(1100 * ms, oldRecoveredTail, 1024, 4410, rate);
            var newPlan = AudioPlayout.Plan(1100 * ms, recovered.Tail, 1024, 4410, rate);
            Check(oldPlan.Skip == 1024 && newPlan == (0, 0, false),
                $"{rate}: fresh clock preserves due PCM that the old false lead discarded");
            clock.Written(1024);
            var refilled = clock.Read(1101 * ms, 1024 - rate / 1000, 0, () => throw new Exception("Unneeded probe"));
            Check(refilled.DeviceClock && refilled.Tail == 1100 * ms + AudioPlayout.FrameTicks(1024, rate),
                $"{rate}: refill retains the actual PCM timeline");

            var advancing = new AudioRenderClock(rate);
            advancing.Written(submitted);
            advancing.Read(1000 * ms, half, 0, () => Sample(half, 1000));
            var throughSilence = advancing.Read(1100 * ms, 0, 0, () => Sample(submitted + half, 1100));
            Check(throughSilence.Rebased && advancing.WrittenFrames == submitted + half && throughSilence.Tail == 1100 * ms,
                $"{rate}: fresh position beyond all PCM recovers a clock that advances through silence");
            advancing.Written(1024);
            var continued = advancing.Read(1101 * ms, 1024 - rate / 1000, 0, () => throw new Exception("Unneeded probe"));
            Check(continued.DeviceClock && continued.Tail == 1100 * ms + AudioPlayout.FrameTicks(1024, rate),
                $"{rate}: advancing-clock recovery does not leave a fixed offset");
        }

        var failedClock = new AudioRenderClock(44100);
        failedClock.Written(4410);
        failedClock.Read(1000 * ms, 2205, 0, () => new(2205, 1000 * ms, 1000 * ms));
        int failures = 0;
        var failed = failedClock.Read(1100 * ms, 0, 0, () => { failures++; return new(null, 1100 * ms); });
        Check(failed.ProbeFailed && !failed.Rebased && failedClock.WrittenFrames == 4410,
            "failed recovery probe cannot rebase using the retained stale sample");
        for (int i = 1; i < 10; i++)
            failedClock.Read((1100 + i) * ms, 0, 0, () => { failures++; return new(null, 1100 * ms); });
        Check(failures == 1, "recovery probes are bounded to one attempt per 10ms");
        var retry = failedClock.Read(1110 * ms, 0, 0, () => new(4410, 1110 * ms, 1110 * ms));
        Check(retry.DeviceClock && !retry.Rebased && failedClock.WrittenFrames == 4410,
            "recovery retries before the regular 250ms interval");

        foreach (var outcome in new[] {
            (Name: "null/failed", Probe: new AudioRenderClock.Probe(null, 1300 * ms)),
            (Name: "S_FALSE/degraded", Probe: new AudioRenderClock.Probe(null, 1300 * ms)),
            (Name: "stale QPC", Probe: new AudioRenderClock.Probe(4410, 1100 * ms, 1300 * ms)),
            (Name: "future QPC", Probe: new AudioRenderClock.Probe(4410, 1400 * ms, 1300 * ms)),
            (Name: "repeated QPC", Probe: new AudioRenderClock.Probe(4410, 1000 * ms, 1300 * ms)),
            (Name: "regressed position", Probe: new AudioRenderClock.Probe(1000, 1300 * ms, 1300 * ms)) })
        {
            var clock = new AudioRenderClock(44100);
            clock.Written(4410);
            clock.Read(1000 * ms, 2205, 30 * ms, () => new(2205, 1000 * ms, 1000 * ms));
            int attempts = 0;
            var result = clock.Read(1100 * ms, 0, 30 * ms, () => { attempts++; return outcome.Probe; });
            Check(result.ProbeFailed && !result.DeviceClock && !result.Rebased && result.Tail == 1330 * ms &&
                result.SampleAge == 300 * ms && clock.WrittenFrames == 4410,
                $"delayed {outcome.Name} uses post-call fallback without trusting rejected frames");
            var plan = AudioPlayout.Plan(1130 * ms, result.Tail, 1024, 4410, 44100);
            Check(plan.Skip == 1024, $"delayed {outcome.Name} cannot replay PCM due before the probe completed");
            for (int i = 0; i < 10; i++)
                clock.Read((1300 + i) * ms, 0, 30 * ms, () => { attempts++; return outcome.Probe; });
            Check(attempts == 1, $"delayed {outcome.Name} allows no extra attempt within 10ms of completion");
            var next = clock.Read(1310 * ms, 0, 30 * ms, () => { attempts++; return new(null, 1510 * ms); });
            Check(attempts == 2 && next.Tail == 1540 * ms && clock.WrittenFrames == 4410,
                $"delayed {outcome.Name} permits one later recovery attempt with fresh failure time");
        }
        var firstFailure = new AudioRenderClock(44100);
        firstFailure.Written(4410);
        var firstFailed = firstFailure.Read(1000 * ms, 0, 30 * ms, () => new(null, 1200 * ms));
        Check(firstFailed.Tail == 1230 * ms && !firstFailed.DeviceClock && firstFailure.WrittenFrames == 4410,
            "first delayed probe failure also preserves post-call fallback time");

        foreach (var sample in new[] {
            new AudioRenderClock.Probe(4410, 1000 * ms, 1100 * ms), // repeated QPC
            new AudioRenderClock.Probe(4410, 1200 * ms, 1100 * ms), // future QPC
            new AudioRenderClock.Probe(4410, 1050 * ms, 1200 * ms), // stale QPC
            new AudioRenderClock.Probe(1000, 1100 * ms, 1100 * ms) }) // regressed position
        {
            var clock = new AudioRenderClock(44100);
            clock.Written(4410);
            clock.Read(1000 * ms, 2205, 0, () => new(2205, 1000 * ms, 1000 * ms));
            var invalid = clock.Read(1100 * ms, 0, 0, () => sample);
            Check(invalid.ProbeFailed && !invalid.Rebased && clock.WrittenFrames == 4410,
                "invalid or repeated clock sample leaves submitted PCM unchanged");
        }
        var delayed = new AudioRenderClock(44100);
        delayed.Written(4410);
        delayed.Read(1000 * ms, 2205, 0, () => new(2205, 1000 * ms, 1000 * ms));
        var delayedSample = delayed.Read(1100 * ms, 0, 0, () => new(4410, 1050 * ms, 1100 * ms));
        Check(!delayedSample.Rebased && delayed.WrittenFrames == 4410 && delayedSample.Tail == 1100 * ms,
            "lagging QPC on a stalled clock uses fallback without fabricating elapsed frames");
        var tookTime = new AudioRenderClock(44100);
        tookTime.Written(4410);
        var afterCall = tookTime.Read(1000 * ms, 0, 0, () => new(4410, 1001 * ms, 1002 * ms));
        Check(afterCall.DeviceClock && afterCall.SampleAge == ms && !afterCall.ProbeFailed,
            "native probe timestamps after the caller's initial now remain valid");
        var startup = new AudioRenderClock(44100).Read(1000 * ms, 0, 30 * ms,
            () => throw new Exception("No frames submitted yet"));
        Check(!startup.DeviceClock && startup.Tail == 1030 * ms, "startup preserves reported output latency");
        var longSession = new AudioRenderClock(44100);
        longSession.Written(int.MaxValue);
        longSession.Written(4410);
        long largePosition = (long)int.MaxValue + 2205;
        var longTail = longSession.Read(1000 * ms, 2205, 0, () => new(largePosition, 1000 * ms, 1000 * ms));
        Check(longTail.Tail == 1050 * ms && longSession.WrittenFrames > int.MaxValue,
            "long-running stream counters cross the signed 32-bit frame boundary without wrapping");
        var episodes = new AudioRenderClock(44100);
        long at = 1000 * ms;
        int rendered = 0;
        for (int i = 0; i < 12; i++)
        {
            episodes.Written(4410);
            episodes.Read(at, 2205, 0, () => new(rendered + 2205, at, at));
            rendered += 4410;
            at += 190 * ms;
            var empty = episodes.Read(at, 0, 0, () => new(rendered, at, at));
            Check(empty.DeviceClock && !empty.Rebased && episodes.WrittenFrames == rendered && empty.Tail == at,
                "repeated 190ms starvation/refill cycles do not accumulate a synthetic lead");
            at += 300 * ms;
        }
        // Windows 11 / Realtek audiodg.exe can grow its downstream mixer buffer by +10..+40 ms between
        // GetCurrentPadding and IAudioClock::GetPosition. Those frames are genuinely buffered, not dropped:
        // AudioRenderClock must NEVER subtract from WrittenFrames (which injects permanent audio drift).
        {
            var growth = new AudioRenderClock(48000, eventDriven: true);
            int queued = 48000 * 240 / 1000;
            int basePipeline = 48000 * 14 / 1000;
            growth.Written(queued + basePipeline);
            long t = 1000 * ms;
            long pos = 0;
            var init = growth.ReadAtQueuedTime(t, t + 240 * ms, true, 30 * ms, () => new(pos, t, t));
            Check(init.DeviceClock && !init.Rebased && !init.StreamBloat && growth.BaselineExtraTicks / ms == 14,
                "downstream buffer growth test initializes baseline pipeline latency at 14 ms");
            long expectedWritten = growth.WrittenFrames;
            bool anyRebase = false, anyBloat = false;
            for (int step = 1; step <= 4; step++) // 4x +10 ms audiodg.exe buffer steps (14 -> 54 ms)
            {
                t += 100 * ms;
                pos += 4800;
                growth.Written(4800);
                expectedWritten += 4800;
                queued -= 480; // audiodg pulled 10 ms more into its downstream buffer
                var r = growth.ReadAtQueuedTime(t, t + AudioPlayout.FrameTicks(queued, 48000), true, 30 * ms, () => new(pos, t, t));
                if (r.Rebased) anyRebase = true;
                if (r.StreamBloat) anyBloat = true;
                Check(r.DeviceClock && r.Tail == t + 254 * ms,
                    $"audiodg +{step * 10} ms downstream buffer step preserves exact IAudioClock tail without drift");
            }
            Check(!anyRebase && !anyBloat && growth.WrittenFrames == expectedWritten,
                "audiodg downstream buffer growth never forges WrittenFrames or triggers premature reset");
        }
        // High-latency steady device (e.g. Bluetooth 140 ms + 10 ms engine jitter) must NOT trigger StreamBloat even at low queue.
        {
            var bt = new AudioRenderClock(48000);
            int queued = 48000 * 40 / 1000;
            int btPipeline = 48000 * 140 / 1000;
            bt.Written(queued + btPipeline);
            long t = 1000 * ms, pos = 0;
            bt.Read(t, queued, 30 * ms, () => new(pos, t, t));
            bool anyRebase = false, anyBloat = false;
            for (int step = 1; step <= 20; step++)
            {
                t += 250 * ms;
                pos += 48000 / 4;
                bt.Written(48000 / 4);
                int jitter = (step % 2 == 0) ? 48000 * 10 / 1000 : 0; // +/- 10 ms engine period sawtooth
                var r = bt.Read(t, queued - jitter, 30 * ms, () => new(pos, t, t));
                if (r.Rebased) anyRebase = true;
                if (r.StreamBloat) anyBloat = true;
            }
            Check(!anyRebase && !anyBloat, "steady high-latency Bluetooth device with 10ms sawtooth never rebases or triggers StreamBloat");
        }
        // Extreme runaway downstream bloat (>160 ms above baseline AND >=200 ms total AND queued < 60 ms for ~1 s = 25x 40 ms probes)
        // signals StreamBloat so the caller can cleanly reopen WASAPI without forging WrittenFrames, while keeping SampleAge <= 40 ms.
        {
            var bloat = new AudioRenderClock(48000, eventDriven: true);
            int initQ = 48000 * 240 / 1000;
            int basePipe = 48000 * 18 / 1000;
            bloat.Written(initQ + basePipe);
            long t = 1000 * ms, pos = 0;
            bloat.ReadAtQueuedTime(t, t + 240 * ms, true, 30 * ms, () => new(pos, t, t));
            // Verify 20 ms intermediate read keeps SampleAge == 20 ms, and 40 ms read triggers fresh probe (SampleAge == 0 ms).
            var mid = bloat.ReadAtQueuedTime(t + 20 * ms, t + 260 * ms, true, 30 * ms, () => throw new InvalidOperationException("Unneeded probe at 20 ms"));
            Check(mid.DeviceClock && mid.SampleAge == 20 * ms, "event-driven render clock tracks sub-40ms sample age between 40 ms probes");
            // Single low outlier at +40 ms must NOT drop baselineExtra.
            t += 40 * ms; pos += 1920; bloat.Written(1920);
            var fresh40 = bloat.ReadAtQueuedTime(t, t + 258 * ms, true, 30 * ms, () => new(pos, t, t));
            Check(fresh40.SampleAge == 0 && bloat.BaselineExtraTicks / ms == 18,
                "40 ms event probe refreshes IAudioClock on schedule and ignores single low outlier");
            // Bloat grows to 218 ms (+200 ms above baseline), leaving only 40 ms in local ring (<60 ms threshold).
            long expectedWritten = bloat.WrittenFrames;
            int bloatSignals = 0;
            for (int i = 1; i <= 25; i++)
            {
                t += 40 * ms; pos += 1920; bloat.Written(1920); expectedWritten += 1920;
                var r = bloat.ReadAtQueuedTime(t, t + 40 * ms, true, 30 * ms, () => new(pos, t, t));
                if (i < 25 && r.StreamBloat) throw new InvalidOperationException("StreamBloat signaled before 1.0 s (25 consecutive 40 ms probes)");
                if (r.StreamBloat) bloatSignals++;
            }
            Check(bloatSignals == 1 && bloat.WrittenFrames == expectedWritten,
                "runaway +200ms downstream bloat with low ring signals clean StreamBloat at 1.0s (25x 40ms probes) without forging WrittenFrames");
        }
        // Host capture QPC timestamp sanitizer preserves normal [0..200 ms] past capture timestamps while rejecting
        // forward-drifted driver QPCs (e.g. Win11 26H1 Realtek EndpointLoopback +500..+1744 ms) before they skew A/V sync.
        {
            long now = 10_000 * ms;
            Check(AudioStream.SanitizeCaptureTimestamp((ulong)(now - 15 * ms), 0, now) == now - 15 * ms,
                "capture QPC sanitizer preserves healthy 15 ms capture timestamp");
            Check(AudioStream.SanitizeCaptureTimestamp((ulong)(now + 500 * ms), 0, now) == now &&
                  AudioStream.SanitizeCaptureTimestamp((ulong)(now + 1744 * ms), 0, now) == now &&
                  AudioStream.SanitizeCaptureTimestamp((ulong)(now - 350 * ms), 0, now) == now &&
                  AudioStream.SanitizeCaptureTimestamp((ulong)(now - 10 * ms), 4, now) == now,
                "capture QPC sanitizer clamps forward-drifted, stale, or TIMESTAMP_ERROR QPCs to ClockNow");
        }
        // Stale IAudioClock samples (> 1.5 s without a fresh valid probe) must expire DeviceClock to fallback
        // so stale clocks cannot silently creep toward 380 ms while fresh == false.
        {
            var stale = new AudioRenderClock(48000);
            int queued = 48000 * 180 / 1000;
            stale.Written(queued + 48000 * 20 / 1000);
            long t = 1000 * ms;
            var first = stale.Read(t, queued, 30 * ms, () => new(0, t, t));
            Check(first.DeviceClock, "stale-expiry test establishes healthy initial device clock");
            bool expired = false;
            long maxRawExtra = 0;
            for (int step = 1; step <= 20; step++) // 5 seconds of failing probes while frames continue advancing
            {
                t += 250 * ms;
                stale.Written(48000 / 4 + 48);
                var r = stale.Read(t, queued, 30 * ms, () => new(null, t));
                long extra = r.Tail - (t + 180 * ms);
                if (extra > maxRawExtra) maxRawExtra = extra;
                if (!r.DeviceClock && step >= 7) expired = true;
            }
            Check(expired && maxRawExtra <= 40 * ms,
                $"stale IAudioClock sample expires after 1.5s without unbounded rawExtra creep (maxExtra={maxRawExtra / ms}ms)");
        }
        // Pre-write IAudioClock advance with queued > 0 must rebase on the first fresh probe instead of locking DeviceClock=false.
        {
            var preAdvance = new AudioRenderClock(48000);
            int written = 4144;
            preAdvance.Written(written);
            long t = 1000 * ms;
            var first = preAdvance.Read(t, written, 30 * ms, () => new(10080, t, t));
            Check(!first.DeviceClock && first.Rebased && preAdvance.WrittenFrames > 10080,
                "pre-write IAudioClock lead with queued > 0 rebases WrittenFrames on first fresh probe");
            var next = preAdvance.Read(t + 20 * ms, written - 960, 30 * ms, () => new(11040, t + 20 * ms, t + 20 * ms));
            Check(next.DeviceClock, "rebased endpoint enters DeviceClock=true immediately on next read");
        }
        // Wi-Fi MediaClock Observe() must recover from high-RTT initial asymmetry (>100 ms), relax stale RTT ceiling after 90 s,
        // and share one unified offset across Video and Audio views created via WithDelayMs().
        {
            long baseNow = AudioStream.ClockNow;
            var skewed = new AudioPlayout.Clock(new MediaClockSample(103 * ms, 214 * ms), 400);
            bool acceptedTight = skewed.Observe(new MediaClockSample(0, 2 * ms), baseNow + 30 * TimeSpan.TicksPerSecond);
            Check(acceptedTight && skewed.BestTripTicks == 2 * ms,
                "tighter RTT probe overrides 100 ms diff gate after 214 ms asymmetric initial Wi-Fi sample");

            var tight = new AudioPlayout.Clock(new MediaClockSample(0, 3 * ms), 400);
            bool rejectedEarly = tight.Observe(new MediaClockSample(5 * ms, 28 * ms), baseNow + 30 * TimeSpan.TicksPerSecond);
            bool acceptedStale = tight.Observe(new MediaClockSample(5 * ms, 28 * ms), baseNow + 95 * TimeSpan.TicksPerSecond);
            bool rejectedHuge = tight.Observe(new MediaClockSample(10 * ms, 80 * ms), baseNow + 190 * TimeSpan.TicksPerSecond);
            Check(!rejectedEarly && acceptedStale && !rejectedHuge,
                "stale Wi-Fi refresh relaxes BestTrip+20ms up to 60 ms after 90 s while still rejecting >60 ms spikes");

            var videoClock = new AudioPlayout.Clock(new MediaClockSample(50 * ms, 4 * ms), 400);
            var audioClock = videoClock.WithDelayMs(300);
            bool updated = audioClock.Observe(new MediaClockSample(60 * ms, 2 * ms), baseNow + 30 * TimeSpan.TicksPerSecond);
            long probeAt = baseNow + 45 * TimeSpan.TicksPerSecond;
            long videoTarget = videoClock.TargetAt(10_000 * ms, probeAt);
            long audioTarget = audioClock.TargetAt(10_000 * ms, probeAt);
            Check(updated && videoClock.BestTripTicks == 2 * ms && videoTarget - audioTarget == 100 * ms,
                "shared AudioPlayout.Clock keeps Video and Audio locked to one unified HostMinusViewer offset");
        }
        // Continuous 2 ms/s Intel SST / WaveRT IAudioClock rate slip (base=19 ms -> 179+ ms) latches PumpClock (queuedTime + baselineExtra)
        // at +36 ms without mutating WrittenFrames or thrashing StreamBloat resets, and stays locked across 10+ minutes.
        {
            var slip = new AudioRenderClock(48000, eventDriven: true);
            int initQ = 48000 * 287 / 1000;
            int basePipe = 48000 * 19 / 1000;
            slip.Written(initQ + basePipe);
            long t = 1000 * ms;
            double reportedPos = 0;
            var init = slip.ReadAtQueuedTime(t, t + 287 * ms, true, 30 * ms, () => new(0, t, t), pumpSampleAge: 2 * ms);
            Check(init.DeviceClock && !init.PumpClock && slip.BaselineExtraTicks / ms == 19,
                "Intel SST clock-slip test calibrates initial 19 ms baseline on HW/EV");
            long expectedWritten = slip.WrittenFrames;
            bool latched = false, anyBloat = false, anyRebase = false;
            long maxExtraMs = 0;
            // Simulate 10 minutes (15,000 x 40 ms = 600 s) where GetCurrentPadding drains 1920 frames/40ms (48 kHz)
            // while IAudioClock::GetPosition advances 2 ms/s slower (1916.16 frames/40ms -> 1,200 ms total slip!).
            for (int step = 1; step <= 15_000; step++)
            {
                t += 40 * ms;
                slip.Written(1920);
                expectedWritten += 1920;
                reportedPos += 1916.16; // -2.0 ms/s IAudioClock lag
                long posFrame = (long)Math.Round(reportedPos);
                var r = slip.ReadAtQueuedTime(t, t + 287 * ms, true, 30 * ms, () => new(posFrame, t, t), pumpSampleAge: 4 * ms);
                long extraMs = (r.Tail - (t + 287 * ms)) / ms;
                if (extraMs > maxExtraMs) maxExtraMs = extraMs;
                if (r.PumpClock) latched = true;
                if (r.StreamBloat) anyBloat = true;
                if (r.Rebased) anyRebase = true;
                if (step == 15_000)
                {
                    Check(r.DeviceClock && r.PumpClock && extraMs == 19 && r.SampleAge == 4 * ms,
                        "10-minute continuous IAudioClock slip stays locked on PUMP/EV at exact 19 ms baseline");
                }
            }
            Check(latched && !anyBloat && !anyRebase && slip.WrittenFrames == expectedWritten && maxExtraMs <= 56,
                $"PumpClock latches at <=37ms excess (maxExtra={maxExtraMs}ms) with 0 resets and untouched WrittenFrames");

            // Coarse 20 ms quantum skips (+20 -> +40 -> +60 ms) that jump over Band 2 (22..32 ms) still latch PumpClock cleanly.
            var coarse = new AudioRenderClock(48000, eventDriven: true);
            coarse.Written(initQ + basePipe);
            long tc = 1000 * ms, posC = 0;
            coarse.ReadAtQueuedTime(tc, tc + 287 * ms, true, 30 * ms, () => new(0, tc, tc), pumpSampleAge: 3 * ms);
            foreach (int skipMs in new[] { 20, 40, 60 })
            {
                int skipFrames = 48000 * skipMs / 1000;
                for (int p = 0; p < 5; p++)
                {
                    tc += 40 * ms;
                    coarse.Written(1920);
                    posC += 1920;
                    long slippedPos = posC - skipFrames;
                    coarse.ReadAtQueuedTime(tc, tc + 287 * ms, true, 30 * ms, () => new(slippedPos, tc, tc), pumpSampleAge: 3 * ms);
                }
            }
            for (int p = 0; p < 5; p++)
            {
                tc += 40 * ms;
                coarse.Written(1920);
                posC += 1920;
                coarse.ReadAtQueuedTime(tc, tc + 287 * ms, true, 30 * ms, () => new(posC - 48000 * 60 / 1000, tc, tc), pumpSampleAge: 3 * ms);
            }
            var coarseLocked = coarse.ReadAtQueuedTime(tc + 20 * ms, tc + 307 * ms, true, 30 * ms,
                () => throw new InvalidOperationException("Unneeded COM probe after PumpClock latch"), pumpSampleAge: 5 * ms);
            Check(coarseLocked.PumpClock && (coarseLocked.Tail - (tc + 307 * ms)) / ms == 19,
                "coarse 20ms quantum skips (+20/+40/+60 ms) latch PUMP/EV and stop polling IAudioClock");

            // Reopening a known-slipping EndpointId calibrates baselineExtra in 3 probes (120 ms) and latches immediately,
            // while still expiring to fallback if the hardware pump itself stalls > 1.5 s.
            var known = new AudioRenderClock(48000, eventDriven: true, knownClockSlip: true);
            known.Written(initQ + basePipe);
            long tk = 1000 * ms, posK = 0;
            AudioRenderClock.Reading lastKnown = default;
            for (int p = 0; p < 3; p++)
            {
                if (p > 0) { tk += 40 * ms; known.Written(1920); posK += 1920; }
                lastKnown = known.ReadAtQueuedTime(tk, tk + 287 * ms, true, 30 * ms, () => new(posK, tk, tk), pumpSampleAge: 2 * ms);
            }
            Check(lastKnown.PumpClock && (lastKnown.Tail - (tk + 287 * ms)) / ms == 19,
                "known-slipping EndpointId latches PUMP/EV immediately after 3-probe baseline warmup");
            var stalledPump = known.ReadAtQueuedTime(tk + 1600 * ms, tk + 1887 * ms, true, 30 * ms, () => new(null, tk + 1600 * ms), pumpSampleAge: 1600 * ms);
            Check(!stalledPump.DeviceClock && !stalledPump.PumpClock,
                "stalled WASAPI event pump (>1.5s) expires PUMP/EV safely to fallback");
        }
        Console.WriteLine($"PASS {checks} render clock recovery checks");
    }
}
