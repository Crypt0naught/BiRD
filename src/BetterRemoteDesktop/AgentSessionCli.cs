using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

internal sealed record AgentCommand(string Id, string Op, long Epoch = 0, int X = 0, int Y = 0,
    string Text = "", string Button = "left", int Delta = 0, int? ToX = null, int? ToY = null, string[]? Modifiers = null)
{
    internal bool IsInput => Op is "move" or "click" or "drag" or "key" or "text" or "scroll";

    internal Task<JsonElement> SendInput(bool supportsDrag, Func<Request, Task<JsonElement>> call,
        DesktopImageGeometry? image = null, bool supportsModifiedClick = false)
    {
        var point = image?.Map(X, Y) ?? new Point(X, Y);
        var request = ModifiedClick.Apply(new Request(Op == "drag" ? DragGesture.Start : Op, X: point.X, Y: point.Y,
            Button: Button, Text: Text, Delta: Delta, PictureZoomRevision: image?.PictureZoomRevision ?? 0), Modifiers);
        ModifiedClick.RequireSupport(request, supportsModifiedClick);
        if (Op != "drag") return call(request);
        if (!supportsDrag) throw new ArgumentException("This Host needs an update to support dragging.");
        if (ToX is not { } x || ToY is not { } y || Button != "left")
            throw new ArgumentException("Drag requires a destination and the left mouse button.");
        return DragGesture.Send(request, image?.Map(x, y) ?? new Point(x, y), call);
    }
}

// All host calls run in one actor; heartbeat/presence cannot race reads on Remote's framed stream.
internal static class AgentSessionCli
{
    internal sealed class InputGate
    {
        internal long Epoch { get; private set; } = 1;
        internal bool Granted { get; private set; }
        internal bool Paused { get; private set; } = true;
        internal bool Requested { get; private set; }
        internal void Pause() { Granted = false; Paused = true; Requested = false; Epoch++; }
        internal void Acquired() { Granted = true; Paused = false; Epoch++; }
        internal void Request() => Requested = true;
        internal bool Observe(bool granted, bool waiting = false)
        {
            if (Requested && granted) { Requested = false; Acquired(); return false; }
            if (!waiting) Requested = false;
            bool lost = Granted && !granted;
            if (lost) Pause();
            return lost;
        }
        internal void Require(AgentCommand command, long queued)
        {
            if (!Granted || Paused || command.Epoch != Epoch || Stopwatch.GetElapsedTime(queued) > TimeSpan.FromSeconds(2))
                throw new InvalidOperationException("Input discarded: paused, expired or from an earlier control epoch. Read status and explicitly resume.");
        }
    }

