using System.Diagnostics;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestRelayBudgetSelfTest
{
    internal static async Task Run()
    {
        var budget = new NestRelayBudget(() => 1000);
        var order = new List<int>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async flow =>
        {
            for (int chunk = 0; chunk < 3; chunk++)
            {
                await budget.Wait(16384, timeout.Token);
                lock (order) order.Add(flow);
            }
        }));
        if (clock.Elapsed.TotalSeconds < 1.4 || order.Take(5).Distinct().Count() != 4)
            throw new Exception("Relay budget failed pacing or fairness.");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try { await budget.Wait(16384, canceled.Token); throw new Exception("Relay budget ignored cancellation."); }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
        await budget.Wait(1, timeout.Token);
        Console.WriteLine("PASS relay budget paces total bytes, shares active tunnels and releases canceled waiters");

        var congested = new NestRelayBudget(() => 128);
        if (congested.ChunkSize > 640)
            throw new Exception("One bulk chunk can block audio for more than 40 ms.");
        // Hold the next slot long enough to place every test waiter in the queue.
        int chunkSize = congested.ChunkSize;
        await congested.Wait(4096, timeout.Token);
        var bulk = congested.Wait(chunkSize, timeout.Token).AsTask();
        var firstAudio = congested.WaitAudio(chunkSize, timeout.Token).AsTask();
        var secondAudio = congested.WaitAudio(chunkSize, timeout.Token).AsTask();
        var thirdAudio = congested.WaitAudio(chunkSize, timeout.Token).AsTask();
        using var queuedCancellation = new CancellationTokenSource();
        var canceledAudio = congested.WaitAudio(chunkSize, queuedCancellation.Token).AsTask();
        queuedCancellation.Cancel();
        try { await canceledAudio; throw new Exception("Queued audio ignored cancellation."); }
        catch (OperationCanceledException) when (queuedCancellation.IsCancellationRequested) { }
        if (await Task.WhenAny(bulk, firstAudio, secondAudio, thirdAudio) != firstAudio ||
            await Task.WhenAny(bulk, secondAudio, thirdAudio) != secondAudio ||
            await Task.WhenAny(bulk, thirdAudio) != bulk)
            throw new Exception("Relay audio did not take priority or starved queued bulk traffic.");
        await thirdAudio;
        Console.WriteLine("PASS audio passes queued bulk traffic within the same cap and bulk still advances");
    }
}
