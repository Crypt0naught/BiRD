namespace BetterRemoteDesktop;

// Keep submitted PCM and the endpoint's clock on one timeline after starvation.
// A cached clock/QPC pair may predate a stopped endpoint clock; projecting that
// pair to 'now' must not manufacture submitted frames during an empty interval.
internal sealed class AudioRenderClock(int rate, bool eventDriven = false, bool knownClockSlip = false)
{
    internal readonly record struct Position(long Frame, long At);
    internal readonly record struct Probe(Position? Sample, long ObservedAt)
    {
        internal Probe(long frame, long at, long observedAt) : this(new Position(frame, at), observedAt) { }
    }
    internal readonly record struct Reading(long Tail, bool DeviceClock, bool Rebased, bool ProbeFailed, long SampleAge, bool StreamBloat = false, bool PumpClock = false);
    private const long PollingProbeInterval = 250 * TimeSpan.TicksPerMillisecond;
    private const long EventProbeInterval = 40 * TimeSpan.TicksPerMillisecond;
    private const long InitialLockProbeInterval = 20 * TimeSpan.TicksPerMillisecond;
    private const long RecoveryProbeInterval = 10 * TimeSpan.TicksPerMillisecond;
    private const long MaxClockSampleAge = 1500 * TimeSpan.TicksPerMillisecond;
    // Windows 11 / Realtek audiodg.exe can grow its internal downstream pipeline buffer by +10..+40 ms
    // between GetCurrentPadding and IAudioClock::GetPosition. Those frames are genuinely buffered, not
    // dropped — WrittenFrames must NEVER be decremented (forging WrittenFrames injects permanent drift).
    // Conversely, some Intel SST / WaveRT laptop drivers advance IAudioClock::GetPosition ~1-3 ms/s slower
    // than hardware DMA actually drains GetCurrentPadding, ramping rawExtra unboundedly (19 -> 179 -> 220+ ms).
    // In event-driven mode, once gradual multi-band monotonic ramp proves continuous IAudioClock rate slip,
    // latch onto the hardware event-pump horizon (queuedTime + baselineExtra) with zero WrittenFrames mutation.
    private const long BaselineDropGuard = 5 * TimeSpan.TicksPerMillisecond;
    private const long SlipResetMargin = 8 * TimeSpan.TicksPerMillisecond;
    private const long SlipBand1Floor = 12 * TimeSpan.TicksPerMillisecond;
    private const long SlipBand2Floor = 22 * TimeSpan.TicksPerMillisecond;
    private const long SlipBand3Floor = 32 * TimeSpan.TicksPerMillisecond;
    private const long SlipLatchFloor = 36 * TimeSpan.TicksPerMillisecond;
    private const long CoarseSlipMidFloor = 10 * TimeSpan.TicksPerMillisecond;
    private const long CoarseSlipHighFloor = 55 * TimeSpan.TicksPerMillisecond;
    private const int SlipMinBandProbes = 5;
    private const int CoarseSlipMinProbes = 8;
    private const int KnownSlipWarmupProbes = 3;
    private const long BloatDriftThreshold = 160 * TimeSpan.TicksPerMillisecond;
    private const long BloatAbsoluteFloor = 200 * TimeSpan.TicksPerMillisecond;
    private const long BloatLowQueueThreshold = 60 * TimeSpan.TicksPerMillisecond;
    private const int PollingBloatConsecutiveProbes = 10;
    private const int EventBloatConsecutiveProbes = 25;
    private readonly long probeInterval = eventDriven ? EventProbeInterval : PollingProbeInterval;
    private readonly int bloatConsecutiveProbes = eventDriven ? EventBloatConsecutiveProbes : PollingBloatConsecutiveProbes;
    private Position position;
    private long nextProbe, nextRecoveryProbe;
    private long baselineExtra = -1;
    private int lowExtraStreak, bloatStreak;
    private int freshBaselineProbes, slipBand1Probes, slipBand2Probes, slipBand3Probes, coarseMidProbes, coarseHighProbes;
    private bool pumpClock;
    internal long WrittenFrames { get; private set; }
    internal long BaselineExtraTicks => baselineExtra;
    internal bool IsPumpClockLatched => pumpClock;

    internal void Written(int frames) => WrittenFrames += frames;

    internal Reading Read(long now, long queued, long latency, Func<Probe> measure)
    {
        long queuedTicks = AudioPlayout.FrameTicks(queued, rate);
        return ReadCore(now, now + queuedTicks, queuedTicks, queued > 0, adjustQueuedTimeOnMeasure: true, latency, pumpSampleAge: 0, measure);
    }

    internal Reading ReadAtQueuedTime(long now, long queuedTime, bool hasQueued, long latency, Func<Probe> measure, long pumpSampleAge = 0) =>
        ReadCore(now, queuedTime, Math.Max(0, queuedTime - now), hasQueued, adjustQueuedTimeOnMeasure: false, latency, pumpSampleAge, measure);

