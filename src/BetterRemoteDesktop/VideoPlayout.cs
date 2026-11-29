namespace BetterRemoteDesktop;

internal static class VideoPlayout
{
    private const long MaxLate = 75 * TimeSpan.TicksPerMillisecond;
    private const long MaxFuture = 2 * TimeSpan.TicksPerSecond;
    internal enum Action { Wait, Present, Skip }

    internal static long TimeUntil(AudioPlayout.Clock clock, long timestamp, long now) =>
        timestamp == 0 ? 0 : clock.TargetAt(timestamp, now) - now;

    internal static Action Decide(long remaining, long newerRemaining)
    {
        if (remaining < -MaxLate || remaining > MaxFuture || newerRemaining <= 0) return Action.Skip;
        return remaining > 0 ? Action.Wait : Action.Present;
    }
}
