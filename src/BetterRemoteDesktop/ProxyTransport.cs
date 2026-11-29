using System.Net.Sockets;
using System.Text;

namespace BetterRemoteDesktop;

internal sealed class ProxyDeniedException(string message) : IOException(message);

// A configured proxy is mandatory: rejection never falls back to direct access.
public static class ProxyTransport
{
    public static string? EnvironmentProxy() =>
        Environment.GetEnvironmentVariable("BRD_PROXY") ??
        (Environment.GetEnvironmentVariable("CODEX_NETWORK_PROXY_ACTIVE") == "1"
            ? Environment.GetEnvironmentVariable("HTTPS_PROXY") ?? Environment.GetEnvironmentVariable("https_proxy") ??
              Environment.GetEnvironmentVariable("HTTP_PROXY") ?? Environment.GetEnvironmentVariable("http_proxy")
            : null) ??
        Environment.GetEnvironmentVariable("ALL_PROXY") ?? Environment.GetEnvironmentVariable("all_proxy") ??
        Environment.GetEnvironmentVariable("HTTPS_PROXY") ?? Environment.GetEnvironmentVariable("https_proxy");

    public static async Task Connect(TcpClient tcp, string host, int port, CancellationToken ct)
    {
        var setting = EnvironmentProxy();
        if (setting is null) { await tcp.ConnectAsync(host, port, ct); return; }
        if (!Uri.TryCreate(setting, UriKind.Absolute, out var proxy) ||
            proxy.Scheme is not ("socks5" or "socks5h" or "http") ||
            proxy.UserInfo.Length != 0 || proxy.Host.Length == 0)
            throw new ArgumentException("Proxy must be an http:// or socks5:// endpoint without credentials.");
        int proxyPort = proxy.Port > 0 ? proxy.Port : proxy.Scheme == "http" ? 80 : 1080;
        await tcp.ConnectAsync(proxy.Host, proxyPort, ct);
        await Negotiate(tcp.GetStream(), proxy.Scheme, host, port, ct);
    }

    public static async Task Negotiate(Stream stream, string scheme, string host, int port, CancellationToken ct)
    {
        if (port is < 1 or > 65535 || host.Length == 0 || host.Any(c => c > 127 || char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new ArgumentException("Invalid proxy destination.");
        if (scheme == "http")
        {
            string authority = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n"), ct);
            var header = new List<byte>();
            var next = new byte[1];
            while (header.Count < 16384)
            {
                await stream.ReadExactlyAsync(next, ct); header.Add(next[0]);
                if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10)
                {
                    var status = Encoding.ASCII.GetString(header.ToArray()).Split('\r')[0].Split(' ');
                    if (status.Length >= 2 && status[1] is "401" or "403" or "407")
                        throw new ProxyDeniedException($"HTTP proxy denied CONNECT ({status[1]}).");
                    if (status.Length < 2 || !status[0].StartsWith("HTTP/1.") || status[1] != "200")
                        throw new IOException("HTTP proxy refused CONNECT; direct fallback is disabled.");
                    return;
                }
            }
            throw new IOException("Proxy response headers exceeded 16 KiB.");
        }
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, ct);
        byte[] greeting = new byte[2]; await stream.ReadExactlyAsync(greeting, ct);
        if (greeting[0] != 5 || greeting[1] != 0) throw new ProxyDeniedException("SOCKS5 proxy rejected unauthenticated negotiation.");
        byte[] name = Encoding.ASCII.GetBytes(host);
        if (name.Length > 255) throw new ArgumentException("Proxy hostname too long.");
        byte[] request = new byte[7 + name.Length];
        request[0] = 5; request[1] = 1; request[3] = 3; request[4] = (byte)name.Length;
        name.CopyTo(request, 5); request[^2] = (byte)(port >> 8); request[^1] = (byte)port;
        await stream.WriteAsync(request, ct);
        byte[] reply = new byte[4]; await stream.ReadExactlyAsync(reply, ct);
        if (reply[0] == 5 && reply[1] == 2) throw new ProxyDeniedException("SOCKS5 proxy denied the destination.");
        if (reply[0] != 5 || reply[1] != 0 || reply[2] != 0) throw new IOException($"SOCKS5 connection failed (reply {reply[1]}); direct fallback is disabled.");
        int length = reply[3] switch { 1 => 4, 4 => 16, 3 => -1, _ => throw new IOException("Invalid SOCKS5 address type.") };
        if (length == -1) { byte[] size = new byte[1]; await stream.ReadExactlyAsync(size, ct); length = size[0]; }
        await stream.ReadExactlyAsync(new byte[length + 2], ct);
    }
}
