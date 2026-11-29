namespace BetterRemoteDesktop.Endpoint;

internal sealed class NestDownloadBudget(NestRelayBudget budget)
{
    internal async Task Run(HttpContext context, RequestDelegate next)
    {
        // ForwardedHeaders has already accepted at most one hop from the configured proxy.
        // A loopback proxy with missing forwarding data is not proof of a LAN client.
        bool local = IsLocal(context);
        context.Response.Headers["X-BiRD-Route"] = local ? "local" : "external";
        if (local) { await next(context); return; }
        var original = context.Response.Body;
        context.Response.Body = new DownloadStream(original, budget, context.RequestAborted);
        try { await next(context); }
        finally { context.Response.Body = original; }
    }

    internal static bool IsLocal(HttpContext context, LocalSubnet[]? networks = null) => NestHttp.LocalRequest(context) ||
        context.Connection.RemoteIpAddress is { } peer && !System.Net.IPAddress.IsLoopback(peer) && LocalNetwork.IsLocalPeer(peer, networks);

    private sealed class DownloadStream(Stream output, NestRelayBudget budget, CancellationToken requestAborted) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => output.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken ct) => output.FlushAsync(ct);
        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), requestAborted).AsTask().GetAwaiter().GetResult();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (!ct.CanBeCanceled) ct = requestAborted;
            while (!buffer.IsEmpty)
            {
                int length = Math.Min(budget.DownloadChunkSize, buffer.Length);
                await budget.WaitDownload(length, ct);
                await output.WriteAsync(buffer[..length], ct);
                buffer = buffer[length..];
            }
        }
    }
}
