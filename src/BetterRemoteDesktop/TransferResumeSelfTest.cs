using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading.Channels;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class TransferResumeSelfTest
{
    internal static async Task Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "brd-resume-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        int passed = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); passed++; }
        void Reject(Action action) { try { action(); } catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException) { passed++; return; } throw new Exception("Invalid resume operation accepted."); }
        try
        {
            var clock = new Clock();
            var store = new TransferResumeStore(Path.Combine(root, "checkpoints"), clock); store.Prepare(false);
            string id = new('A', 64), owner = TransferResumeStore.Owner("test-only-credential");
            var offer = new ClipboardOffer(0, "files", [new("sample", 6)]);
            var state = store.Create(id, owner, "file-put", offer, new string('0', 64), 0);
            Check(store.Append(id, state, 0, [1, 2, 3]) == 3, "First checkpoint");
            using (var partial = store.Payload(id, FileAccess.ReadWrite)) { partial.Position = partial.Length; partial.Write([4, 5]); partial.Flush(true); }
            var restarted = new TransferResumeStore(Path.Combine(root, "checkpoints"), clock);
            var recovered = restarted.Find(id, owner)!;
            using (var partial = restarted.Payload(id)) Check(partial.Length == 3, "Unacknowledged bytes rolled back after restart");
            Check(recovered.Offer.Parts[0].Length == 6 && restarted.Append(id, recovered, 0, [1, 2, 3]) == 3, "Lost acknowledgement replay after store restart");
            Reject(() => restarted.Append(id, recovered, 0, [9, 2, 3]));
            Reject(() => restarted.Append(id, recovered, 4, [4]));
            Reject(() => restarted.Find(id, TransferResumeStore.Owner("different-identity")));
            Reject(() => restarted.Append(id, recovered, 3, [4, 5, 6, 7]));
            clock.Advance(TimeSpan.FromSeconds(9.9));
            Check(restarted.Find(id, owner) is not null, "Checkpoint survives a short outage");
            clock.Advance(TimeSpan.FromSeconds(.1));
            Reject(() => restarted.Find(id, owner));
            Check(!Directory.Exists(restarted.Folder(id)), "Expired checkpoint removed");
            Reject(() => store.Folder("../escape"));
            string largeA = new('B', 64), largeB = new('C', 64);
            var largeOffer = new ClipboardOffer(0, "files", [new("large.bin", FileTransfer.MaximumLength)]);
            store.Create(largeA, owner, "file-put", largeOffer, new string('0', 64), 0);
            store.Create(largeB, owner, "file-put", largeOffer, new string('0', 64), 0);
            bool full = false;
            try { store.Create(new string('D', 64), owner, "file-put", offer, new string('0', 64), 0); }
            catch (IOException) { full = true; }
            Check(full, "Quota reserves complete declared sizes before accepting chunks");
            store.Delete(largeA); store.Delete(largeB);
            Console.WriteLine("PASS checkpoint persistence, replay, ownership, bounds, and expiry");

            await using var fixture = new Fixture(Path.Combine(root, "host"));
            await fixture.Start();
            byte[] content = new byte[3 * 1024 * 1024 + 17]; RandomNumberGenerator.Fill(content);
            string source = Path.Combine(root, "roundtrip.bin"); await File.WriteAllBytesAsync(source, content);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using var remote = await fixture.Connect(deadline.Token);
            await remote.Call(new(ViewerRegistry.Register, Text: "Fixture agent", ClientKind: "codex", ClientVersion: "fixture-agent-build", InteractionPlatform: "android"), deadline.Token);
            Console.WriteLine("PASS in-memory TLS authentication");
            bool interruptedUpload = false;
            await remote.UploadFile(source, new Progress(n =>
            {
                if (!interruptedUpload && n >= TransferResumeStore.ChunkSize)
                { interruptedUpload = true; fixture.Interrupt(TimeSpan.FromSeconds(1)); }
            }), deadline.Token);
            Check(interruptedUpload && File.ReadAllBytes(Path.Combine(root, "host", "Transfers", "roundtrip.bin")).SequenceEqual(content), "Upload resumes after host object restart with matching bytes");
            Check(fixture.Registrations.Count >= 2 && fixture.Registrations.All(r => r.ClientVersion == "fixture-agent-build" && r.InteractionPlatform == "android"),
                "transfer reconnect retains original agent build and platform");
            Console.WriteLine("PASS interrupted upload");
            string output = Path.Combine(root, "download.bin");
            await using var downloadRemote = await fixture.Connect(deadline.Token);
            bool interruptedDownload = false;
            await downloadRemote.DownloadFile("roundtrip.bin", output, new Progress(n =>
            {
                if (!interruptedDownload && n >= TransferResumeStore.ChunkSize)
                { interruptedDownload = true; fixture.Interrupt(TimeSpan.FromSeconds(1)); }
            }), deadline.Token);
            Check(interruptedDownload && File.ReadAllBytes(output).SequenceEqual(content), "Download resumes after host object restart with matching bytes");
            Console.WriteLine("PASS interrupted download");
            string failed = Path.Combine(root, "expired.bin"); await File.WriteAllBytesAsync(failed, content);
            await using var expiredRemote = await fixture.Connect(deadline.Token);
            bool cut = false, expired = false;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await expiredRemote.UploadFile(failed, new Progress(n => { if (!cut) { cut = true; fixture.Interrupt(TimeSpan.FromSeconds(12)); } }), deadline.Token);
            }
            catch (IOException ex) when (ex.Message.Contains("10-second", StringComparison.Ordinal)) { expired = true; }
            Check(expired && elapsed.Elapsed >= TimeSpan.FromSeconds(9) && elapsed.Elapsed < TimeSpan.FromSeconds(12), "Reconnect stops at the ten-second deadline");
            Check(!File.Exists(Path.Combine(root, "host", "Transfers", "expired.bin")), "Expired transfer never published");
            Console.WriteLine($"Transfer resume tests passed: {passed}. Includes authenticated TLS upload/download interruption, checkpoint restart, replay, expiry, and byte integrity.");
        }
        finally
        {
            // Only this unique, test-created directory is removed.
            Directory.Delete(root, true);
        }
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan elapsed) => now += elapsed;
    }
    private sealed class Progress(Action<long> report) : IProgress<long> { public void Report(long value) => report(value); }
    private sealed class Duplex(Channel<byte[]> incoming, Channel<byte[]> outgoing) : Stream
    {
        private byte[] pending = [];
        private int position;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (position == pending.Length)
            {
                try { pending = await incoming.Reader.ReadAsync(ct); position = 0; }
                catch (ChannelClosedException) { return 0; }
            }
            int count = Math.Min(buffer.Length, pending.Length - position);
            pending.AsMemory(position, count).CopyTo(buffer); position += count; return count;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            try { await outgoing.Writer.WriteAsync(buffer.ToArray(), ct); }
            catch (ChannelClosedException ex) { throw new IOException("Test connection interrupted.", ex); }
        }
        protected override void Dispose(bool disposing) { incoming.Writer.TryComplete(); outgoing.Writer.TryComplete(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
    // Uses the production authenticated protocol and file handlers, without a desktop or input loop.
    private sealed class Fixture(string root) : IAsyncDisposable
    {
        
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentBag<Stream> clients = [];
        private readonly ConcurrentBag<Task> handlers = [];
        internal readonly ConcurrentQueue<Request> Registrations = [];

        private X509Certificate2? certificate;
        private Host? host;
        private DateTimeOffset offline;
        internal Connection Connection { get; private set; } = null!;
        internal async Task<Remote> Connect(CancellationToken ct)
        {
            if (DateTimeOffset.UtcNow < offline) throw new IOException("Test host is restarting.");
            var toServer = Channel.CreateUnbounded<byte[]>();
            var toClient = Channel.CreateUnbounded<byte[]>();
            var pipe = new Duplex(toClient, toServer);
            var server = new Duplex(toServer, toClient);
            clients.Add(server); handlers.Add(Task.Run(() => Serve(server)));
            try
            {
                var remote = await Remote.OpenTransport(Connection, ct, null, pipe);
                remote.ResumeConnector = Connect;
                return remote;
            }
            catch { pipe.Dispose(); throw; }
        }
        internal Task Start()
        {
            int port = 47990;
            var identity = Identity.Create(root, port);
            FileTransfer.PrepareFolder(Path.Combine(root, "Transfers"));
            certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(root, "host.pfx"), identity.Password, X509KeyStorageFlags.UserKeySet);
            Connection = new("127.0.0.1", port, identity.Fingerprint, identity.Token);
            host = new(root, IPAddress.Loopback, false, false, false, true);
            return Task.CompletedTask;
        }
        internal void Interrupt(TimeSpan duration)
        {
            offline = DateTimeOffset.UtcNow + duration;
            foreach (var client in clients) client.Dispose();
            host = new(root, IPAddress.Loopback, false, false, false, true);
        }
        private async Task Serve(Stream tcp)
        {
            try
            {
                using (tcp)
                using (var ssl = new SslStream(tcp))
                {
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, stop.Token);

                    var auth = await Wire.Read<Request>(ssl, 4096, stop.Token);
                    if (auth.Op != "auth" || !Wire.SecretEquals(auth.Token, Connection.Token)) throw new AuthenticationException();
                    await Wire.Write(ssl, new Reply(true, Data: new { protocol = 1, transferResume = true, cliActivity = true }), stop.Token);
                    while (!stop.IsCancellationRequested)
                    {
                        var request = await Wire.Read<Request>(ssl, 512 * 1024, stop.Token);
                        if (request.Op == ViewerRegistry.Register)
                        { Registrations.Enqueue(request); await Wire.Write(ssl, new Reply(true, Data: new { }), stop.Token); continue; }
                        await host!.ServeResume(ssl, request, TransferResumeStore.Owner(auth.Token!), new ControlLease.Session(), 0, stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or ObjectDisposedException) { }
        }
        public async ValueTask DisposeAsync()
        {
            stop.Cancel(); foreach (var client in clients) client.Dispose();

            await Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds(5)); certificate?.Dispose(); stop.Dispose();
        }
    }
}
