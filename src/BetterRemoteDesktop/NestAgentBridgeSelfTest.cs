using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class NestAgentBridgeSelfTest
{
    internal static async Task Run(string receiverSession, string senderSession, Guid sender)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string thread = Guid.NewGuid().ToString(); Guid agent = Guid.NewGuid();
        int prompts = 0; bool ambiguous = false, completed = false;
        Task<JsonElement> Rpc(string method, object parameters, CancellationToken ct)
        {
            if (method is "turn/start" or "turn/steer")
            {
                Interlocked.Increment(ref prompts);
                if (ambiguous) throw new IOException("Fixture loses reply after accepting input.");
            }
            object result = method switch
            {
                "thread/read" or "thread/resume" => new { thread = new { id = thread, name = "Nest integration fixture", status = new { type = "active" } } },
                "thread/turns/list" => new { data = prompts == 0 ? [] : new[] { new { id = "nest-fixture-turn", status = completed ? "completed" : "inProgress", items = Array.Empty<object>() } } },
                "turn/start" => new { turn = new { id = "nest-fixture-turn" } },
                _ => new { }
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(result, Wire.Json));
        }
        await using var bridge = new CodexAgentBridge(thread, Rpc);
        await bridge.Attach(stop.Token);
        Task<NestCollaborationReply> Receive(NestCollaborationCommand c) => NestCli.Collaborate(receiverSession, c, stop.Token);
        Task<NestCollaborationReply> Send(NestCollaborationCommand c) => NestCli.Collaborate(senderSession, c, stop.Token);
        Task Pump() => NestAgentBridge.RunConnected(bridge, Receive, agent, thread, ["integration"], "Nest bridge fixture", stop.Token);
        var first = Pump();
        Task? second = null;
        try
        {
            while (!(await Send(new("directory"))).Agents!.Any(a => a.Id == agent)) await Task.Delay(20, stop.Token);
            second = Pump(); // Two consumers must not dispatch the same request.
            Guid id = Guid.NewGuid(); await Send(new("send", sender, agent, id, Text: "Fixture task"));
            var accepted = await Wait(id, "accepted");
            AgentSelfTest.Check(accepted.Result == "codex-turn:nest-fixture-turn" && prompts == 1, "two Nest consumers dispatch once and store the actual turn ID");
            completed = true; await Wait(id, "completed");
            AgentSelfTest.Check(prompts == 1, "Nest completion follows runtime turn state without replay");
            ambiguous = true;
            Guid uncertain = Guid.NewGuid(); await Send(new("send", sender, agent, uncertain, Text: "Fixture ambiguous response"));
            await Wait(uncertain, "uncertain");
            await Task.Delay(1200, stop.Token);
            AgentSelfTest.Check(prompts == 2, "ambiguous Codex response is marked uncertain and never automatically replayed");
        }
        finally
        {
            stop.Cancel();
            foreach (var task in second is null ? new[] { first } : new[] { first, second })
                try { await task; } catch (OperationCanceledException) { }
        }
        await CheckInboxAlerts(receiverSession, senderSession, sender);
        async Task<NestAgentMessage> Wait(Guid id, string state)
        {
            while (true)
            {
                var message = (await Send(new("message", sender, Id: id))).Messages![0];
                if (message.State == state) return message;
                await Task.Delay(25, stop.Token);
            }
        }
    }

    private static async Task CheckInboxAlerts(string receiverSession, string senderSession, Guid sender)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(17));
        var ct = deadline.Token;
        string thread = Guid.NewGuid().ToString();
        Guid agent = Guid.NewGuid();
        Task<NestCollaborationReply> Poll(CancellationToken token) =>
            NestCli.Collaborate(receiverSession, new(NestCollaborationProtocol.InboxStatusLookup, agent), token);
        await NestCli.Collaborate(receiverSession, new("register", agent, Name: "Inbox alert fixture", Thread: thread, Projects: ["integration"]), ct);
        string path = Path.Combine(Path.GetDirectoryName(receiverSession)!, "alert-fixture-" + agent.ToString("N") + ".json");
        bool unread = false;
        int updates = 0;
        Task<CodexAgentBridge> Open(CancellationToken _) => Task.FromResult(new CodexAgentBridge(thread, (method, _, _) =>
        {
            if (method == "thread/readState/update") { unread = true; Interlocked.Increment(ref updates); }
            var readState = new { revision = "fixture-" + updates, firstUnread = unread ? new { type = "threadStart" } : null };
            object reply = method switch
            {
                "thread/read" => new { thread = new { id = thread, status = new { type = "idle" } }, readState },
                "thread/readState/update" => new { readState },
                _ => throw new InvalidOperationException("The alert tried to invoke a non-read-state operation.")
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(reply, Wire.Json));
        }));
        async Task<NestInboxAlerts> Start()
        {
            var inbox = await Poll(ct);
            return new(await Open(ct), agent, thread,
                File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None),
                path, inbox, Poll, async token => await Open(token));
        }
        async Task<Guid> Send()
        {
            Guid id = Guid.NewGuid();
            await NestCli.Collaborate(senderSession, new("send", sender, agent, id, Text: "Inbox alert fixture"), ct);
            return id;
        }
        async Task CheckQueued(Guid id)
        {
            var receipt = await NestCli.LookupMessageReceipt(senderSession, sender, id, null, ct);
            AgentSelfTest.Check(receipt == new NestMessageReceipt(id, "queued"), "an unread alert leaves the actual Nest message queued without an ACK");
        }

        Guid first = await Send();
        await using (var watcher = await Start())
        {
            while (Volatile.Read(ref updates) < 1) await Task.Delay(25, ct);
            AgentSelfTest.Check(Volatile.Read(ref updates) == 1, "the watcher marks the idle fixture from an authenticated Nest inbox");
            await CheckQueued(first);
        }
        unread = false;
        await using (var restarted = await Start())
        {
            AgentSelfTest.Check(Volatile.Read(ref updates) == 1 && !unread, "a restarted watcher does not re-alert the previously seen queued message");
            Guid fresh = await Send();
            while (Volatile.Read(ref updates) < 2) await Task.Delay(25, ct);
            AgentSelfTest.Check(updates == 2 && unread, "a fresh Nest message marks the chat after watcher restart");
            await CheckQueued(fresh);
        }
    }
}
