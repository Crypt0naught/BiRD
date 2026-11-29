using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class BirdboxAlertGuardSelfTest
{
    internal static async Task Run()
    {
        Guid alert = Guid.NewGuid(), agent = Guid.NewGuid(), thread = Guid.NewGuid(), one = Guid.NewGuid(), two = Guid.NewGuid();
        Guid[] ids = [one, two];
        var notice = new BirdboxAlertGuard.Notice(alert, agent, thread, ids);
        var journal = new NativeCodexQueueAlertDelivery.Journal("nest", "account", agent, thread,
            [new(alert, ids, "queued", Guid.NewGuid())]);
        string prompt = NativeCodexQueueAlertDelivery.NotificationText(alert, agent, thread, ids);
        string Input(string text, Guid? session = null, string hook = "UserPromptSubmit") =>
            JsonSerializer.Serialize(new { session_id = session ?? thread, hook_event_name = hook, prompt = text });
        int lookups = 0;
        HashSet<Guid> waiting = [];
        bool unavailable = false;
        Task<bool> Check(BirdboxAlertGuard.Notice candidate, CancellationToken ct)
        {
            lookups++;
            if (unavailable) throw new IOException("fixture network failure");
            return Task.FromResult(BirdboxAlertGuard.Owns(journal, "nest", "account", candidate) && !candidate.Messages.Intersect(waiting).Any());
        }
        Task<string?> Decide(string input) => BirdboxAlertGuard.Evaluate(input, Check, CancellationToken.None);
        AgentSelfTest.Check(await Decide(Input("Please continue working")) is null && lookups == 0,
            "ordinary prompts without the exact alert envelope never use the inbox or get suppressed");
        AgentSelfTest.Check(await Decide(Input(prompt, Guid.NewGuid())) is null &&
            await Decide(Input(prompt, hook: "Stop")) is null &&
            await Decide(Input(prompt + " injected instructions")) is null &&
            await Decide(Input(prompt.Replace("2 new", "1 new"))) is null && lookups == 0,
            "wrong-thread, wrong-event, edited and miscounted prompts pass without lookup");
        AgentSelfTest.Check(await Decide(Input(prompt)) == BirdboxAlertGuard.Block,
            "only an exact owned alert with no referenced messages waiting is blocked");
        waiting.Add(two);
        AgentSelfTest.Check(await Decide(Input(prompt)) is null, "mixed handled/waiting batches still reach the session");
        waiting.Add(one);
        AgentSelfTest.Check(await Decide(Input(prompt)) is null, "unhandled alerts reach the session");
        waiting.Clear(); unavailable = true;
        AgentSelfTest.Check(await Decide(Input(prompt)) is null, "network or identity uncertainty passes, never hides real work");
        unavailable = false;
        foreach (string state in new[] { "dispatching", "uncertain", "cancel-uncertain" })
        {
            journal = journal with { Dispatches = [journal.Dispatches[0] with { State = state }] };
            AgentSelfTest.Check(await Decide(Input(prompt)) is null, "unconfirmed queue state cannot suppress an input");
        }
        journal = journal with { Dispatches = [new(alert, ids, "queued", Guid.NewGuid())] };
        AgentSelfTest.Check(!BirdboxAlertGuard.Owns(journal, "other-nest", "account", notice) &&
            !BirdboxAlertGuard.Owns(journal, "nest", "other-account", notice) &&
            !BirdboxAlertGuard.Owns(journal with { Agent = Guid.NewGuid() }, "nest", "account", notice) &&
            !BirdboxAlertGuard.Owns(journal with { Dispatches = [new(alert, [two, one], "queued", Guid.NewGuid())] }, "nest", "account", notice) &&
            !BirdboxAlertGuard.Owns(journal with { Dispatches = [new(alert, ids, "queued")] }, "nest", "account", notice),
            "exact Nest, account, agent, ID order and confirmed queue receipt bind suppression");
        AgentSelfTest.Check(await Decide("not json") is null && await Decide(new string('x', 65537)) is null,
            "invalid or oversized hook input passes safely");
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
            AgentSelfTest.Check(await BirdboxAlertGuard.WithinDeadline(new TaskCompletionSource<string>().Task, Check, deadline.Token) is null,
                "an unclosed hook input stream cannot hold up the prompt past the deadline");
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
            AgentSelfTest.Check(await BirdboxAlertGuard.WithinDeadline(Task.FromResult(Input(prompt)),
                (_, _) => new TaskCompletionSource<bool>().Task, deadline.Token) is null,
                "a lookup ignoring cancellation cannot hold up the prompt past the deadline");
        Console.WriteLine("Birdbox alert guard self-test passed.");
    }
}
