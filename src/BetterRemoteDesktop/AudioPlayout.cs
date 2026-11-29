namespace BetterRemoteDesktop;

// A common capture-to-play delay leaves room for transport and output latency.
// Each renderer maps the same deadline onto its own audio output queue.
internal static class AudioPlayout
{
    internal const int DelayMs = 400;
    internal const int TargetDelayMs = 200;
    internal const int HostPreferredDelayMs = DelayMs;
    internal const int MinDelayMs = 120;
    internal const int MaxDelayMs = 400;
    internal static bool IsSupportedDelay(int delayMs) => delayMs is >= MinDelayMs and <= MaxDelayMs;
    internal const long MaxClockRoundTrip = 250 * TimeSpan.TicksPerMillisecond;
    private const long MaxQueueLead = 65 * TimeSpan.TicksPerMillisecond;
    private const long Tolerance = 3 * TimeSpan.TicksPerMillisecond;
    private const long MaxFuture = 2 * TimeSpan.TicksPerSecond;

    internal sealed class Clock
    {
        private const long StaleRefreshWindow = 90 * TimeSpan.TicksPerSecond;
        private const long RelaxedTripCeiling = 60 * TimeSpan.TicksPerMillisecond;
        private const long MaxObservationJump = 250 * TimeSpan.TicksPerMillisecond;
        private sealed record Offset(long Start, long End, long At, long BestTrip);
        private sealed class OffsetState(MediaClockSample initial)
        {
            internal readonly object Gate = new();
            internal Offset Current = new(initial.HostMinusViewerTicks, initial.HostMinusViewerTicks, AudioStream.ClockNow, initial.RoundTripTicks);
        }
        private readonly OffsetState state;
        private readonly int delayMs;

        internal Clock(MediaClockSample initial, int delayMs = AudioPlayout.DelayMs)
            : this(new OffsetState(initial), delayMs) { }

        private Clock(OffsetState state, int delayMs)
        {
            this.state = state;
            this.delayMs = IsSupportedDelay(delayMs) ? delayMs : AudioPlayout.DelayMs;
        }

        internal Clock WithDelayMs(int delayMs)
        {
            int normalized = IsSupportedDelay(delayMs) ? delayMs : AudioPlayout.DelayMs;
            return normalized == this.delayMs ? this : new Clock(state, normalized);
        }

        internal int DelayMs => delayMs;
        internal long BestTripTicks => Volatile.Read(ref state.Current).BestTrip;
        internal long Target(long captured) => TargetAt(captured, AudioStream.ClockNow);
        internal long TargetAt(long captured, long now) => captured - Estimate(Volatile.Read(ref state.Current), now)
            + delayMs * TimeSpan.TicksPerMillisecond;

        internal bool Observe(MediaClockSample sample, long now)
        {
            lock (state.Gate)
            {
                var current = Volatile.Read(ref state.Current);
                long atNow = Estimate(current, now);
                if (now < current.At || sample.RoundTripTicks > MaxClockRoundTrip) return false;
                long maxTrip = now - current.At >= StaleRefreshWindow
                    ? Math.Min(MaxClockRoundTrip, Math.Max(current.BestTrip + 20 * TimeSpan.TicksPerMillisecond, RelaxedTripCeiling))
                    : current.BestTrip + 20 * TimeSpan.TicksPerMillisecond;
                if (sample.RoundTripTicks > maxTrip) return false;
                bool tighter = sample.RoundTripTicks <= current.BestTrip;
                long diff = Math.Abs(sample.HostMinusViewerTicks - atNow);
                long maxDiff = tighter
                    ? MaxObservationJump
                    : Math.Max(100 * TimeSpan.TicksPerMillisecond, (current.BestTrip + sample.RoundTripTicks) / 2 + 15 * TimeSpan.TicksPerMillisecond);
                if (diff > maxDiff) return false;
                Volatile.Write(ref state.Current, new(atNow, sample.HostMinusViewerTicks, now, Math.Min(sample.RoundTripTicks, current.BestTrip)));
                return true;
            }
        }

        private static long Estimate(Offset offset, long now)
        {
            long limit = Math.Max(0, now - offset.At) / 1000; // Slew at no more than one millisecond per second.
            return offset.Start + Math.Clamp(offset.End - offset.Start, -limit, limit);
        }
    }

    internal static (int Silence, int Skip, bool Wait) Plan(long target, long tail, int frames, int capacity, int rate)
    {
        long delta = target - tail;
        // A discontinuous timestamp must not make the renderer wait indefinitely.
        if (delta > MaxFuture || delta <= -FrameTicks(frames, rate)) return (0, frames, false);
        if (delta > MaxQueueLead) return (0, 0, true);
        int offset = Math.Abs(delta) <= Tolerance ? 0 : (int)(delta * rate / TimeSpan.TicksPerSecond);
        int silence = Math.Max(0, offset), skip = Math.Clamp(-offset, 0, frames);
        return silence + frames - skip > capacity ? (0, 0, true) : (silence, skip, false);
    }

    internal static long FrameTicks(long frames, int rate) => frames * TimeSpan.TicksPerSecond / rate;
}
