using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record ResumeStart(ClipboardOffer Offer, string Digest);
internal sealed record ResumeInfo(ClipboardOffer Offer, string Digest, long Offset, uint? Revision);

public sealed partial class Host
{
    private readonly SemaphoreSlim resumeGate = new(1);
    private TransferResumeStore ResumeStore => new(Path.Combine(directory, "ResumeTransfers"));

    internal async Task ServeResume(Stream wire, Request request, string owner, ControlLease.Session session, long generation, CancellationToken ct)
    {
        await resumeGate.WaitAsync(ct);
        try
        {
            var store = ResumeStore;
            store.Prepare(consoleDesktop is not null);
            string id = request.Token ?? throw new ArgumentException("Missing transfer identifier.");
            var state = store.Find(id, owner);
            bool start = request.Op is "resume-clipboard-put" or "resume-clipboard-get" or "resume-file-put" or "resume-file-get";
            string mode = start ? request.Op[7..] : state?.Mode ?? throw new InvalidOperationException("Transfer checkpoint is missing or expired. Copy again to retry.");
            if (mode.StartsWith("clipboard-", StringComparison.Ordinal)) ClipboardPermission(session, generation);
            else if (ActiveTransferFolder is null) throw new InvalidOperationException("File sharing is disabled on this host.");
            // Keep the indicator between chunk requests; the session is removed on disconnect.
            // Text and image clipboard operations never set the file indicator.
            lock (inputGate)
            {
                session.FileTransferring = mode.StartsWith("file-", StringComparison.Ordinal) || state?.Offer.Kind == "files";
                session.FileTransferExpires = null;
            }
            if (start)
            {
                if (state is not null && state.Mode != mode) throw new InvalidDataException("Transfer mode changed.");
                if (state is null)
                {
                    if (mode.EndsWith("put", StringComparison.Ordinal))
                    {
                        var setup = JsonSerializer.Deserialize<ResumeStart>(request.Text, Wire.Json) ?? throw new InvalidDataException("Missing transfer manifest.");
                        setup.Offer.Validate();
                        lock (inputGate) session.FileTransferring = setup.Offer.Kind == "files";
                        if (mode == "file-put" && (setup.Offer.Kind != "files" || setup.Offer.Parts.Length != 1)) throw new InvalidDataException("Expected one file.");
                        if (mode == "file-put" && File.Exists(Path.Combine(ActiveTransferFolder!, setup.Offer.Parts[0].Name)))
                            throw new InvalidOperationException("A file with that name already exists.");
                        uint expected = mode == "clipboard-put" ? OnDesktop(() => NativeClipboard.Revision, generation) : 0;
                        state = store.Create(id, owner, mode, setup.Offer, setup.Digest, expected);
                    }
                    else
                    {
                        using var outgoing = mode == "clipboard-get" ? OnDesktop(() => NativeClipboard.Capture(), generation) : SharedDownload();
                        lock (inputGate) session.FileTransferring = outgoing.Offer.Kind == "files";
                        string digest = ClipboardFingerprint.Compute(outgoing);
                        state = store.Create(id, owner, mode, outgoing.Offer, digest, 0);
                        try
                        {
                            using (var payload = store.Payload(id, FileAccess.ReadWrite))
                            { await ClipboardWire.Send(payload, outgoing, ct); payload.Flush(true); }
                            store.Save(id, state);
                        }
                        catch { store.Delete(id); throw; }
                    }
                }
                store.Save(id, state);
                lock (inputGate) { session.FileTransferring = state.Offer.Kind == "files" && state.Completed is null; session.FileTransferExpires = DateTimeOffset.UtcNow + TransferResumeStore.Window; }
                long offset = state.Completed is null ? new FileInfo(Path.Combine(store.Folder(id), "payload")).Length : state.Offer.Parts.Sum(p => p.Length);
                await Wire.Write(wire, new Reply(true, Data: new ResumeInfo(state.Offer, state.Digest, offset, state.Completed)), ct);
                return;
            }
            object data;
            lock (inputGate) { session.FileTransferring = state!.Offer.Kind == "files" && state.Completed is null; session.FileTransferExpires = request.Op == "resume-finish" ? null : DateTimeOffset.UtcNow + TransferResumeStore.Window; }
            switch (request.Op)
            {
                case "resume-write":
                    data = new { offset = store.Append(id, state!, request.Length, Convert.FromBase64String(request.Text)) };
                    break;
                case "resume-read":
                    if (!mode.EndsWith("get", StringComparison.Ordinal)) throw new InvalidOperationException("Transfer is not readable.");
                    data = new { bytes = Convert.ToBase64String(store.Read(id, state!, request.Length)) };
                    break;
                case "resume-finish":
                    if (state!.Completed is { } completed) { data = new { revision = completed }; break; }
                    if (mode.EndsWith("get", StringComparison.Ordinal))
                    {
                        if (request.Text != state.Digest) throw new InvalidDataException("Transfer checksum mismatch.");
                        state = state with { Completed = state.Offer.Revision };
                    }
                    else
                    {
                        using var payload = store.Payload(id);
                        if (payload.Length != state.Offer.Parts.Sum(p => p.Length)) throw new InvalidDataException("Transfer is incomplete.");
                        uint revision = 0;
                        if (mode == "clipboard-put")
                        {
                            using var incoming = await ClipboardWire.Receive(payload, state.Offer, ct);
                            if (ClipboardFingerprint.Compute(incoming) != state.Digest) throw new InvalidDataException("Transfer checksum mismatch.");
                            incoming.VerifiedDigest = state.Digest;
                            revision = OnDesktop(() => { ClipboardPermission(session, generation); return NativeClipboard.Apply(incoming, state.Expected); }, generation);
                        }
                        else
                        {
                            string target = Path.Combine(ActiveTransferFolder!, state.Offer.Parts[0].Name);
                            var incoming = new ClipboardBundle(state.Offer, [payload]);
                            if (ClipboardFingerprint.Compute(incoming) != state.Digest) throw new InvalidDataException("Transfer checksum mismatch.");
                            if (File.Exists(target))
                            {
                                using var existing = File.OpenRead(target);
                                if (existing.Length != payload.Length || ClipboardFingerprint.Compute(new(state.Offer, [existing])) != state.Digest)
                                    throw new InvalidOperationException("A different file with that name already exists.");
                            }
                            else
                            {
                                string staged = FileTransfer.TemporaryPath(ActiveTransferFolder!);
                                try
                                {
                                    using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                    { await FileTransfer.CopyExactly(payload, output, payload.Length, null, ct); output.Flush(true); }
                                    File.Move(staged, target, false);
                                }
                                finally { File.Delete(staged); }
                            }
                        }
                        state = state with { Completed = revision };
                    }
                    store.Save(id, state);
                    data = new { revision = state.Completed!.Value };
                    break;
                case "resume-cancel": store.Delete(id); data = new { canceled = true }; break;
                default: throw new ArgumentException("Unknown resume command.");
            }
            await Wire.Write(wire, new Reply(true, Data: data), ct);
            if (request.Op is "resume-finish" or "resume-cancel") lock (inputGate) session.FileTransferring = false;

            ClipboardBundle SharedDownload()
            {
                var source = FileTransfer.OpenDownload(ActiveTransferFolder!, request.Text);
                try
                {
                    FileTransfer.ValidateLength(source.Length);
                    return new(new(0, "files", [new(request.Text, source.Length)]), [source]);
                }
                catch { source.Dispose(); throw; }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or JsonException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException)
        { lock (inputGate) session.FileTransferring = false; await Wire.Write(wire, new Reply(false, ex.Message), ct); }
        finally { resumeGate.Release(); }
    }
}

// The caller keeps the same transfer id and offsets while this transport reconnects.
internal sealed class ResumeChannel(Connection connection, Func<CancellationToken, Task<Remote>>? connect = null, Remote? initial = null) : IAsyncDisposable
{
    private Remote? remote = initial;
    private readonly Remote? original = initial;
    internal async Task<JsonElement> Call(Request request, CancellationToken ct)
    {
        long interrupted = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (interrupted != 0)
            {
                var remaining = TransferResumeStore.Window - Stopwatch.GetElapsedTime(interrupted);
                if (remaining <= TimeSpan.Zero) throw new IOException("The 10-second transfer resume window expired. Retry the transfer.");
                attempt.CancelAfter(remaining);
            }
            else attempt.CancelAfter(request.Op is "resume-finish" or "resume-clipboard-get" or "resume-file-get" ? TimeSpan.FromMinutes(2) : TransferResumeStore.Window);
            try
            {
                if (remote is null)
                {
                    remote = await (connect is null ? Remote.Open(connection, attempt.Token) : connect(attempt.Token));
                    if (remote.SupportsCliActivity && original?.RegisteredClientKind is { } kind)
                        await remote.Call(new Request(ViewerRegistry.Register, Text: original.RegisteredViewerName ?? "CLI", ClientKind: kind,
                            ClientVersion: original.RegisteredClientVersion, InteractionPlatform: original.RegisteredInteractionPlatform), attempt.Token);
                }
                if (!remote.SupportsTransferResume) throw new InvalidOperationException("The host does not support resumable transfers. Update the host first.");
                return await remote.Call(request, attempt.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (ProxyDeniedException or HostIdentityException) &&
                ex is IOException or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
            {
                interrupted = interrupted == 0 ? Stopwatch.GetTimestamp() : interrupted;
                if (remote is not null) { await remote.DisposeAsync(); remote = null; }
                if (Stopwatch.GetElapsedTime(interrupted) >= TransferResumeStore.Window)
                    throw new IOException("The 10-second transfer resume window expired. Retry the transfer.", ex);
                await Task.Delay(150, ct);
            }
        }
    }
    public async ValueTask DisposeAsync() { if (remote is not null && !ReferenceEquals(remote, original)) await remote.DisposeAsync(); }
}

internal static class ResumableTransfer
{
    internal static async Task<uint> Upload(Connection connection, ClipboardBundle bundle, string mode, CancellationToken ct, IProgress<long>? progress = null, Func<CancellationToken, Task<Remote>>? connect = null, Remote? initial = null)
    {
        bundle.Offer.Validate();
        string digest = await Task.Run(() => ClipboardFingerprint.Compute(bundle), ct);
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var channel = new ResumeChannel(connection, connect, initial);
        var start = new ResumeStart(bundle.Offer, digest);
        await channel.Call(new("resume-" + mode, Token: id, Text: JsonSerializer.Serialize(start, Wire.Json)), ct);
        long offset = 0;
        byte[] buffer = new byte[TransferResumeStore.ChunkSize];
        foreach (var source in bundle.Streams)
        {
            source.Position = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) != 0)
            {
                var receipt = await channel.Call(new("resume-write", Token: id, Length: offset, Text: Convert.ToBase64String(buffer, 0, read)), ct);
                offset += read;
                if (receipt.GetProperty("offset").GetInt64() != offset) throw new InvalidDataException("Invalid transfer acknowledgement.");
                progress?.Report(offset);
            }
        }
        return (await channel.Call(new("resume-finish", Token: id), ct)).GetProperty("revision").GetUInt32();
    }

