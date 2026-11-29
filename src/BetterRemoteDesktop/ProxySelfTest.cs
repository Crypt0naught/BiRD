using System.Text;
namespace BetterRemoteDesktop;

public static class ProxySelfTest
{
    sealed class Exchange(byte[] response) : MemoryStream(response)
    {
        public MemoryStream Sent { get; } = new();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => Sent.WriteAsync(buffer, ct);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], ct);
    }
    public static async Task Run()
    {
        int passed = 0;
        foreach (byte type in new byte[] { 1, 3, 4 })
        {
            byte[] tail = type == 1 ? new byte[6] : type == 4 ? new byte[18] : new byte[] { 1, 65, 0, 0 };
            using var stream = new Exchange(new byte[] { 5, 0, 5, 0, 0, type }.Concat(tail).ToArray());
            await ProxyTransport.Negotiate(stream, "socks5", "192.0.2.20", 47990, default);
            var sent = stream.Sent.ToArray();
            if (sent[0] != 5 || sent[6] != 3 || sent[^2] != (47990 >> 8) || sent[^1] != (47990 & 255)) throw new Exception("SOCKS request corrupted");
            passed++;
        }
        foreach (byte[] reply in new[] { new byte[] { 5, 255 }, new byte[] { 5, 0, 5, 2, 0, 1 }, new byte[] { 5 }, new byte[] { 5, 0, 5, 0, 0, 99 } })
        {
            using var stream = new Exchange(reply);
            try { await ProxyTransport.Negotiate(stream, "socks5", "192.0.2.20", 47990, default); }
            catch (IOException) { passed++; continue; }
            throw new Exception("SOCKS refusal was accepted");
        }
        using (var stream = new Exchange(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\nX")))
        {
            await ProxyTransport.Negotiate(stream, "http", "192.0.2.20", 47990, default);
            if (stream.ReadByte() != 'X') throw new Exception("Proxy consumed TLS payload");
            if (!Encoding.ASCII.GetString(stream.Sent.ToArray()).StartsWith("CONNECT 192.0.2.20:47990 HTTP/1.1")) throw new Exception("Bad CONNECT destination");
            passed++;
        }
        using (var stream = new Exchange(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\n\r\n")))
        {
            bool denied = false;
            try { await ProxyTransport.Negotiate(stream, "http", "192.0.2.20", 47990, default); } catch (IOException) { denied = true; }
            if (!denied) throw new Exception("HTTP refusal was accepted");
            passed++;
        }
        Program.Print(new { proxyTestsPassed = passed });
    }
}
