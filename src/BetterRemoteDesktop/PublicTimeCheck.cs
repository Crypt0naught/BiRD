using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record PublicTimeResult(string? Server, double? OffsetMs, double? RoundTripMs)
{
    public override string ToString() => Server is null ? "Public time unavailable"
        : $"{OffsetMs:+0.0;-0.0;0.0} ms offset · {RoundTripMs:F0} ms round trip · {Server}";
}

public sealed partial class Remote
{
    internal async Task<PublicTimeResult?> CheckPublicTime(CancellationToken ct)
    {
        if (!SupportsPublicTimeCheck) return null;
        var data = await Call(new Request(PublicTimeCheck.Operation), ct);
        return data.Deserialize<PublicTimeResult>(Wire.Json);
    }
}

internal static class PublicTimeCheck
{
    internal const string Operation = "time-check-v1";
    private const double NtpUnitsPerMillisecond = 4294967.296;
    private const long NtpEpochOffsetSeconds = 2208988800;
    private static readonly string[] Servers = ["time1.google.com", "time2.google.com"];
    private static readonly SemaphoreSlim gate = new(1);
    private static long lastChecked;
    private static PublicTimeResult? lastResult;

    internal static async Task<PublicTimeResult> Run(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (lastResult is { } recent && Stopwatch.GetElapsedTime(lastChecked) < TimeSpan.FromMinutes(5))
                return recent;
            lastResult = await Query(Probe, ct);
            lastChecked = Stopwatch.GetTimestamp();
            return lastResult;
        }
        finally { gate.Release(); }
    }

    internal static async Task<PublicTimeResult> Query(Func<string, CancellationToken, Task<PublicTimeResult?>> probe, CancellationToken ct)
    {
        foreach (string server in Servers)
        {
            ct.ThrowIfCancellationRequested();
            if (await probe(server, ct) is { } sample) return sample;
        }
        return new(null, null, null);
    }

    private static async Task<PublicTimeResult?> Probe(string server, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(1200));
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(server, timeout.Token);
            var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
            if (address is null) return null;
            using var client = new UdpClient(address.AddressFamily);
            client.Connect(address, 123);
            byte[] request = new byte[48];
            request[0] = 0x23; // NTPv4 client.
            long started = Stopwatch.GetTimestamp();
            var now = DateTimeOffset.UtcNow;
            long seconds = now.ToUnixTimeSeconds() + NtpEpochOffsetSeconds;
            long fraction = (now.Ticks % TimeSpan.TicksPerSecond << 32) / TimeSpan.TicksPerSecond;
            // Randomize the least significant fraction bits without changing the measured time by more than 16 µs.
            long sent = (seconds << 32) | (fraction & ~0xffffL) | (uint)RandomNumberGenerator.GetInt32(0x10000);
            BinaryPrimitives.WriteInt64BigEndian(request.AsSpan(40), sent);
            await client.SendAsync(request.AsMemory(), timeout.Token);
            var response = await client.ReceiveAsync(timeout.Token);
            long received = unchecked(sent + (long)(Stopwatch.GetElapsedTime(started).TotalMilliseconds * NtpUnitsPerMillisecond));
            return Sample(server, response.Buffer, sent, received);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (SocketException) { return null; }
    }

    internal static PublicTimeResult? Sample(string server, ReadOnlySpan<byte> response, long sent, long received)
    {
        if (response.Length < 48 || (response[0] >> 6) == 3 || ((response[0] >> 3) & 7) is not (3 or 4) ||
            (response[0] & 7) != 4 || response[1] is 0 or > 15 || BinaryPrimitives.ReadInt64BigEndian(response[24..]) != sent)
            return null;
        long atServer = BinaryPrimitives.ReadInt64BigEndian(response[32..]);
        long fromServer = BinaryPrimitives.ReadInt64BigEndian(response[40..]);
        long processing = unchecked(fromServer - atServer);
        long duration = unchecked(received - sent);
        if (atServer == 0 || fromServer == 0 || processing < 0 || duration < processing) return null;
        double offset = (unchecked(atServer - sent) / NtpUnitsPerMillisecond + unchecked(fromServer - received) / NtpUnitsPerMillisecond) / 2;
        return new(server, offset, (duration - processing) / NtpUnitsPerMillisecond);
    }
}