    internal static async Task<ClipboardBundle> Download(Connection connection, string mode, string name, CancellationToken ct, IProgress<long>? progress = null, Func<CancellationToken, Task<Remote>>? connect = null, Remote? initial = null)
    {
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var channel = new ResumeChannel(connection, connect, initial);
        var info = (await channel.Call(new("resume-" + mode, Token: id, Text: name), ct)).Deserialize<ResumeInfo>(Wire.Json)
            ?? throw new InvalidDataException("Missing transfer manifest.");
        info.Offer.Validate();
        using var source = new ResumeReadStream(channel, id, info.Offer, progress);
        var received = await ClipboardWire.Receive(source, info.Offer, ct);
        try
        {
            if (source.Digest() != info.Digest) throw new InvalidDataException("Transfer checksum mismatch.");
            received.VerifiedDigest = info.Digest;
            await channel.Call(new("resume-finish", Token: id, Text: info.Digest), ct);
            return received;
        }
        catch { received.Dispose(); throw; }
    }

    private sealed class ResumeReadStream : Stream
    {
        private readonly ResumeChannel channel;
        private readonly string id;
        private readonly long length;
        private readonly IProgress<long>? progress;
        private readonly IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        internal ResumeReadStream(ResumeChannel channel, string id, ClipboardOffer offer, IProgress<long>? progress)
        {
            this.channel = channel; this.id = id; this.progress = progress;
            length = offer.Parts.Sum(p => p.Length);
            digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { offer.Kind, offer.Parts }));
        }
        internal string Digest() => Convert.ToHexString(digest.GetHashAndReset());
        protected override void Dispose(bool disposing) { if (disposing) digest.Dispose(); base.Dispose(disposing); }
        private long offset;
        private byte[] buffered = [];
        private int position;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.Length == 0 || offset == length) return 0;
            if (position == buffered.Length)
            {
                buffered = Convert.FromBase64String((await channel.Call(new("resume-read", Token: id, Length: offset), ct)).GetProperty("bytes").GetString()!);
                position = 0;
                if (buffered.Length is <= 0 or > TransferResumeStore.ChunkSize || buffered.Length > length - offset) throw new InvalidDataException("Invalid transfer chunk.");
            }
            int count = Math.Min(buffer.Length, buffered.Length - position);
            buffered.AsMemory(position, count).CopyTo(buffer); digest.AppendData(buffer.Span[..count]);
            position += count; offset += count; progress?.Report(offset); return count;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
