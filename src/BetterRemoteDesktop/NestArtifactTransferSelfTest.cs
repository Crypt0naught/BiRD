using System.Security.Cryptography;

namespace BetterRemoteDesktop;

internal static class NestArtifactTransferSelfTest
{
    internal static async Task Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-pinned-transfer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        int checks = 0;
        try
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(NestCollaborationProtocol.ChunkBytes * 2 + 13);
            string source = Path.Combine(root, "source.bin"); await File.WriteAllBytesAsync(source, bytes);
            string hash = Hash(bytes);
            Fake fresh = new();
            await Reject(() => Upload(fresh, bytes.Length + 1, hash), "length pin mismatch rejects before any RPC");
            await Reject(() => Upload(fresh, bytes.Length, new string('0', 64)), "hash pin mismatch rejects before any RPC");
            Check(fresh.Calls.Count == 0, "local pin mismatch has zero remote effects");
            await Reject(() => Upload(fresh, -1, hash), "negative length pin rejected");
            await Reject(() => Upload(fresh, NestCollaborationProtocol.MaxArtifactBytes + 1, hash), "oversized pin rejected");
            await Reject(() => Upload(fresh, bytes.Length, "bad-hash"), "malformed hash pin rejected");
            Check(fresh.Calls.Count == 0, "invalid static pins have zero RPCs");
            await Reject(() => NestArtifactTransfer.UploadPinned((_, _) => Task.FromResult<NestCollaborationReply>(null!), fresh.Agent, fresh.Recipient, fresh.Id, source, bytes.Length, hash, null, null, default), "null RPC reply rejected as a transfer error");

            var happy = new Fake();
            var uploaded = await Upload(happy, bytes.Length, hash.ToLowerInvariant(), "bird-files");
            Check(uploaded.Complete && happy.Payload.SequenceEqual(bytes) && happy.Notice?.Id == happy.Id, "pinned multi-chunk upload verifies bytes and queues same-ID notice");
            Check(happy.Calls.All(c => c.JobTag == "BIRD-FILES"), "explicit job scope canonicalized on every upload RPC including notice");
            Check(happy.Calls.Count(c => c.Op == "send") == 1 && happy.Calls.Count(c => c.Op == "artifact-finish") == 1, "single successful invocation sends exactly one finish and notice");
            string output = Path.Combine(root, "download.bin");
            await Download(happy, output, bytes.Length, hash, "BIRD-FILES");
            Check(File.ReadAllBytes(output).SequenceEqual(bytes), "pinned download publishes verified bytes");
            int callsBefore = happy.Calls.Count;
            await Reject(() => Download(happy, output, bytes.Length, hash, "BIRD-FILES"), "existing output is never overwritten");
            Check(happy.Calls.Count == callsBefore && File.ReadAllBytes(output).SequenceEqual(bytes), "no-overwrite fails before RPC and preserves output");
            var unrelated = happy.Artifact! with { Sender = Guid.NewGuid(), Recipient = Guid.NewGuid() };
            await RejectStatus(unrelated, bytes.Length, hash, "BIRD-FILES", "nonparticipant cannot download artifact");
            await RejectStatus(happy.Artifact! with { Id = Guid.NewGuid() }, bytes.Length, hash, "BIRD-FILES", "status swapped artifact ID rejected");
            await RejectStatus(happy.Artifact! with { JobTag = "BIRD-OTHER" }, bytes.Length, hash, "BIRD-FILES", "status swapped scope rejected");
            await RejectStatus(happy.Artifact!, bytes.Length, hash, null, "unscoped pin rejects scoped artifact");
            await RejectStatus(happy.Artifact!, bytes.Length + 1, hash, "BIRD-FILES", "download caller length pin enforced before writing");
            await RejectStatus(happy.Artifact!, bytes.Length, new string('0', 64), "BIRD-FILES", "download caller hash pin enforced before writing");
            await RejectStatus(happy.Artifact! with { Uploaded = bytes.Length - 1 }, bytes.Length, hash, "BIRD-FILES", "complete status requires full uploaded cursor");
            await RejectStatus(happy.Artifact! with { Complete = false }, bytes.Length, hash, "BIRD-FILES", "unfinished artifact cannot publish output");

