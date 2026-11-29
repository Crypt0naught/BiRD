using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class NestInboxAlertFreshnessSelfTest
{
    internal static async Task Run()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bird-alert-freshness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Guid old = Guid.NewGuid(), fresh = Guid.NewGuid(), agent = Guid.NewGuid();
            foreach (bool arrives in new[] { false, true })
            {
                string path = Path.Combine(folder, arrives ? "mixed.json" : "handled.json");
                var delivery = new Delivery();
                var initial = new NestCollaborationReply("nest", InboxStatus: new([old], 1, 128));
                var current = initial with { InboxStatus = new(arrives ? [fresh] : [], arrives ? 1 : 0, 128) };
                var lease = File.Open(path + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                await using var watcher = new NestInboxAlerts(delivery, agent, Guid.NewGuid().ToString(), lease, path,
                    initial, _ => Task.FromResult(current), _ => Task.FromResult<IInboxAlertDelivery>(delivery));
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                while (JsonSerializer.SerializeToElement(watcher.Status, Wire.Json).GetProperty("lastDeliverySuccess").ValueKind == JsonValueKind.Null)
                    await Task.Delay(10, deadline.Token);
                var saved = File.Exists(path) ? JsonSerializer.Deserialize<Guid[]>(File.ReadAllBytes(path), Wire.Json)! : [];
                AgentSelfTest.Check(!delivery.Sent.Contains(old), "ACK during delivery setup removes the stale notification");
                AgentSelfTest.Check(arrives ? delivery.Sent.SequenceEqual(new[] { fresh }) && saved.SequenceEqual(new[] { fresh }) : delivery.Sent.Count == 0 && saved.Length == 0,
                    "fresh arrivals are notified and checkpointed; handled IDs are not retained");
            }
            {
                string path = Path.Combine(folder, "refresh-failure.json");
                var delivery = new Delivery();
                int polls = 0;
                var inbox = new NestCollaborationReply("nest", InboxStatus: new([fresh], 1, 128));
                Task<NestCollaborationReply> Poll(CancellationToken ct)
                {
                    if (Interlocked.Increment(ref polls) == 1) throw new HttpRequestException("fixture refresh unavailable");
                    return Task.FromResult(inbox);
                }
                var lease = File.Open(path + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                await using var watcher = new NestInboxAlerts(delivery, agent, Guid.NewGuid().ToString(), lease, path,
                    inbox, Poll, _ => Task.FromResult<IInboxAlertDelivery>(delivery));
                AgentSelfTest.Check(delivery.Sent.Count == 0 && !File.Exists(path),
                    "failed freshness lookup neither dispatches stale state nor checkpoints an unseen message");
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                while (!File.Exists(path)) await Task.Delay(20, deadline.Token);
                AgentSelfTest.Check(delivery.Sent.SequenceEqual(new[] { fresh }),
                    "a genuinely waiting message is delivered once when freshness lookup recovers");
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
        Console.WriteLine("Inbox alert freshness self-test passed.");
    }
    private sealed class Delivery : IInboxAlertMessageDelivery
    {
        internal List<Guid> Sent { get; } = [];
        public Task Notify(Guid[] messages, CancellationToken ct) { Sent.AddRange(messages); return Task.CompletedTask; }
        public Task Notify(int count, CancellationToken ct) => throw new InvalidOperationException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
