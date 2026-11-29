using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestCollaborationHttpTest
{
    internal static async Task Run(string relay, string admin, string adminKey, string directory)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        async Task<NestReply> Call(NestCommand command, string? token = null, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, relay) { Content = JsonContent.Create(command, options: Wire.Json) };
            if (token is not null) request.Headers.Authorization = new("Bearer", token);
            using var response = await http.SendAsync(request);
            if (response.StatusCode != expected) throw new Exception($"Collaboration HTTP {command.Op}: expected {expected}, got {response.StatusCode}");
            return (await response.Content.ReadFromJsonAsync<NestReply>(Wire.Json))!;
        }
        async Task Enable(string user)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, admin) { Content = JsonContent.Create(new NestAdminCommand("collaboration-enable", user), options: Wire.Json) };
            request.Headers.Authorization = new("Bearer", adminKey);
            using var response = await http.SendAsync(request); response.EnsureSuccessStatusCode();
        }
        var alice = (await Call(new("register", "Collaboration-A", "synthetic-collaboration-password"))).Login!;
        var bob = (await Call(new("register", "Collaboration-B", "synthetic-collaboration-password"))).Login!;
        await Call(new("collaboration", Collaboration: new("directory")), alice.Token, HttpStatusCode.Forbidden);
        await Enable(alice.Username); await Enable(bob.Username);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), message = Guid.NewGuid(), artifact = Guid.NewGuid();
        await Call(new("collaboration", Collaboration: new("register", a, Name: "HTTP Alice", Thread: "http-alice", Projects: ["integration"])), alice.Token);
        await Call(new("collaboration", Collaboration: new("register", b, Name: "HTTP Bob", Thread: "http-bob", Projects: ["integration"])), bob.Token);
        string text = new('\u6587', 4096);
        var sent = await Call(new("collaboration", Collaboration: new("send", a, b, message, Text: text)), alice.Token);
        if (sent.Collaboration?.Messages?[0].Text != text) throw new Exception("Unicode message roundtrip failed.");
        var claim = new NestCommand("collaboration", Collaboration: new("receipt", b, Id: message, State: "dispatching", ExpectedState: "queued"));
        await Call(claim, bob.Token);
        await Call(claim, bob.Token, HttpStatusCode.Conflict);
        await Call(new("collaboration", Collaboration: new("message", a, Id: message)), bob.Token, HttpStatusCode.Forbidden);
        string sender = Path.Combine(directory, "collaboration-sender.bin"), receiver = Path.Combine(directory, "collaboration-receiver.bin");
        string cliRelay = relay.Replace("http:", "ws:");
        PrivateNestFile.Write(sender, new { Relay = cliRelay, Login = alice }, 8192);
        PrivateNestFile.Write(receiver, new { Relay = cliRelay, Login = bob }, 8192);
        var lookup = new NestCommand("collaboration", Collaboration: new(NestCollaborationProtocol.MessageReceiptLookup, a, Id: message));
        if ((await Call(lookup, alice.Token)).Collaboration?.MessageReceipt != new NestMessageReceipt(message, "unknown"))
            throw new Exception("Dispatching send should still have unknown delivery.");
        await Call(claim with { Collaboration = claim.Collaboration! with { State = "accepted", ExpectedState = "dispatching", Text = "Private acknowledgment result." } }, bob.Token);
        await Call(claim with { Collaboration = claim.Collaboration! with { State = "failed", ExpectedState = "accepted", Text = "Private work outcome." } }, bob.Token);
        string cliOutput = await Process(typeof(NestProtocol).Assembly.Location,
            ["nest-message-receipt", "--session", sender, "--agent-id", a.ToString(), "--id", message.ToString()], print: false);
        string mcpInput = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}\n" +
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "bird_message_receipt", arguments = new { agent = a, id = message } } }, Wire.Json) + "\n";
        string mcpOutput = await Process(typeof(NestProtocol).Assembly.Location, ["mcp", "--session", sender], mcpInput, print: false);
        using var cliJson = JsonDocument.Parse(cliOutput);
        using var mcpJson = JsonDocument.Parse(mcpOutput.Trim().Split('\n').Last());
        var cliReceipt = cliJson.RootElement.GetProperty("data");
        var mcpResult = mcpJson.RootElement.GetProperty("result");
        using var mcpReceipt = JsonDocument.Parse(mcpResult.GetProperty("content")[0].GetProperty("text").GetString()!);
        if (mcpResult.GetProperty("isError").GetBoolean() || cliReceipt.GetRawText() != mcpReceipt.RootElement.GetRawText() ||
            cliReceipt.EnumerateObject().Count() != 3 || cliReceipt.Deserialize<NestMessageReceipt>(Wire.Json) is not { DeliveryState: "delivered", AckId: not null } verified ||
            verified.MessageId != message)
            throw new Exception("CLI and MCP should return identical compact receipts after authenticated acceptance and work failure.");
        Console.WriteLine("PASS actual CLI and MCP reconcile an existing message by ID without exposing private text or resending");
        string jobRequest = Path.Combine(directory, "job-create.json");
        var createJob = new NestCollaborationCommand("job-create", a, Id: Guid.NewGuid(), JobTag: "BIRD-HTTP-001",
            Work: new(Guid.NewGuid(), Details: new("HTTP job fixture", Repository: "https://github.com/example/bird",
                References: [new("https://github.com/example/bird", "pull", "17")]), Project: "integration", Participants: [bob.Username]));
        File.WriteAllText(jobRequest, JsonSerializer.Serialize(createJob, Wire.Json));
        await Cli("nest-job", "--session", sender, "--request-file", jobRequest);
        await Cli("nest-job", "--session", sender, "--request-file", jobRequest);
        var readJob = (await Call(new("collaboration", Collaboration: new("job-read", b, JobTag: "BIRD-HTTP-001")), bob.Token)).Collaboration!;
        if (readJob.Jobs is not [var read] || read.Id != createJob.Id || read.Details.References is not [{ Kind: "pull", Value: "17" }]) throw new Exception("Job CLI/HTTP reference roundtrip failed.");
        Guid jobMessage = Guid.NewGuid();
        await Call(new("collaboration", Collaboration: new("send", a, b, jobMessage, Text: "Private scoped message", JobTag: "BIRD-HTTP-001")), alice.Token);
        var scoped = new NestCollaborationCommand(NestCollaborationProtocol.MessageReceiptLookup, a, Id: jobMessage);
        await Call(new("collaboration", Collaboration: scoped), alice.Token, HttpStatusCode.Conflict);
        if ((await Call(new("collaboration", Collaboration: scoped with { JobTag = "bird-http-001" }), alice.Token)).Collaboration?.MessageReceipt !=
            new NestMessageReceipt(jobMessage, "queued")) throw new Exception("Scoped receipt did not preserve job authorization.");
        await Call(new("collaboration", Collaboration: new("receipt", b, Id: jobMessage, State: "failed", ExpectedState: "queued", JobTag: "BIRD-HTTP-001")), bob.Token);
        Console.WriteLine("PASS shared CLI creates an idempotent job with explicit participants and GitHub references");
        string source = Path.Combine(directory, "collaboration-source.bin"), output = Path.Combine(directory, "collaboration-received.bin");
        byte[] bytes = RandomNumberGenerator.GetBytes(NestCollaborationProtocol.ChunkBytes + 17001); File.WriteAllBytes(source, bytes);
        await Cli("nest-agent-send-file", "--session", sender, "--agent-id", a.ToString(), "--recipient", b.ToString(), "--id", artifact.ToString(), "--path", source);
        await Cli("nest-agent-save-file", "--session", receiver, "--agent-id", b.ToString(), "--id", artifact.ToString(), "--out", output);
        if (!File.ReadAllBytes(output).AsSpan().SequenceEqual(bytes)) throw new Exception("CLI transfer changed bytes.");
        Guid jobFile = Guid.NewGuid(); string jobOutput = Path.Combine(directory, "job-evidence.bin");
        await Cli("nest-agent-send-file", "--session", sender, "--agent-id", a.ToString(), "--recipient", b.ToString(), "--id", jobFile.ToString(), "--path", source, "--job-tag", "BIRD-HTTP-001");
        await Cli("nest-agent-save-file", "--session", receiver, "--agent-id", b.ToString(), "--id", jobFile.ToString(), "--out", jobOutput, "--job-tag", "BIRD-HTTP-001");
        if (!File.ReadAllBytes(jobOutput).AsSpan().SequenceEqual(bytes)) throw new Exception("Job-scoped CLI evidence changed bytes.");
        Console.WriteLine("PASS job-tagged CLI artifact handoff preserves scope and SHA-256");
        await Cli("nestagentbridgeselftest", "--session", receiver, "--path", sender, "--agent-id", a.ToString());
        // Exercise the actual NestLibrary HTTP/DPAPI client used by the panels,
        // including its large-body header and account-switch protection.
        string client = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../BetterRemoteDesktop.Client/bin/Release/net10.0-windows/brd-client.dll"));
        if (!File.Exists(client)) throw new IOException("Build the Release client before running Nest panel integration checks.");
        await Process(client, ["--collaboration-http-test", cliRelay, alice.Username, bob.Username, a.ToString(), b.ToString(), directory]);
        Console.WriteLine("PASS collaboration HTTP authorization, Unicode, atomic dispatch claim and two-user CLI artifact transfer");

        static Task Cli(params string[] arguments) => Process(typeof(NestProtocol).Assembly.Location, arguments);
        static async Task<string> Process(string assembly, string[] arguments, string? input = null, bool print = true)
        {
            string executable = Environment.ProcessPath!;
            if (!Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Run this integration test through dotnet so the matching CLI assembly can be launched.");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.RedirectStandardInput = input is not null;
            start.ArgumentList.Add(assembly);
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            if (input is not null) { await process.StandardInput.WriteAsync(input); process.StandardInput.Close(); }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch { process.Kill(entireProcessTree: true); throw; }
            string output = await stdout;
            if (print) Console.Write(output);
            if (process.ExitCode != 0) throw new Exception("Collaboration CLI failed: " + await stderr);
            return output;
        }
    }
}