            var variants = new (string Name, Func<NestAgentArtifact, NestAgentArtifact> Change)[]
            {
                ("ID", a => a with { Id = Guid.NewGuid() }),
                ("sender", a => a with { Sender = Guid.NewGuid() }),
                ("recipient", a => a with { Recipient = Guid.NewGuid() }),
                ("filename", a => a with { Name = "swapped.bin" }),
                ("length", a => a with { Length = a.Length + 1 }),
                ("digest", a => a with { Sha256 = new string('0', 64) }),
                ("scope", a => a with { JobTag = "BIRD-OTHER" }),
                ("oversized cursor", a => a with { Uploaded = a.Length + 1 }),
                ("negative cursor", a => a with { Uploaded = -1 }),
                ("unsafe filename", a => a with { Name = "../secret.bin" })
            };
            foreach (string op in new[] { "artifact-begin", "artifact-write", "artifact-finish" })
                foreach (var variant in variants)
                {
                    var f = new Fake();
                    f.Transform = (c, r) => c.Op == op ? r with { Artifacts = [variant.Change(r.Artifacts![0])] } : r;
                    await Reject(() => Upload(f, bytes.Length, hash), op + " validates " + variant.Name);
                    Check(f.Calls.Last().Op == op, "invalid " + op + " metadata stops without replay or notice");
                }
            foreach (string op in new[] { "artifact-write", "artifact-finish" })
            {
                var f = new Fake { Transform = (c, r) => c.Op == op ? r with { NestId = "different-nest" } : r };
                await Reject(() => Upload(f, bytes.Length, hash), op + " cannot switch Nest identity");
            }
            foreach (var envelope in new NestAgentArtifact[]?[] { null, [], [happy.Artifact!, happy.Artifact!] })
            {
                var f = new Fake { Transform = (c, r) => c.Op == "artifact-begin" ? r with { Artifacts = envelope } : r };
                await Reject(() => Upload(f, bytes.Length, hash), "invalid metadata envelope rejected");
            }
            var wrongCursor = new Fake { Transform = (c, r) => c.Op == "artifact-write" ? r with { Artifacts = [r.Artifacts![0] with { Uploaded = c.Offset }] } : r };
            await Reject(() => Upload(wrongCursor, bytes.Length, hash), "acknowledgement must advance by exactly the sent bytes");
            var earlyComplete = new Fake { Transform = (c, r) => c.Op == "artifact-write" ? r with { Artifacts = [r.Artifacts![0] with { Complete = true }] } : r };
            await Reject(() => Upload(earlyComplete, bytes.Length, hash), "write acknowledgement cannot claim unrequested completion");

            foreach (string lost in new[] { "artifact-write", "artifact-finish", "send" })
            {
                var f = new Fake { DropAfterApply = lost };
                await Reject(() => Upload(f, bytes.Length, hash), "lost " + lost + " reply exits without automatic replay");
                Check(f.Calls.Last().Op == lost && f.Calls.Count(c => c.Op == lost) == 1, "lost " + lost + " makes no subsequent RPC");
                long cursor = f.Artifact!.Uploaded;
                int before = f.Calls.Count;
                var resumed = await Upload(f, bytes.Length, hash);
                var newCalls = f.Calls.Skip(before).ToArray();
                Check(resumed.Complete && f.Payload.SequenceEqual(bytes) && newCalls[0].Op == "artifact-begin" &&
                    (cursor < bytes.Length ? newCalls.First(c => c.Op == "artifact-write").Offset == cursor : newCalls.All(c => c.Op != "artifact-write")),
                    "explicit same-pin retry resumes " + lost + " from validated durable cursor");
                Check(f.Notice is not null && f.Notice.Id == f.Id, "explicit recovery retains one durable notice identity");
            }
            var badNotice = new Fake { Transform = (c, r) => c.Op == "send" ? r with { Messages = [r.Messages![0] with { Recipient = Guid.NewGuid() }] } : r };
            await Reject(() => Upload(badNotice, bytes.Length, hash), "notice reply must match explicit recipient");
            Check(badNotice.Artifact!.Complete && badNotice.Calls.Last().Op == "send", "notice rejection preserves completed artifact without retry");

