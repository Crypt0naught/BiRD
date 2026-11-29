using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Real stdio MCP child against disposable concurrent TLS peers. No Nest or desktop.
internal static class McpConnectSelfTest
{
    internal static async Task Run()
    {
        int checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
            checks++; Console.WriteLine("PASS " + message);
        }
        string root = Path.Combine(Path.GetTempPath(), "bird-mcp-connect-" + Guid.NewGuid().ToString("N"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var identity = Identity.Create(root, port);
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(root, "host.pfx"),
            identity.Password, X509KeyStorageFlags.UserKeySet);
        string pairing = Path.Combine(root, "fixture-pairing.json");
        Identity.ExportSavedConnection(new("127.0.0.1", port, identity.Fingerprint, identity.Token), pairing);
        var faults = new ConcurrentDictionary<string, int>(); // -1 = bind; positive = control poll number.
        var binds = new ConcurrentDictionary<string, int>();
        var closed = new ConcurrentDictionary<string, TaskCompletionSource>();
        var peers = new ConcurrentBag<Task>();
        int active = 0, accepted = 0;
        async Task Serve(TcpClient client)
        {
            using (client)
            using (var ssl = new SslStream(client.GetStream(), false))
            {
                Interlocked.Increment(ref active);
                string? thread = null;
                string session = Guid.NewGuid().ToString("N");
                int failAt = 0, polls = 0;
                try
                {
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        { ServerCertificate = certificate }, stop.Token);
                    while (!stop.IsCancellationRequested)
                    {
                        var request = await Wire.Read<Request>(ssl, 65536, stop.Token);
                        bool ok = true;
                        object data = new { };
                        switch (request.Op)
                        {
                            case "auth":
                                ok = request.Token == identity.Token;
                                data = new { agentSessions = true, viewerPresence = true, exclusiveControl = true };
                                break;
                            case AgentProtocol.Bind:
                                thread = JsonSerializer.Deserialize<AgentBind>(request.Text!, Wire.Json)!.ThreadId;
                                binds.AddOrUpdate(thread, 1, (_, count) => count + 1);
                                faults.TryRemove(thread, out failAt);
                                ok = failAt != -1;
                                data = new { sessionId = session };
                                break;
                            case ControlLease.Poll:
                                ok = ++polls != failAt;
                                data = new ControlState(false, false, null, null);
                                break;
                        }
                        await Wire.Write(ssl, new Reply(ok, ok ? null : "Fixture connection setup rejected", data), stop.Token);
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException) { }
                finally
                {
                    Interlocked.Decrement(ref active);
                    if (thread is not null && closed.TryGetValue(thread, out var completion)) completion.TrySetResult();
                }
            }
        }
        var server = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(stop.Token);
                    Interlocked.Increment(ref accepted);
                    peers.Add(Serve(client));
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
        var start = SelfTest.CreateSelfStartInfo(["mcp", "--connection", pairing], redirectInput: true);
        using var mcp = Process.Start(start) ?? throw new IOException("Could not start disposable MCP child.");
        var errors = mcp.StandardError.ReadToEndAsync(ct);
        try
        {
            int sequence = 0;
            async Task<JsonElement> Rpc(string method, object parameters)
            {
                int id = ++sequence;
                await mcp.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }, Wire.Json));
                await mcp.StandardInput.FlushAsync(ct);
                using var reply = JsonDocument.Parse(await mcp.StandardOutput.ReadLineAsync(ct) ?? throw new IOException("MCP exited."));
                if (reply.RootElement.GetProperty("id").GetInt32() != id) throw new IOException("MCP response ID differs.");
                return reply.RootElement.GetProperty("result").Clone();
            }
            Task<JsonElement> Tool(string name, object arguments) => Rpc("tools/call", new { name, arguments });
            static JsonElement Data(JsonElement result)
            {
                if (result.GetProperty("isError").GetBoolean()) throw new IOException(result.GetProperty("content")[0].GetProperty("text").GetString());
                using var document = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
                return document.RootElement.Clone();
            }
            await Rpc("initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "connect fixture", version = "1" } });
            string healthyThread = Guid.NewGuid().ToString();
            var healthy = Data(await Tool("bird_connect", new { thread = healthyThread, title = "Healthy existing fixture" }));
            string healthyHandle = healthy.GetProperty("handle").GetString()!;
            string healthySession = healthy.GetProperty("sessionId").GetString()!;
            Check(healthy.GetProperty("state").GetProperty("online").GetBoolean() &&
                healthy.GetProperty("state").GetProperty("paused").GetBoolean(), "successful connect returns an online paused observer");
            foreach (int fault in new[] { -1, 1, 2 })
            {
                string thread = Guid.NewGuid().ToString();
                string phase = fault == -1 ? "open/bind" : "initial status poll " + fault;
                faults[thread] = fault;
                var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                closed[thread] = disconnected;
                var failed = await Tool("bird_connect", new { thread, title = "Rejected fixture" });
                Check(failed.GetProperty("isError").GetBoolean(), phase + " failure is returned as an MCP error");
                await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
                Check(binds[thread] == 1 && !faults.ContainsKey(thread), phase + " failure closes the new peer without automatic reconnect");
                var existing = Data(await Tool("bird_control", new { handle = healthyHandle, op = "status" }));
                Check(existing.GetProperty("online").GetBoolean() && existing.GetProperty("sessionId").GetString() == healthySession &&
                    existing.GetProperty("thread").GetString() == healthyThread, phase + " cleanup preserves the healthy existing handle and chat binding");
                var retry = Data(await Tool("bird_connect", new { thread, title = "Explicit reconnect fixture" }));
                string handle = retry.GetProperty("handle").GetString()!;
                Check(binds[thread] == 2 && retry.GetProperty("state").GetProperty("online").GetBoolean(),
                    phase + " failure leaves no inaccessible duplicate entry on explicit reconnect");
                Data(await Tool("bird_disconnect", new { handle }));
            }
            int beforeDuplicate = Volatile.Read(ref accepted);
            var duplicate = await Tool("bird_connect", new { thread = healthyThread, title = "Duplicate fixture" });
            string duplicateText = duplicate.GetProperty("content")[0].GetProperty("text").GetString()!;
            Check(duplicate.GetProperty("isError").GetBoolean() && duplicateText.Contains("already has a connection", StringComparison.Ordinal) &&
                !duplicateText.Contains(healthyHandle, StringComparison.Ordinal) && !duplicateText.Contains(healthySession, StringComparison.Ordinal),
                "duplicate error explains the existing connection without disclosing any handle or session");
            Check(Volatile.Read(ref accepted) == beforeDuplicate &&
                Data(await Tool("bird_control", new { handle = healthyHandle, op = "status" })).GetProperty("online").GetBoolean(),
                "duplicate rejection opens no peer and preserves the successful handle");
            mcp.StandardInput.Close();
            await mcp.WaitForExitAsync(ct);
            while (Volatile.Read(ref active) != 0) await Task.Delay(10, ct);
            Check(mcp.ExitCode == 0, "MCP EOF disposes the remaining successful observer cleanly");
        }
        finally
        {
            if (!mcp.HasExited) mcp.Kill(true); // Only this test's disposable child.
            stop.Cancel();
            await server;
            await Task.WhenAll(peers);
            await errors;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        Console.WriteLine($"MCP connection transaction checks passed: {checks}; disposable TLS peers and native stdio only.");
    }
}
