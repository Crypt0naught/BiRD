using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Attaches to an explicitly selected, already-running Codex app-server. Never starts/forks a chat.
internal sealed class CodexAgentBridge : IInboxAlertDelivery
{
    internal sealed class ReadStateConflict() : InvalidOperationException("Codex read state changed before the alert could be applied.");
    readonly ClientWebSocket socket = new();
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim writes = new(1);
    readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    readonly ConcurrentQueue<AgentPrompt> inbox = new();
    readonly ConcurrentQueue<AgentPromptResult> results = new();
    readonly HashSet<string> delivered = [];
    readonly object activityGate = new();
    readonly List<AgentChatItem> liveItems = [];
    readonly Func<string, object, CancellationToken, Task<JsonElement>> rpc;
    HttpMessageInvoker? localTransport;
    Task? receiver, worker;
    int sequence, interrupt, available;
    volatile bool healthy;
    AgentChatItem[] items = [];
    internal string ThreadId { get; }
    internal string Title { get; private set; } = "Codex";
    internal bool Healthy => healthy;
    internal AgentChatItem[] Items => Volatile.Read(ref items);
    internal CodexAgentBridge(string threadId, Func<string, object, CancellationToken, Task<JsonElement>>? testRpc = null)
    {
        if (!Guid.TryParse(threadId, out _)) throw new ArgumentException("Supply the existing Codex thread UUID.");
        ThreadId = threadId;
        rpc = testRpc ?? Call;
    }

