using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterRemoteDesktop;

// User-space QUIC transport (MsQuic / TLS 1.3) for Direct Local QUIC and WireGuard-mesh QUIC Relay sessions.
// Eliminates TCP head-of-line blocking, runs entirely in user space (zero kernel driver or UAC),
// uses pinned SHA-256 certificates, and falls back silently to TCP/TLS or Cloud WebSocket
// whenever UDP/QUIC is unavailable (leaving Android Phone & Perch TV untouched).
internal static class QuicTransport
{
    internal static readonly SslApplicationProtocol Protocol = new("bird-quic-v1");
    internal static readonly SslApplicationProtocol RelayProtocol = new("bird-quic-relay-v1");
    internal const int MaxInboundBidirectionalStreams = 64;
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan DirectConnectTimeout = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan DirectQuicCooldown = TimeSpan.FromMinutes(2);
    private static readonly object DirectQuicGate = new();
    private static readonly Dictionary<string, long> DirectQuicBlockedUntil = new(StringComparer.OrdinalIgnoreCase);
    private static long directQuicNetworkGeneration = -1;

    internal static bool IsSupported => QuicListener.IsSupported && QuicConnection.IsSupported;

    internal static bool ShouldSkipDirectQuic(string host, int port)
    {
        long gen = LocalNetwork.Generation;
        string key = $"{host}:{port}";
        lock (DirectQuicGate)
        {
            if (directQuicNetworkGeneration != gen)
            {
                DirectQuicBlockedUntil.Clear();
                directQuicNetworkGeneration = gen;
                return false;
            }
            if (!DirectQuicBlockedUntil.TryGetValue(key, out long until)) return false;
            if (Environment.TickCount64 < until) return true;
            DirectQuicBlockedUntil.Remove(key);
            return false;
        }
    }

    internal static void RecordDirectQuicFailure(string host, int port)
    {
        long gen = LocalNetwork.Generation;
        string key = $"{host}:{port}";
        lock (DirectQuicGate)
        {
            if (directQuicNetworkGeneration != gen)
            {
                DirectQuicBlockedUntil.Clear();
                directQuicNetworkGeneration = gen;
            }
            if (DirectQuicBlockedUntil.Count >= 128 && !DirectQuicBlockedUntil.ContainsKey(key))
                DirectQuicBlockedUntil.Clear();
            DirectQuicBlockedUntil[key] = Environment.TickCount64 + (long)DirectQuicCooldown.TotalMilliseconds;
        }
    }

    internal static void RecordDirectQuicSuccess(string host, int port)
    {
        string key = $"{host}:{port}";
        lock (DirectQuicGate) DirectQuicBlockedUntil.Remove(key);
    }

