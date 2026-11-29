using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class NativeCodexQueueAlertSelfTest
{
    internal static async Task Run()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bird-native-queue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "journal.json");
            Guid agent = Guid.NewGuid(), thread = Guid.NewGuid(), message = Guid.NewGuid(), second = Guid.NewGuid();
            int calls = 0;
            string input = "";
            Task<string> Queue(string text, CancellationToken ct)
            {
                var claimed = JsonSerializer.Deserialize<NativeCodexQueueAlertDelivery.Journal>(File.ReadAllBytes(path), Wire.Json)!;
                AgentSelfTest.Check(claimed.Dispatches[^1].State == "dispatching", "native queue claim is durable before invoking Codex");
                calls++; input = text;
                return Task.FromResult($"Queued message {Guid.NewGuid()} for thread {thread}.");
            }
            await using (var delivery = new NativeCodexQueueAlertDelivery(path, agent, thread, Queue))
                await delivery.Notify([message], CancellationToken.None);
            await using (var restarted = new NativeCodexQueueAlertDelivery(path, agent, thread, Queue))
            {
                await restarted.Notify([message], CancellationToken.None);
                AgentSelfTest.Check(calls == 1, "native queue restart does not repeat a confirmed dispatch before the watcher checkpoint");
                await restarted.Notify([message, second], CancellationToken.None);
                AgentSelfTest.Check(calls == 2 && input.Contains(second.ToString()) && !input.Contains(message.ToString()),
                    "native queue batches only fresh Birdbox IDs into a bounded notification");
            }
            Guid uncertain = Guid.NewGuid();
            await using (var broken = new NativeCodexQueueAlertDelivery(path, agent, thread, (_, _) =>
                throw new IOException("private fixture detail")))
            {
                try { await broken.Notify([uncertain], CancellationToken.None); } catch (IOException) { }
            }
            await using (var retry = new NativeCodexQueueAlertDelivery(path, agent, thread, Queue))
            {
                bool refused = false;
                try { await retry.Notify([uncertain], CancellationToken.None); } catch (IOException) { refused = true; }
                AgentSelfTest.Check(refused && calls == 2, "an uncertain native queue result is not replayed after restart");
            }
            await using (var wrong = new NativeCodexQueueAlertDelivery(path, agent, Guid.NewGuid(), Queue))
            {
                bool refused = false;
                try { await wrong.Notify([Guid.NewGuid()], CancellationToken.None); } catch (IOException) { refused = true; }
                AgentSelfTest.Check(refused && calls == 2, "a different chat cannot inherit the native queue journal");
            }
            await using (var wrongAccount = new NativeCodexQueueAlertDelivery(path, agent, thread, Queue, account: "replacement"))
            {
                bool refused = false;
                try { await wrongAccount.Notify([Guid.NewGuid()], CancellationToken.None); } catch (IOException) { refused = true; }
                AgentSelfTest.Check(refused && calls == 2, "a replacement account cannot inherit the native queue journal");
            }
            Guid mismatched = Guid.NewGuid();
            await using (var wrongAcknowledgement = new NativeCodexQueueAlertDelivery(path, agent, thread, (_, _) =>
                Task.FromResult($"Queued message {Guid.NewGuid()} for thread {Guid.NewGuid()}.")))
            {
                bool refused = false;
                try { await wrongAcknowledgement.Notify([mismatched], CancellationToken.None); }
                catch (NativeCodexQueueAlertDelivery.NativeQueueUncertain) { refused = true; }
                AgentSelfTest.Check(refused, "a queue acknowledgement for another chat is uncertain, never a delivery success");
            }
            string saved = File.ReadAllText(path);
            AgentSelfTest.Check(!saved.Contains("private fixture detail") && !saved.Contains("Check this"),
                "native queue journal contains IDs and transport states without prompt bodies or private errors");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
