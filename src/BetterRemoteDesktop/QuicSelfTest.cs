using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterRemoteDesktop;

internal static class QuicSelfTest
{
    internal static async Task Run()
    {
        if (!QuicTransport.IsSupported)
            throw new PlatformNotSupportedException("MsQuic / System.Net.Quic is not supported on this host.");

        string dir = Path.Combine(Path.GetTempPath(), "brd-quic-selftest-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(dir);
        try
        {
            int port = PickFreePort();
            var settings = Identity.Create(dir, port);
            using var cert = X509CertificateLoader.LoadPkcs12FromFile(
                Path.Combine(dir, "host.pfx"), settings.Password, X509KeyStorageFlags.UserKeySet);

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var listener = await QuicTransport.TryStartListenerAsync(
                IPAddress.Loopback, port, cert, stop.Token, applicationProtocol: QuicTransport.RelayProtocol)
                ?? throw new InvalidOperationException("QuicListener failed to bind on loopback.");

            // Minimal echo server exercising WatchStandby + multi-stream bidirectional QUIC
            var serverTask = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    QuicConnection conn;
                    try { conn = await listener.AcceptConnectionAsync(stop.Token); }
                    catch { continue; }
                    _ = Task.Run(async () =>
                    {
                        await using (conn)
                        {
                            while (!stop.IsCancellationRequested)
                            {
                                QuicStream raw;
                                try { raw = await conn.AcceptInboundStreamAsync(stop.Token); }
                                catch { break; }
                                _ = Task.Run(async () =>
                                {
                                    await using var s = new QuicTransportStream(conn, raw, ownsConnection: false);
                                    var req = await Wire.Read<Request>(s, 4096, stop.Token);
                                    await Wire.Write(s, new Reply(true, Data: req.Op), stop.Token);
                                }, stop.Token);
                            }
                        }
                    }, stop.Token);
                }
            }, stop.Token);

            // 1. Pinned QUIC handshake + echo
            var sw = Stopwatch.StartNew();
            await using (var s = await QuicTransport.ConnectStreamAsync("127.0.0.1", port, settings.Fingerprint, stop.Token, QuicTransport.RelayProtocol))
            {
                sw.Stop();
                await Wire.Write(s, new Request("ping"), stop.Token);
                var rep = await Wire.Read<Reply>(s, 4096, stop.Token);
                if (!rep.Ok) throw new InvalidOperationException("QUIC echo failed.");
            }
            double handshakeMs = sw.Elapsed.TotalMilliseconds;

            // 2. Wrong fingerprint fails closed with HostIdentityException
            bool rejectedBadPin = false;
            try
            {
                await using var _ = await QuicTransport.ConnectStreamAsync("127.0.0.1", port, new string('F', 64), stop.Token, QuicTransport.RelayProtocol);
            }
            catch (HostIdentityException) { rejectedBadPin = true; }
            if (!rejectedBadPin) throw new InvalidOperationException("QUIC accepted wrong SHA-256 fingerprint.");

            // 3. Multi-stream concurrency + single-stream abort isolation over ONE QuicConnection
            if (QuicTransport.KeepAliveInterval <= TimeSpan.Zero || QuicTransport.KeepAliveInterval >= QuicTransport.IdleTimeout)
                throw new InvalidOperationException("QUIC KeepAliveInterval must be strictly between 0 and IdleTimeout.");
            await using var shared = await QuicTransport.ConnectConnectionAsync("127.0.0.1", port, settings.Fingerprint, stop.Token, QuicTransport.RelayProtocol);
            var abortedRaw = await shared.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, stop.Token);
            abortedRaw.Abort(QuicAbortDirection.Both, 0x02);
            await abortedRaw.DisposeAsync();
            var tasks = Enumerable.Range(0, 12).Select(async i =>
            {
                var raw = await shared.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, stop.Token);
                await using var s = new QuicTransportStream(shared, raw, ownsConnection: false);
                var psw = Stopwatch.StartNew();
                await Wire.Write(s, new Request("ping-" + i), stop.Token);
                var rep = await Wire.Read<Reply>(s, 4096, stop.Token);
                psw.Stop();
                if (!rep.Ok) throw new InvalidOperationException("Concurrent QUIC stream failed.");
                return psw.Elapsed.TotalMilliseconds;
            }).ToArray();
            var lats = await Task.WhenAll(tasks);

            stop.Cancel();
            try { await serverTask; } catch { }

            Program.Print(new
            {
                passed = true,
                alpn = QuicTransport.RelayProtocol.ToString(),
                handshakeMs = Math.Round(handshakeMs, 2),
                badFingerprintRejected = rejectedBadPin,
                concurrentStreams = lats.Length,
                avgStreamMs = Math.Round(lats.Average(), 2),
                maxStreamMs = Math.Round(lats.Max(), 2)
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static int PickFreePort()
    {
        using var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }
}