    internal static async ValueTask<QuicListener?> TryStartListenerAsync(
        IPAddress address, int port, X509Certificate2 certificate, CancellationToken ct, Action<string>? log = null,
        SslApplicationProtocol? applicationProtocol = null)
    {
        if (!QuicListener.IsSupported) return null;
        var alpn = applicationProtocol ?? Protocol;
        try
        {
            var options = new QuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(address, port),
                ApplicationProtocols = [alpn],
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
                {
                    DefaultStreamErrorCode = 0x01,
                    DefaultCloseErrorCode = 0x00,
                    IdleTimeout = IdleTimeout,
                    KeepAliveInterval = KeepAliveInterval,
                    MaxInboundBidirectionalStreams = MaxInboundBidirectionalStreams,
                    MaxInboundUnidirectionalStreams = 0,
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ApplicationProtocols = [alpn],
                        ServerCertificate = certificate,
                        EnabledSslProtocols = SslProtocols.Tls13
                    }
                })
            };
            var listener = await QuicListener.ListenAsync(options, ct).ConfigureAwait(false);
            log?.Invoke($"QUIC (MsQuic/TLS 1.3) listening on UDP {listener.LocalEndPoint} (ALPN {alpn}).");
            return listener;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"QUIC listener unavailable ({ex.GetType().Name}: {ex.Message}); TCP/TLS and Cloud relay remain active.");
            return null;
        }
    }

    internal static async Task<QuicConnection> ConnectConnectionAsync(
        string host, int port, string expectedFingerprint, CancellationToken ct,
        SslApplicationProtocol? applicationProtocol = null)
    {
        if (!QuicConnection.IsSupported)
            throw new PlatformNotSupportedException("QUIC is not supported on this platform.");

        var alpn = applicationProtocol ?? Protocol;
        IPAddress address = await ResolveAddressAsync(host, ct).ConfigureAwait(false);
        string expected = expectedFingerprint.ToUpperInvariant();
        bool mismatched = false;

        var options = new QuicClientConnectionOptions
        {
            RemoteEndPoint = new IPEndPoint(address, port),
            DefaultStreamErrorCode = 0x01,
            DefaultCloseErrorCode = 0x00,
            IdleTimeout = IdleTimeout,
            KeepAliveInterval = KeepAliveInterval,
            MaxInboundBidirectionalStreams = 0,
            MaxInboundUnidirectionalStreams = 0,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "BetterRemoteDesktop",
                ApplicationProtocols = [alpn],
                EnabledSslProtocols = SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is null) return false;
                    mismatched = !Wire.SecretEquals(certificate.GetCertHashString(HashAlgorithmName.SHA256), expected);
                    return !mismatched;
                }
            }
        };

        try
        {
            return await QuicConnection.ConnectAsync(options, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (mismatched)
        {
            throw new HostIdentityException(ex);
        }
    }

    internal static async Task<QuicTransportStream> ConnectStreamAsync(
        string host, int port, string expectedFingerprint, CancellationToken ct,
        SslApplicationProtocol? applicationProtocol = null)
    {
        var connection = await ConnectConnectionAsync(host, port, expectedFingerprint, ct, applicationProtocol).ConfigureAwait(false);
        try
        {
            var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct).ConfigureAwait(false);
            return new QuicTransportStream(connection, stream, ownsConnection: true);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<IPAddress> ResolveAddressAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var parsed)) return parsed;
        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        foreach (var addr in addresses)
        {
            if (addr.AddressFamily == AddressFamily.InterNetwork) return addr;
        }
        if (addresses.Length > 0) return addresses[0];
        throw new SocketException((int)SocketError.HostNotFound);
    }
}

public sealed record QuicRelayInfo(
    bool Enabled,
    string Alpn,
    int Port,
    string Fingerprint,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Host = null);

// Thin Stream wrapper around a QuicStream that cleanly owns and disposes the underlying QuicConnection when requested,
// and supports 1-byte WatchStandby just like WebSocketStream for Nest relay standby pooling.
internal sealed class QuicTransportStream(QuicConnection connection, QuicStream inner, bool ownsConnection) : Stream
{
    private int disposed;
    private readonly byte[] firstByte = new byte[1];
    private Task<int>? pendingRead;

    public override bool CanRead => inner.CanRead;
    public override bool CanWrite => inner.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public Task<int> WatchStandby(CancellationToken ct) =>
        pendingRead = inner.ReadAsync(firstByte, ct).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0) return 0;
        if (pendingRead is { } pending)
        {
            int count = await pending.WaitAsync(ct).ConfigureAwait(false);
            pendingRead = null;
            if (count != 0) firstByte.AsMemory(0, count).CopyTo(buffer);
            return count;
        }
        return await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        inner.WriteAsync(buffer, ct);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        inner.WriteAsync(buffer, offset, count, ct);

    public override int Read(byte[] buffer, int offset, int count) =>
        inner.Read(buffer, offset, count);

    public override void Write(byte[] buffer, int offset, int count) =>
        inner.Write(buffer, offset, count);

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { await inner.DisposeAsync().ConfigureAwait(false); } catch { }
        if (ownsConnection)
        {
            try { await connection.CloseAsync(0).ConfigureAwait(false); } catch { }
            try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
        {
            try { inner.Dispose(); } catch { }
            if (ownsConnection)
            {
                try { connection.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
            }
        }
        base.Dispose(disposing);
    }
}