    internal static async Task Run(Connection connection, Options options, CancellationToken ct)
    {
        string? interactionPlatform = options.Has("interaction-platform") ? options.Required("interaction-platform") : null;
        if (!ViewerClientMetadata.ValidPlatform(interactionPlatform)) throw new ArgumentException("Use android for the explicit interaction platform.");
        string thread = options.Get("codex-thread", Environment.GetEnvironmentVariable("CODEX_THREAD_ID") ?? "");
        await using var bridge = new CodexAgentBridge(thread);
        var endpoint = CodexAgentBridge.Endpoint(options);
        string? token = CodexAgentBridge.Token(options);
        using (var attach = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            attach.CancelAfter(TimeSpan.FromSeconds(20));
            await bridge.Connect(endpoint, token, attach.Token);
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var commands = Channel.CreateBounded<(AgentCommand Command, long Queued)>(new BoundedChannelOptions(64)
            { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        // Console's synchronized reader can block synchronously despite its Async suffix.
        // Keep stdin off the host actor so an idle agent still renews its lease.
        var reader = Task.Run(() => ReadCommands(commands.Writer, lifetime.Token), lifetime.Token);
        var gate = new InputGate();
        var seen = new HashSet<string>();
        var completed = new Dictionary<string, AgentPromptResult>();
        bool wasOccupied = false, heldBeforeDisconnect = false;
        long nextReminder = Stopwatch.GetTimestamp();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var open = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    open.CancelAfter(TimeSpan.FromSeconds(8));
                    await using var remote = await Remote.Open(connection, open.Token);
                    if (!remote.SupportsAgentSessions) throw new NotSupportedException("The host does not support agent sessions yet.");
                    async Task<JsonElement> Call(Request request)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromSeconds(4));
                        return await remote.Call(request, deadline.Token);
                    }
                    async Task<NestControlProof?> Proof()
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromSeconds(4));
                        return options.Has("session") && remote.ControlChallenge is { } challenge
                            ? await NestCli.ControlProof(options.Required("session"), challenge, deadline.Token) : null;
                    }
                    await Call(new Request(ViewerRegistry.Register, Text: Environment.UserName, ClientKind: "codex", ControlProof: await Proof(), InteractionPlatform: interactionPlatform));
                    var binding = await Call(new Request(AgentProtocol.Bind, Text: JsonSerializer.Serialize(new AgentBind(thread, bridge.Title), Wire.Json)));
                    string sessionId = AgentProtocol.ReadBindingSessionId(binding);
                    string? publication = null;
                    Event("connected", new { session = sessionId, sessionId, thread, gate.Epoch, paused = true });
                    while (!ct.IsCancellationRequested)
                    {
                        var state = (await Call(new Request(ControlLease.Poll))).Deserialize<ControlState>(Wire.Json)
                            ?? throw new InvalidDataException("Invalid control state.");
                        bool requested = gate.Requested;
                        if (gate.Observe(state.Granted, state.Waiting))
                        {
                            bridge.HumanTakeover();
                            Event("control_lost", new { gate.Epoch, reason = state.Notice, queuedInputDiscarded = true });
                            nextReminder = Stopwatch.GetTimestamp();
                        }
                        if (requested && gate.Granted)
                            Event("control_granted", new { gate.Epoch, gate.Granted, gate.Paused });
                        bool occupied = state.Presence?.Controller is not null && !state.Granted;
                        if (!occupied && !gate.Granted && (wasOccupied || heldBeforeDisconnect))
                        {
                            bridge.ControlAvailable();
                            Event("control_available", new { gate.Epoch, resumeRequired = true });
                            heldBeforeDisconnect = false;
                        }
                        wasOccupied = occupied;
                        if (gate.Paused && Stopwatch.GetElapsedTime(nextReminder) >= TimeSpan.FromMinutes(10))
                        {
                            Event("waiting_reminder", new { occupied, gate.Epoch, resumeRequired = true });
                            if (!occupied) bridge.ControlAvailable();
                            nextReminder = Stopwatch.GetTimestamp();
                        }
                        if (!bridge.Healthy && gate.Granted)
                        {
                            gate.Pause();
                            await Call(new Request(ControlLease.Release));
                            Event("paused", new { gate.Epoch, reason = "Codex bridge unavailable" });
                        }
                        string nextPublication = JsonSerializer.Serialize(new AgentPublication(bridge.Items, bridge.Healthy), Wire.Json);
                        if (nextPublication != publication)
                        { await Call(new Request(AgentProtocol.Publish, Text: nextPublication)); publication = nextPublication; }
                        while (bridge.TryResult(out var result)) completed[result!.Id] = result;
                        foreach (var prompt in (await Call(new Request(AgentProtocol.Inbox))).Deserialize<AgentPrompt[]>(Wire.Json) ?? [])
                        {
                            if (completed.TryGetValue(prompt.Id, out var result))
                            {
                                await Call(new Request(AgentProtocol.Result, Text: JsonSerializer.Serialize(result, Wire.Json)));
                                completed.Remove(prompt.Id); bridge.Acknowledged(prompt.Id);
                            }
                            else if (!bridge.Healthy)
                                await Call(new Request(AgentProtocol.Result, Text: JsonSerializer.Serialize(new AgentPromptResult(prompt.Id, "uncertain"), Wire.Json)));
                            else bridge.Queue(prompt);
                        }
                        // One command per cycle: presence and heartbeat always run before another input.
                        if (commands.Reader.TryRead(out var queued))
                        {
                            var command = queued.Command;
                            bool input = command.IsInput;
                            try
                            {
                                using var tool = CodexToolScope.Begin("cli", "agent-session." + command.Op);
                                if (!Guid.TryParse(command.Id, out _) || !seen.Add(command.Id)) throw new ArgumentException("Use a new UUID for every command; commands are never replayed.");
                                if (seen.Count > 10000) throw new NotSupportedException("Session command limit reached; restart the session.");
                                object? data = null;
                                switch (command.Op)
                                {
                                    case "status":
                                        await Call(new Request(ControlLease.Poll));
                                        data = new { sessionId, thread, gate.Epoch, gate.Paused, gate.Granted, state.Waiting, state.Notice, bridgeHealthy = bridge.Healthy, state.Presence }; break;
                                    case "request":
                                        if (command.Epoch != gate.Epoch || Stopwatch.GetElapsedTime(queued.Queued) > TimeSpan.FromSeconds(2))
                                            throw new InvalidOperationException("Stale request discarded. Read status and use its current epoch.");
                                        if (!bridge.Healthy || !remote.SupportsControlHandoff)
                                            throw new InvalidOperationException("A connected Codex bridge and Host control handoff are required.");
                                        var requestedState = (await Call(new Request(ControlLease.RequestTransfer, ControlProof: await Proof())))
                                            .Deserialize<ControlState>(Wire.Json) ?? throw new InvalidDataException("Invalid control state.");
                                        gate.Request();
                                        gate.Observe(requestedState.Granted, requestedState.Waiting);
                                        data = new { gate.Epoch, gate.Granted, requestedState.Waiting, requestedState.Notice }; break;
                                    case "acquire": case "resume":
                                        if (command.Epoch != gate.Epoch || Stopwatch.GetElapsedTime(queued.Queued) > TimeSpan.FromSeconds(2))
                                            throw new InvalidOperationException("Stale acquire discarded. Read status and explicitly resume with its epoch.");
                                        if (!bridge.Healthy) throw new InvalidOperationException("Reconnect the Codex bridge before taking control.");
                                        // Never request a transfer from a human; Claim fails if anyone else owns it.
                                        await Call(new Request(ControlLease.Claim, ControlProof: await Proof()));
                                        gate.Acquired(); data = new { gate.Epoch, gate.Granted }; break;
                                    case "pause": case "release":
                                        gate.Pause(); await Call(new Request(ControlLease.Release)); data = new { gate.Epoch, paused = true }; break;
                                    case "stop":
                                        gate.Pause(); await Call(new Request(ControlLease.Release));
                                        Event("result", new { command.Id, ok = true, data = new { stopped = true } }); return;
                                    case "screenshot":
                                        data = await Call(new Request("screenshot", Width: 1600, Quality: 85)); break;
                                    default:
                                        if (!input) throw new ArgumentException("Unknown agent command.");
                                        gate.Require(command, queued.Queued);
                                        data = await command.SendInput(remote.SupportsDrag, Call, supportsModifiedClick: remote.SupportsModifiedClick);
                                        break;
                                }
                                Event("result", new { command.Id, ok = true, data });
                            }
                            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                            { Event("result", new { command.Id, ok = false, error = ex.Message }); }
                            catch
                            {
                                Event("result", new { command.Id, ok = false, uncertain = input, error = "Connection lost; command will not be replayed." });
                                throw;
                            }
                        }
                        else if (commands.Reader.Completion.IsCompleted) return;
                        await Task.Delay(150, ct);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException)
                {
                    heldBeforeDisconnect |= gate.Granted;
                    gate.Pause(); bridge.HumanTakeover();
                    Event("disconnected", new { gate.Epoch, paused = true, error = "Host connection interrupted; reconnecting without reclaiming control." });
                    while (commands.Reader.TryRead(out var stale)) Event("discarded", new { stale.Command.Id, reason = "Host disconnected" });
                    if (commands.Reader.Completion.IsCompleted) return;
                    await Task.Delay(1000, ct);
                }
            }
        }
        finally { lifetime.Cancel(); /* Closing Remote releases all held input even on EOF/cancellation. */ }
    }
    static async Task ReadCommands(ChannelWriter<(AgentCommand, long)> output, CancellationToken ct)
    {
        try
        {
            var buffer = new char[1024];
            var line = new System.Text.StringBuilder();
            bool oversized = false;
            void Submit()
            {
                if (oversized) { Event("error", new { error = "Command too long." }); return; }
                if (line.Length == 0) return;
                try
                {
                    var command = JsonSerializer.Deserialize<AgentCommand>(line.ToString(), Wire.Json) ?? throw new JsonException();
                    if (!output.TryWrite((command, Stopwatch.GetTimestamp()))) Event("discarded", new { command.Id, reason = "Input queue full" });
                }
                catch (JsonException) { Event("error", new { error = "Expected one JSON command per line." }); }
            }
            int count;
            while ((count = await Console.In.ReadAsync(buffer.AsMemory(), ct)) > 0)
                for (int i = 0; i < count; i++)
                    if (buffer[i] == '\n') { Submit(); line.Clear(); oversized = false; }
                    else if (!oversized)
                    {
                        if (line.Length >= 16000) { oversized = true; line.Clear(); }
                        else line.Append(buffer[i]);
                    }
            Submit();
        }
        catch (OperationCanceledException) { }
        finally { output.TryComplete(); }
    }
    static readonly object outputGate = new();
    static void Event(string type, object data)
    {
        lock (outputGate) { Console.WriteLine(JsonSerializer.Serialize(new { type, data }, Wire.Json)); Console.Out.Flush(); }
    }
}
