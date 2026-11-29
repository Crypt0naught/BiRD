using System.Diagnostics;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class AgentSelfTest
{
    internal static void Check(bool value, string name)
    { if (!value) throw new InvalidOperationException("FAILED: " + name); Console.WriteLine("PASS: " + name); }
    internal static void Reject(Action action, string name)
    {
        bool failed = false;
        try { action(); } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { failed = true; }
        Check(failed, name);
    }
    internal static async Task Run()
    {
        Check(CodexAgentBridge.Endpoint(Options.Parse(["--codex-url", "ws://127.0.0.1:4500"])).Port == 4500,
            "explicit Codex endpoint takes precedence over environment discovery");
        Reject(() => CodexAgentBridge.Endpoint(Options.Parse(["--codex-url", "invalid"])), "malformed Codex endpoint is rejected");
        Reject(() => CodexAgentBridge.Token(Options.Parse(["--codex-token-env", "BIRD_TEST_MISSING_" + Guid.NewGuid().ToString("N")])),
            "an explicitly selected but missing token fails before connection");
        var lease = new ControlLease(TimeProvider.System);
        var agent = new ControlLease.Session { ClientKind = "codex", Agent = new(Guid.NewGuid().ToString(), "Test chat") };
        var human = new ControlLease.Session();
        lease.Take(agent);
        bool releasedBeforeGrant = false;
        lease.Ask(human, null, owner => releasedBeforeGrant = owner == agent && lease.Owner == agent);
        Check(releasedBeforeGrant && lease.Owner == human && !lease.State(agent).Granted, "human request releases agent inputs before immediate grant");
        lease.Drop(human);
        Check(lease.Owner is null && !lease.State(agent).Granted, "human release does not automatically restore agent control");
        lease.Take(agent);
        Reject(() => lease.Ask(human, null, _ => throw new InvalidOperationException("release failed")), "input release failure blocks takeover");
        Check(lease.Owner == agent, "failed release preserves old ownership");
        var otherAgent = new ControlLease.Session { ClientKind = "codex", Agent = new(Guid.NewGuid().ToString(), "Other") };
        lease.Ask(otherAgent, null, _ => { });
        Check(lease.Owner == agent && lease.State(otherAgent).Waiting, "another agent cannot silently displace the controller");
        lease.Drop(otherAgent); lease.Drop(agent);
        var sameAccount = new ControlAccount(new Uri("https://nest.example"), "shared-account");
        lease.Take(agent, sameAccount); lease.Ask(otherAgent, sameAccount, _ => { });
        Check(lease.Owner == agent && lease.State(otherAgent).Waiting, "same-account agents still require takeover consent");
        Reject(() => lease.Take(human), "claim cannot steal occupied control");

        var gate = new AgentSessionCli.InputGate();
        var command = new AgentCommand(Guid.NewGuid().ToString(), "click", gate.Epoch);
        Reject(() => gate.Require(command, Stopwatch.GetTimestamp()), "input initially paused");
        gate.Acquired(); command = command with { Epoch = gate.Epoch };
        gate.Require(command, Stopwatch.GetTimestamp());
        Check(gate.Observe(false), "loss detected by control poll");
        Reject(() => gate.Require(command, Stopwatch.GetTimestamp()), "queued input invalidated by takeover");
        gate.Acquired();
        Reject(() => gate.Require(command, Stopwatch.GetTimestamp()), "old input cannot replay after explicit reacquire");
        command = command with { Epoch = gate.Epoch };
        Reject(() => gate.Require(command, Stopwatch.GetTimestamp() - Stopwatch.Frequency * 3), "stale input ages out");

        var geometry = new DesktopImageGeometry(960, 540, 1920, 1080, -1920, 40, 7);
        Check(geometry.Map(430, 212) == new Point(-1060, 464), "preview pixels map to the correct point on a negative-origin display");
        Reject(() => geometry.Map(960, 212), "out-of-bounds preview coordinates are rejected");
        var mouseRequests = new List<Request>();
        Task<JsonElement> MouseCall(Request request)
        {
            mouseRequests.Add(request);
            return Task.FromResult(default(JsonElement));
        }
        await (command with { X = 430, Y = 212, Button = "right" }).SendInput(false, MouseCall, geometry);
        Check(mouseRequests is [{ Op: "click", X: -1060, Y: 464, Button: "right", PictureZoomRevision: 7 }],
            "image click sends mapped coordinates, button and shared zoom revision");
        mouseRequests.Clear();
        var drag = command with { Op = "drag", X = 430, Y = 212, ToX = 530, ToY = 312 };
        await drag.SendInput(true, MouseCall, geometry);
        Check(mouseRequests is
            [{ Op: DragGesture.Start, X: -1060, Y: 464 }, { Op: DragGesture.Move, X: -960, Y: 564 },
             { Op: DragGesture.End, X: -860, Y: 664 }] && mouseRequests.All(request => request.PictureZoomRevision == 7),
            "image drag maps both endpoints and uses the existing Host gesture");
        mouseRequests.Clear();
        try
        {
            await drag.SendInput(true, request => request.Op == DragGesture.End
                ? throw new InvalidOperationException("fixture rejects end")
                : MouseCall(request), geometry);
            throw new Exception("Expected the drag to fail.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "fixture rejects end") { }
        Check(mouseRequests is [{ Op: DragGesture.Start }, { Op: DragGesture.Move }, { Op: DragGesture.Cancel }],
            "a rejected drag requests release without replaying input");
        mouseRequests.Clear();
        var modified = command with { Modifiers = ["ctrl", "shift"], X = 430, Y = 212 };
        await modified.SendInput(false, MouseCall, geometry, supportsModifiedClick: true);
        Check(mouseRequests is [{ Op: ModifiedClick.Operation, X: -1060, Y: 464, Modifiers: ["ctrl", "shift"] }],
            "combined modifier-click is one mapped Host request");
        mouseRequests.Clear();
        Reject(() => modified.SendInput(false, MouseCall, geometry), "older Hosts reject modifier-click before sending input");
        Reject(() => ModifiedClick.Keys(["ctrl", "control"]), "duplicate click modifiers are rejected");
        Reject(() => ModifiedClick.Keys(["A"]), "ordinary keys cannot become held click modifiers");
        Check(mouseRequests.Count == 0, "unsupported modifier-click never sends an ordinary click");
        Desktop.TestModifiedClickReleases();
        Check(true, "partial modifier-click injection recovers every pending mouse and key release");
        Host.TestAgentBroker();

        string thread = Guid.NewGuid().ToString();
        var calls = new List<(string Method, JsonElement Parameters)>();
        bool active = true, reject = false;
        string threadState = "active", returnedThread = thread;
        Task<JsonElement> Rpc(string method, object parameters, CancellationToken ct)
        {
            var value = JsonSerializer.SerializeToElement(parameters, Wire.Json);
            calls.Add((method, value));
            if (reject && method == "turn/steer") throw new InvalidOperationException("Turn ended");
            object result = method switch
            {
                "thread/read" or "thread/resume" => new { thread = new { id = returnedThread, name = "Test session", status = new { type = threadState } } },
                "thread/turns/list" => new { data = new[] { new { id = "turn1", status = active ? "inProgress" : "completed", items = Array.Empty<object>() } } },
                "turn/start" => new { turn = new { id = "new-turn" } },
                _ => new { }
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(result, Wire.Json));
        }
        await using (var probe = new CodexAgentBridge(thread, Rpc))
        {
            await probe.Attach(CancellationToken.None, inspectOnly: true);
            Check(calls.Select(c => c.Method).SequenceEqual(new[] { "initialize", "thread/read" }) && !probe.Healthy,
                "ownership preflight reads metadata only and does not claim an active bridge");
        }
        foreach (string unavailable in new[] { "notLoaded", "systemError", "unknown" })
        {
            calls.Clear(); threadState = unavailable;
            await using var probe = new CodexAgentBridge(thread, Rpc);
            bool refused = false;
            try { await probe.Attach(CancellationToken.None, inspectOnly: true); }
            catch (InvalidOperationException) { refused = true; }
            Check(refused && !calls.Any(c => c.Method == "thread/resume"), "ownership preflight refuses " + unavailable + " without loading a saved chat");
        }
        threadState = "idle"; returnedThread = Guid.NewGuid().ToString(); calls.Clear();
        await using (var probe = new CodexAgentBridge(thread, Rpc))
        {
            bool refused = false;
            try { await probe.Attach(CancellationToken.None, inspectOnly: true); }
            catch (InvalidDataException) { refused = true; }
            Check(refused, "ownership preflight refuses a different chat ID");
        }
        returnedThread = thread; calls.Clear();
        await using var bridge = new CodexAgentBridge(thread, Rpc);
        await bridge.Attach(CancellationToken.None);
        await bridge.Prompt("hello", CancellationToken.None);
        var steer = calls.Last();
        Check(steer.Method == "turn/steer" && steer.Parameters.GetProperty("expectedTurnId").GetString() == "turn1", "active prompt steers exact current turn");
        active = false; await bridge.Prompt("continue", CancellationToken.None);
        Check(calls.Last().Method == "turn/start" && calls.Last().Parameters.GetProperty("threadId").GetString() == thread, "idle prompt starts turn on same chat");
        Check(await bridge.PromptTracked("Nest request", CancellationToken.None) == "new-turn", "Nest dispatch records actual new turn ID");
        active = true;
        Check(await bridge.PromptTracked("Nest followup", CancellationToken.None) == "turn1", "Nest steer records existing active turn ID");
        var states = await bridge.TurnStates(CancellationToken.None);
        Check(states["turn1"] == "inProgress" && NestAgentBridge.CompletionState(states["turn1"]) == "accepted", "an active turn is not reported completed");
        Check(NestAgentBridge.CompletionState("completed") == "completed" && NestAgentBridge.CompletionState("interrupted") == "failed" &&
            NestAgentBridge.CompletionState(null) == "uncertain", "completion, interruption and missing turn have distinct receipts");
        active = true; await bridge.Interrupt(CancellationToken.None);
        Check(calls.Last().Method == "turn/interrupt" && calls.Last().Parameters.GetProperty("threadId").GetString() == thread, "takeover interrupts owning chat");
        reject = true;
        bool rejected = false;
        try { await bridge.Prompt("race", CancellationToken.None); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected && calls.Last().Method == "turn/steer", "steer race is not retried into another turn");
        Check(!calls.Any(c => c.Method is "thread/start" or "thread/fork"), "bridge never creates or forks chats");
        Check(calls.Where(c => c.Method.StartsWith("thread/") || c.Method.StartsWith("turn/"))
            .All(c => c.Parameters.GetProperty("threadId").GetString() == thread), "all operations stay bound to selected chat");
        var page = JsonSerializer.SerializeToElement(new { data = new[] { new { items = new object[] {
            new { id = "secret", type = "reasoning", text = "hidden" },
            new { id = "a", type = "agentMessage", text = "visible response" },
            new { id = "t", type = "commandExecution", status = "completed", command = "SECRET", aggregatedOutput = "SECRET" },
            new { id = "u", type = "userMessage", content = new[] { new { type = "text", text = "visible prompt" } } }
        } } } }, Wire.Json);
        var visible = CodexAgentBridge.VisibleItems(page);
        Check(visible.Length == 3 && !JsonSerializer.Serialize(visible).Contains("SECRET") && !visible.Any(i => i.Id == "secret"), "visible chat and tool status exclude reasoning and raw command output");
        await InboxAlertChecks();
        await RemoteCallSelfTest.Run();
        await McpConnectSelfTest.Run();
        await AgentWireSelfTest.Run();
        Console.WriteLine("Agent handoff and chat protocol checks passed.");
    }

    private static async Task InboxAlertChecks()
    {
        string thread = Guid.NewGuid().ToString();
        string returned = thread;
        bool unread = false, concurrentRead = false, confirmUnread = true;
        string revision = "fixture-revision";
        var calls = new List<string>();
        Task<JsonElement> Rpc(string method, object parameters, CancellationToken ct)
        {
            calls.Add(method);
            var request = JsonSerializer.SerializeToElement(parameters, Wire.Json);
            if (method == "thread/readState/update")
            {
                Check(request.GetProperty("threadId").GetString() == thread &&
                    request.GetProperty("expectedRevision").GetString() == revision &&
                    request.GetProperty("operation").GetProperty("type").GetString() == "unread" &&
                    request.EnumerateObject().Count() == 3, "alert requests only an unread marker for the exact chat and current revision");
                if (concurrentRead)
                {
                    revision = "newer-user-revision";
                    throw new CodexAgentBridge.ReadStateConflict();
                }
                unread = confirmUnread;
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    readState = new { revision, firstUnread = unread ? new { type = "threadStart" } : null }
                }, Wire.Json));
            }
            object response = method == "thread/read"
                ? new { thread = new { id = returned, status = new { type = "notLoaded" } },
                    readState = unread ? (object)new { revision, firstUnread = new { type = "threadStart" } } : new { revision } }
                : new { };
            return Task.FromResult(JsonSerializer.SerializeToElement(response, Wire.Json));
        }
        await using var bridge = new CodexAgentBridge(thread, Rpc);
        await bridge.Attach(CancellationToken.None, inspectOnly: true, inboxAlerts: true);
        await bridge.MarkInboxUnread(CancellationToken.None);
        await bridge.MarkInboxUnread(CancellationToken.None);
        Check(calls.SequenceEqual(new[] { "initialize", "thread/read", "thread/read", "thread/readState/update", "thread/read" }),
            "alerts accept an omitted unread position and mark an unloaded chat unread once without starting a turn");
        calls.Clear();
        var inspected = await bridge.InspectInboxReadState(CancellationToken.None);
        Check(inspected.Unread && !inspected.LoadedInSelectedServer && calls.SequenceEqual(new[] { "thread/read" }),
            "the alert preflight distinguishes a saved unread marker from a loaded chat without changing either");
        calls.Clear(); unread = false; concurrentRead = true;
        await bridge.MarkInboxUnread(CancellationToken.None);
        Check(!unread && calls.SequenceEqual(new[] { "thread/read", "thread/readState/update", "thread/read" }),
            "an unread alert preserves a concurrent user read-state change without replaying");
        concurrentRead = false;
        confirmUnread = false;
        bool unconfirmed = false;
        try { await bridge.MarkInboxUnread(CancellationToken.None); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("did not confirm", StringComparison.Ordinal)) { unconfirmed = true; }
        Check(unconfirmed, "an unread update without an unread position is not confirmed");
        returned = Guid.NewGuid().ToString();
        bool refused = false;
        try { await bridge.MarkInboxUnread(CancellationToken.None); }
        catch (InvalidDataException) { refused = true; }
        Check(refused && calls.Last() == "thread/read", "an app-server returning a different chat cannot receive an unread marker");

        Guid recipient = Guid.NewGuid(), sender = Guid.NewGuid();
        var waiting = new NestAgentMessage(Guid.NewGuid(), sender, "sender", recipient, "private fixture", "queued", "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var handled = waiting with { Id = Guid.NewGuid(), State = "accepted" };
        var other = waiting with { Id = Guid.NewGuid(), Recipient = Guid.NewGuid() };
        Check(NestInboxAlerts.Waiting([waiting, waiting, handled, other], recipient).SetEquals([waiting.Id]),
            "only distinct waiting messages for the registered recipient qualify for an alert");

        string path = Path.Combine(Path.GetTempPath(), "bird-inbox-alert-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            string statePath = Path.Combine(path, "seen.json");
            var inbox = new NestCollaborationReply("fixture", InboxStatus: new([waiting.Id], 1, 64));
            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnected = new CodexAgentBridge(thread, (_, _, _) => throw new IOException("Fixture disconnected"));
            int reconnects = 0;
            Task<CodexAgentBridge> Reconnect(CancellationToken ct)
            {
                reconnects++;
                return Task.FromResult(new CodexAgentBridge(thread, (method, parameters, token) =>
                {
                    if (method == "thread/readState/update")
                    {
                        delivered.TrySetResult();
                        return Task.FromResult(JsonSerializer.SerializeToElement(new
                        {
                            readState = new { revision = "fixture-unread", firstUnread = new { type = "threadStart" } }
                        }, Wire.Json));
                    }
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        thread = new { id = thread },
                        readState = new { revision = "fixture", firstUnread = (object?)null }
                    }, Wire.Json));
                }));
            }
            var lease = File.Open(statePath + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await using (var watcher = new NestInboxAlerts(disconnected, recipient, disconnected.ThreadId, lease,
                statePath, inbox, _ => Task.FromResult(inbox), async ct => await Reconnect(ct)))
            {
                Check(JsonSerializer.SerializeToElement(watcher.Status, Wire.Json).GetProperty("state").GetString() == "waiting-for-codex" &&
                    !File.Exists(statePath), "a disconnected alert remains pending without recording delivery");
                await delivered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            Check(reconnects == 1 && JsonSerializer.Deserialize<Guid[]>(File.ReadAllBytes(statePath), Wire.Json)!.SequenceEqual([waiting.Id]),
                "watcher reconnects and records the alert after the unread update succeeds");
        }
        finally { Directory.Delete(path, recursive: true); }
    }
}

