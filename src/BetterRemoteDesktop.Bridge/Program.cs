using System.Text.Json;
using BetterRemoteDesktop;

if (args.Length is < 2 or > 3 || !Path.IsPathFullyQualified(args[1]))
{
    Console.Error.WriteLine("Usage: brd-mcp MACHINE ABSOLUTE_PAIRING_PATH [NEST_RELAY]");
    return 2;
}

string target = args[0];
string pairingPath = args[1];
string relay = args.Length == 3 ? args[2] : NestProtocol.DefaultRelay;
if (target.Length is < 1 or > 80 || target.Any(char.IsControl) || !ValidRelay(relay))
{
    Console.Error.WriteLine("Supply a valid machine label and an approved HTTPS Nest relay or loopback fixture.");
    return 2;
}

string[] versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
const string StatusTool = "bird_status";
bool initialized = false;
while (await Console.In.ReadLineAsync() is { } line)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    if (line.Length > 65536) { Error(null, -32600, "Request is too large."); continue; }
    JsonDocument document;
    try { document = JsonDocument.Parse(line); }
    catch (JsonException) { Error(null, -32700, "Invalid JSON."); continue; }
    using (document)
    {
        var request = document.RootElement;
        if (request.ValueKind != JsonValueKind.Object) { Error(null, -32600, "Invalid request."); continue; }
        JsonElement? id = request.TryGetProperty("id", out var suppliedId) ? suppliedId : null;
        if (id is null) continue;
        if (id.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
            String(request, "jsonrpc") != "2.0" || String(request, "method") is not { } method)
        { Error(null, -32600, "Invalid request."); continue; }
        request.TryGetProperty("params", out var parameters);
        if (method == "initialize")
        {
            string? requested = String(parameters, "protocolVersion");
            initialized = true;
            Reply(id, new
            {
                protocolVersion = requested is not null && versions.Contains(requested) ? requested : versions[0],
                capabilities = new { tools = new { } },
                serverInfo = new { name = "bird", version = "0.1.0" }
            });
        }
        else if (method == "ping") Reply(id, new { });
        else if (!initialized) Error(id, -32002, "Initialize the BiRD MCP bridge first.");
        else if (method == "tools/list")
        {
            Reply(id, new
            {
                tools = new[] { new
                {
                    name = StatusTool,
                    description = $"Check authenticated, read-only BiRD status for {target} through its configured Nest.",
                    inputSchema = new { type = "object", properties = new { }, additionalProperties = false },
                    annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = true }
                } }
            });
        }
        else if (method == "tools/call")
        {
            if (String(parameters, "name") != StatusTool ||
                (parameters.TryGetProperty("arguments", out var input) &&
                    (input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Any())))
                Error(id, -32602, "Use bird_status with empty arguments.");
            else Reply(id, await CheckStatus());
        }
        else Error(id, -32601, "Method not found.");
    }
}
return 0;

async Task<object> CheckStatus()
{
    try
    {
        if (!File.Exists(pairingPath)) return ToolError("The authorized workstation pairing has not been provided to this computer.");
        var connection = BetterRemoteDesktop.Program.LoadConnection(pairingPath);
        var routes = (connection.Cloud ?? []).Where(endpoint => endpoint is not null && endpoint.Url == relay).ToArray();
        if (routes.Length != 1) return ToolError("The authorized pairing must identify exactly one configured Nest relay.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var remote = await Remote.Open(connection with { Route = "cloud", Cloud = routes }, timeout.Token);
        var status = await remote.Call(new Request("status"), timeout.Token);
        if (remote.RelayUrl != relay) return ToolError("The connection did not use the configured Nest relay.");
        var data = new
        {
            machine = target, authenticated = true, route = "cloud", relay,
            port = new Uri(relay).Port, serviceMode = Boolean(status, "serviceMode"),
            secureDesktop = Boolean(status, "secureDesktop"), fileSharing = Boolean(status, "fileSharing")
        };
        return new { isError = false, structuredContent = data, content = new[] { new { type = "text", text = JsonSerializer.Serialize(data) } } };
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or
        InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException or
        System.Net.WebSockets.WebSocketException or System.Security.Authentication.AuthenticationException)
    {
        return ToolError("BiRD could not authenticate the configured machine through Nest. Check its host check-in and the approved route.");
    }
}

static bool ValidRelay(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
    (uri.Scheme == "wss" && uri.Port == 443 || uri.Scheme == "ws" && uri.IsLoopback) &&
    uri.AbsolutePath == "/relay" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
static string? String(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
    value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
static bool? Boolean(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
    value.TryGetProperty(name, out var item) && item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() : null;
static object ToolError(string text) => new { isError = true, content = new[] { new { type = "text", text } } };
static void Reply(JsonElement? id, object result) => Console.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }));
static void Error(JsonElement? id, int code, string message) =>
    Console.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }));
