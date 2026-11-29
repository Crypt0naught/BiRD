using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    internal static async Task TestFocusJoins(string output)
    {
        Directory.CreateDirectory(output);
        int delayed = 0;
        for (int run = 0; run < 30; run++)
        {
            var host = new Host("", System.Net.IPAddress.Loopback, true, false, false);
            bool detail = run % 3 == 2;
            host.focus.Enabled = detail;
            using var shared = new SharedFocusStream(host, new Request(VideoStream.Operation, Width: detail ? 1920 : 640,
                VideoBitrate: detail ? 3_000_000 : 550_000, VideoRelay30: run % 3 == 1), 0);
            using var existing = new FocusVideoSelfTest.Decoder();
            long sequence = 0;
            for (int join = 0; join < 8; join++)
            {
                var start = shared.Join();
                using var newcomer = new FocusVideoSelfTest.Decoder();
                FocusPacket? packet;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                while ((packet = shared.Next(start.Cursor)) is null) await Task.Delay(5, timeout.Token);
                try
                {
                    existing.Decode(packet.Format, packet.Data, ++sequence);
                    newcomer.Decode(packet.Format, packet.Data, 1);
                    delayed += existing.DeferredOutputFrames + newcomer.DeferredOutputFrames;
                }
                catch
                {
                    File.WriteAllBytes(Path.Combine(output, "failed.h264"), packet.Data);
                    File.WriteAllText(Path.Combine(output, "failed.json"), JsonSerializer.Serialize(new { run, join, packet.Format, packet.Bitrate }, Wire.Json));
                    throw;
                }
                shared.Viewers--;
            }
            Console.WriteLine($"PASS join cycle {run + 1}/30 (8 fresh decoders)");
        }
        Console.WriteLine($"PASS 240 joins, 480 decoded keyframes, {delayed} deferred outputs recovered without new input");
        // Invalid data must still fail in bounded time, rather than hanging or
        // replaying input to manufacture an apparent successful frame.
        using var invalid = new MediaFoundationVideoCodec(640, 352, false);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try { if (invalid.ConvertFrame([0, 0, 0, 1, 9, 16], 1) is not null) throw new Exception("Incomplete picture unexpectedly decoded."); }
        catch (System.Runtime.InteropServices.COMException) { }
        if (watch.Elapsed > TimeSpan.FromSeconds(2)) throw new Exception("Incomplete picture exceeded the bounded decoder wait.");
        Console.WriteLine("PASS incomplete picture fails within bounded decoder wait");
    }
}