    private Reading ReadCore(long now, long queuedTime, long queuedTicks, bool hasQueued, bool adjustQueuedTimeOnMeasure, long latency, long pumpSampleAge, Func<Probe> measure)
    {
        if (eventDriven && pumpClock && baselineExtra >= 0 && pumpSampleAge >= 0 && pumpSampleAge <= MaxClockSampleAge)
            return new(queuedTime + baselineExtra, DeviceClock: true, Rebased: false, ProbeFailed: false, SampleAge: pumpSampleAge, StreamBloat: false, PumpClock: true);

        long fallback = queuedTime + latency;
        bool fresh = false, failed = false;
        bool regularProbe = WrittenFrames != 0 && now >= nextProbe;
        bool recoveryProbe = WrittenFrames != 0 && !hasQueued && position.At != 0 &&
            !Usable(now, queuedTime, hasQueued, out _) && now >= nextRecoveryProbe;
        if (regularProbe || recoveryProbe)
        {
            Probe measured = measure();
            bool validObservation = measured.ObservedAt >= now;
            now = Math.Max(now, measured.ObservedAt);
            if (adjustQueuedTimeOnMeasure) queuedTime = now + queuedTicks;
            fallback = queuedTime + latency;
            nextRecoveryProbe = now + RecoveryProbeInterval;
            if (validObservation && measured.Sample is { } sample && sample.At > position.At &&
                sample.At <= now && now - sample.At <= 100 * TimeSpan.TicksPerMillisecond &&
                sample.Frame >= position.Frame)
            {
                position = sample;
                fresh = true;
                nextProbe = now + probeInterval;
            }
            else
            {
                failed = true;
                nextProbe = now + (position.At == 0 ? InitialLockProbeInterval : probeInterval);
            }
        }

        if (Usable(now, queuedTime, hasQueued, out long tail))
        {
            bool streamBloat = false;
            if (fresh && hasQueued)
            {
                long rawExtra = tail - queuedTime;
                if (rawExtra >= 0)
                {
                    if (baselineExtra < 0)
                    {
                        baselineExtra = rawExtra;
                        freshBaselineProbes = 1;
                        lowExtraStreak = 0;
                        bloatStreak = 0;
                        ResetSlipBands();
                    }
                    else if (rawExtra < baselineExtra)
                    {
                        freshBaselineProbes++;
                        bloatStreak = 0;
                        ResetSlipBands();
                        // Guard against single-sample quantization dips dragging baselineExtra down to 0 ms.
                        if (rawExtra < baselineExtra - BaselineDropGuard)
                        {
                            if (++lowExtraStreak >= 2)
                            {
                                baselineExtra = (baselineExtra * 7 + rawExtra) / 8;
                                lowExtraStreak = 0;
                            }
                        }
                        else
                        {
                            lowExtraStreak = 0;
                            baselineExtra = (baselineExtra * 3 + rawExtra) / 4;
                        }
                    }
                    else
                    {
                        freshBaselineProbes++;
                        lowExtraStreak = 0;
                        long excess = rawExtra - baselineExtra;
                        if (eventDriven)
                            ObserveSlipRamp(excess);
                        long bloatLimit = Math.Max(baselineExtra + BloatDriftThreshold, BloatAbsoluteFloor);
                        if (!pumpClock && rawExtra > bloatLimit && queuedTicks < BloatLowQueueThreshold)
                        {
                            if (++bloatStreak >= bloatConsecutiveProbes)
                            {
                                streamBloat = true;
                                bloatStreak = 0;
                            }
                        }
                        else
                        {
                            bloatStreak = 0;
                        }
                    }
                    if (eventDriven && knownClockSlip && freshBaselineProbes >= KnownSlipWarmupProbes)
                        pumpClock = true;
                    if (eventDriven && pumpClock && pumpSampleAge >= 0 && pumpSampleAge <= MaxClockSampleAge)
                        return new(queuedTime + baselineExtra, DeviceClock: true, Rebased: false, ProbeFailed: false, SampleAge: pumpSampleAge, StreamBloat: false, PumpClock: true);
                }
            }
            return new(tail, true, false, failed, now - position.At, streamBloat);
        }

        bool rebased = false;
        if (fresh && position.Frame > WrittenFrames)
        {
            WrittenFrames = position.Frame + (fallback - position.At) * rate / TimeSpan.TicksPerSecond;
            rebased = true;
        }
        return new(fallback, false, rebased, failed, position.At == 0 ? 0 : now - position.At);
    }

    private void ResetSlipBands() =>
        slipBand1Probes = slipBand2Probes = slipBand3Probes = coarseMidProbes = coarseHighProbes = 0;

    private void ObserveSlipRamp(long excess)
    {
        if (excess < SlipResetMargin)
        {
            ResetSlipBands();
            return;
        }
        if (excess is >= CoarseSlipMidFloor and < CoarseSlipHighFloor)
            coarseMidProbes++;
        else if (excess >= CoarseSlipHighFloor)
            coarseHighProbes++;

        if (excess is >= SlipBand1Floor and < SlipBand2Floor)
            slipBand1Probes++;
        else if (excess is >= SlipBand2Floor and < SlipBand3Floor)
            slipBand2Probes++;
        else if (excess >= SlipBand3Floor)
            slipBand3Probes++;

        bool fineRamp = slipBand1Probes >= SlipMinBandProbes && slipBand2Probes >= SlipMinBandProbes &&
            slipBand3Probes >= SlipMinBandProbes && excess >= SlipLatchFloor;
        bool coarseRamp = coarseMidProbes >= CoarseSlipMinProbes && coarseHighProbes >= CoarseSlipMinProbes;
        if (fineRamp || coarseRamp)
            pumpClock = true;
    }

    private bool Usable(long now, long queuedTime, bool hasQueued, out long tail)
    {
        tail = position.At + AudioPlayout.FrameTicks(WrittenFrames - position.Frame, rate);
        long lowerMargin = (hasQueued ? 15 : 5) * TimeSpan.TicksPerMillisecond;
        return position.At != 0 && now >= position.At && now - position.At <= MaxClockSampleAge &&
            tail >= queuedTime - lowerMargin &&
            tail <= queuedTime + 380 * TimeSpan.TicksPerMillisecond;
    }
}
