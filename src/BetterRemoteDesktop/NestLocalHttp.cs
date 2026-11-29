using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record NestDownloadRoutes(LocalNetworkAddress[] Networks);

// Keep the URL, Host header, SNI and normal HTTPS certificate validation intact.
// Only the TCP destination changes. Public HTTPS remains the fallback.
public static class NestLocalHttp
{
    public const string Route = "/download/local-routes";
    private static readonly HttpClient Public = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private sealed class Cached(HttpClient? client, DateTimeOffset until, long network)
    {
        internal HttpClient? Client => client;
        internal DateTimeOffset Until => until;
        internal long Network => network;
        private int users;
        private bool retired;
        internal Cached Acquire() { lock (this) users++; return this; }
        internal void Release() { lock (this) { users--; if (retired && users == 0) client?.Dispose(); } }
        internal void Retire() { lock (this) { retired = true; if (users == 0) client?.Dispose(); } }
    }
    private sealed class OwnedContent(HttpContent content, Cached owner) : HttpContent
    {
        private int disposed;
        internal void CopyHeaders() { foreach (var h in content.Headers) Headers.TryAddWithoutValidation(h.Key, h.Value); }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => content.CopyToAsync(stream);
        protected override Task<Stream> CreateContentReadStreamAsync() => content.ReadAsStreamAsync();
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken ct) => content.ReadAsStreamAsync(ct);
        protected override bool TryComputeLength(out long length) { length = content.Headers.ContentLength ?? -1; return length >= 0; }
        protected override void Dispose(bool disposing) { if (disposing && Interlocked.Exchange(ref disposed, 1) == 0) { content.Dispose(); owner.Release(); } base.Dispose(disposing); }
    }
    private static readonly Dictionary<string, Cached> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Gate = new(1);

    public static async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct, Action<string>? route = null, bool publicOnly = false)
    {
        var uri = request.RequestUri ?? throw new ArgumentException("An absolute download URL is required.");
        if (!uri.IsAbsoluteUri || request.Content is not null || request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            throw new ArgumentException("LAN downloads support only bodyless GET and HEAD requests.");
        Cached? local = null;
        bool proxy = ProxyTransport.EnvironmentProxy() is not null || !HttpClient.DefaultProxy.IsBypassed(uri);
        if (uri.Scheme == "https" && !proxy && !publicOnly) local = await LocalClient(uri, request, ct);
        if (local is not null)
        {
            try
            {
                using var copy = Copy(request);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromSeconds(3));
                var response = await local.Client!.SendAsync(copy, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                var owned = new OwnedContent(response.Content, local); owned.CopyHeaders(); response.Content = owned;
                route?.Invoke("LAN");
                return response;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
            {
                local.Release();
                await Gate.WaitAsync(ct);
                try
                {
                    string key = uri.GetLeftPart(UriPartial.Authority);
                    if (Cache.GetValueOrDefault(key) == local)
                    { local.Retire(); Cache[key] = new(null, DateTimeOffset.UtcNow.AddMinutes(15), LocalNetwork.Generation); }
                }
                finally { Gate.Release(); }
            }
            catch { local.Release(); throw; }
        }
        route?.Invoke("Public");
        return await Public.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static HttpRequestMessage Copy(HttpRequestMessage request)
    {
        var copy = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var h in request.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
        return copy;
    }

    private static async Task<Cached?> LocalClient(Uri uri, HttpRequestMessage callerRequest, CancellationToken ct)
    {
        string origin = uri.GetLeftPart(UriPartial.Authority);
        await Gate.WaitAsync(ct);
        try
        {
            if (Cache.TryGetValue(origin, out var cached) && cached.Until > DateTimeOffset.UtcNow && cached.Network == LocalNetwork.Generation)
                return cached.Client is null ? null : cached.Acquire();
            HttpClient? client = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var request = new HttpRequestMessage(HttpMethod.Get, origin + Route);
                if (callerRequest.Headers.Authorization is { } auth)
                    request.Headers.Authorization = auth;
                if (callerRequest.Headers.TryGetValues("X-BiRD-Host", out var hostValues))
                    request.Headers.TryAddWithoutValidation("X-BiRD-Host", hostValues);
                using var response = await Public.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    using var data = new MemoryStream();
                    var buffer = new byte[4097];
                    while (true)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, 4097 - (int)data.Length)), timeout.Token);
                        if (read == 0) break;
                        data.Write(buffer, 0, read);
                        if (data.Length > 4096) throw new InvalidDataException("Invalid LAN route advertisement.");
                    }
                    var reply = JsonSerializer.Deserialize<NestDownloadRoutes>(data.ToArray(), Wire.Json);
                    if (reply?.Networks is { Length: <= 32 } networks && networks.All(n => n is not null) &&
                        LocalNetwork.MutualCandidates(networks) is [var candidate, ..])
                        client = CreateLocalClient(uri, candidate);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or JsonException or ArgumentException) { }
            foreach (var expired in Cache.Where(p => p.Value.Until <= DateTimeOffset.UtcNow || p.Value.Network != LocalNetwork.Generation).Select(p => p.Key).ToArray())
            { Cache[expired].Retire(); Cache.Remove(expired); }
            if (Cache.Count >= 64 && !Cache.ContainsKey(origin)) { client?.Dispose(); return null; }
            if (Cache.Remove(origin, out var previous)) previous.Retire();
            var next = new Cached(client, DateTimeOffset.UtcNow.AddMinutes(15), LocalNetwork.Generation);
            Cache[origin] = next;
            return client is null ? null : next.Acquire();
        }
        finally { Gate.Release(); }
    }

    internal static HttpClient CreateLocalClient(Uri origin, IPAddress address)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(1), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = async (context, ct) =>
            {
                if (!context.DnsEndPoint.Host.Equals(origin.Host, StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port != origin.Port)
                    throw new IOException("LAN destination changed.");
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await socket.ConnectAsync(address, origin.Port, ct); return new NetworkStream(socket, ownsSocket: true); }
                catch { socket.Dispose(); throw; }
            }
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