            bool writeDenied = false;
            var locked = new Fake { Transform = (c, r) =>
            {
                if (c.Op == "artifact-begin")
                    try { using var writer = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
                    catch (IOException) { writeDenied = true; }
                return r;
            } };
            await Upload(locked, bytes.Length, hash);
            Check(writeDenied && Hash(await File.ReadAllBytesAsync(source)) == hash, "source remains write-locked from initial hash through final notice");

            foreach (var variant in variants.Where(v => v.Name != "negative cursor" && v.Name != "oversized cursor"))
                await RejectRead((c, r) => r with { Artifacts = [variant.Change(r.Artifacts![0])] }, "every read validates " + variant.Name);
            await RejectRead((c, r) => r with { NestId = "different-nest" }, "read cannot switch Nest identity");
            await RejectRead((c, r) => r with { Artifacts = [r.Artifacts![0] with { Expires = r.Artifacts[0].Expires.AddMinutes(1) }] }, "read cannot substitute artifact expiration");
            await RejectRead((c, r) => r with { Data = r.Data![..^1] }, "truncated chunk rejected");
            await RejectRead((c, r) => r with { Data = new byte[NestCollaborationProtocol.ChunkBytes + 1] }, "oversized chunk rejected");
            await RejectRead((c, r) => r with { Data = [] }, "empty premature chunk rejected");
            await RejectRead((c, r) => { r.Data![0] ^= 1; return r; }, "actual bytes must pass final SHA-256");
            var lostRead = CompleteFake(); lostRead.DropAfterApply = "artifact-read";
            string lostReadOutput = Path.Combine(root, "lost-read.bin");
            await Reject(() => Download(lostRead, lostReadOutput, bytes.Length, hash), "lost read reply stops without automatic replay");
            Check(Clean(lostReadOutput) && lostRead.Calls.Count(c => c.Op == "artifact-read") == 1, "lost read leaves no partial or published output");

            var cancelled = CompleteFake();
            using (var cts = new CancellationTokenSource())
            {
                string target = Path.Combine(root, "cancelled.bin");
                var progress = new InlineProgress(value => { if (value > 0) cts.Cancel(); });
                try { await NestArtifactTransfer.DownloadPinned(cancelled.Call, cancelled.Agent, cancelled.Id, target, bytes.Length, hash, null, progress, cts.Token); throw new Exception("Expected cancellation."); }
                catch (OperationCanceledException) { Check(Clean(target), "cancellation removes partial output after a written chunk"); }
            }
            var racing = CompleteFake();
            string raced = Path.Combine(root, "raced.bin");
            racing.Transform = (c, r) => { if (c.Op == "artifact-read" && c.Offset + r.Data!.Length == bytes.Length) File.WriteAllText(raced, "other owner"); return r; };
            await Reject(() => Download(racing, raced, bytes.Length, hash), "concurrent destination creation prevents publication");
            Check(File.ReadAllText(raced) == "other owner" && !Directory.EnumerateFiles(root, "raced.bin.*.partial").Any(), "atomic no-clobber preserves competing output and cleans partial");

            var publisher = CompleteFake();
            string published = Path.Combine(root, "publisher.bin");
            bool publicationCalled = false;
            await NestArtifactTransfer.DownloadPinned(publisher.Call, publisher.Agent, publisher.Id, published, bytes.Length, hash, null, null, default,
                (temporary, destination) =>
                {
                    publicationCalled = true;
                    Check(destination == published && Path.GetDirectoryName(temporary) == root && Hash(File.ReadAllBytes(temporary)) == hash,
                        "trusted publication callback receives fully verified bytes in the selected output directory");
                    File.Move(temporary, destination, overwrite: false);
                });
            Check(publicationCalled && File.ReadAllBytes(published).SequenceEqual(bytes), "pinned download supports an explicit trusted publisher without changing legacy publication");
            string publishRace = Path.Combine(root, "publisher-race.bin");
            await Reject(() => NestArtifactTransfer.DownloadPinned(publisher.Call, publisher.Agent, publisher.Id, publishRace, bytes.Length, hash, null, null, default,
                (temporary, destination) =>
                {
                    File.WriteAllText(destination, "competing publisher output");
                    File.Move(temporary, destination, overwrite: false);
                }), "publisher failure is surfaced without automatic download replay");
            Check(File.ReadAllText(publishRace) == "competing publisher output" && !Directory.EnumerateFiles(root, "publisher-race.bin.*.partial").Any(),
                "publication callback no-clobber failure preserves the competitor and cleans the verified temporary file");

            string empty = Path.Combine(root, "empty.bin"); await File.WriteAllBytesAsync(empty, []);
            var zero = new Fake();
            await NestArtifactTransfer.UploadPinned(zero.Call, zero.Agent, zero.Recipient, zero.Id, empty, 0, Hash([]), null, null, default);
            string zeroOut = Path.Combine(root, "zero-out.bin");
            await NestArtifactTransfer.DownloadPinned(zero.Call, zero.Agent, zero.Id, zeroOut, 0, Hash([]), null, null, default);
            Check(new FileInfo(zeroOut).Length == 0 && zero.Calls.All(c => c.Op is not ("artifact-read" or "artifact-write")), "empty file verifies and publishes without data chunks");

            string maximum = Path.Combine(root, "maximum.bin");
            using (var sparse = new FileStream(maximum, FileMode.CreateNew, FileAccess.Write)) sparse.SetLength(NestCollaborationProtocol.MaxArtifactBytes);
            string maximumHash; using (var file = File.OpenRead(maximum)) maximumHash = Convert.ToHexString(SHA256.HashData(file));
            var max = new Fake(); max.Artifact = new(max.Id, max.Agent, max.Recipient, Path.GetFileName(maximum), NestCollaborationProtocol.MaxArtifactBytes, maximumHash, NestCollaborationProtocol.MaxArtifactBytes, true, max.Expires);
            Check((await NestArtifactTransfer.UploadPinned(max.Call, max.Agent, max.Recipient, max.Id, maximum, NestCollaborationProtocol.MaxArtifactBytes, maximumHash, null, null, default)).Complete, "exact 64 MiB source bound accepted with matching completed resume");
            using (var sparse = new FileStream(maximum, FileMode.Open, FileAccess.Write)) sparse.SetLength(NestCollaborationProtocol.MaxArtifactBytes + 1);
            var oversized = new Fake();
            await Reject(() => NestArtifactTransfer.Upload(oversized.Call, oversized.Agent, oversized.Recipient, oversized.Id, maximum, null, default), "legacy upload enforces actual 64 MiB maximum");
            Check(oversized.Calls.Count == 0, "oversized actual file rejected before first RPC");
            var legacy = new Fake();
            Task<NestCollaborationReply> Scoped(NestCollaborationCommand c, CancellationToken ct) => legacy.Call(c with { JobTag = "BIRD-LEGACY" }, ct);
            await NestArtifactTransfer.Upload(Scoped, legacy.Agent, legacy.Recipient, legacy.Id, source, null, default);
            string legacyOut = Path.Combine(root, "legacy.bin"); await NestArtifactTransfer.Download(Scoped, legacy.Recipient, legacy.Id, legacyOut, null, default);
            Check(File.ReadAllBytes(legacyOut).SequenceEqual(bytes), "legacy scoped callers retain compatible signatures and verified roundtrip");
            Console.WriteLine($"Nest pinned artifact transfer self-test passed ({checks} checks).");

            Task<NestAgentArtifact> Upload(Fake f, long length, string digest, string? job = null) => NestArtifactTransfer.UploadPinned(f.Call, f.Agent, f.Recipient, f.Id, source, length, digest, job, null, default);
            Task<NestAgentArtifact> Download(Fake f, string target, long length, string digest, string? job = null) => NestArtifactTransfer.DownloadPinned(f.Call, f.Agent, f.Id, target, length, digest, job, null, default);
            Fake CompleteFake()
            {
                var f = new Fake { Payload = bytes.ToArray() };
                f.Artifact = new(f.Id, f.Agent, f.Recipient, "source.bin", bytes.Length, hash, bytes.Length, true, f.Expires);
                return f;
            }
            async Task RejectStatus(NestAgentArtifact metadata, long length, string digest, string? job, string label)
            {
                var f = new Fake { Artifact = metadata, Payload = bytes.ToArray(), Agent = happy.Agent, Id = happy.Id };
                string target = Path.Combine(root, Guid.NewGuid().ToString("N") + ".bin");
                await Reject(() => Download(f, target, length, digest, job), label);
                Check(Clean(target) && f.Calls.Count == 1, "invalid status creates no partial and sends no read");
            }
            async Task RejectRead(Func<NestCollaborationCommand, NestCollaborationReply, NestCollaborationReply> mutate, string label)
            {
                var f = CompleteFake(); f.Transform = (c, r) => c.Op == "artifact-read" ? mutate(c, r) : r;
                string target = Path.Combine(root, Guid.NewGuid().ToString("N") + ".bin");
                await Reject(() => Download(f, target, bytes.Length, hash), label);
                Check(Clean(target), "invalid downloaded data/metadata leaves no output or partial");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
        async Task Reject(Func<Task> action, string label)
        {
            try { await action(); throw new Exception("Expected rejection: " + label); }
            catch (Exception ex) when (ex is IOException or ArgumentException) { Check(true, label); }
        }
        bool Clean(string target) => !File.Exists(target) && !Directory.EnumerateFiles(root, Path.GetFileName(target) + ".*.partial").Any();
        void Check(bool condition, string label) { if (!condition) throw new Exception("Pinned artifact test failed: " + label); checks++; Console.WriteLine("PASS " + label); }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private sealed class InlineProgress(Action<long> report) : IProgress<long> { public void Report(long value) => report(value); }
    private sealed class Fake
    {
        internal Guid Agent = Guid.NewGuid(), Recipient = Guid.NewGuid(), Id = Guid.NewGuid();
        internal DateTimeOffset Expires = DateTimeOffset.UtcNow.AddDays(1);
        internal NestAgentArtifact? Artifact;
        internal NestAgentMessage? Notice;
        internal byte[] Payload = [];
        internal List<NestCollaborationCommand> Calls = [];
        internal string? DropAfterApply;
        internal Func<NestCollaborationCommand, NestCollaborationReply, NestCollaborationReply>? Transform;
        internal Task<NestCollaborationReply> Call(NestCollaborationCommand c, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested(); Calls.Add(c);
            NestCollaborationReply reply;
            switch (c.Op)
            {
                case "artifact-begin":
                    Artifact ??= new(c.Id, c.Agent, c.Recipient, c.FileName!, c.Length, c.Sha256!, 0, false, Expires, c.JobTag);
                    reply = new("fixture", Artifacts: [Artifact]); break;
                case "artifact-write":
                    if (c.Offset != Payload.Length || Artifact!.Complete) throw new IOException("Fixture invalid cursor.");
                    Payload = Payload.Concat(c.Data!).ToArray(); Artifact = Artifact with { Uploaded = Payload.Length };
                    reply = new("fixture", Artifacts: [Artifact]); break;
                case "artifact-finish":
                    if (Payload.Length != Artifact!.Length || Hash(Payload) != Artifact.Sha256) throw new IOException("Fixture checksum failure.");
                    Artifact = Artifact with { Complete = true }; reply = new("fixture", Artifacts: [Artifact]); break;
                case "artifact-status": reply = new("fixture", Artifacts: [Artifact!]); break;
                case "artifact-read":
                    reply = new("fixture", Artifacts: [Artifact!], Data: Payload.AsSpan((int)c.Offset, (int)Math.Min(NestCollaborationProtocol.ChunkBytes, Payload.Length - c.Offset)).ToArray()); break;
                case "send":
                    Notice ??= new(c.Id, c.Agent, "fixture-owner", c.Recipient, c.Text!, "queued", "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, c.JobTag);
                    reply = new("fixture", Messages: [Notice]); break;
                default: throw new Exception("Unexpected fixture operation: " + c.Op);
            }
            if (DropAfterApply == c.Op) { DropAfterApply = null; throw new IOException("Fixture lost reply after applying " + c.Op); }
            return Task.FromResult(Transform?.Invoke(c, reply) ?? reply);
        }
    }
}
