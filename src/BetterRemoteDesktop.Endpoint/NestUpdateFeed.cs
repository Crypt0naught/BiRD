using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed class NestUpdateFeed(string directory, NestDownloads downloads, Func<string?, Enrollment?> findHost)
{
    internal const string Route = "/download/updates/{component}/{file}";

    internal async Task Serve(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        string? component = context.Request.RouteValues["component"] as string;
        string? file = context.Request.RouteValues["file"] as string;
        if (component is not (BrdUpdate.Viewer or BrdUpdate.Service) || file is null || !NestHttp.SecureRequest(context))
        { context.Response.StatusCode = 404; return; }

        if (component == BrdUpdate.Service)
        {
            var authorization = context.Request.Headers.Authorization.ToString();
            var host = findHost(context.Request.Headers["X-BiRD-Host"].ToString());
            if (host is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                !Wire.SecretEquals(authorization[7..], host.HostKey))
            { context.Response.StatusCode = 403; return; }
        }
        else if (!downloads.IsPublished) { context.Response.StatusCode = 404; return; }

        bool manifest = file == "manifest.json";
        if (!manifest)
        {
            string extension = BrdUpdate.Extension(component);
            if (file.Length != 64 + extension.Length || !file.EndsWith(extension, StringComparison.Ordinal) || !BrdUpdate.IsHash(file[..64]))
            { context.Response.StatusCode = 404; return; }
            file = file[..64].ToUpperInvariant() + extension;
        }
        string path = Path.Combine(directory, component, file);
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || (manifest && info.Length > BrdUpdate.ManifestLimit))
        { context.Response.StatusCode = 404; return; }
        await Results.File(path, manifest ? "application/json" : "application/octet-stream", enableRangeProcessing: !manifest).ExecuteAsync(context);
    }
}
