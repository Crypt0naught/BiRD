using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BetterRemoteDesktop;
using Microsoft.Net.Http.Headers;

namespace BetterRemoteDesktop.Endpoint;

internal sealed record AndroidRelease(int Format, string Package, string Version, int VersionCode, int MinSdk,
    long Length, string Sha256, string ApkUrl, bool Preview);

internal sealed class NestAndroidDownloads(string bundled, string state, Func<string?> relay, bool television = false)
{
    internal const string Route = "/download/android";
    internal const string TvRoute = "/download/android-tv";
    private readonly string route = television ? TvRoute : Route;
    private readonly ConcurrentDictionary<string, (long Length, long WriteTicks, string Sha256)> verifiedHashes = new(StringComparer.OrdinalIgnoreCase);
    private sealed record Asset(AndroidPayload Payload, string Path, string Route)
    {
        internal AndroidPayloadFile Pin => Payload.Files.Single(f => f.Name == Payload.Apk);
        internal AndroidRelease Metadata => new(1, Payload.Package, Payload.Version, Payload.VersionCode, Payload.MinSdk,
            Pin.Length, Pin.Sha256.ToUpperInvariant(), Route + "/" + Pin.Sha256.ToUpperInvariant() + "/" + Payload.Apk, Payload.Preview);
    }

    internal async Task Setup(HttpContext context)
    {
        try
        {
            if (relay() is not { } address || !File.Exists(System.IO.Path.Combine(bundled, AndroidPayload.ManifestName(television))))
            { context.Response.StatusCode = 404; return; }
            var metadata = CacheCurrent(context.RequestAborted).Metadata;
            string name = television ? "Perch" : "Watcher";
            string scheme = television ? "bird-perch" : "bird-watcher";
            string setup = address.Length <= 512 && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == "wss"
                ? $"<p>After installation, return here to open {name} with this Nest's relay.</p>" +
                  $"<p><a href=\"intent://setup?relay={Uri.EscapeDataString(uri.AbsoluteUri)}#Intent;scheme={scheme};package={metadata.Package};end\">Open {name}</a></p>" +
                  $"<p>Nest address <code>{HtmlEncoder.Default.Encode(uri.AbsoluteUri)}</code></p>"
                : "";
            byte[] page = Encoding.UTF8.GetBytes($"<!doctype html><html lang=\"en\"><meta charset=\"utf-8\">" +
                $"<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>Install {name}</title>" +
                $"<main><h1>Install {name}</h1><p><a href=\"{HtmlEncoder.Default.Encode(metadata.ApkUrl)}\">Download {name} {metadata.Version}</a></p>{setup}</main></html>");
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            context.Response.Headers["Permissions-Policy"] = "accelerometer=(), autoplay=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()";
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength = page.Length;
            if (!HttpMethods.IsHead(context.Request.Method)) await context.Response.Body.WriteAsync(page, context.RequestAborted);
        }
        catch (Exception ex) when (Expected(ex) && !context.Response.HasStarted) { context.Response.StatusCode = 503; }
    }

    internal async Task Manifest(HttpContext context)
    {
        if (relay() is null || !File.Exists(System.IO.Path.Combine(bundled, AndroidPayload.ManifestName(television)))) { context.Response.StatusCode = 404; return; }
        try
        {
            var asset = CacheCurrent(context.RequestAborted);
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(asset.Metadata, Wire.Json);
            string tag = '"' + Convert.ToHexString(SHA256.HashData(json)) + '"';
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers.ETag = tag;
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (context.Request.Headers.IfNoneMatch.ToString() == tag) { context.Response.StatusCode = 304; return; }
            context.Response.ContentType = "application/json"; context.Response.ContentLength = json.Length;
            if (!HttpMethods.IsHead(context.Request.Method)) await context.Response.Body.WriteAsync(json, context.RequestAborted);
        }
        catch (Exception ex) when (Expected(ex) && !context.Response.HasStarted) { context.Response.StatusCode = 503; }
    }

