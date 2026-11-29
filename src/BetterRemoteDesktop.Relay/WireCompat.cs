using System.Buffers;
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterRemoteDesktop.Relay;

public sealed record CloudHello(
    string Role,
    string HostId,
    string Key,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Traffic = null);

public sealed record RelayReply(
    bool Ok,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null);

public static class WireCompat
{
    public const string UpgradeScheme = "BRD";
    public const int MaxHelloSize = 4096;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public static string NewHexKey(int bytes = 32) =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    public static bool SecretEquals(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
        byte[] a = SHA256.HashData(Encoding.UTF8.GetBytes(left));
        byte[] b = SHA256.HashData(Encoding.UTF8.GetBytes(right));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static bool HashEquals(string? plaintext, string? expectedSha256Hex)
    {
        if (string.IsNullOrEmpty(plaintext) || string.IsNullOrEmpty(expectedSha256Hex)) return false;
        string actual = Sha256Hex(plaintext);
        byte[] a = Encoding.ASCII.GetBytes(actual);
        byte[] b = Encoding.ASCII.GetBytes(expectedSha256Hex.ToLowerInvariant());
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static async Task WriteFrame(Stream stream, object data, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json);
        if (bytes.Length > MaxHelloSize) throw new InvalidDataException("Relay control frame too large.");
        byte[] frame = ArrayPool<byte>.Shared.Rent(4 + bytes.Length);
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(frame, bytes.Length);
            bytes.CopyTo(frame, 4);
            await stream.WriteAsync(frame.AsMemory(0, 4 + bytes.Length), ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame, clearArray: true);
        }
    }

    public static async Task<T> ReadFrame<T>(Stream stream, int maxSize, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await ReadExact(stream, header, ct);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > maxSize) throw new InvalidDataException("Invalid relay frame length.");
        byte[] payload = new byte[length];
        await ReadExact(stream, payload, ct);
        return JsonSerializer.Deserialize<T>(payload, Json) ?? throw new InvalidDataException("Empty relay frame.");
    }

    private static async Task ReadExact(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], ct);
            if (read == 0) throw new EndOfStreamException("Relay peer disconnected during handshake.");
            offset += read;
        }
    }

    public static async Task Bridge(Stream left, Stream right, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var a = Copy(left, right, stop.Token);
        var b = Copy(right, left, stop.Token);
        var finished = await Task.WhenAny(a, b);

        // Even if the source abruptly aborted after flushing its final HTTP response (e.g., older 1.0.84.4 host),
        // send a graceful Close frame to the destination BEFORE cancelling the reverse copy so all already-forwarded
        // frames drain cleanly to the peer instead of triggering ManagedWebSocket.Abort().
        if (!ct.IsCancellationRequested)
        {
            Task other = ReferenceEquals(finished, a) ? b : a;
            RelayWebSocketStream? srcWs = ReferenceEquals(finished, a) ? left as RelayWebSocketStream : right as RelayWebSocketStream;
            RelayWebSocketStream? dstWs = ReferenceEquals(finished, a) ? right as RelayWebSocketStream : left as RelayWebSocketStream;
            if (dstWs is not null) await dstWs.SendCloseOutputOnlyAsync(ct);
            try { await other.WaitAsync(TimeSpan.FromSeconds(2), ct); } catch { }
            if (srcWs is not null && finished.IsCompletedSuccessfully) await srcWs.SendCloseOutputOnlyAsync(ct);
        }

        stop.Cancel();
        try { await Task.WhenAll(a, b); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        static Task Copy(Stream source, Stream destination, CancellationToken token) =>
            source.CopyToAsync(destination, 65536, token);
    }
}

public sealed class RelayWebSocketStream(WebSocket socket) : Stream
{
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    private readonly byte[] firstByte = new byte[1];
    private Task<int>? pendingRead;

    public Task<int> WatchStandby(CancellationToken ct) =>
        pendingRead = Receive(firstByte, ct).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0) return 0;
        if (pendingRead is { } pending)
        {
            int count = await pending.WaitAsync(ct);
            pendingRead = null;
            if (count != 0) firstByte.AsMemory().CopyTo(buffer);
            return count;
        }
        return await Receive(buffer, ct);
    }

    private async ValueTask<int> Receive(Memory<byte> buffer, CancellationToken ct)
    {
        while (true)
        {
            ValueWebSocketReceiveResult result;
            try { result = await socket.ReceiveAsync(buffer, ct); }
            catch (WebSocketException ex) { throw new IOException("Relay WebSocket receive interrupted.", ex); }
            if (result.MessageType == WebSocketMessageType.Close) return 0;
            if (result.MessageType != WebSocketMessageType.Binary) throw new IOException("Expected binary WebSocket frame.");
            if (result.Count != 0) return result.Count;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        try { await socket.SendAsync(buffer, WebSocketMessageType.Binary, true, ct); }
        catch (WebSocketException ex) { throw new IOException("Relay WebSocket send interrupted.", ex); }
    }

    public override Task<int> ReadAsync(byte[] b, int o, int n, CancellationToken ct) => ReadAsync(b.AsMemory(o, n), ct).AsTask();
    public override Task WriteAsync(byte[] b, int o, int n, CancellationToken ct) => WriteAsync(b.AsMemory(o, n), ct).AsTask();
    public override int Read(byte[] b, int o, int n) => ReadAsync(b, o, n).GetAwaiter().GetResult();
    public override void Write(byte[] b, int o, int n) => WriteAsync(b, o, n).GetAwaiter().GetResult();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
    public override void SetLength(long n) => throw new NotSupportedException();

    public async Task SendCloseOutputOnlyAsync(CancellationToken ct = default)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                closeCts.CancelAfter(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, closeCts.Token).ConfigureAwait(false);
            }
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (socket.State is not (WebSocketState.Closed or WebSocketState.CloseSent or WebSocketState.Aborted))
                try { socket.Abort(); } catch { }
            socket.Dispose();
        }
        base.Dispose(disposing);
    }
}
