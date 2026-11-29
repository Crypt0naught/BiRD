using System.Runtime.CompilerServices;

namespace BetterRemoteDesktop;

internal static class PreparedVideoSelfTest
{
    internal static async Task Run()
    {
        int readers = 0, decoded = 0, acknowledged = 0, disposed = 0;
        using var warmStop = new CancellationTokenSource();
        await using (var prepared = new PreparedVideo(Read))
        {
            await prepared.Warm(warmStop.Token);
            Check(readers == 1 && decoded == 1 && acknowledged == 0 && disposed == 0,
                "warming owns one decoder and one frame without reading ahead or acknowledging an unpresented frame");
            var first = prepared.FirstFrame;
            warmStop.Cancel(); // The completed preparation token must not kill adoption.
            using var playStop = new CancellationTokenSource();
            var shown = new List<DecodedFrame>();
            try { await prepared.Play(frame => { shown.Add(frame); if (shown.Count == 2) playStop.Cancel(); }, playStop.Token); }
            catch (OperationCanceledException) when (playStop.IsCancellationRequested) { }
            Check(shown.Count == 2 && ReferenceEquals(shown[0].Pixels, first.Pixels) && shown[0].Sequence == 1 && shown[1].Sequence == 2,
                "adoption presents the exact buffered first frame and continues the same sequence");
            Check(readers == 1 && decoded == 2 && acknowledged == 1,
                "decoder and receipt continuity survive the handoff without a second reader");
            bool refused = false;
            try { await prepared.Play(_ => throw new Exception("Duplicate pixels."), CancellationToken.None); }
            catch (InvalidOperationException) { refused = true; }
            Check(refused, "a prepared reader cannot be adopted twice");
        }
        Check(disposed == 1, "adopted playback disposes its decoder once");

        disposed = 0;
        using (var canceled = new CancellationTokenSource(TimeSpan.FromMilliseconds(30)))
        await using (var stalled = new PreparedVideo(Stalled))
        {
            bool refused = false;
            try { await stalled.Warm(canceled.Token).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested) { refused = true; }
            Check(refused && disposed == 1, "a canceled first-frame wait stops and disposes its pending reader");
        }

        disposed = 0;
        await using (var invalid = new PreparedVideo(Invalid))
        {
            bool refused = false;
            try { await invalid.Warm(CancellationToken.None); }
            catch (InvalidDataException) { refused = true; }
            Check(refused && disposed == 1, "malformed first-frame failure disposes the reader before it can be adopted");
        }

        disposed = 0;
        await using (var unused = new PreparedVideo(Read))
        {
            await unused.Warm(CancellationToken.None);
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            int shown = 0;
            try { await unused.Play(_ => shown++, canceled.Token); }
            catch (OperationCanceledException) { }
            Check(shown == 0, "a canceled adoption cannot publish its buffered pixels");
        }
        Check(disposed == 1, "a canceled buffered candidate releases its reader");

        // The actual migration owner must isolate decoder errors just like TLS failures.
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            var saved = new Connection("fixture.invalid", 1, new string('A', 64), "fixture")
            { Route = "cloud", Cloud = [new("Fixture", "ws://127.0.0.1:1/relay", "fixture", "fixture")] };
            var request = new ViewerManualRoutes(); request.TryRequest("direct");
            var route = new ViewerRouteMigration(saved, proxyConfigured: () => false, delay: (_, ct) => Task.Delay(Timeout.Infinite, ct));
            bool kept = false; disposed = 0;
            try
            {
                await route.WaitForRoute<PreparedVideo>(async (_, ct) =>
                {
                    var candidate = new PreparedVideo(Invalid);
                    await candidate.Warm(ct);
                    return candidate;
                }, () => true, stop.Token, request, message =>
                {
                    if (message.Contains("current connection was kept")) { kept = true; stop.Cancel(); }
                });
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(kept && request.Current is null && disposed == 1,
                "a malformed candidate frame leaves the current route intact and clears the failed manual request");
        }
        await ScheduledPresentation();
        Console.WriteLine("Prepared video lifecycle checks passed.");

        async IAsyncEnumerable<DecodedFrame> Read([EnumeratorCancellation] CancellationToken ct)
        {
            readers++;
            try
            {
                for (long sequence = 1; ; sequence++)
                {
                    ct.ThrowIfCancellationRequested(); decoded++;
                    yield return new DecodedFrame([(byte)sequence], sequence, 100, 1, sequence);
                    ct.ThrowIfCancellationRequested(); acknowledged++;
                    await Task.Yield();
                }
            }
            finally { disposed++; }
        }
        async IAsyncEnumerable<DecodedFrame> Stalled([EnumeratorCancellation] CancellationToken ct)
        {
            try { await Task.Delay(Timeout.Infinite, ct); yield break; }
            finally { disposed++; }
        }
        async IAsyncEnumerable<DecodedFrame> Invalid([EnumeratorCancellation] CancellationToken ct)
        {
            try { await Task.Yield(); ct.ThrowIfCancellationRequested(); throw new InvalidDataException("Synthetic malformed first frame."); }
            finally { disposed++; }
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    private static async Task ScheduledPresentation()
    {
        long ms = TimeSpan.TicksPerMillisecond, now = AudioStream.ClockNow;
        const long offset = 2 * TimeSpan.TicksPerSecond;
        var clock = new AudioPlayout.Clock(new(offset, 0));
        long firstTarget = now + 250 * ms, secondTarget = firstTarget + 45 * ms;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await using var frames = Read(now - 200 * ms, firstTarget, firstTarget, secondTarget).GetAsyncEnumerator();
        await frames.MoveNextAsync();
        var shown = new List<(long Sequence, byte Pixel, long At)>();
        int skipped = 0;
        await VideoStream.PresentQueue(frames,
            frame => shown.Add((frame.Sequence, frame.Pixels[0], AudioStream.ClockNow)), () => Interlocked.Increment(ref skipped), stop, clock);
        Check(skipped == 2 && shown.Count == 2 && shown[0] is (3, 3, _) && shown[1] is (4, 4, _) &&
            shown[0].At >= firstTarget && shown[1].At >= secondTarget,
            "timed video waits for the Host target, coalesces due frames, and retains each reused decoder buffer");

        using var closed = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
        await using var future = Read(AudioStream.ClockNow + 1000 * ms).GetAsyncEnumerator();
        await future.MoveNextAsync();
        bool presented = false;
        try { await VideoStream.PresentQueue(future, _ => presented = true, () => { }, closed, clock); }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        Check(!presented, "closing a timed viewer discards future pictures");

        static async IAsyncEnumerable<DecodedFrame> Read(params long[] targets)
        {
            var pixels = new byte[1];
            await Task.Yield();
            for (int i = 0; i < targets.Length; i++)
            {
                pixels[0] = (byte)(i + 1);
                long stamp = targets[i] + offset - AudioPlayout.DelayMs * TimeSpan.TicksPerMillisecond;
                yield return new DecodedFrame(pixels, i + 1, 100, 1, stamp);
            }
        }
    }

    private static void Check(bool passed, string description)
    { if (!passed) throw new InvalidOperationException(description); Console.WriteLine("PASS " + description); }
}
