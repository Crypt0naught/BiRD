using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class AgentCliSelfTest
{
    internal static async Task Run(Uri codex, string thread, CancellationToken ct)
    {
        TestToolThreadContext();
        string root = Path.Combine(Path.GetTempPath(), "bird-cli-test-" + Guid.NewGuid().ToString("N"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var identity = Identity.Create(root, port);
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(root, "host.pfx"), identity.Password, X509KeyStorageFlags.UserKeySet);
        string pairing = Path.Combine(root, "pairing.json");
        Identity.ExportSavedConnection(new("127.0.0.1", port, identity.Fingerprint, identity.Token), pairing);
        string? owner = null, requestOwner = null;
        int claims = 0, inputs = 0, polls = 0, connections = 0, slowDiagnostics = 0, stalledPoll = 0;
        var registrations = new System.Collections.Concurrent.ConcurrentQueue<Request>();
        var toolCalls = new System.Collections.Concurrent.ConcurrentQueue<CodexToolCall>();
        var modifierClicks = new System.Collections.Concurrent.ConcurrentQueue<Request>();
        TcpClient? current = null;
        ControlState StateFor(string session)
        {
            string? active = Volatile.Read(ref owner);
            return new(active == session, Volatile.Read(ref requestOwner) == session && active != session, null, null, new([],
                active is null ? null : new ConnectedViewer(active, active == "human" ? "Human" : "Agent", false, true,
                    active == "human" ? null : "codex", active == "human" ? null : thread)));
        }
        var server = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    current = client; Interlocked.Increment(ref connections);
                    string session = Guid.NewGuid().ToString("N");
                    using var ssl = new SslStream(client.GetStream(), false);
                    try
                    {
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, stop.Token);
                        while (!stop.IsCancellationRequested)
                        {
                            var request = await Wire.Read<Request>(ssl, 512 * 1024, stop.Token);
                            if (request.ToolActivity is { } tool) toolCalls.Enqueue(tool);
                            object data = new { };
                            bool ok = true;
                            switch (request.Op)
                            {
                                case "auth": ok = request.Token == identity.Token;
                                    data = new { agentSessions = true, viewerPresence = true, exclusiveControl = true, controlHandoff = true,
                                        agentControlRequests = true, modifiedClick = true }; break;
                                case AgentProtocol.Bind: data = new { sessionId = session }; break;
                                case ViewerRegistry.Register: registrations.Enqueue(request); break;
                                case AgentProtocol.Inbox: data = Array.Empty<AgentPrompt>(); break;
                                case "status":
                                    if (Interlocked.Exchange(ref slowDiagnostics, 0) != 0) await Task.Delay(6000, stop.Token);
                                    data = new { fixtureStatus = true }; break;
                                case ControlLease.Poll:
                                    Interlocked.Increment(ref polls);
                                    if (Interlocked.Exchange(ref stalledPoll, 0) != 0) await Task.Delay(6000, stop.Token);
                                    data = StateFor(session);
                                    break;
                                case ControlLease.RequestTransfer:
                                    if (Interlocked.CompareExchange(ref owner, session, null) is null) Interlocked.Increment(ref claims);
                                    else Volatile.Write(ref requestOwner, session);
                                    data = StateFor(session); break;
                                case ControlLease.Claim:
                                    ok = Interlocked.CompareExchange(ref owner, session, null) is null;
                                    if (ok) Interlocked.Increment(ref claims); break;
                                case ControlLease.Release:
                                    Interlocked.CompareExchange(ref owner, null, session);
                                    Interlocked.CompareExchange(ref requestOwner, null, session); break;
                                case "click":
                                    ok = Volatile.Read(ref owner) == session;
                                    if (ok) Interlocked.Increment(ref inputs); break;
                                case ModifiedClick.Operation:
                                    ok = Volatile.Read(ref owner) == session;
                                    if (ok) modifierClicks.Enqueue(request); break;
                            }
                            await Wire.Write(ssl, new Reply(ok, ok ? null : "Control denied", data), stop.Token);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or System.Security.Authentication.AuthenticationException) { }
                    finally
                    {
                        Interlocked.CompareExchange(ref owner, null, session);
                        Interlocked.CompareExchange(ref requestOwner, null, session);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, stop.Token);
        var start = SelfTest.CreateSelfStartInfo(
            ["agent-session", "--connection", pairing, "--codex-url", codex.ToString(), "--codex-thread", thread, "--interaction-platform", "android"],
            redirectInput: true);
        using var process = Process.Start(start) ?? throw new IOException("Could not start CLI test helper.");
        var errors = process.StandardError.ReadToEndAsync(ct);
        try
        {
            async Task<JsonElement> Read(string type, string? id = null)
            {
                while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    using var doc = JsonDocument.Parse(line);
                    if (!doc.RootElement.TryGetProperty("type", out var kind)) throw new InvalidOperationException("CLI fixture failed: " + line);
                    var data = doc.RootElement.GetProperty("data");
                    if (kind.GetString() == type && (id is null || data.TryGetProperty("id", out var found) && found.GetString() == id)) return data.Clone();
                }
                throw new IOException("CLI stopped before expected event: " + type);
            }
            async Task<JsonElement> Command(string op, long epoch = 0)
            {
                string id = Guid.NewGuid().ToString();
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new AgentCommand(id, op, epoch, 10, 10), Wire.Json));
                await process.StandardInput.FlushAsync(ct);
                return await Read("result", id);
            }
            var connected = await Read("connected");
            string? cliSessionId = connected.GetProperty("sessionId").GetString();
            var cliStatus = (await Command("status")).GetProperty("data");
            AgentSelfTest.Check(Guid.TryParseExact(cliSessionId, "N", out _) && cliSessionId == connected.GetProperty("session").GetString() &&
                cliSessionId == cliStatus.GetProperty("sessionId").GetString(), "CLI connects and reports the same public session ID in status and the legacy field");
            AgentSelfTest.Check(registrations.TryPeek(out var cliRegistration) && cliRegistration is { ClientKind: "codex", InteractionPlatform: "android" } &&
                cliRegistration.ClientVersion == ViewerClientMetadata.CurrentVersion, "actual CLI child sends its build and explicit Android marker");
            AgentSelfTest.Check(connected.GetProperty("paused").GetBoolean(), "CLI connects with idle stdin and starts paused");
            var acquire = await Command("acquire", connected.GetProperty("epoch").GetInt64());
            long epoch = acquire.GetProperty("data").GetProperty("epoch").GetInt64();
            AgentSelfTest.Check(acquire.GetProperty("ok").GetBoolean() && (await Command("click", epoch)).GetProperty("ok").GetBoolean(), "persistent CLI explicitly acquires and sends input");
            int before = Volatile.Read(ref polls);
            await Task.Delay(16000, ct);
            AgentSelfTest.Check(Volatile.Read(ref polls) > before + 15 && connections == 1 && claims == 1, "idle stdin maintains one session and control heartbeat past lease timeout");
            Volatile.Write(ref owner, "human");
            var lost = await Read("control_lost");
            AgentSelfTest.Check(!(await Command("click", epoch)).GetProperty("ok").GetBoolean(), "process rejects queued input after human takeover");
            Volatile.Write(ref owner, null);
            await Read("control_available");
            AgentSelfTest.Check(!(await Command("resume", epoch)).GetProperty("ok").GetBoolean() && claims == 1, "quick human release cannot replay an old acquire");
            acquire = await Command("resume", lost.GetProperty("epoch").GetInt64());
            AgentSelfTest.Check(acquire.GetProperty("ok").GetBoolean() && claims == 2, "fresh explicit resume reacquires free control");
            Volatile.Write(ref owner, "human");
            lost = await Read("control_lost");
            var requested = await Command("request", lost.GetProperty("epoch").GetInt64());
            AgentSelfTest.Check(requested.GetProperty("ok").GetBoolean() && requested.GetProperty("data").GetProperty("waiting").GetBoolean() &&
                !(await Command("click", lost.GetProperty("epoch").GetInt64())).GetProperty("ok").GetBoolean(),
                "persistent CLI requests consent and keeps input paused while waiting");
            Volatile.Write(ref owner, Volatile.Read(ref requestOwner));
            var cliApproved = await Read("control_granted");
            epoch = cliApproved.GetProperty("epoch").GetInt64();
            AgentSelfTest.Check(epoch > lost.GetProperty("epoch").GetInt64() &&
                !(await Command("click", lost.GetProperty("epoch").GetInt64())).GetProperty("ok").GetBoolean(),
                "persistent CLI approval emits a fresh epoch and rejects pre-approval input");
            current!.Dispose();
            await Read("disconnected");
            var reconnected = await Read("connected");
            AgentSelfTest.Check(reconnected.GetProperty("paused").GetBoolean() && claims == 2 && inputs == 1 &&
                reconnected.GetProperty("sessionId").GetString() != cliSessionId, "transport reconnect issues a new ID, preserves pause and never replays input");
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new AgentCommand(Guid.NewGuid().ToString(), "stop"), Wire.Json));
            await process.StandardInput.FlushAsync(ct);
            await process.WaitForExitAsync(ct);
            AgentSelfTest.Check(process.ExitCode == 0, "persistent helper stops cleanly");
            AgentSelfTest.Check(Volatile.Read(ref owner) is null && Volatile.Read(ref requestOwner) is null,
                "closing the persistent fixture releases its lease and pending request");
            // Only this disposable TLS fixture can select a published MCP child
            // for a before/after regression. Production connection paths ignore it.
            string? publishedMcp = Environment.GetEnvironmentVariable("BIRD_TEST_MCP_EXECUTABLE");
            string mcpExecutable = publishedMcp ?? Environment.ProcessPath!;
            string mcpVersion = publishedMcp is null ? ViewerClientMetadata.CurrentVersion :
                FileVersionInfo.GetVersionInfo(mcpExecutable).ProductVersion ?? throw new IOException("Fixture MCP build has no version.");
            string protectedPairing = Path.Combine(root, "mcp-pairing.bin");
            PrivateNestFile.Write(protectedPairing, new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token), 16384);
            var mcpStart = SelfTest.CreateSelfStartInfo(
                ["mcp", "--protected-connection", protectedPairing, "--session", Path.Combine(root, "missing-nest-session.bin")],
                redirectInput: true, executable: mcpExecutable);
            using var mcp = Process.Start(mcpStart)!;
            var mcpErrors = mcp.StandardError.ReadToEndAsync(ct);
            try
            {
                int seq = 0;
                async Task<JsonElement> Rpc(string method, object parameters)
                {
                    int id = ++seq;
                    await mcp.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }, Wire.Json));
                    await mcp.StandardInput.FlushAsync(ct);
                    using var reply = JsonDocument.Parse(await mcp.StandardOutput.ReadLineAsync(ct) ?? throw new IOException("MCP exited."));
                    AgentSelfTest.Check(reply.RootElement.GetProperty("id").GetInt32() == id, "MCP correlates response ID");
                    return reply.RootElement.Clone();
                }
                async Task<JsonElement> Tool(string name, object arguments)
                    => (await Rpc("tools/call", new { name, arguments })).GetProperty("result");
                static JsonElement Data(JsonElement result)
                {
                    string text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
                    if (result.TryGetProperty("isError", out var error) && error.GetBoolean()) throw new InvalidOperationException(text);
                    using var document = JsonDocument.Parse(text);
                    return document.RootElement.Clone();
                }
                AgentSelfTest.Check((await Rpc("tools/list", new { })).TryGetProperty("error", out _), "MCP requires initialization");
                await Rpc("initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "fixture", version = "1" } });
                var tools = (await Rpc("tools/list", new { })).GetProperty("result").GetProperty("tools");
                AgentSelfTest.Check(tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "bird_agents")
                    .GetProperty("inputSchema").GetProperty("properties").TryGetProperty("thread", out _),
                    "directory calls can supply the actual caller thread for activity attribution");
                AgentSelfTest.Check(tools.EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == "bird_message_receipt"),
                    "MCP advertises the read-only message receipt tool");
                AgentSelfTest.Check(tools.EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == "bird_inbox_status"),
                    "MCP advertises a read-only inbox capacity check");
                var receiptSchema = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "bird_receipt").GetProperty("inputSchema");
                AgentSelfTest.Check(receiptSchema.GetProperty("properties").TryGetProperty("job", out _) &&
                    receiptSchema.GetProperty("required").EnumerateArray().All(field => field.GetString() != "job"),
                    "MCP allows acknowledgments for messages with no job tag");
                var sendSchema = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "bird_send").GetProperty("inputSchema");
                AgentSelfTest.Check(sendSchema.GetProperty("properties").TryGetProperty("job", out _) &&
                    sendSchema.GetProperty("required").EnumerateArray().All(field => field.GetString() != "job"),
                    "MCP advertises ordinary Birdbox sends without a job tag");
                AgentSelfTest.Check(tools.EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == "bird_live_view"),
                    "MCP advertises scoped collaboration, control and live-view tools");
                registrations.Clear(); int beforeInvalid = Volatile.Read(ref connections);
                foreach (object invalid in new object[] { new { thread, title = "Bad", interactionPlatform = "windows" }, new { thread, title = "Bad", interactionPlatform = 3 } })
                    AgentSelfTest.Check((await Tool("bird_connect", invalid)).GetProperty("isError").GetBoolean(), "MCP rejects invalid platform before opening a connection");
                AgentSelfTest.Check(Volatile.Read(ref connections) == beforeInvalid, "invalid platform produces no host traffic");
                var opened = Data(await Tool("bird_connect", new { thread, title = "MCP fixture", interactionPlatform = "android" }));
                AgentSelfTest.Check(registrations.TryDequeue(out var mcpRegistration) && mcpRegistration is { ClientKind: "codex", InteractionPlatform: "android" } &&
                    mcpRegistration.ClientVersion == mcpVersion, "actual MCP child sends its build and optional Android marker");
                AgentSelfTest.Check(mcpRegistration?.ToolActivity is { Source: "mcp", Tool: "bird_connect" } connectedTool && connectedTool.Thread == thread,
                    "actual MCP invocation labels its source, exact tool and caller thread");
                string handle = opened.GetProperty("handle").GetString()!;
                string? mcpSessionId = opened.GetProperty("sessionId").GetString();
                AgentSelfTest.Check(Guid.TryParseExact(mcpSessionId, "N", out _) && mcpSessionId != handle &&
                    mcpSessionId == opened.GetProperty("state").GetProperty("sessionId").GetString(), "MCP exposes the host's public session ID separately from its handle");
                AgentSelfTest.Check(!opened.GetProperty("state").GetProperty("granted").GetBoolean(), "MCP connects as observer");
                int beforeSlowConnections = Volatile.Read(ref connections), beforeSlowClaims = Volatile.Read(ref claims);
                Volatile.Write(ref slowDiagnostics, 1);
                AgentSelfTest.Check(Data(await Tool("bird_diagnostics", new { handle })).GetProperty("fixtureStatus").GetBoolean(),
                    "MCP completes a six-second read-only Host response while heartbeat waits");
                await Task.Delay(200, ct);
                var afterSlow = Data(await Tool("bird_control", new { handle, op = "status" }));
                AgentSelfTest.Check(afterSlow.GetProperty("online").GetBoolean() && !afterSlow.GetProperty("granted").GetBoolean() &&
                    afterSlow.GetProperty("sessionId").GetString() == mcpSessionId && Volatile.Read(ref connections) == beforeSlowConnections &&
                    Volatile.Read(ref claims) == beforeSlowClaims,
                    "heartbeat mutex contention does not cancel the observer, reconnect or acquire control");
                AgentSelfTest.Check((await Tool("bird_connect", new { thread, title = "duplicate" })).GetProperty("isError").GetBoolean(), "MCP refuses duplicate thread connection");
                long mcpEpoch = opened.GetProperty("state").GetProperty("epoch").GetInt64();
                var acquired = Data(await Tool("bird_control", new { handle, op = "acquire", epoch = mcpEpoch }));
                AgentSelfTest.Check(acquired.GetProperty("granted").GetBoolean(), "MCP explicitly acquires actual fixture lease");
                long inputEpoch = acquired.GetProperty("epoch").GetInt64();
                await Tool("bird_input", new { handle, epoch = inputEpoch, op = "click", x = 20, y = 30, modifiers = new[] { "ctrl", "shift" } });
                AgentSelfTest.Check(modifierClicks.TryDequeue(out var modifiedClick) &&
                    modifiedClick is { Op: ModifiedClick.Operation, X: 20, Y: 30, Modifiers: ["ctrl", "shift"] },
                    "actual MCP routes a combined modifier-click in one Host request");
                var releasedState = Data(await Tool("bird_control", new { handle, op = "release" }));
                Volatile.Write(ref owner, "human");
                long requestEpoch = releasedState.GetProperty("epoch").GetInt64();
                var waiting = Data(await Tool("bird_control", new { handle, op = "request", epoch = requestEpoch }));
                AgentSelfTest.Check(waiting.GetProperty("waiting").GetBoolean() && !waiting.GetProperty("granted").GetBoolean() &&
                    Volatile.Read(ref owner) == "human", "actual MCP request waits while the human retains control");
                Volatile.Write(ref owner, Volatile.Read(ref requestOwner));
                var approved = Data(await Tool("bird_control", new { handle, op = "status" }));
                AgentSelfTest.Check(approved.GetProperty("granted").GetBoolean() && approved.GetProperty("epoch").GetInt64() > requestEpoch,
                    "actual MCP adopts an approved request with a fresh epoch");
                inputEpoch = approved.GetProperty("epoch").GetInt64();
                Volatile.Write(ref owner, "human");
                await Task.Delay(1300, ct);
                var mcpLost = Data(await Tool("bird_control", new { handle, op = "status" }));
                AgentSelfTest.Check((await Tool("bird_input", new { handle, epoch = inputEpoch, op = "click", x = 20, y = 30, modifiers = new[] { "ctrl" } }))
                    .GetProperty("isError").GetBoolean() && modifierClicks.IsEmpty,
                    "human takeover discards modifier-click without sending any input");
                AgentSelfTest.Check(!mcpLost.GetProperty("granted").GetBoolean() && mcpLost.GetProperty("epoch").GetInt64() > mcpEpoch, "MCP heartbeat detects takeover and invalidates epoch");
                var explicitControls = toolCalls.Where(value => value.Source == "mcp" && value.Tool == "bird_control").ToArray();
                AgentSelfTest.Check(explicitControls.Length == 6 && explicitControls.Select(value => value.Id).Distinct().Count() == 6,
                    "repeated explicit MCP tools have distinct identities while heartbeats add no tool events");
                Volatile.Write(ref owner, null);
                var disconnected = Data(await Tool("bird_disconnect", new { handle }));
                AgentSelfTest.Check(disconnected.GetProperty("sessionId").GetString() == mcpSessionId,
                    "MCP disconnect receipt identifies the closed session");
                AgentSelfTest.Check((await Tool("bird_control", new { handle, op = "status" })).GetProperty("isError").GetBoolean(), "MCP refuses closed handles");
                AgentSelfTest.Check((await Tool("bird_agents", new { })).GetProperty("isError").GetBoolean(), "MCP fails closed without configured Nest identity");
                opened = Data(await Tool("bird_connect", new { thread, title = "Heartbeat timeout fixture" }));
                string stalledHandle = opened.GetProperty("handle").GetString()!;
                beforeSlowConnections = Volatile.Read(ref connections); beforeSlowClaims = Volatile.Read(ref claims);
                Volatile.Write(ref stalledPoll, 1);
                await Task.Delay(5500, ct);
                AgentSelfTest.Check((await Tool("bird_control", new { handle = stalledHandle, op = "status" })).GetProperty("isError").GetBoolean() &&
                    Volatile.Read(ref connections) == beforeSlowConnections && Volatile.Read(ref claims) == beforeSlowClaims,
                    "actual stalled heartbeat transport still times out and closes without reconnect or control acquisition");
                await Tool("bird_disconnect", new { handle = stalledHandle });
                opened = Data(await Tool("bird_connect", new { thread, title = "EOF fixture" }));
                AgentSelfTest.Check(registrations.TryDequeue(out var ordinaryRegistration) && ordinaryRegistration.InteractionPlatform is null &&
                    ordinaryRegistration.ClientVersion == mcpVersion, "ordinary MCP omits Android marker and still reports actual build");
                handle = opened.GetProperty("handle").GetString()!;
                await Tool("bird_control", new { handle, op = "acquire", epoch = opened.GetProperty("state").GetProperty("epoch").GetInt64() });
                mcp.StandardInput.Close();
                await mcp.WaitForExitAsync(ct);
                await Task.Delay(150, ct);
                AgentSelfTest.Check(mcp.ExitCode == 0 && Volatile.Read(ref owner) is null && inputs == 1, "MCP EOF closes lease and sends no native input");
            }
            finally { if (!mcp.HasExited) mcp.Kill(true); await mcpErrors; }
            var clickStart = SelfTest.CreateSelfStartInfo(
                ["click", "--connection", pairing, "--x", "40", "--y", "50", "--modifiers", "Shift", "--request-control"]);
            using var oneShot = Process.Start(clickStart)!;
            var clickReply = oneShot.StandardOutput.ReadToEndAsync(ct);
            await oneShot.WaitForExitAsync(ct);
            AgentSelfTest.Check(oneShot.ExitCode == 0 && (await clickReply).Contains("\"ok\":true", StringComparison.Ordinal) &&
                modifierClicks.TryDequeue(out var cliClick) && cliClick is { X: 40, Y: 50, Modifiers: ["Shift"] },
                "actual one-shot CLI parses and routes Shift+Click");
        }
        finally
        {
            if (!process.HasExited) process.Kill(true); // Only this disposable child fixture.
            stop.Cancel(); current?.Dispose();
            await server;
            await errors;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void TestToolThreadContext()
    {
        string? previous = Environment.GetEnvironmentVariable("CODEX_THREAD_ID");
        string thread = Guid.NewGuid().ToString();
        try
        {
            Environment.SetEnvironmentVariable("CODEX_THREAD_ID", thread);
            using (CodexToolScope.Begin("cli", "brd-dev.diagnose"))
                AgentSelfTest.Check(CodexToolScope.ForNest()?.Thread == thread, "CLI entry points capture the actual Codex process thread");
            using (CodexToolScope.Begin("mcp", "bird_agents"))
                AgentSelfTest.Check(CodexToolScope.ForNest()?.Thread is null, "a shared MCP process cannot infer its caller from the process environment");
            Environment.SetEnvironmentVariable("CODEX_THREAD_ID", "not-a-chat-uuid");
            using (var call = CodexToolScope.Begin("cli", "status"))
            {
                call.Thread(thread);
                AgentSelfTest.Check(CodexToolScope.ForNest()?.Thread == thread, "explicit caller identity overrides missing CLI environment context");
            }
            using (CodexToolScope.Begin("cli", "status"))
                AgentSelfTest.Check(CodexToolScope.ForNest()?.Thread is null, "invalid environment context remains unattributed");
        }
        finally { Environment.SetEnvironmentVariable("CODEX_THREAD_ID", previous); }
    }
}
