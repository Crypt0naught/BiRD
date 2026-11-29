using System.Buffers.Binary;

namespace BetterRemoteDesktop;

internal static class PublicTimeCheckSelfTest
{
    internal static async Task Run()
    {
        var reply = new byte[48];
        reply[0] = 0x24;
        reply[1] = 1;
        const long unit = 4294967, local = long.MaxValue - 100;
        BinaryPrimitives.WriteInt64BigEndian(reply.AsSpan(24), local);
        BinaryPrimitives.WriteInt64BigEndian(reply.AsSpan(32), unchecked(local + 11 * unit));
        BinaryPrimitives.WriteInt64BigEndian(reply.AsSpan(40), unchecked(local + 13 * unit));
        long received = unchecked(local + 18 * unit);
        var sample = PublicTimeCheck.Sample("time1.google.com", reply, local, received);
        if (sample?.OffsetMs is not (>= 2.99 and <= 3.01) || sample.RoundTripMs is not (>= 15.99 and <= 16.01))
            throw new InvalidOperationException("NTP offset or round-trip calculation failed across the signed timestamp boundary.");
        if (PublicTimeCheck.Sample("time1.google.com", reply, local - 1, received) is not null)
            throw new InvalidOperationException("An unrelated NTP response was accepted.");
        reply[1] = 0;
        if (PublicTimeCheck.Sample("time1.google.com", reply, local, received) is not null)
            throw new InvalidOperationException("A stratum-zero response was accepted.");
        var queried = new List<string>();
        var fallback = await PublicTimeCheck.Query((server, _) =>
        {
            queried.Add(server);
            return Task.FromResult<PublicTimeResult?>(server == "time2.google.com" ? new(server, 0, 10) : null);
        }, CancellationToken.None);
        if (!queried.SequenceEqual(new[] { "time1.google.com", "time2.google.com" }) || fallback.Server != "time2.google.com")
            throw new InvalidOperationException("The time check did not fall back to the second server.");
        if ((await PublicTimeCheck.Query((_, _) => Task.FromResult<PublicTimeResult?>(null), CancellationToken.None)).Server is not null)
            throw new InvalidOperationException("An unavailable time source was reported as valid.");
        const long capture = 12000, playoutDelay = 4000;
        var first = MediaClockSample.Measure(1000, new(6010, 6014), 1024);
        var late = MediaClockSample.Measure(3000, new(2015, 2023), 3038);
        if (first is not { HostMinusViewerTicks: 5000, RoundTripTicks: 20 } ||
            late is not { HostMinusViewerTicks: -1000, RoundTripTicks: 30 } ||
            first.ViewerTime(capture + playoutDelay) + first.HostMinusViewerTicks != late.ViewerTime(capture + playoutDelay) + late.HostMinusViewerTicks)
            throw new InvalidOperationException("A late viewer with a different clock did not map to the existing Host playout point.");
        if (MediaClockSample.Measure(1000, new(6010, 7010), 1020) is not null)
            throw new InvalidOperationException("Invalid Host clock processing time was accepted.");
        Console.WriteLine("PASS NTP timestamp validation, offset, round trip, fallback and unavailability");
        Console.WriteLine("PASS media clock maps independently timed and late viewers to a common Host playout point");
    }
}
