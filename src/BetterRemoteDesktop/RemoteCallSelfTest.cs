using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace BetterRemoteDesktop;

internal static class RemoteCallSelfTest
{
    internal static async Task Run()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        string root = Path.Combine(Path.GetTempPath(), "bird-rpc-test-" + Guid.NewGuid().ToString("N"));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var identity = Identity.Create(root, port);
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(root, "host.pfx"), identity.Password, X509KeyStorageFlags.UserKeySet);
        var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
        try
        {
            foreach (string operation in new[] { "status", "key" })
            {
                var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var lateReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int operations = 0, claims = 0;
                var server = Task.Run(async () =>
                {
                    using var client = await listener.AcceptTcpClientAsync(ct);
                    using var ssl = new SslStream(client.GetStream(), false);
                    try
                    {
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct);
                        var auth = await Wire.Read<Request>(ssl, Wire.MaxReply, ct);
                        AgentSelfTest.Check(auth.Op == "auth" && auth.Token == identity.Token, "local delayed-RPC fixture authenticates its own pairing");
                        await Wire.Write(ssl, new Reply(true, null, new { }), ct);
                        var request = await Wire.Read<Request>(ssl, Wire.MaxReply, ct);
                        if (request.Op == operation) Interlocked.Increment(ref operations);
                        if (request.Op == ControlLease.Claim) Interlocked.Increment(ref claims);
                        received.TrySetResult();
                        await release.Task.WaitAsync(ct);
                        try { await Wire.Write(ssl, new Reply(true, null, new { originalReply = operation }), ct); }
                        finally { lateReply.TrySetResult(); }
                        // An unsafe client may explicitly send another status after cancellation.
                        var next = await Wire.Read<Request>(ssl, Wire.MaxReply, ct);
                        if (next.Op == operation) Interlocked.Increment(ref operations);
                        if (next.Op == ControlLease.Claim) Interlocked.Increment(ref claims);
                        await Wire.Write(ssl, new Reply(true, null, new { currentReply = next.Op }), ct);
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { lateReply.TrySetResult(); }
                }, ct);
                await using var remote = await Remote.Open(connection, ct);
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pending = remote.Call(new Request(operation, Text: operation == "key" ? "Return" : ""), cancel.Token);
                await received.Task.WaitAsync(ct);
                cancel.Cancel();
                bool cancelled = false;
                try { await pending; } catch (OperationCanceledException) { cancelled = true; }
                AgentSelfTest.Check(cancelled, "cancellation interrupts the in-flight " + operation + " response");
                release.TrySetResult();
                await lateReply.Task.WaitAsync(ct);
                bool closed = false;
                try { await remote.Call(new Request("status"), ct); }
                catch (IOException) { closed = true; }
                AgentSelfTest.Check(closed, "cancelled " + operation + " closes its uncorrelated socket before a late reply can become status");
                await remote.DisposeAsync();
                await server;
                AgentSelfTest.Check(operations == 1 && claims == 0,
                    "uncertain " + operation + " is never replayed or followed by a control claim");
            }
            var rejectionServer = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                using var ssl = new SslStream(client.GetStream(), false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct);
                await Wire.Read<Request>(ssl, Wire.MaxReply, ct);
                await Wire.Write(ssl, new Reply(true, null, new { }), ct);
                await Wire.Read<Request>(ssl, Wire.MaxReply, ct);
                await Wire.Write(ssl, new Reply(false, "Fixture permission rejected", null), ct);
                var status = await Wire.Read<Request>(ssl, Wire.MaxReply, ct);
                await Wire.Write(ssl, new Reply(true, null, new { healthy = status.Op == "status" }), ct);
            }, ct);
            await using var healthy = await Remote.Open(connection, ct);
            using var beforeWrite = new CancellationTokenSource();
            beforeWrite.Cancel();
            bool preCancelled = false;
            try { await healthy.Call(new Request("must-not-send"), beforeWrite.Token); }
            catch (OperationCanceledException) { preCancelled = true; }
            AgentSelfTest.Check(preCancelled, "a request cancelled before entry sends no bytes and keeps the connection usable");
            bool refused = false;
            try { await healthy.Call(new Request("denied"), ct); }
            catch (InvalidOperationException) { refused = true; }
            AgentSelfTest.Check(refused && (await healthy.Call(new Request("status"), ct)).GetProperty("healthy").GetBoolean(),
                "a complete Host rejection preserves framing and the healthy observer connection");
            await rejectionServer;
        }
        finally
        {
            listener.Stop();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
