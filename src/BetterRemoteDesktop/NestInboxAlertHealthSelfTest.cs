using System.Net.Http;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class NestInboxAlertHealthSelfTest
{
    internal static async Task Run()
    {
        AgentSelfTest.Check(Options.Parse(["--alert-health-file", "fixture.json"]).Required("alert-health-file") == "fixture.json",
            "the normal CLI accepts the supervisor health path");
        string folder = Path.Combine(Path.GetTempPath(), "bird-alert-health-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string seen = Path.Combine(folder, "seen.json"), health = Path.Combine(folder, "health.json");
            Guid agent = Guid.NewGuid(), message = Guid.NewGuid();
            string thread = Guid.NewGuid().ToString();
            int polls = 0;
            var delivery = new Delivery();
            var empty = new NestCollaborationReply("fixture", InboxStatus: new([], 0, 64));
            Task<NestCollaborationReply> Poll(CancellationToken ct)
            {
                if (Interlocked.Increment(ref polls) == 1)
                    throw new HttpRequestException(HttpRequestError.NameResolutionError, "private fixture details");
                return Task.FromResult(empty with { InboxStatus = new([message], 1, 64) });
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var lease = File.Open(seen + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await using var watcher = new NestInboxAlerts(delivery, agent, thread, lease, seen, empty,
                Poll, _ => Task.FromResult<IInboxAlertDelivery>(delivery), windows: true);

            JsonElement Snapshot() => JsonSerializer.SerializeToElement(watcher.Status, Wire.Json);
            DateTimeOffset initial = Snapshot().GetProperty("lastPollSuccess").GetDateTimeOffset();
            await WaitFor(() => Snapshot().GetProperty("state").GetString() == "waiting-for-nest", deadline.Token);
            var failedPoll = Snapshot();
            AgentSelfTest.Check(failedPoll.GetProperty("lastError").GetString() == "poll:NameResolutionError" &&
                failedPoll.GetProperty("lastPollAttempt").GetDateTimeOffset() > initial &&
                failedPoll.GetProperty("lastPollSuccess").GetDateTimeOffset() == initial,
                "health distinguishes a failed poll from the last successful poll without private error details");

            await WaitFor(() => Snapshot().GetProperty("state").GetString() == "waiting-for-windows-notification", deadline.Token);
            var failedPost = Snapshot();
            AgentSelfTest.Check(failedPost.GetProperty("lastDeliveryAttempt").ValueKind == JsonValueKind.String &&
                failedPost.GetProperty("lastDeliverySuccess").ValueKind == JsonValueKind.Null &&
                (!File.Exists(seen) || JsonSerializer.Deserialize<Guid[]>(File.ReadAllBytes(seen), Wire.Json)!.Length == 0),
                "a failed Windows post records its error and leaves the message uncheckpointed");
            await WaitFor(() => Snapshot().GetProperty("lastDeliverySuccess").ValueKind == JsonValueKind.String, deadline.Token);
            watcher.WriteHealth(health);
            using var saved = JsonDocument.Parse(File.ReadAllBytes(health));
            var result = saved.RootElement;
            AgentSelfTest.Check(result.GetProperty("processId").GetInt32() == Environment.ProcessId &&
                result.GetProperty("agent").GetGuid() == agent && result.GetProperty("thread").GetString() == thread &&
                result.GetProperty("state").GetString() == "watching" &&
                result.GetProperty("lastPollSuccess").GetDateTimeOffset() > initial &&
                result.GetProperty("lastError").GetString() == "delivery:IOException" &&
                !result.GetRawText().Contains("private fixture details"),
                "atomic health snapshot exposes the recovered watcher identity, current progress and last safe error");
            using (var reader = File.Open(health, FileMode.Open, FileAccess.Read, FileShare.Read))
                watcher.WriteHealth(health);
            watcher.WriteHealth(health);
            AgentSelfTest.Check(!watcher.Completion.IsCompleted, "a temporary status reader cannot terminate the watcher");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static async Task WaitFor(Func<bool> ready, CancellationToken ct)
    {
        while (!ready()) await Task.Delay(25, ct);
    }

    private sealed class Delivery : IInboxAlertDelivery
    {
        private int attempts;
        public Task Notify(int count, CancellationToken ct)
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new IOException("private fixture details");
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
