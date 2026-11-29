using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BetterRemoteDesktop.Client;

internal sealed partial class NestLibrary
{
    internal static async Task TestHumanReplyErrors()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
        string relay = "ws://127.0.0.1:" + ((IPEndPoint)port.LocalEndpoint).Port + "/relay"; port.Stop();
        using var listener = new HttpListener(); listener.Prefixes.Add(new UriBuilder(relay) { Scheme = "http" }.Uri.GetLeftPart(UriPartial.Authority) + "/"); listener.Start();
        HttpStatusCode[] codes = [HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.Conflict, HttpStatusCode.Unauthorized];
        int calls = 0;
        var server = Task.Run(async () =>
        {
            foreach (var code in codes)
            {
                var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
                var command = await JsonSerializer.DeserializeAsync<NestCommand>(context.Request.InputStream, Wire.Json, timeout.Token);
                Check(command?.Op == (calls == 5 ? "message-reply-receipt" : "message-reply"), "transport uses the requested send/lookup operation without a retry");
                calls++;
                context.Response.StatusCode = (int)code; context.Response.ContentType = "application/json";
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(new NestReply(Error: "Fixture rejection"), Wire.Json);
                await context.Response.OutputStream.WriteAsync(json, timeout.Token); context.Response.Close();
            }
        });
        var library = new NestLibrary(Path.Combine(Path.GetTempPath(), "bird-human-client-" + Guid.NewGuid().ToString("N")));
        library.state = new(relay, "human-fixture", new("human-fixture", "synthetic-fixture-token", DateTimeOffset.UtcNow.AddHours(1), false), [], []);
        try
        {
            foreach (var code in codes.Take(4))
            {
                bool rejected = false;
                try { await library.ReplyToMessage(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Explicit human reply", timeout.Token); }
                catch (NestHumanReplyRejectedException) { rejected = true; }
                Check(rejected, "HTTP " + (int)code + " is an explicit send rejection, preserving editable draft semantics");
            }
            bool uncertain = false;
            try { await library.ReplyToMessage(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Explicit human reply", timeout.Token); }
            catch (NestRequestException ex) when (ex.Status == HttpStatusCode.Conflict) { uncertain = true; }
            Check(uncertain, "HTTP409 remains conservative because the UUID may already identify a committed send");
            bool lookupDenied = false;
            try { await library.LookupReplyReceipt(Guid.NewGuid(), timeout.Token); }
            catch (NestRequestException ex) when (ex.Status == HttpStatusCode.Unauthorized) { lookupDenied = true; }
            Check(lookupDenied, "a denied receipt lookup never declares the earlier send rejected");
            await server;
            Check(calls == 6, "send/receipt adapter made exactly one request per explicit action and no automatic retry");
        }
        finally { library.Close(); listener.Stop(); }
        Console.WriteLine("Human reply client rejection/uncertainty checks passed.");
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); }
}
