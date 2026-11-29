using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record MediaClockReply(long ReceivedTicks, long SentTicks);

// Video and audio capture timestamps share the Host's monotonic clock. The
// viewer measures its offset on the actual BiRD route, independent of UTC.
internal sealed record MediaClockSample(long HostMinusViewerTicks, long RoundTripTicks)
{
    internal static MediaClockSample? Measure(long viewerSent, MediaClockReply host, long viewerReceived)
    {
        long duration = viewerReceived - viewerSent, processing = host.SentTicks - host.ReceivedTicks;
        if (viewerSent <= 0 || viewerReceived < viewerSent || host.ReceivedTicks <= 0 || host.SentTicks < host.ReceivedTicks || duration < processing ||
            duration > TimeSpan.TicksPerSecond * 2) return null;
        long offset = host.ReceivedTicks + processing / 2 - (viewerSent + duration / 2);
        return new(offset, duration - processing);
    }

    internal long ViewerTime(long hostTime) => hostTime - HostMinusViewerTicks;
}

public sealed partial class Remote
{
    internal const string MediaClockOperation = "media-clock-v1";
    internal async Task<MediaClockSample?> CheckMediaClock(CancellationToken ct)
    {
        if (!SupportsMediaClock) return null;
        MediaClockSample? best = null;
        for (int i = 0; i < 4; i++)
        {
            long sent = AudioStream.ClockNow;
            var data = await Call(new Request(MediaClockOperation), ct);
            long received = AudioStream.ClockNow;
            if (data.Deserialize<MediaClockReply>(Wire.Json) is not { } reply) continue;
            if (MediaClockSample.Measure(sent, reply, received) is { } sample &&
                (best is null || sample.RoundTripTicks < best.RoundTripTicks)) best = sample;
        }
        return best;
    }

    internal async Task RefreshPlayoutClock(AudioPlayout.Clock clock, bool audio, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stop);
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(stop);
                probe.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    if (await ProbePlayoutClock(audio, probe.Token) is { } sample) clock.Observe(sample, AudioStream.ClockNow);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or
                    OperationCanceledException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException or JsonException) { }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal async Task<MediaClockSample?> ProbePlayoutClock(bool audio, CancellationToken ct)
    {
        var pinned = PinnedRoute;
        if (RelayUrl is { } relay) pinned = pinned with { Cloud = pinned.Cloud.Where(item => item.Url == relay).ToArray() };
        await using var probe = await Open(pinned, ct, progress: null, audio: audio);
        return await probe.CheckMediaClock(ct);
    }
}
