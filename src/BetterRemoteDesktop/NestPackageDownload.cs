using System.Security.Cryptography;

namespace BetterRemoteDesktop;

public sealed record PackageDownloadProgress(string Route, long Received, long Total);

public static class NestPackageDownload
{
    public static Task<string> Save(DownloadBootstrap config, string target, CancellationToken ct,
        Action<PackageDownloadProgress>? progress = null) => Save(config, target, ct, progress,
            (request, token, route, publicOnly) => NestLocalHttp.Send(request, token, route, publicOnly));

    internal static async Task<string> Save(DownloadBootstrap config, string target, CancellationToken ct,
        Action<PackageDownloadProgress>? progress,
        Func<HttpRequestMessage, CancellationToken, Action<string>, bool, Task<HttpResponseMessage>> send)
    {
        config.Validate();
        var uri = new Uri(new Uri(config.Origin), config.Path);
        string route = "Public";
        using var head = new HttpRequestMessage(HttpMethod.Head, uri);
        using var metadata = await send(head, ct, r => route = r, false);
        metadata.EnsureSuccessStatusCode();
        long length = metadata.Content.Headers.ContentLength ?? 0;
        string? hash = metadata.Headers.ETag?.Tag.Trim('"');
        if (length is <= 0 or > 2L * 1024 * 1024 * 1024 || metadata.Headers.ETag?.IsWeak != false || !BrdUpdate.IsHash(hash))
            throw new InvalidDataException("Nest did not supply a bounded package and SHA-256 checksum.");
        string staged = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            try { await Transfer(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested && route == "LAN" && ex is IOException or HttpRequestException)
            { File.Delete(staged); await Transfer(true); }
            File.Move(staged, target, true);
            return route;
        }
        finally { File.Delete(staged); }

        async Task Transfer(bool publicOnly)
        {
            using var get = new HttpRequestMessage(HttpMethod.Get, uri);
            get.Headers.TryAddWithoutValidation("If-Match", metadata.Headers.ETag!.Tag);
            using var response = await send(get, ct, r => route = r, publicOnly);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength != length || response.Headers.ETag?.Tag != metadata.Headers.ETag.Tag)
                throw new InvalidDataException("The package changed. Start a new download.");
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            byte[] buffer = new byte[65536]; long received = 0;
            progress?.Invoke(new(route, 0, length));
            while (true)
            {
                int count = await body.ReadAsync(buffer, ct);
                if (count == 0) break;
                received += count;
                if (received > length) throw new InvalidDataException("The package exceeds its advertised length.");
                digest.AppendData(buffer.AsSpan(0, count)); await file.WriteAsync(buffer.AsMemory(0, count), ct);
                progress?.Invoke(new(route, received, length));
            }
            if (received != length || !Wire.SecretEquals(Convert.ToHexString(digest.GetHashAndReset()), hash!.ToUpperInvariant()))
                throw new InvalidDataException("Package verification failed.");
        }
    }
}
