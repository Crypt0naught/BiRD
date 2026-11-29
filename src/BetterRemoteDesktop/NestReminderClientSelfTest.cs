using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Real CLI/MCP processes against a disposable HTTP Nest fixture. No real account,
// credential, device, scheduler or delivery loop is used by this client test.
internal static class NestReminderClientSelfTest
{
    internal static async Task Run()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        string root = Path.Combine(Path.GetTempPath(), "bird-reminder-client-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var reserve = new TcpListener(IPAddress.Loopback, 0); reserve.Start();
        int port = ((IPEndPoint)reserve.LocalEndpoint).Port; reserve.Stop();
        using var listener = new HttpListener(); listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
        string relay = $"ws://127.0.0.1:{port}/relay", session = Path.Combine(root, "session.bin"), textFile = Path.Combine(root, "text.txt");
        const string token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        const string remoteSecret = "PRIVATE-REMOTE-DETAIL-MUST-NOT-LEAK";
        const string text = "Review the test result.\nKeep the exact Unicode reminder: 漢字.";
        File.WriteAllText(textFile, text, new UTF8Encoding(false));
        PrivateNestFile.Write(session, new { Relay = relay, Login = new NestLogin("reminder-fixture", token, DateTimeOffset.UtcNow.AddHours(1), false) }, 8192);
        var calls = new ConcurrentQueue<JsonElement>();
        var reminders = new ConcurrentDictionary<Guid, NestReminder>();
        int fault = 0, authenticated = 0, checks = 0;
        bool stopping = false;
        var server = Serve();
        Process? mcp = null; Task<string>? mcpErrors = null;
        try
        {
            Guid agent = Guid.NewGuid();
            string oneAt = DateTimeOffset.UtcNow.AddDays(2).ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:sszzz");
            string repeatAt = DateTimeOffset.UtcNow.AddDays(3).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
            var oneDue = DateTimeOffset.Parse(oneAt);
            var repeatDue = DateTimeOffset.Parse(repeatAt);
            string[] Cli(string op, params string[] fields) => ["nest-reminder", "--session", session, "--agent-id", agent.ToString(), "--op", op, .. fields];
            async Task<JsonElement> CliSuccess(string op, params string[] fields)
            {
                int before = calls.Count;
                var result = await Child(Cli(op, fields));
                using var document = JsonDocument.Parse(result.Output);
                Check(result.Exit == 0 && document.RootElement.GetProperty("ok").GetBoolean() && calls.Count == before + 1,
                    "actual CLI " + op + " makes one authenticated collaboration request");
                return document.RootElement.GetProperty("data").Clone();
            }
            async Task CliRejected(string[] fields, string name)
            {
                int before = calls.Count; var result = await Child(fields);
                Check(result.Exit != 0 && calls.Count == before, "CLI rejects before HTTP: " + name);
            }
            Guid cliOne = Guid.NewGuid(), cliRepeat = Guid.NewGuid();
            var one = await CliSuccess("create", "--id", cliOne.ToString(), "--at", oneAt, "--text-file", textFile);
            AssertReminder(one, cliOne, agent, text, oneDue, null, "active");
            AssertWire("reminder-create", agent, cliOne, oneDue, null, null);
            var recurring = await CliSuccess("create", "--id", cliRepeat.ToString(), "--at", repeatAt, "--text-file", textFile, "--repeat-seconds", "60", "--job-tag", "EXISTING-SCOPE");
            AssertReminder(recurring, cliRepeat, agent, text, repeatDue, 60, "active");
            AssertWire("reminder-create", agent, cliRepeat, repeatDue, 60, "EXISTING-SCOPE");
            var all = await CliSuccess("list");
            Check(all.GetProperty("reminders").GetArrayLength() == 2 && calls.Last().GetProperty("collaboration").GetProperty("id").GetGuid() == Guid.Empty,
                "CLI list needs no reminder ID and returns both one-time and recurring entries");
            var absent = await CliSuccess("list", "--id", Guid.NewGuid().ToString());
            Check(absent.GetProperty("reminders").GetArrayLength() == 0, "an exact-ID list may safely return no visible reminder");
            await CliSuccess("list", "--after", "0");
            var cliPage = await CliSuccess("list", "--after", "1");
            Check(calls.Last().GetProperty("collaboration").GetProperty("after").GetInt64()==1 && cliPage.GetProperty("cursor").GetInt64()==73,
                "CLI forwards list paging and preserves the server continuation cursor");
            foreach (var (op, state) in new[] { ("pause", "paused"), ("resume", "active"), ("cancel", "canceled") })
            {
                var result = await CliSuccess(op, "--id", cliRepeat.ToString());
                AssertReminder(result, cliRepeat, agent, text, repeatDue, 60, state);
                AssertWire("reminder-" + op, agent, cliRepeat);
            }
            foreach (var (args, name) in new (string[] Args, string Name)[] {
                (Cli("create", "--at", oneAt, "--text-file", textFile), "missing caller ID"),
                (Cli("create", "--id", Guid.NewGuid().ToString(), "--text-file", textFile), "missing date"),
                (Cli("create", "--id", Guid.NewGuid().ToString(), "--at", oneAt), "missing text file"),
                (Cli("create", "--id", Guid.NewGuid().ToString(), "--at", "2030-01-01T12:00:00", "--text-file", textFile), "naive date without offset"),
                (Cli("create", "--id", Guid.NewGuid().ToString(), "--at", "2030-01-01", "--text-file", textFile), "date without time"),
                (Cli("create", "--id", Guid.NewGuid().ToString(), "--at", oneAt, "--text-file", textFile, "--repeat-seconds", "59"), "repeat below minimum"),
                (Cli("create", "--id", Guid.NewGuid().ToString(), "--at", oneAt, "--text-file", textFile, "--repeat-seconds", "31622401"), "repeat above maximum"),
                (Cli("create", "--id", Guid.NewGuid().ToString(), "--at", oneAt, "--text-file", textFile, "--repeat-seconds", "60.5"), "fractional repeat"),
                (Cli("create", "--id", Guid.NewGuid().ToString(), "--at", oneAt, "--text-file", textFile, "--recipient", Guid.NewGuid().ToString()), "foreign recipient"),
                (Cli("create", "--id", Guid.NewGuid().ToString(), "--at", oneAt, "--text-file", textFile, "--job-tag", "1BAD"), "job tag without a leading letter"),
                (Cli("create", "--id", Guid.NewGuid().ToString(), "--at", oneAt, "--text-file", textFile, "--after", "0"), "paging on create"),
                (Cli("unknown", "--id", Guid.NewGuid().ToString()), "unknown operation"),
                (Cli("pause"), "pause without ID"),
                (Cli("list", "--at", oneAt), "create-only date on list"),
                (Cli("list", "--after", "-1"), "negative page cursor"),
                (Cli("list", "--after", "1.5"), "fractional page cursor"),
                (Cli("list", "--id", cliOne.ToString(), "--after", "1"), "paging combined with exact ID"),
                (Cli("cancel", "--id", cliOne.ToString(), "--job-tag", "NEW-SCOPE"), "create-only job on cancel") })
                await CliRejected(args, name);

            mcp = Process.Start(Start(["mcp", "--session", session], input: true)) ?? throw new IOException("Could not start MCP fixture.");
            mcpErrors = mcp.StandardError.ReadToEndAsync(ct);
            int sequence = 0;
            async Task<JsonElement> Rpc(string method, object parameters)
            {
                string id = "reminder-fixture-" + ++sequence;
                await mcp.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }, Wire.Json));
                await mcp.StandardInput.FlushAsync(ct);
                using var document = JsonDocument.Parse(await mcp.StandardOutput.ReadLineAsync(ct) ?? throw new IOException("MCP fixture exited."));
                Check(document.RootElement.GetProperty("id").GetString() == id, "MCP preserves the exact JSON-RPC request ID");
                return document.RootElement.GetProperty("result").Clone();
            }
            async Task<JsonElement> Tool(Dictionary<string, object?> arguments) => await Rpc("tools/call", new { name = "bird_reminder", arguments });
            Dictionary<string, object?> Payload(string op, Guid? id = null)
            {
                var value = new Dictionary<string, object?> { ["agent"] = agent.ToString(), ["op"] = op };
                if (id is not null) value["id"] = id.ToString(); return value;
            }
            static JsonElement Data(JsonElement result)
            {
                if (result.GetProperty("isError").GetBoolean()) throw new InvalidOperationException("Reminder tool unexpectedly failed.");
                using var document = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
                return document.RootElement.Clone();
            }
            await Rpc("initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "reminder fixture", version = "1" } });
            var tools = (await Rpc("tools/list", new { })).GetProperty("tools");
            var schema = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "bird_reminder").GetProperty("inputSchema");
            var properties = schema.GetProperty("properties");
            Check(!schema.GetProperty("additionalProperties").GetBoolean() && !properties.TryGetProperty("recipient", out _) &&
                new[] { "agent", "op", "id", "text", "dueAt", "repeatSeconds", "job", "after" }.All(key => properties.TryGetProperty(key, out _)) &&
                schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()).ToHashSet().SetEquals(["agent", "op"]),
                "MCP exposes only self-reminder fields and requires agent plus operation");
            Guid mcpOne = Guid.NewGuid(), mcpRepeat = Guid.NewGuid();
            foreach (var (id, date, repeat) in new[] { (mcpOne, oneAt, (long?)null), (mcpRepeat, repeatAt, (long?)31622400) })
            {
                var arguments = Payload("create", id); arguments["text"] = text; arguments["dueAt"] = date;
                if (repeat is not null) arguments["repeatSeconds"] = repeat;
                int before = calls.Count; var result = Data(await Tool(arguments));
                Check(calls.Count == before + 1, "MCP create makes exactly one HTTP request");
                AssertReminder(result, id, agent, text, DateTimeOffset.Parse(date), repeat, "active");
                AssertWire("reminder-create", agent, id, DateTimeOffset.Parse(date), repeat, null);
            }
            int beforeList = calls.Count; var mcpAll = Data(await Tool(Payload("list")));
            Check(calls.Count == beforeList + 1 && mcpAll.GetProperty("reminders").GetArrayLength() == 4,
                "MCP list needs no ID and projects current reminders without creating a send");
            Data(await Tool(new(Payload("list")){["after"]=0}));
            var mcpPage=Data(await Tool(new(Payload("list")){["after"]=1}));
            Check(calls.Last().GetProperty("collaboration").GetProperty("after").GetInt64()==1 && mcpPage.GetProperty("cursor").GetInt64()==73,
                "MCP forwards list paging and preserves the server continuation cursor");
            foreach (var (op, state) in new[] { ("pause", "paused"), ("resume", "active"), ("cancel", "canceled") })
            {
                int before = calls.Count; var result = Data(await Tool(Payload(op, mcpOne)));
                Check(calls.Count == before + 1, "MCP " + op + " makes one exact-ID request");
                AssertReminder(result, mcpOne, agent, text, oneDue, null, state); AssertWire("reminder-" + op, agent, mcpOne);
            }
            async Task McpRejected(Dictionary<string, object?> args, string name)
            {
                int before = calls.Count; var result = await Tool(args);
                Check(result.GetProperty("isError").GetBoolean() && calls.Count == before, "MCP rejects before HTTP: " + name);
            }
            var valid = Payload("create", Guid.NewGuid()); valid["text"] = text; valid["dueAt"] = oneAt;
            foreach (var (field, value, name) in new (string Field, object? Value, string Name)[] {
                ("dueAt", "2030-01-01T12:00:00", "naive date"), ("dueAt", "2030-01-01", "date without time"),
                ("repeatSeconds", 0, "zero repeat"), ("repeatSeconds", 59, "short repeat"), ("repeatSeconds", 31622401L, "long repeat"),
                ("repeatSeconds", 60.5, "fractional repeat"), ("repeatSeconds", "60", "string repeat"),
                ("agent", Guid.Empty.ToString(), "empty agent"), ("id", "not-a-uuid", "malformed reminder ID"),
                ("recipient", Guid.NewGuid().ToString(), "foreign recipient"), ("password", remoteSecret, "unknown private field"),
                ("job", "1BAD", "job tag without a leading letter"), ("after", 0, "list-only cursor on create"),
                ("op", "send", "unsupported operation") })
            { var args = new Dictionary<string, object?>(valid) { [field] = value }; await McpRejected(args, name); }
            foreach (string missing in new[] { "agent", "id", "text", "dueAt" })
            { var args = new Dictionary<string, object?>(valid); args.Remove(missing); await McpRejected(args, "missing " + missing); }
            await McpRejected(Payload("pause"), "pause without ID");
            await McpRejected(new(Payload("list")) { ["job"] = "INFERRED-SCOPE" }, "create-only job on list");
            await McpRejected(new(Payload("list")) { ["after"] = -1 }, "negative page cursor");
            await McpRejected(new(Payload("list")) { ["after"] = 1.5 }, "fractional page cursor");
            await McpRejected(new(Payload("list")) { ["after"] = "1" }, "string page cursor");
            await McpRejected(new(Payload("list",mcpOne)) { ["after"] = 1 }, "paging combined with exact ID");

            Guid uncertainCli = Guid.NewGuid(); int beforeUncertain = calls.Count;
            Volatile.Write(ref fault, 1);
            var uncertain = await Child(Cli("create", "--id", uncertainCli.ToString(), "--at", oneAt, "--text-file", textFile));
            Check(uncertain.Exit != 0 && calls.Count == beforeUncertain + 1 && uncertain.Output.Contains(uncertainCli.ToString(), StringComparison.OrdinalIgnoreCase) &&
                uncertain.Output.Contains("list", StringComparison.OrdinalIgnoreCase) && !uncertain.Output.Contains(remoteSecret),
                "CLI interrupted create retains original ID/list advice and never automatically resends");
            var reconciled = await CliSuccess("list", "--id", uncertainCli.ToString());
            AssertReminder(reconciled, uncertainCli, agent, text, oneDue, null, "active"); AssertWire("reminder-list", agent, uncertainCli);
            Guid uncertainMcp = Guid.NewGuid(); var uncertainArgs = new Dictionary<string, object?>(valid) { ["id"] = uncertainMcp.ToString() };
            beforeUncertain = calls.Count; Volatile.Write(ref fault, 2); var unconfirmed = await Tool(uncertainArgs);
            string errorText = unconfirmed.GetProperty("content")[0].GetProperty("text").GetString()!;
            Check(unconfirmed.GetProperty("isError").GetBoolean() && calls.Count == beforeUncertain + 1 && errorText.Contains(uncertainMcp.ToString(), StringComparison.OrdinalIgnoreCase) &&
                errorText.Contains("list", StringComparison.OrdinalIgnoreCase) && !errorText.Contains(remoteSecret),
                "MCP HTTP503 create retains original ID/list advice, hides server text and never resends");
            var found = Data(await Tool(Payload("list", uncertainMcp)));
            AssertReminder(found, uncertainMcp, agent, text, oneDue, null, "active"); AssertWire("reminder-list", agent, uncertainMcp);
            Guid malformedCli=Guid.NewGuid();beforeUncertain=calls.Count;Volatile.Write(ref fault,6);
            var malformedCreate=await Child(Cli("create","--id",malformedCli.ToString(),"--at",oneAt,"--text-file",textFile));
            Check(malformedCreate.Exit!=0 && calls.Count==beforeUncertain+1 && malformedCreate.Output.Contains(malformedCli.ToString(),StringComparison.OrdinalIgnoreCase) &&
                malformedCreate.Output.Contains("reminder-list",StringComparison.OrdinalIgnoreCase) && !malformedCreate.Output.Contains(remoteSecret),
                "CLI malformed JSON after committed create keeps original ID/list guidance and makes one attempt");
            var malformedCliFound=await CliSuccess("list","--id",malformedCli.ToString());
            AssertReminder(malformedCliFound,malformedCli,agent,text,oneDue,null,"active");AssertWire("reminder-list",agent,malformedCli);
            Guid malformedMcp=Guid.NewGuid();beforeUncertain=calls.Count;Volatile.Write(ref fault,6);
            var malformedArgs=new Dictionary<string,object?>(valid){["id"]=malformedMcp.ToString()};
            var malformedTool=await Tool(malformedArgs);string malformedError=malformedTool.GetProperty("content")[0].GetProperty("text").GetString()!;
            Check(malformedTool.GetProperty("isError").GetBoolean() && calls.Count==beforeUncertain+1 && malformedError.Contains(malformedMcp.ToString(),StringComparison.OrdinalIgnoreCase) &&
                malformedError.Contains("reminder-list",StringComparison.OrdinalIgnoreCase) && !malformedError.Contains(remoteSecret),
                "MCP malformed JSON after committed create keeps original ID/list guidance and makes one attempt");
            var malformedMcpFound=Data(await Tool(Payload("list",malformedMcp)));
            AssertReminder(malformedMcpFound,malformedMcp,agent,text,oneDue,null,"active");AssertWire("reminder-list",agent,malformedMcp);
            beforeUncertain=calls.Count;Volatile.Write(ref fault,6);
            var malformedRead=await Child(Cli("list","--id",malformedCli.ToString()));
            Check(malformedRead.Exit!=0 && calls.Count==beforeUncertain+1 && !malformedRead.Output.Contains("Reminder outcome is uncertain",StringComparison.OrdinalIgnoreCase),
                "malformed CLI read-only list does not claim a reminder write is uncertain or retry");
            beforeUncertain=calls.Count;Volatile.Write(ref fault,6);
            var malformedReadTool=await Tool(Payload("list",malformedMcp));
            Check(malformedReadTool.GetProperty("isError").GetBoolean() && calls.Count==beforeUncertain+1 &&
                !malformedReadTool.GetProperty("content")[0].GetProperty("text").GetString()!.Contains("Reminder outcome is uncertain",StringComparison.OrdinalIgnoreCase),
                "malformed MCP read-only list does not claim a reminder write is uncertain or retry");
            foreach (var (failure, label) in new[] { (3, "another agent"), (4, "another reminder ID"), (5, "no mutation result") })
            {
                Guid id = Guid.NewGuid(); int before = calls.Count;
                Volatile.Write(ref fault, failure);
                var args = new Dictionary<string, object?>(valid) { ["id"] = id.ToString() };
                var result = await Tool(args); string message = result.GetProperty("content")[0].GetProperty("text").GetString()!;
                Check(result.GetProperty("isError").GetBoolean() && calls.Count == before + 1 && message.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase),
                    "a reply containing " + label + " cannot confirm create or trigger automatic retry");
            }
            Check(authenticated == calls.Count && calls.All(call => call.GetProperty("op").GetString() == "collaboration"),
                "every valid operation used the isolated authenticated collaboration endpoint");
            mcp.StandardInput.Close(); await mcp.WaitForExitAsync(ct);
            Check(mcp.ExitCode == 0 && string.IsNullOrWhiteSpace(await mcpErrors), "MCP fixture exits cleanly without background reminder actions");
            Console.WriteLine($"Reminder client checks passed: {checks}; actual child processes, fake local Nest only.");

            void Check(bool passed, string name){if(!passed)throw new InvalidOperationException("FAILED: " + name);checks++;Console.WriteLine("PASS " + name);}
            void AssertReminder(JsonElement result, Guid id, Guid owner, string body, DateTimeOffset due, long? repeat, string state)
            {
                var row = result.GetProperty("reminders").EnumerateArray().Single(value => value.GetProperty("id").GetGuid() == id);
                Check(row.GetProperty("agent").GetGuid() == owner && row.GetProperty("text").GetString() == body && row.GetProperty("dueAt").GetDateTimeOffset() == due &&
                    (repeat is null ? row.GetProperty("repeatSeconds").ValueKind == JsonValueKind.Null : row.GetProperty("repeatSeconds").GetInt64() == repeat) && row.GetProperty("state").GetString() == state,
                    "client preserves exact reminder ID, self-agent, Unicode body, due instant, recurrence and state");
            }
            void AssertWire(string op, Guid owner, Guid id, DateTimeOffset? due = null, long? repeat = null, string? job = null)
            {
                var command = calls.Last().GetProperty("collaboration");
                Check(command.GetProperty("op").GetString() == op && command.GetProperty("agent").GetGuid() == owner && command.GetProperty("id").GetGuid() == id &&
                    command.GetProperty("recipient").GetGuid() == Guid.Empty, "wire request is the exact self-reminder operation/agent/UUID with no recipient");
                if(due is not null){var input=command.GetProperty("reminder");Check(input.GetProperty("dueAt").GetDateTimeOffset()==due &&
                    (repeat is null ? input.GetProperty("repeatSeconds").ValueKind==JsonValueKind.Null : input.GetProperty("repeatSeconds").GetInt64()==repeat) &&
                    command.GetProperty("jobTag").GetString()==job, "wire schedule uses explicit due instant and requested recurrence/job without inference");}
            }
        }
        finally
        {
            if(mcp is not null){if(!mcp.HasExited)mcp.Kill();mcp.Dispose();}
            stopping=true;listener.Close();await server;
            if(Directory.Exists(root))Directory.Delete(root,true);
        }
        ProcessStartInfo Start(string[] args, bool input = false) => SelfTest.CreateSelfStartInfo(args, redirectInput: input);
        async Task<(int Exit,string Output)> Child(string[] args)
        {
            using var process=Process.Start(Start(args))??throw new IOException("Could not start reminder CLI fixture.");
            var output=process.StandardOutput.ReadToEndAsync(ct);var errors=process.StandardError.ReadToEndAsync(ct);
            try{await process.WaitForExitAsync(ct);}finally{if(!process.HasExited)process.Kill();}
            _=await errors;return(process.ExitCode,await output);
        }
        async Task Serve()
        {
            try
            {
                while(listener.IsListening)
                {
                    var context=await listener.GetContextAsync().WaitAsync(ct);using var response=context.Response;
                    using var document=await JsonDocument.ParseAsync(context.Request.InputStream,cancellationToken:ct);var call=document.RootElement.Clone();calls.Enqueue(call);
                    if(context.Request.Headers["Authorization"]=="Bearer "+token && context.Request.Headers[NestCollaborationProtocol.Header]=="1" && context.Request.Url?.AbsolutePath==NestProtocol.AccountUri(relay).AbsolutePath)Interlocked.Increment(ref authenticated);
                    var command=call.GetProperty("collaboration").Deserialize<NestCollaborationCommand>(Wire.Json)!;var now=DateTimeOffset.UtcNow;
                    NestReminder[] result;
                    if(command.Op=="reminder-create")
                    {
                        var input=command.Reminder!;
                        var item=new NestReminder(command.Id,command.Agent,command.Text!,command.JobTag,input.DueAt,input.RepeatSeconds,"active",input.DueAt,null,null,now,now);
                        reminders.TryAdd(command.Id,item);result=[reminders[command.Id]];
                    }
                    else if(command.Op=="reminder-list")result=reminders.Values.Where(value=>value.Agent==command.Agent&&(command.Id==Guid.Empty||value.Id==command.Id)).OrderBy(value=>value.Created).ThenBy(value=>value.Id).Skip((int)Math.Min(command.After,int.MaxValue)).ToArray();
                    else
                    {
                        var prior=reminders[command.Id];string state=command.Op=="reminder-pause"?"paused":command.Op=="reminder-resume"?"active":"canceled";
                        var changed=prior with{State=state,Updated=now};reminders[command.Id]=changed;result=[changed];
                    }
                    int failure=Interlocked.Exchange(ref fault,0);
                    if(failure==1){response.ContentType="application/json";response.ContentLength64=8192;await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"collaboration\":"),ct);response.Abort();continue;}
                    response.ContentType="application/json";
                    if(failure==2){response.StatusCode=503;await JsonSerializer.SerializeAsync(response.OutputStream,new NestReply(Error:remoteSecret),Wire.Json,ct);}
                    else if(failure==6)await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"collaboration\":]"),ct);
                    else
                    {
                        if(failure==3)result=[result[0] with{Agent=Guid.NewGuid()}];
                        if(failure==4)result=[result[0] with{Id=Guid.NewGuid()}];
                        if(failure==5)result=[];
                        long cursor=command.Op=="reminder-list"&&command.After>0?73:0;
                        await JsonSerializer.SerializeAsync(response.OutputStream,new NestReply(Collaboration:new NestCollaborationReply("reminder-client-fixture",Cursor:cursor,Reminders:result)),Wire.Json,ct);
                    }
                }
            }
            catch(HttpListenerException)when(stopping){}
            catch(ObjectDisposedException)when(stopping){}
        }
    }
}
