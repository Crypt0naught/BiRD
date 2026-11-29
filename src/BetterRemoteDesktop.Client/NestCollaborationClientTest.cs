using System.Security.Cryptography;

namespace BetterRemoteDesktop.Client;

internal static class NestCollaborationClientTest
{
    internal static async Task Run(string relay, string alice, string bob, Guid a, Guid b, string root)
    {
        if (!new Uri(relay).IsLoopback) throw new ArgumentException("This fixture only connects to loopback.");
        var library = new NestLibrary(Path.Combine(root, "client-account-fixture"));
        const string password = "synthetic-collaboration-password";
        try
        {
            await library.SignIn(relay, alice, password, false, default);
            var call = library.CollaborationForCurrentAccount();
            Guid message = Guid.NewGuid(), artifact = Guid.NewGuid();
            var command = new NestCollaborationCommand("send", a, b, message, Text: "Client panel retry fixture");
            await call(command, default); await call(command, default);
            Check((await call(new("conversation", a, b), default)).Messages!.Count(m => m.Id == message) == 1, "panel retry has one message and shared receipt");
            string source = Path.Combine(root, "panel-source.bin"), output = Path.Combine(root, "panel-received.bin");
            byte[] bytes = RandomNumberGenerator.GetBytes(NestCollaborationProtocol.ChunkBytes * 2 + 7);
            await File.WriteAllBytesAsync(source, bytes);
            bool interrupted = false;
            async Task<NestCollaborationReply> DropReply(NestCollaborationCommand c, CancellationToken ct)
            {
                var reply = await call(c, ct);
                if (c.Op == "artifact-write" && !interrupted) { interrupted = true; throw new IOException("Fixture dropped upload acknowledgement."); }
                return reply;
            }
            try { await NestArtifactTransfer.Upload(DropReply, a, b, artifact, source, null, default); throw new Exception("Expected interrupted upload."); }
            catch (IOException) { }
            var partial = (await call(new("artifact-status", a, Id: artifact), default)).Artifacts![0];
            Check(interrupted && partial.Uploaded > 0 && partial.Uploaded < bytes.Length, "interrupted panel upload retains a bounded resume cursor");
            await NestArtifactTransfer.Upload(call, a, b, artifact, source, null, default);
            await NestArtifactTransfer.Upload(call, a, b, artifact, source, null, default);
            Check((await call(new("conversation", a, b), default)).Messages!.Count(m => m.Id == artifact) == 1,
                "file delivery queues exactly one recipient notice across upload retries");
            await NestArtifactTransfer.Download(call, a, artifact, output, null, default);
            Check(File.ReadAllBytes(output).SequenceEqual(bytes), "panel transfer header supports multi-chunk files and exact hash");
            try { await NestArtifactTransfer.Download(call, a, artifact, output, null, default); throw new Exception("Expected no-overwrite rejection."); }
            catch (IOException) { Check(File.ReadAllBytes(output).SequenceEqual(bytes), "existing download is preserved"); }
            string corrupt = Path.Combine(root, "panel-corrupt.bin");
            async Task<NestCollaborationReply> Tamper(NestCollaborationCommand c, CancellationToken ct)
            {
                var reply = await call(c, ct);
                if (reply.Data is { Length: > 0 } data) data[0] ^= 1;
                return reply;
            }
            try { await NestArtifactTransfer.Download(Tamper, a, artifact, corrupt, null, default); throw new Exception("Expected hash rejection."); }
            catch (IOException) { Check(!File.Exists(corrupt) && !Directory.EnumerateFiles(root, "panel-corrupt.bin.*.partial").Any(), "corrupt download leaves no output or partial file"); }
            await library.SignIn(relay, bob, password, false, default);
            try { await call(new("directory"), default); throw new Exception("Old panel followed account switch."); }
            catch (InvalidOperationException) { Check(true, "panel operations remain pinned to the account that opened them"); }
            var receiver = library.CollaborationForCurrentAccount();
            try { await receiver(new("conversation", a, b), default); throw new Exception("Spoofed sender accepted."); }
            catch (NestRequestException ex) { Check(ex.Status == System.Net.HttpStatusCode.Forbidden, "different user cannot use the old sender identity"); }
            string received = Path.Combine(root, "panel-recipient.bin");
            await NestArtifactTransfer.Download(receiver, b, artifact, received, null, default);
            Check(File.ReadAllBytes(received).SequenceEqual(bytes), "recipient user downloads verified file through the panel client");
            await library.SignOut(default);
            try { await receiver(new("directory"), default); throw new Exception("Signed-out panel accepted."); }
            catch (InvalidOperationException) { Check(true, "sign-out stops panel access"); }
        }
        finally { library.Close(); }
    }
    static void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); }
}
