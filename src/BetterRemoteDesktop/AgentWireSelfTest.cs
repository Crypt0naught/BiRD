using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class AgentWireSelfTest
{
    internal static async Task Run()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string thread = Guid.NewGuid().ToString();
        var methods = new List<string>();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Serve(Stream stream, List<string> calls, bool alerts = false)
        {
            var header = new StringBuilder(); var one = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (header.Length > 8192 || await stream.ReadAsync(one, ct) == 0) throw new IOException("Invalid test handshake.");
                header.Append((char)one[0]);
            }
            string key = header.ToString().Split("\r\n").Single(s => s.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), ct);
            using var socket = WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(30));
            var buffer = new byte[32768];
            bool unread = false;
            async Task Send(object value) => await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, Wire.Json).AsMemory(), WebSocketMessageType.Text, true, ct);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var part = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                    if (part.MessageType == WebSocketMessageType.Close) break;
                    using var document = JsonDocument.Parse(buffer.AsMemory(0, part.Count));
                    var request = document.RootElement;
                    string method = request.GetProperty("method").GetString()!;
                    lock (calls) calls.Add(method);
                    if (!request.TryGetProperty("id", out var id)) continue;
                    if (method == "thread/readState/update") unread = true;
                    var readState = new { revision = unread ? "unread" : "read", firstUnread = unread ? new { type = "threadStart" } : null };
                    object result = method switch
                    {
                        "thread/read" when alerts => new { thread = new { id = thread, status = new { type = "notLoaded" } }, readState },
                        "thread/readState/update" when alerts => new { readState },
                        "thread/read" or "thread/resume" => new { thread = new { id = thread, name = "Wire fixture", status = new { type = "active" } } },
                        "thread/turns/list" => new { data = new[] { new { id = "active1", status = "inProgress", items = Array.Empty<object>() } } },
                        _ => new { }
                    };
                    await Send(new { id = id.GetInt32(), result });
                    if (method == "turn/steer") received.TrySetResult();
                    if (method == "thread/resume")
                    {
                        await Send(new { method = "item/agentMessage/delta", @params = new { threadId = thread, itemId = "live1", delta = "Live update from fixture" } });
                        await Send(new { method = "item/agentMessage/delta", @params = new { threadId = Guid.NewGuid().ToString(), itemId = "wrong", delta = "WRONG CHAT" } });
                        await Send(new { method = "item/commandExecution/requestApproval", id = 900, @params = new { threadId = thread } });
                    }
                }
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException) { }
        }
        var server = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(ct);
                    using var stream = client.GetStream();
                    await Serve(stream, methods);
                }
            }
            catch (OperationCanceledException) { }
        }, ct);
        await using (var probe = new CodexAgentBridge(thread))
        {
            await probe.Connect(new Uri($"ws://127.0.0.1:{port}"), null, ct, inspectOnly: true);
            lock (methods) AgentSelfTest.Check(methods.SequenceEqual(new[] { "initialize", "initialized", "thread/read" }),
                "WebSocket ownership preflight never resumes, reads turns, or sends a prompt");
        }
        await using (var bridge = new CodexAgentBridge(thread))
        {
            await bridge.Connect(new Uri($"ws://127.0.0.1:{port}"), null, ct);
            AgentSelfTest.Check(bridge.Healthy, "WebSocket attach initializes and binds existing chat");
            var prompt = new AgentPrompt(Guid.NewGuid().ToString(), "fixture only", "signed-in");
            bridge.Queue(prompt); bridge.Queue(prompt);
            await received.Task.WaitAsync(ct);
            AgentPromptResult? delivered = null;
            while (!bridge.TryResult(out delivered)) await Task.Delay(20, ct);
            AgentSelfTest.Check(delivered?.Id == prompt.Id && delivered.State == "accepted", "queued prompt acknowledged after actual RPC response");
            AgentSelfTest.Check(bridge.Items.Any(i => i.Id == "live1") && !bridge.Items.Any(i => i.Id == "wrong"), "live stream filters other chats");
            AgentSelfTest.Check(bridge.Items.Any(i => i.Id == "approval-needed"), "approval request is surfaced without auto-approval");
            bridge.HumanTakeover(); bridge.ControlAvailable();
            await Task.Delay(1000, ct);
            AgentSelfTest.Check(bridge.Healthy, "quick takeover and release keep bridge connected");
        }
        await AgentCliSelfTest.Run(new Uri($"ws://127.0.0.1:{port}"), thread, ct);
        if (Socket.OSSupportsUnixDomainSockets)
        {
            string folder = Path.Combine(Path.GetTempPath(), "bird-socket-" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "codex.sock");
            try
            {
                using var local = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                local.Bind(new UnixDomainSocketEndPoint(path));
                local.Listen(1);
                var calls = new List<string>();
                var session = Task.Run(async () =>
                {
                    using var connection = await local.AcceptAsync(ct);
                    using var stream = new NetworkStream(connection);
                    await Serve(stream, calls, alerts: true);
                }, ct);
                var url = CodexAgentBridge.Endpoint(Options.Parse(["--codex-url", "unix:///" + path.Replace('\\', '/') ]));
                await using (var alerts = new CodexAgentBridge(thread))
                {
                    await alerts.Connect(url, null, ct, inspectOnly: true, inboxAlerts: true);
                    await alerts.MarkInboxUnread(ct);
                    await alerts.MarkInboxUnread(ct);
                }
                await session;
                AgentSelfTest.Check(calls.SequenceEqual(new[] { "initialize", "initialized", "thread/read", "thread/read",
                    "thread/readState/update", "thread/read" }), "a local control socket marks the exact idle chat unread once without starting a turn");
            }
            finally { File.Delete(path); Directory.Delete(folder); }
        }
        timeout.Cancel();
        await server;
        lock (methods) AgentSelfTest.Check(methods.Contains("turn/interrupt") && !methods.Contains("thread/start") && !methods.Contains("thread/fork"),
            "wire handoff interrupts existing chat without creating another");
        await Host.TestAgentWire();
    }
}