    internal async Task Apk(HttpContext context)
    {
        string? hash = context.Request.RouteValues["sha256"]?.ToString();
        if (relay() is null || hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigit)) { context.Response.StatusCode = 404; return; }
        try
        {
            hash = hash.ToUpperInvariant();
            string generation = Generation(hash);
            if (!Directory.Exists(generation))
            {
                // Also allow a cold request for the current APK; all other hashes stay inaccessible.
                if (!File.Exists(System.IO.Path.Combine(bundled, AndroidPayload.ManifestName(television)))) { context.Response.StatusCode = 404; return; }
                var current = AndroidClientStore.Current(bundled, state, television);
                if (!current.Payload.Files.Single(f => f.Name == current.Payload.Apk).Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase))
                { context.Response.StatusCode = 404; return; }
                CacheCurrent(context.RequestAborted);
            }
            var asset = ReadGeneration(hash);
            using var file = OpenVerified(asset);
            context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            await Results.File(file, "application/vnd.android.package-archive", asset.Payload.Apk,
                entityTag: new EntityTagHeaderValue('"' + hash + '"'), enableRangeProcessing: true).ExecuteAsync(context);
        }
        catch (Exception ex) when (Expected(ex) && !context.Response.HasStarted) { context.Response.StatusCode = 503; }
    }

    private string Generation(string hash) => System.IO.Path.Combine(state, AndroidClientStore.StoreName(television), "packages", hash);
    private Asset ReadGeneration(string hash)
    {
        string folder = Generation(hash);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked APK generations are unsupported.");
        var payload = AndroidPayload.Load(folder, television);
        if (!payload.Files.Single(f => f.Name == payload.Apk).Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase)) throw new IOException("APK generation checksum mismatch.");
        return new(payload, System.IO.Path.Combine(folder, payload.Apk), route);
    }
    private FileStream OpenVerified(Asset asset)
    {
        if ((File.GetAttributes(asset.Path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked APK files are unsupported.");
        var info = new FileInfo(asset.Path);
        long writeTicks = info.LastWriteTimeUtc.Ticks;
        var file = File.Open(asset.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (file.Length != asset.Pin.Length) throw new IOException("APK checksum mismatch.");
            if (verifiedHashes.TryGetValue(asset.Path, out var cached) && cached.Length == file.Length &&
                cached.WriteTicks == writeTicks && cached.Sha256.Equals(asset.Pin.Sha256, StringComparison.OrdinalIgnoreCase))
                return file;
            string digest = Convert.ToHexString(SHA256.HashData(file));
            if (!digest.Equals(asset.Pin.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("APK checksum mismatch.");
            verifiedHashes[asset.Path] = (file.Length, writeTicks, digest);
            file.Position = 0; return file;
        }
        catch { file.Dispose(); throw; }
    }
    private Asset CacheCurrent(CancellationToken cancellation)
    {
        var current = AndroidClientStore.Current(bundled, state, television);
        var original = new Asset(current.Payload, current.ApkPath, route);
        string hash = original.Pin.Sha256.ToUpperInvariant(), target = Generation(hash);
        if (!Directory.Exists(target))
        {
            using var source = OpenVerified(original);
            string parent = System.IO.Path.GetDirectoryName(target)!; Directory.CreateDirectory(parent);
            string pending = System.IO.Path.Combine(parent, "download-pending-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(pending);
            try
            {
                using (var file = new FileStream(System.IO.Path.Combine(pending, original.Payload.Apk), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { source.CopyTo(file); file.Flush(true); }
                using (var file = new FileStream(System.IO.Path.Combine(pending, AndroidPayload.ManifestName(television)), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { file.Write(JsonSerializer.SerializeToUtf8Bytes(original.Payload, Wire.Json)); file.Flush(true); }
                cancellation.ThrowIfCancellationRequested();
                try { Directory.Move(pending, target); }
                catch (IOException) when (Directory.Exists(target)) { /* Another request materialized this exact hash. */ }
            }
            finally
            {
                if (Directory.Exists(pending))
                { File.Delete(System.IO.Path.Combine(pending, original.Payload.Apk)); File.Delete(System.IO.Path.Combine(pending, AndroidPayload.ManifestName(television))); Directory.Delete(pending); }
            }
        }
        var cached = ReadGeneration(hash);
        if (cached.Payload.Package != original.Payload.Package || cached.Payload.VersionCode != original.Payload.VersionCode || cached.Payload.Version != original.Payload.Version || cached.Payload.MinSdk != original.Payload.MinSdk)
            throw new IOException("APK metadata conflicts with the immutable generation.");
        using var verified = OpenVerified(cached);
        return cached;
    }
    private static bool Expected(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException;
}