public sealed partial class Host
{
    internal static void TestAgentBroker()
    {
        var host = new Host("", System.Net.IPAddress.Loopback, true, false, false);
        var agent = new ControlLease.Session { ClientKind = "codex" };
        var guest = new ControlLease.Session();
        host.viewerRegistry.Add(agent, "test"); host.viewerRegistry.Add(guest, "test");
        string thread = Guid.NewGuid().ToString();
        Request Bind(string id) => new(AgentProtocol.Bind, Text: JsonSerializer.Serialize(new AgentBind(id, "Fixture"), Wire.Json));
        host.control.Take(agent);
        host.HandleAgent(Bind(thread), agent, null);
        host.HandleAgent(new Request(AgentProtocol.Publish, Text: JsonSerializer.Serialize(new AgentPublication([]), Wire.Json)), agent, null);
        var snapshot = (AgentPanelState)host.HandleAgent(new Request(AgentProtocol.Read, Token: agent.PublicId), guest, null);
        AgentSelfTest.Check(snapshot.ThreadId == thread && snapshot.Controlling, "binding after claim remains readable by guest");
        var account = new ControlAccount(new Uri("https://nest.example/accounts"), "signed-in");
        string id = Guid.NewGuid().ToString();
        var request = new Request(AgentProtocol.Prompt, Token: agent.PublicId,
            Text: JsonSerializer.Serialize(new AgentPrompt(id, "hello", "forged sender"), Wire.Json));
        AgentSelfTest.Reject(() => host.HandleAgent(request, guest, null), "unsigned viewer cannot prompt even with a forged sender");
        guest.Identity = account;
        AgentSelfTest.Reject(() => host.HandleAgent(request, guest, null), "cached viewer identity is insufficient without verified request proof");
        var accepted = (AgentPrompt)host.HandleAgent(request, guest, account);
        AgentSelfTest.Check(accepted.Sender == account.Name, "prompt attribution uses verified Nest account");
        host.HandleAgent(request, guest, account);
        AgentSelfTest.Check(agent.Agent!.Prompts.Count == 1, "same prompt identifier deduplicates retries");
        AgentSelfTest.Reject(() => host.HandleAgent(request, guest, account with { Nest = new Uri("https://other.example") }),
            "same username on another Nest cannot reuse a prompt identifier");
        var enrollment = new CloudEndpoint("Fixture", "wss://nest.example/relay", "fixture-host", new string('B', 64));
        string nonce = new string('A', 64);
        var proof = NestControlProof.Issue(enrollment.HostId, enrollment.Key, account.Name, nonce, DateTimeOffset.UtcNow);
        AgentSelfTest.Check(proof.Verify([enrollment], nonce, DateTimeOffset.UtcNow) is not null &&
            proof.Verify([enrollment], new string('C', 64), DateTimeOffset.UtcNow) is null &&
            proof.Verify([enrollment], nonce, DateTimeOffset.UtcNow.AddMinutes(3)) is null,
            "Nest proof accepts current nonce and rejects replay or expiry");
        AgentSelfTest.Reject(() => host.HandleAgent(Bind(Guid.NewGuid().ToString()), agent, null), "agent connection cannot switch chats");
        host.control.Ask(guest, null, _ => { });
        AgentSelfTest.Check(!((AgentPanelState)host.HandleAgent(new Request(AgentProtocol.Read, Token: agent.PublicId), guest, null)).Controlling,
            "panel remains attached while human controls");
        var other = new ControlLease.Session { ClientKind = "codex" };
        host.viewerRegistry.Add(other, "test"); host.HandleAgent(Bind(Guid.NewGuid().ToString()), other, null);
        host.control.Drop(guest); host.control.Take(other);
        AgentSelfTest.Reject(() => host.HandleAgent(request, guest, account), "replacement agent rejects stale panel prompts");
        host.control.Drop(other);
        host.viewerRegistry.Remove(agent);
        AgentSelfTest.Reject(() => host.HandleAgent(request, guest, account), "disconnected agent cannot receive prompts");
        AgentSelfTest.Reject(() => AgentProtocol.ValidateItems([new("hidden", "reasoning", "secret")]), "host rejects reasoning publications");
        var unicode = new AgentChatItem("u", "assistant", new string('漢', 12000));
        var publication = new Request(AgentProtocol.Publish, Text: JsonSerializer.Serialize(new AgentPublication([unicode, unicode with { Id = "v" }]), Wire.Json));
        AgentSelfTest.Check(JsonSerializer.SerializeToUtf8Bytes(publication, Wire.Json).Length < 512 * 1024, "maximum Unicode transcript fits host request budget");

        // Verify agentic sessions cannot capture or take control on Winlogon / Secure Desktop or invoke SecureAttention.
        string activeDesktop = "Default";
        var secureHost = new Host("", System.Net.IPAddress.Loopback, true, false, false, false, null,
            secureAttention: () => { })
        {
            DesktopTestSource = () => activeDesktop
        };
        secureHost.OnDesktop(() => true);
        var secureAgent = new ControlLease.Session { ClientKind = "codex", Agent = new(Guid.NewGuid().ToString(), "Agent") };
        secureHost.viewerRegistry.Add(secureAgent, "test");
        AgentSelfTest.Reject(() => secureHost.Handle(new Request(SecureAttention.Operation), secureAgent, null),
            "agentic session cannot invoke SecureAttention");
        activeDesktop = "Winlogon";
        secureHost.OnDesktop(() => true);
        AgentSelfTest.Reject(() => secureHost.Handle(new Request(ControlLease.Claim), secureAgent, null),
            "agentic session cannot claim control on Winlogon");
        AgentSelfTest.Reject(() => secureHost.Handle(new Request("screenshot"), secureAgent, null),
            "agentic session cannot screenshot Winlogon");
    }
}
