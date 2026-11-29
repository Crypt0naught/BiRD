using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

try
{
    if (args.Length != 2) throw new ArgumentException("Supply the dotnet executable and BiRD DLL or executable.");
    var json = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    var utf8 = new UTF8Encoding(false, true);
    string[] ids = ["ascii", "caf\u00e9-\u2014-\u65e5\u672c\u8a9e-\U0001f426", "escaped-\"-\\-\u00e9"];
    int checks = 0;
    foreach (bool fragmented in new[] { false, true })
    {
        var start = new ProcessStartInfo(Path.GetExtension(args[1]).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? args[1] : args[0])
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
        };
        if (!Path.GetExtension(args[1]).Equals(".exe", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(args[1]);
        start.ArgumentList.Add("mcp");
        using var child = new Process { StartInfo = start };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        bool started = false;
        try
        {
            if (!(started = child.Start())) throw new Exception("Could not start the private MCP fixture.");
            var output = child.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = child.StandardError.ReadToEndAsync(deadline.Token);
            for (int i = 0; i < ids.Length; i++)
            {
                var payload = utf8.GetBytes(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ids[i], method = i == 0 ? "initialize" : "ping", @params = new { } }, json) + "\r\n");
                if (i > 0 && !payload.Any(b => b >= 128)) throw new Exception("Fixture must contain raw UTF-8, not only JSON escapes.");
                if (fragmented)
                    foreach (byte b in payload) await child.StandardInput.BaseStream.WriteAsync(new[] { b }, deadline.Token);
                else await child.StandardInput.BaseStream.WriteAsync(payload, deadline.Token);
                await child.StandardInput.BaseStream.FlushAsync(deadline.Token);
            }
            child.StandardInput.Close();
            await child.WaitForExitAsync(deadline.Token);
            string stderr = await error;
            var lines = (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (child.ExitCode != 0 || stderr.Length != 0 || lines.Length != ids.Length) throw new Exception("MCP fixture failed or produced non-protocol output.");
            for (int i = 0; i < ids.Length; i++)
            {
                using var reply = JsonDocument.Parse(lines[i]);
                if (reply.RootElement.GetProperty("id").GetString() != ids[i] || !reply.RootElement.TryGetProperty("result", out _))
                    throw new Exception("MCP corrupted a raw UTF-8 request ID.");
                checks++;
                Console.WriteLine($"PASS {(fragmented ? "byte-fragmented" : "whole-line")} UTF-8 case {i + 1}");
            }
        }
        finally
        {
            if (started && !child.HasExited) { child.Kill();await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        }
    }
    Console.WriteLine($"MCP UTF-8 checks passed: {checks}. Redirected initialize/ping only; no Nest login, network, observer, desktop or input.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
