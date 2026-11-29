using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class NestCollaborationDiagnosticSelfTest
{
    internal static async Task Run()
    {
        const string privateError = "private-server-token-and-path-must-not-be-printed";
        foreach (var (status, message, code) in new[] {
            (HttpStatusCode.BadRequest, "An explicit job tag is required (3–64 letters, digits, hyphens or underscores).", "job-tag-invalid"),
            (HttpStatusCode.NotFound, "Job is unavailable to this account.", "job-unavailable"),
            (HttpStatusCode.Conflict, "Specify this message's job tag explicitly.", "message-job-tag-required"),
            (HttpStatusCode.Conflict, "Message ID already has different content.", "message-id-conflict"),
            (HttpStatusCode.Forbidden, privateError, "collaboration-forbidden"),
            (HttpStatusCode.NotFound, privateError, "collaboration-unavailable"),
            (HttpStatusCode.InternalServerError, privateError, "collaboration-outcome-uncertain") })
        {
            var diagnostic = NestCollaborationDiagnostic.Classify(status, message)!;
            var error = new NestRequestFailed(status, message, diagnostic);
            Check(diagnostic.Code == code && error.Message == BirdMcp.SafeError(error) &&
                error.Message.Contains("HTTP " + (int)status) && !error.Message.Contains(privateError),
                "CLI and MCP use safe fixed " + code + " classification without private server text");
        }
        Check(NestCollaborationDiagnostic.Classify(HttpStatusCode.BadRequest, "Unknown collaboration operation.") is null &&
            NestCollaborationDiagnostic.Classify(HttpStatusCode.Conflict, NestCollaborationProtocol.InboxFull) is null &&
            BirdMcp.SafeError(new NestRequestFailed(HttpStatusCode.Conflict, NestCollaborationProtocol.InboxFull)) == NestCollaborationProtocol.InboxFull,
            "legacy operation fallback and existing capacity diagnostics remain compatible");
        Check(!BirdMcp.SafeError(new IOException(privateError)).Contains(privateError) &&
            BirdMcp.SafeError(new IOException(privateError)).Contains("uncertain"), "transport failures still report uncertainty without remote or local details");
        foreach (var (cause, title, retryable) in new (Exception? Cause, string Title, bool Retryable)[] {
            (null, "No relay configured", false),
            (new OperationCanceledException(privateError), "Relay timed out", true),
            (new SocketException((int)SocketError.ConnectionRefused), "Cloud connection failed", true),
            (new IOException(privateError, new Exception(privateError)), "Cloud connection failed", true),
            (new RelayChannelUnavailableException(new IOException(privateError)), "No relay channel", true),
            (new RelayUpgradeException(HttpStatusCode.Unauthorized, new IOException(privateError)), "Relay access rejected", false),
            (new RelayUpgradeException(HttpStatusCode.Forbidden, new IOException(privateError)), "Relay access rejected", false),
            (new RelayUpgradeException(HttpStatusCode.NotFound, new IOException(privateError)), "Relay address not found", false),
            (new RelayUpgradeException(HttpStatusCode.ServiceUnavailable, new IOException(privateError)), "Relay unavailable", true),
            (new RelayUpgradeException(HttpStatusCode.TooManyRequests, new IOException(privateError)), "Relay unavailable", true) })
        {
            var error = new CloudConnectionException(cause);
            var issue = ConnectionIssue.Describe(error);
            string publicError = BirdMcp.SafeError(error);
            Check(issue.Title == title && error.Retryable == retryable &&
                (cause is null ? error.Message == "No cloud relay is configured." : error.Message == "The configured cloud relay could not open a channel.") &&
                publicError == title + ": " + issue.Detail + " No automatic retry was made." && !publicError.Contains(privateError),
                "MCP safely distinguishes " + title + " without leaking nested failures or changing retry policy");
        }

        string root = Path.Combine(Path.GetTempPath(), "bird-scoped-diagnostic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        using var listener = new HttpListener(); listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string relay = $"ws://127.0.0.1:{port}/relay";
        int requests = 0, storageAttempts = 0; bool stopping = false, accept = false;
        NestCollaborationCommand? received = null;
        var serve = Serve();
        try
        {
            try
            {
                await NestCli.Send(relay, new("collaboration", Collaboration: new("send", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                    Text: "Private fixture body", JobTag: "ACTUAL-FIXTURE-SCOPE")), "fixture-token", deadline.Token);
                throw new InvalidOperationException("Expected HTTP rejection.");
            }
            catch (NestRequestFailed error)
            {
                Check(error.Status == HttpStatusCode.NotFound && error.Diagnostic?.Code == "job-unavailable",
                    "actual authenticated collaboration HTTP rejection receives the safe job classification");
            }
            string executable = Path.Combine(AppContext.BaseDirectory, "brd.exe");
            if (!File.Exists(executable)) throw new InvalidOperationException("Build the CLI apphost alongside this diagnostic fixture.");
            string session = Path.Combine(root, "fixture-session.bin"), request = Path.Combine(root, "send.json");
            var login = new NestLogin("fixture-collaborator", new string('A', 64), DateTimeOffset.UtcNow.AddHours(1), false);
            PrivateNestFile.Write(session, new { Relay = relay, Login = login }, 8192);
            Guid sender = Guid.NewGuid(), recipient = Guid.NewGuid(), id = Guid.NewGuid();
            File.WriteAllText(request, JsonSerializer.Serialize(new NestCollaborationCommand("send", sender, recipient, id,
                Text: "Private fixture body", JobTag: "ACTUAL-FIXTURE-SCOPE"), Wire.Json));
            int before = Volatile.Read(ref requests);
            var cli = await Child(["nest-agent", "--session", session, "--request-file", request]);
            Check(cli.Exit == 1 && cli.Output.Contains("job-unavailable (HTTP 404)") &&
                !cli.Output.Contains("Private fixture body") && !cli.Output.Contains("ACTUAL-FIXTURE-SCOPE") && requests == before + 1,
                "actual CLI exposes the classification, excludes body/scope and never resends a rejected request");
            string input = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}\n" +
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "bird_send",
                    arguments = new { agent = sender, recipient, id, job = "ACTUAL-FIXTURE-SCOPE", text = "Private fixture body" } } }, Wire.Json) + "\n";
            before = requests;
            var mcp = await Child(["mcp", "--session", session], input);
            using var result = JsonDocument.Parse(mcp.Output.Trim().Split('\n').Last());
            Check(mcp.Exit == 0 && result.RootElement.GetProperty("result").GetProperty("isError").GetBoolean() &&
                mcp.Output.Contains("job-unavailable (HTTP 404)") && !mcp.Output.Contains("Private fixture body") &&
                !mcp.Output.Contains("ACTUAL-FIXTURE-SCOPE") && requests == before + 1,
                "actual MCP returns the same safe rejection classification and makes exactly one send attempt");

            accept = true;
            foreach (string? invalid in new string?[] { null, "", " \r\n\t", "body\0", "body\u0001", new('x', 4097) })
            {
                before = requests;
                try
                {
                    await NestCli.Send(relay, new("collaboration", Collaboration: new("send", sender, recipient, Guid.NewGuid(), Text: invalid)),
                        "fixture-token", deadline.Token);
                    throw new InvalidOperationException("Expected local text rejection.");
                }
                catch (NestMessageTextInvalid error)
                {
                    Check(!NestCollaborationProtocol.ValidMessageText(invalid) && BirdMcp.SafeError(error) == error.Message &&
                        error.Message.Contains("4096 UTF-16") && error.Message.Contains("No request was sent") && requests == before,
                        "shared text preflight rejects invalid content before HTTP without exposing the body");
                }
            }
            string emoji = char.ConvertFromUtf32(0x1F600);
            string astralBoundary = string.Concat(Enumerable.Repeat(emoji, 2048));
            foreach (var (body, valid, label) in new[] {
                (new string('x', 4095), true, "below boundary"),
                (new string('x', 4096), true, "exact boundary"),
                (new string('x', 4097), false, "over boundary"),
                (astralBoundary, true, "2048 surrogate pairs at boundary"),
                (astralBoundary + "x", false, "surrogate pairs one unit over boundary"),
                (astralBoundary + emoji, false, "2049 surrogate pairs over boundary"),
                (" \t\r\ne\u0301\u00e9 " + emoji, true, "whitespace and Unicode preserved without normalization") })
            {
                var command = new NestCollaborationCommand("send", sender, recipient, Guid.NewGuid(), Text: body, JobTag: "ACTUAL-FIXTURE-SCOPE");
                File.WriteAllText(request, LiteralEmoji(JsonSerializer.Serialize(command, Wire.Json)));
                string sendInput = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}\n" +
                    JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "bird_send",
                    arguments = new { agent = sender, recipient, id = command.Id, job = command.JobTag, text = body } } }, Wire.Json) + "\n";
                foreach (bool useMcp in new[] { false, true })
                {
                    before = requests;
                    int storedBefore = storageAttempts;
                    var child = useMcp ? await Child(["mcp", "--session", session], sendInput)
                        : await Child(["nest-agent", "--session", session, "--request-file", request]);
                    using var json = JsonDocument.Parse(child.Output.Trim().Split('\n').Last());
                    bool success = useMcp ? !json.RootElement.GetProperty("result").GetProperty("isError").GetBoolean()
                        : json.RootElement.GetProperty("ok").GetBoolean();
                    Check(success == valid && child.Exit == (useMcp || valid ? 0 : 1) &&
                        requests == before + (valid ? 1 : 0) && storageAttempts == storedBefore + (valid ? 1 : 0) &&
                        (valid ? received == command : child.Output.Contains("4096 UTF-16") && child.Output.Contains("No request was sent") &&
                            !child.Output.Contains("ACTUAL-FIXTURE-SCOPE") && !child.Output.Contains(body)),
                        $"actual {(useMcp ? "MCP" : "CLI")} {label}: exact payload or local rejection with zero outbound/storage attempts");
                }
            }
            before = requests;
            int priorStorage = storageAttempts;
            await NestCli.Send(relay, new("collaboration", Collaboration: new("heartbeat", sender, Text: new string('x', 4097))), "fixture-token", deadline.Token);
            await NestCli.Send(relay, new("machines"), "fixture-token", deadline.Token);
            Check(requests == before + 2 && storageAttempts == priorStorage && received is null,
                "other collaboration operations and non-collaboration requests retain their existing transport behavior");

            // Literal non-BMP JSON keeps this valid CLI fixture below the existing request-file byte bound.
            string LiteralEmoji(string json) => json.Replace("\\uD83D\\uDE00", emoji, StringComparison.OrdinalIgnoreCase);

            async Task<(int Exit, string Output)> Child(string[] args, string? input = null)
            {
                var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = input is not null, RedirectStandardOutput = true, RedirectStandardError = true };
                if (string.Equals(Path.GetFileName(Environment.ProcessPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                {
                    string sdk = Path.GetDirectoryName(Environment.ProcessPath)!;
                    start.Environment["DOTNET_ROOT"] = sdk; start.Environment["DOTNET_ROOT_X64"] = sdk;
                }
                foreach (string argument in args) start.ArgumentList.Add(argument);
                using var process = Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync(deadline.Token); var errors = process.StandardError.ReadToEndAsync(deadline.Token);
                if (input is not null) { await process.StandardInput.WriteAsync(input); process.StandardInput.Close(); }
                try { await process.WaitForExitAsync(deadline.Token); }
                finally { if (!process.HasExited) process.Kill(); }
                _ = await errors;
                return (process.ExitCode, await output);
            }
        }
        finally { stopping = true; listener.Close(); await serve; Directory.Delete(root, recursive: true); }

        async Task Serve()
        {
            try
            {
                while (listener.IsListening)
                {
                    var context = await listener.GetContextAsync().WaitAsync(deadline.Token);
                    using var response = context.Response;
                    var command = await JsonSerializer.DeserializeAsync<NestCommand>(context.Request.InputStream, Wire.Json, deadline.Token);
                    received = command?.Collaboration;
                    Interlocked.Increment(ref requests);
                    if (received?.Op == "send") Interlocked.Increment(ref storageAttempts);
                    response.StatusCode = accept ? 200 : 404; response.ContentType = "application/json";
                    await JsonSerializer.SerializeAsync(response.OutputStream, accept ? new NestReply(Collaboration: new("fixture"))
                        : new NestReply(Error: "Job is unavailable to this account."), Wire.Json, deadline.Token);
                }
            }
            catch (HttpListenerException) when (stopping) { }
            catch (ObjectDisposedException) when (stopping) { }
        }
    }
    private static void Check(bool passed, string message)
    { if (!passed) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