    internal static Uri Endpoint(Options options)
    {
        string value = options.Get("codex-url", Environment.GetEnvironmentVariable("BIRD_CODEX_URL")
            ?? Environment.GetEnvironmentVariable("CODEX_APP_SERVER_WS_URL") ?? "");
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("No shared Codex endpoint is configured. Supply --codex-url for the server that already owns this chat, or set BIRD_CODEX_URL. A desktop running its private stdio app-server has no shared endpoint. See AGENT-SESSIONS.md.");
        if (!Uri.TryCreate(value, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("ws" or "wss" or "unix"))
            throw new ArgumentException("Use an absolute WebSocket URL or a local unix:/// socket URL.");
        if (endpoint.Scheme == "unix") _ = SocketAddress(endpoint);
        return endpoint;
    }

    private static UnixDomainSocketEndPoint SocketAddress(Uri endpoint)
    {
        string path = endpoint.LocalPath;
        if (!string.IsNullOrEmpty(endpoint.Host) || endpoint.Port != -1 || endpoint.Query.Length != 0 ||
            endpoint.Fragment.Length != 0 || endpoint.UserInfo.Length != 0 || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.Any(char.IsControl))
            throw new ArgumentException("Use the absolute local path of the owning Codex control socket.");
        return new UnixDomainSocketEndPoint(path);
    }

    internal static string? Token(Options options)
    {
        if (!options.Has("codex-token-env")) return null;
        string? token = Environment.GetEnvironmentVariable(options.Required("codex-token-env"));
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("The selected Codex token environment variable is empty or unavailable.");
        return token;
    }

    internal async Task Connect(Uri endpoint, string? token, CancellationToken ct, bool inspectOnly = false, bool inboxAlerts = false)
    {
        if (endpoint.Scheme == "unix")
        {
            if (!string.IsNullOrEmpty(token)) throw new ArgumentException("Use the owning account's local control socket without a WebSocket token.");
            var address = SocketAddress(endpoint);
            localTransport = new HttpMessageInvoker(new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (_, cancellation) =>
                {
                    var connection = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try { await connection.ConnectAsync(address, cancellation); return new NetworkStream(connection, ownsSocket: true); }
                    catch { connection.Dispose(); throw; }
                }
            });
            await socket.ConnectAsync(new Uri("ws://localhost/"), localTransport, ct);
        }
        else
        {
            if (endpoint.Scheme != "wss" && !(endpoint.Scheme == "ws" && endpoint.IsLoopback))
                throw new ArgumentException("Codex needs a local control socket, loopback ws:// endpoint or authenticated wss:// endpoint.");
            if (!endpoint.IsLoopback && string.IsNullOrEmpty(token)) throw new ArgumentException("Remote Codex endpoints require a capability token.");
            if (!string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query)) throw new ArgumentException("Put the Codex token in an environment variable, not its URL.");
            if (!string.IsNullOrEmpty(token)) socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
            await socket.ConnectAsync(endpoint, ct);
        }
        receiver = Receive();
        await Attach(ct, inspectOnly, inboxAlerts);
        if (!inspectOnly) worker = Run();
    }

    internal async Task Attach(CancellationToken ct, bool inspectOnly = false, bool inboxAlerts = false)
    {
        var clientInfo = new { name = "bird_agent", title = "BiRD agent panel", version = "1.0" };
        if (inboxAlerts)
            await rpc("initialize", new { clientInfo, capabilities = new { experimentalApi = true, requestAttestation = false } }, ct);
        else await rpc("initialize", new { clientInfo }, ct);
        if (receiver is not null) await Send(new { method = "initialized" }, ct);
        var read = await rpc("thread/read", new { threadId = ThreadId }, ct);
        var thread = read.GetProperty("thread");
        if (thread.GetProperty("id").GetString() != ThreadId) throw new InvalidDataException("Codex returned a different thread.");
        if (inboxAlerts)
        {
            ReadInboxAlertState(read);
            return;
        }
        // An archived/not-loaded copy is not the session actually controlling this connection.
        if (String(thread.GetProperty("status"), "type") is not ("active" or "idle"))
            throw new InvalidOperationException("This chat is not loaded in that Codex app-server. Connect to its owning server.");
        Title = Clean(String(thread, "name") ?? "Codex", 160);
        if (string.IsNullOrWhiteSpace(Title)) Title = "Codex";
        // A preflight verifies ownership without subscribing, resuming or reading chat contents.
        if (inspectOnly) return;
        var resumed = await rpc("thread/resume", new { threadId = ThreadId, excludeTurns = true }, ct);
        if (resumed.GetProperty("thread").GetProperty("id").GetString() != ThreadId) throw new InvalidDataException("Codex resumed a different thread.");
        await Refresh(ct);
        healthy = true;
    }

    private JsonElement ReadInboxAlertState(JsonElement snapshot)
    {
        if (!snapshot.TryGetProperty("thread", out var thread) || String(thread, "id") != ThreadId)
            throw new InvalidDataException("Codex returned a different thread.");
        return GetReadState(snapshot);
    }

    private static JsonElement GetReadState(JsonElement response)
    {
        if (!response.TryGetProperty("readState", out var state) || state.ValueKind != JsonValueKind.Object ||
            String(state, "revision") is not { Length: > 0 })
            throw new InvalidOperationException("The owning Codex app-server does not expose durable read state for this chat.");
        return state;
    }

    private static bool HasUnreadPosition(JsonElement state) =>
        state.TryGetProperty("firstUnread", out var position) && position.ValueKind == JsonValueKind.Object;

    internal async Task<(bool Unread, bool LoadedInSelectedServer)> InspectInboxReadState(CancellationToken ct)
    {
        var snapshot = await rpc("thread/read", new { threadId = ThreadId, includeTurns = false }, ct);
        var state = ReadInboxAlertState(snapshot);
        var status = String(snapshot.GetProperty("thread").GetProperty("status"), "type");
        return (HasUnreadPosition(state), status is "active" or "idle");
    }

    Task IInboxAlertDelivery.Notify(int newMessages, CancellationToken ct) => MarkInboxUnread(ct);

    internal async Task MarkInboxUnread(CancellationToken ct)
    {
        var request = new { threadId = ThreadId, includeTurns = false };
        var state = ReadInboxAlertState(await rpc("thread/read", request, ct));
        if (HasUnreadPosition(state)) return;
        string revision = state.GetProperty("revision").GetString()!;
        JsonElement update;
        try
        {
            update = await rpc("thread/readState/update", new
            {
                threadId = ThreadId,
                operation = new { type = "unread" },
                expectedRevision = revision
            }, ct);
        }
        catch (ReadStateConflict)
        {
            // If the user or client changed the receipt meanwhile, respect that
            // state and continue watching. Never retry the stale unread mark.
            var latest = ReadInboxAlertState(await rpc("thread/read", request, ct));
            if (latest.GetProperty("revision").GetString() == revision) throw;
            return;
        }
        if (!HasUnreadPosition(GetReadState(update)))
            throw new InvalidOperationException("Codex did not confirm the unread marker. The Birdbox message is still queued.");
    }

    internal void Queue(AgentPrompt prompt) { lock (delivered) if (delivered.Add(prompt.Id)) inbox.Enqueue(prompt); }
    internal void Acknowledged(string id) { lock (delivered) delivered.Remove(id); }
    internal bool TryResult(out AgentPromptResult? result) => results.TryDequeue(out result);
    internal void HumanTakeover() => Interlocked.Exchange(ref interrupt, 1);
    internal void ControlAvailable() => Interlocked.Exchange(ref available, 1);

    async Task Run()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (Interlocked.Exchange(ref interrupt, 0) == 1)
                    try { await Interrupt(stop.Token); } catch (InvalidOperationException) { /* Turn already ended. */ }
                if (Interlocked.Exchange(ref available, 0) == 1)
                    try { await Prompt("BiRD: remote control is available again. Check the current task and a fresh screenshot before explicitly acquiring control. Discard all old queued input.", stop.Token); }
                    catch (InvalidOperationException) { /* Interruption may still be completing; the CLI event and ten-minute fallback remain. */ }
                if (inbox.TryDequeue(out var prompt))
                {
                    string state;
                    try { await Prompt($"[BiRD viewer: {prompt.Sender}]\n{prompt.Text}", stop.Token); state = "accepted"; }
                    catch (InvalidOperationException) { state = "failed"; }
                    catch { results.Enqueue(new(prompt.Id, "uncertain")); throw; }
                    results.Enqueue(new(prompt.Id, state));
                }
                await Refresh(stop.Token);
                await Task.Delay(750, stop.Token);
            }
        }
        catch (Exception) when (!stop.IsCancellationRequested)
        {
            healthy = false;
            Volatile.Write(ref items, [new("bridge-offline", "status", "Codex connection lost. Control paused; delivery may be uncertain. Restart the bridge to reconnect.")]);
        }
        catch (OperationCanceledException) { }
    }

    internal async Task<string?> ActiveTurn(CancellationToken ct)
    {
        var page = await rpc("thread/turns/list", new { threadId = ThreadId, limit = 1, sortDirection = "desc", itemsView = "notLoaded" }, ct);
        foreach (var turn in page.GetProperty("data").EnumerateArray())
            if (String(turn, "status") == "inProgress") return String(turn, "id");
        return null;
    }
    internal async Task Prompt(string text, CancellationToken ct)
    {
        var active = await ActiveTurn(ct);
        var input = new[] { new { type = "text", text } };
        // A steer/start race is an explicit failure, never a retry into another turn.
        if (active is not null) await rpc("turn/steer", new { threadId = ThreadId, expectedTurnId = active, input }, ct);
        else await rpc("turn/start", new { threadId = ThreadId, input }, ct);
    }
    internal async Task<string> PromptTracked(string text, CancellationToken ct)
    {
        var active = await ActiveTurn(ct);
        var input = new[] { new { type = "text", text } };
        if (active is not null)
        {
            await rpc("turn/steer", new { threadId = ThreadId, expectedTurnId = active, input }, ct);
            return active;
        }
        var response = await rpc("turn/start", new { threadId = ThreadId, input }, ct);
        if (!response.TryGetProperty("turn", out var turn) || String(turn, "id") is not { Length: > 0 and <= 160 } id)
            throw new InvalidDataException("Codex accepted a request without a verifiable turn ID; delivery is uncertain.");
        return id;
    }
    internal async Task<Dictionary<string, string>> TurnStates(CancellationToken ct)
    {
        var page = await rpc("thread/turns/list", new { threadId = ThreadId, limit = 32, sortDirection = "desc", itemsView = "notLoaded" }, ct);
        return page.GetProperty("data").EnumerateArray().Where(t => String(t, "id") is not null)
            .ToDictionary(t => String(t, "id")!, t => String(t, "status") ?? "unknown");
    }
    internal async Task Interrupt(CancellationToken ct)
    {
        var active = await ActiveTurn(ct);
        if (active is not null) await rpc("turn/interrupt", new { threadId = ThreadId, turnId = active }, ct);
    }
    async Task Refresh(CancellationToken ct)
    {
        var page = await rpc("thread/turns/list", new { threadId = ThreadId, limit = 8, sortDirection = "desc", itemsView = "full" }, ct);
        lock (activityGate)
        {
            var merged = VisibleItems(page).ToList();
            foreach (var live in liveItems)
            {
                int index = merged.FindIndex(i => i.Id == live.Id);
                if (index < 0) merged.Add(live); else if (live.Text.Length >= merged[index].Text.Length) merged[index] = live;
            }
            while (merged.Count > 64 || merged.Sum(i => i.Text.Length) > 24000) merged.RemoveAt(0);
            Volatile.Write(ref items, merged.ToArray());
        }
    }
    internal void Notification(JsonElement message)
    {
        string? method = String(message, "method");
        if (!message.TryGetProperty("params", out var parameters) || String(parameters, "threadId") != ThreadId) return;
        lock (activityGate)
        {
            if (method == "item/agentMessage/delta" && String(parameters, "itemId") is { } id && String(parameters, "delta") is { } delta)
            {
                var previous = liveItems.FirstOrDefault(i => i.Id == id) ?? Items.FirstOrDefault(i => i.Id == id);
                liveItems.RemoveAll(i => i.Id == id);
                liveItems.Add(new(Clean(id, 160), "assistant", Clean((previous?.Text ?? "") + delta, 4000)));
            }
            else if (method is "item/started" or "item/completed" && parameters.TryGetProperty("item", out var item))
            {
                var page = JsonSerializer.SerializeToElement(new { data = new[] { new { items = new[] { item } } } }, Wire.Json);
                foreach (var visible in VisibleItems(page)) { liveItems.RemoveAll(i => i.Id == visible.Id); liveItems.Add(visible); }
            }
            else if (message.TryGetProperty("id", out _) && method is not null)
            {
                liveItems.RemoveAll(i => i.Id == "approval-needed");
                liveItems.Add(new("approval-needed", "status", "Codex is waiting for approval or input. Respond in the owning Codex app; BiRD does not approve tools on your behalf."));
            }
            else if (method == "serverRequest/resolved") liveItems.RemoveAll(i => i.Id == "approval-needed");
            while (liveItems.Count > 64 || liveItems.Sum(i => i.Text.Length) > 24000) liveItems.RemoveAt(0);
            var merged = Items.Where(i => !liveItems.Any(l => l.Id == i.Id)).Concat(liveItems).TakeLast(64).ToList();
            while (merged.Sum(i => i.Text.Length) > 24000) merged.RemoveAt(0);
            Volatile.Write(ref items, merged.ToArray());
        }
    }
    internal static AgentChatItem[] VisibleItems(JsonElement page)
    {
        var output = new List<AgentChatItem>();
        foreach (var turn in page.GetProperty("data").EnumerateArray().Reverse())
        {
            if (!turn.TryGetProperty("items", out var turnItems)) continue;
            foreach (var item in turnItems.EnumerateArray())
            {
                string? kind = null, text = null;
                switch (String(item, "type"))
                {
                    case "userMessage":
                        kind = "user";
                        if (item.TryGetProperty("content", out var content)) text = string.Join("\n", content.EnumerateArray()
                            .Where(c => String(c, "type") == "text").Select(c => String(c, "text")));
                        break;
                    case "agentMessage": kind = "assistant"; text = String(item, "text"); break;
                    case "commandExecution": kind = "tool"; text = $"Command execution · {String(item, "status")}"; break;
                    case "mcpToolCall": kind = "tool"; text = $"{String(item, "status")} · {String(item, "server")}/{String(item, "tool")}"; break;
                    case "fileChange": kind = "tool"; text = $"File changes · {String(item, "status")}"; break;
                    case "webSearch": kind = "tool"; text = $"Web search · {String(item, "query")}"; break;
                    // Never publish reasoning, credentials, raw tool arguments or arbitrary unknown payloads.
                }
                if (kind is not null && String(item, "id") is { } id && !string.IsNullOrWhiteSpace(text))
                    output.Add(new(Clean(id, 160), kind, Clean(text, 4000)));
            }
        }
        var recent = output.DistinctBy(i => i.Id).TakeLast(64).ToList();
        while (recent.Sum(i => i.Text.Length) > 24000) recent.RemoveAt(0);
        return recent.ToArray();
    }
    static string? String(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    static string Clean(string text, int max) => new(text.Where(c => !char.IsControl(c) || c is '\r' or '\n' or '\t').Take(max).ToArray());

    async Task<JsonElement> Call(string method, object parameters, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        int id = Interlocked.Increment(ref sequence);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        try { await Send(new { id, method, @params = parameters }, deadline.Token); return await completion.Task.WaitAsync(deadline.Token); }
        finally { pending.TryRemove(id, out _); }
    }
    async Task Send(object value, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Wire.Json);
        await writes.WaitAsync(ct);
        try { await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct); }
        finally { writes.Release(); }
    }
    async Task Receive()
    {
        try
        {
            var buffer = new byte[16384];
            while (!stop.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(), stop.Token);
                    if (part.MessageType != WebSocketMessageType.Text || message.Length + part.Count > 4 * 1024 * 1024)
                        throw new IOException("Codex stream closed or exceeded the message limit.");
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                using var document = JsonDocument.Parse(message.ToArray());
                var value = document.RootElement;
                if (value.TryGetProperty("id", out var id) && id.TryGetInt32(out int number) &&
                    !value.TryGetProperty("method", out _) && pending.TryGetValue(number, out var result))
                {
                    if (value.TryGetProperty("error", out var error))
                    {
                        bool conflict = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("data", out var details) &&
                            details.ValueKind == JsonValueKind.Object && String(details, "reason") == "readStateConflict";
                        result.TrySetException(conflict ? new ReadStateConflict() :
                            new InvalidOperationException("Codex rejected the request; use the owning Codex chat for details."));
                    }
                    else result.TrySetResult(value.GetProperty("result").Clone());
                }
                else if (value.TryGetProperty("method", out _)) Notification(value);
            }
        }
        catch (Exception ex)
        {
            healthy = false;
            foreach (var completion in pending.Values) completion.TrySetException(new IOException("Codex connection closed.", ex));
        }
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel(); socket.Abort();
        if (worker is not null) await worker;
        if (receiver is not null) await receiver;
        socket.Dispose(); localTransport?.Dispose(); writes.Dispose(); stop.Dispose();
    }
}