public sealed partial class Host
{
    internal static async Task TestAgentWire()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-agent-test-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task? hosting = null;
        try
        {
            using var reserve = new TcpListener(IPAddress.Loopback, 0); reserve.Start();
            int port = ((IPEndPoint)reserve.LocalEndpoint).Port; reserve.Stop();
            var identity = Identity.Create(root, port);
            var host = new Host(root, IPAddress.Loopback, true, false, false);
            hosting = host.Run(stop.Token);
            var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            await using var agent = await Remote.Open(connection, deadline.Token);
            await using var viewer = await Remote.Open(connection, deadline.Token);
            await agent.Call(new Request(ViewerRegistry.Register, Text: "Fixture", ClientKind: "codex"), deadline.Token);
            string thread = Guid.NewGuid().ToString();
            var binding = await agent.Call(new Request(AgentProtocol.Bind, Text: JsonSerializer.Serialize(new AgentBind(thread, "Test chat"), Wire.Json)), deadline.Token);
            string id = binding.GetProperty("sessionId").GetString()!;
            lock (host.inputGate) host.control.Take(host.viewerRegistry.FindAgent(id)!); // No native input on this synthetic fixture.
            await agent.Call(new Request(AgentProtocol.Publish, Text: JsonSerializer.Serialize(new AgentPublication([new("1", "assistant", "Hello")]), Wire.Json)), deadline.Token);
            var state = (await viewer.Call(new Request(AgentProtocol.Read, Token: id), deadline.Token)).Deserialize<AgentPanelState>(Wire.Json)!;
            AgentProtocol.Validate(state);
            AgentSelfTest.Check(state.ThreadId == thread && state.Items[0].Text == "Hello", "authenticated TLS viewer reads controlling agent transcript");
            bool refused = false;
            try { await viewer.Call(new Request(AgentProtocol.Prompt, Token: id, Text: JsonSerializer.Serialize(new AgentPrompt(Guid.NewGuid().ToString(), "unauthorized"), Wire.Json)), deadline.Token); }
            catch (InvalidOperationException) { refused = true; }
            AgentSelfTest.Check(refused, "wire host rejects prompt without Nest proof");
            refused = false;
            try { await agent.Call(new Request(AgentProtocol.Publish, Text: "{invalid"), deadline.Token); }
            catch (InvalidOperationException) { refused = true; }
            await agent.Call(new Request(AgentProtocol.Inbox), deadline.Token);
            AgentSelfTest.Check(refused, "malformed publication rejects without corrupting connection");
        }
        finally
        {
            stop.Cancel();
            if (hosting is not null) try { await hosting; } catch (OperationCanceledException) { }
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
