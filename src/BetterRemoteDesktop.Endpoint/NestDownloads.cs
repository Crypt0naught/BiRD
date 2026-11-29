using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;
using Microsoft.Net.Http.Headers;

namespace BetterRemoteDesktop.Endpoint;

internal sealed record NestDownloadCommand(string Op, string? Relay = null);
internal sealed record NestDownloadStatus(bool Bundled, string? Relay, string? Url, string? Version, string? Sha256,
    string? ListenAddress = null, int ListenPort = 0, string? LauncherUrl = null);

internal sealed class NestDownloads(string statePath, string viewerPath, string setupPath, Func<string?> configuredRelay, Action? signViewer = null)
{
    internal const string Route = "/download/brd-client.exe";
    internal const string DirectoryRoute = "/download";
    internal const string SetupRoute = "/download/BiRD-Setup.exe";
    internal const string ViewerDirectoryRoute = "/viewer";
    internal const string ViewerFileRoute = "/viewer/brd-client.exe";
    internal const string PreviewRoute = "/download/preview";
    internal const string McpRoute = "/download/mcp";
    // These already-public compatibility links do not follow the Nest app's
    // version. New packages require explicit publication metadata below.
    internal static readonly string[] PreviewFiles = ["BiRD-MCP-1.0.16-preview-win-x64.zip", "BiRD-HostOnly-1.0.15-win-x64.zip", "BiRD-MCP-1.0.22-win-x64.zip", "BiRD-MCP-1.0.23-win-x64.zip", "BiRD-MCP-1.0.24-win-x64.zip", "BiRD-MCP-1.0.25-win-x64.zip", "BiRD-MCP-1.0.28-win-x64.zip", "BiRD-MCP-1.0.30-win-x64.zip", "BiRD-MCP-1.0.33-win-x64.zip", "BiRD-MCP-1.0.36-win-x64.zip", "BiRD-MCP-1.0.37-win-x64.zip", "BiRD-MCP-1.0.38-win-x64.zip", "BiRD-MCP-1.0.39-win-x64.zip", "BiRD-MCP-1.0.72-win-x64.zip", "BiRD-NestSetup-1.0.72-win-x64.exe", "manifest.json"];
    private sealed record PublishedPackage(string Name, string Version, long Length, string Sha256);
    private sealed record PublishedPackages(int Format, bool Preview, PublishedPackage[] Packages);
    private sealed record Settings(string? Relay);
    private readonly object gate = new();
    private Settings? current;
    private readonly Dictionary<string, (long Length, long Written, string Hash)> hashes = new(StringComparer.OrdinalIgnoreCase);

    internal bool IsPublished => PublishedRelay is not null;
    internal string? PublishedRelay { get { lock (gate) return Current.Relay; } }

    internal async Task Serve(HttpContext context)
    {
        bool standalone = context.Request.Path == Route || context.Request.Path.StartsWithSegments(ViewerDirectoryRoute);
        bool setup = !standalone && (context.Request.Path == SetupRoute || File.Exists(setupPath));
        string path = setup ? setupPath : viewerPath;
        string? digest = null;
        try
        {
            lock (gate)
                if (Current.Relay is not null && File.Exists(path)) digest = DownloadHash(path);
        }
        catch (Exception ex) when (StorageError(ex))
        {
            context.Response.StatusCode = 503;
            return;
        }
        if (digest is null) { context.Response.StatusCode = 404; return; }
        await ServeFile(context, path, setup ? "BiRD-Setup.exe" : "brd-client.exe", digest);
    }

    internal static Task ServeFile(HttpContext context, string path, string fileName, string digest)
    {
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        string contentType = fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? "application/zip" : "application/octet-stream";
        return Results.File(path, contentType, fileName,
            lastModified: File.GetLastWriteTimeUtc(path), entityTag: new EntityTagHeaderValue('"' + digest + '"'),
            enableRangeProcessing: true)
            .ExecuteAsync(context);
    }

    internal async Task ServePreview(HttpContext context)
    {
        string? name = context.Request.RouteValues["file"]?.ToString();
        await ServePreviewFile(context, name);
    }

    internal async Task ServeMcp(HttpContext context)
    {
        try
        {
            if (!IsPublished) { context.Response.StatusCode = 404; return; }
            var packages = PublishedPreviewPackages().Where(p => p.Name.StartsWith("BiRD-MCP-", StringComparison.Ordinal)).ToArray();
            // Ambiguous metadata is not permission to choose a newer archive.
            if (packages.Length != 1) { context.Response.StatusCode = 404; return; }
            await ServePreviewFile(context, packages[0].Name, packages[0]);
        }
        catch (Exception ex) when (StorageError(ex) && !context.Response.HasStarted) { context.Response.StatusCode = 503; }
    }

    private PublishedPackage[] PublishedPreviewPackages()
    {
        string manifest = Path.Combine(Path.GetDirectoryName(viewerPath)!, "Preview", "manifest.json");
        if (!File.Exists(manifest)) return [];
        using var input = File.OpenRead(manifest);
        if (input.Length > 8192) throw new InvalidDataException("Published download metadata is too large.");
        var bytes = new byte[8193];
        int length = 0, read;
        while (length < bytes.Length && (read = input.Read(bytes, length, bytes.Length - length)) != 0) length += read;
        if (length > 8192) throw new InvalidDataException("Published download metadata is too large.");
        var published = JsonSerializer.Deserialize<PublishedPackages>(bytes.AsSpan(0, length), Wire.Json);
        if (published is not { Format: 1, Preview: true, Packages.Length: > 0 and <= 16 })
            throw new InvalidDataException("Invalid published download metadata.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in published.Packages)
        {
            if (package is null || !Version.TryParse(package.Version, out var version) || version.ToString() != package.Version ||
                package.Name != $"BiRD-MCP-{version}-win-x64.zip" && package.Name != $"BiRD-NestSetup-{version}-win-x64.exe" ||
                package.Length <= 0 || package.Sha256 is not { Length: 64 } || !package.Sha256.All(Uri.IsHexDigit) || !names.Add(package.Name))
                throw new InvalidDataException("Invalid published download package.");
        }
        return published.Packages;
    }

    internal async Task ServeDownloader(HttpContext context)
    {
        string? package = context.Request.RouteValues["package"]?.ToString();
        string path, digest, servedName;
        try
        {
            lock (gate)
            {
                if (Current.Relay is not { } relay || !File.Exists(viewerPath) || package is not ("client" or "viewer" or "host" or "mcp"))
                { context.Response.StatusCode = 404; return; }
                var origin = new UriBuilder(NestProtocol.AccountUri(relay)) { Path = "/" }.Uri.AbsoluteUri;
                var bootstrap = new DownloadBootstrap(origin, package);
                bootstrap.Validate();
                string key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(origin + "|" + package + "|" + DownloadHash(viewerPath))));
                string directory = Path.Combine(Path.GetDirectoryName(statePath)!, "Downloaders");
                Directory.CreateDirectory(directory);
                bool signed;
                using (var probe = File.OpenRead(viewerPath)) signed = ExecutableOverlay.IsSigned(probe);
                if (signed)
                {
                    path = Path.Combine(directory, key + ".zip");
                    servedName = package == "viewer" ? "BiRD-Viewer-Setup.zip" : "BiRD-Download-" + package + ".zip";
                    if (!File.Exists(path))
                    {
                        string pending = path + "." + Guid.NewGuid().ToString("N") + ".partial";
                        try
                        {
                            using (var zip = ZipFile.Open(pending, ZipArchiveMode.Create))
                            {
                                zip.CreateEntryFromFile(viewerPath, "brd-client.exe", CompressionLevel.NoCompression);
                                using var sidecar = zip.CreateEntry(DownloadBootstrap.SidecarFileName).Open();
                                sidecar.Write(bootstrap.ToJsonBytes());
                            }
                            File.Move(pending, path);
                        }
                        finally { File.Delete(pending); }
                    }
                }
                else
                {
                    path = Path.Combine(directory, key + ".exe");
                    servedName = package == "viewer" ? "BiRD-Viewer-Setup.exe" : "BiRD-Download-" + package + ".exe";
                    if (!File.Exists(path))
                    {
                        string pending = path + "." + Guid.NewGuid().ToString("N") + ".partial";
                        try
                        {
                            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                            using (var template = File.OpenRead(viewerPath)) { template.CopyTo(output); bootstrap.Append(output); output.Flush(true); }
                            File.Move(pending, path);
                        }
                        finally { File.Delete(pending); }
                    }
                }
                digest = DownloadHash(path);
            }
            await ServeFile(context, path, servedName, digest);
        }
        catch (Exception ex) when (StorageError(ex) && !context.Response.HasStarted) { context.Response.StatusCode = 503; }
    }

    internal async Task ServeHost(HttpContext context, string template, string fileName)
    {
        try
        {
            string path = template, digest, servedName = fileName;
            lock (gate)
            {
                using var source = File.OpenRead(template);
                // A public endpoint must never serve an administrator's private ticket.
                if (DeploymentEnvelope.Read(source) is not null)
                    throw new InvalidDataException("The public Host Only template contains a private deployment ticket.");
                var embedded = PublicHostBootstrap.Read(source);
                bool signed = ExecutableOverlay.IsSigned(source);
                if (Current.Relay is { } relay)
                {
                    var bootstrap = new PublicHostBootstrap(1, NestDeploymentSettings.FromAddress(null, relay).Relay);
                    bootstrap.Validate();
                    if (embedded is not null && embedded != bootstrap)
                        throw new InvalidDataException("The public Host Only template belongs to another Nest.");
                    if (embedded is null)
                    {
                        string key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                            bootstrap.Relay + "|" + DownloadHash(template))));
                        string folder = Path.Combine(Path.GetDirectoryName(statePath)!, "Downloaders");
                        Directory.CreateDirectory(folder);
                        if (signed)
                        {
                            path = Path.Combine(folder, "host-" + key + ".zip");
                            servedName = Path.ChangeExtension(fileName, ".zip");
                            if (!File.Exists(path))
                            {
                                string pending = path + "." + Guid.NewGuid().ToString("N") + ".partial";
                                try
                                {
                                    using (var zip = ZipFile.Open(pending, ZipArchiveMode.Create))
                                    {
                                        zip.CreateEntryFromFile(template, fileName, CompressionLevel.NoCompression);
                                        using var sidecar = zip.CreateEntry(PublicHostBootstrap.SidecarFileName).Open();
                                        sidecar.Write(bootstrap.ToJsonBytes());
                                    }
                                    File.Move(pending, path);
                                }
                                finally { File.Delete(pending); }
                            }
                        }
                        else
                        {
                            path = Path.Combine(folder, "host-" + key + ".exe");
                            if (!File.Exists(path))
                            {
                                string pending = path + "." + Guid.NewGuid().ToString("N") + ".partial";
                                try
                                {
                                    using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                                    { source.Position = 0; source.CopyTo(output); bootstrap.Append(output); output.Flush(true); }
                                    File.Move(pending, path);
                                }
                                finally { File.Delete(pending); }
                            }
                        }
                    }
                }
                digest = DownloadHash(path);
            }
            await ServeFile(context, path, servedName, digest);
        }
        catch (Exception ex) when (StorageError(ex) && !context.Response.HasStarted)
        { context.Response.StatusCode = 503; }
    }

    private async Task ServePreviewFile(HttpContext context, string? name, PublishedPackage? published = null)
    {
        try
        {
            if (name is null) { context.Response.StatusCode = 404; return; }
            if (!PreviewFiles.Contains(name, StringComparer.Ordinal))
            {
                published ??= PublishedPreviewPackages().SingleOrDefault(p => p.Name == name);
                if (published is null) { context.Response.StatusCode = 404; return; }
            }
            // Only fixed compatibility links or explicitly published, validated
            // names are admitted. Never inspect a directory for a latest file.
            string path = Path.Combine(Path.GetDirectoryName(viewerPath)!, "Preview", name);
            if (!IsPublished) { context.Response.StatusCode = 404; return; }
            if (!File.Exists(path)) { context.Response.StatusCode = 404; return; }
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked preview files are unsupported.");
            var info = new FileInfo(path);
            string digest = DownloadHash(path);
            if (published is not null && (info.Length != published.Length || !digest.Equals(published.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Published download does not match its metadata.");
            await ServeFile(context, path, name, digest);
        }
        catch (Exception ex) when (StorageError(ex) && !context.Response.HasStarted)
        { context.Response.StatusCode = 503; }
    }

    internal async Task Admin(HttpContext context, string listenAddress, int listenPort)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType()) { context.Response.StatusCode = 415; return; }
        try
        {
            var command = await context.Request.ReadFromJsonAsync<NestDownloadCommand>(Wire.Json, context.RequestAborted);
            if (command is null) { context.Response.StatusCode = 400; return; }
            NestDownloadStatus status;
            lock (gate)
            {
                bool hasSetup = File.Exists(setupPath);
                string path = hasSetup ? setupPath : viewerPath;
                bool bundled = hasSetup || File.Exists(viewerPath);
                switch (command.Op)
                {
                    case "publish" when bundled && command.Relay is { } relay:
                        _ = NestProtocol.AccountUri(relay);
                        signViewer?.Invoke();
                        Save(new Settings(new Uri(relay).AbsoluteUri));
                        break;
                    case "unpublish":
                        Save(new Settings(null));
                        break;
                    case "status":
                        break;
                    default:
                        throw new ArgumentException("A bundled viewer and valid relay URL are required.");
                }
                string? url = Current.Relay is { } address && bundled
                    ? new Uri(NestProtocol.AccountUri(address), hasSetup ? DirectoryRoute + "/" : Route).AbsoluteUri : null;
                string? launcherUrl = Current.Relay is { } launcherRelay && bundled
                    ? new Uri(NestProtocol.AccountUri(launcherRelay), "/download/get/" + (hasSetup ? "client" : "viewer")).AbsoluteUri : null;
                string? version = bundled ? FileVersionInfo.GetVersionInfo(path).ProductVersion : null;
                // Url and Sha256 continue to identify the same final package. The
                // per-Nest launcher is another file and has its own response ETag.
                status = new NestDownloadStatus(bundled, Current.Relay, url, version, bundled ? DownloadHash(path) : null,
                    listenAddress, listenPort, launcherUrl);
            }
            await context.Response.WriteAsJsonAsync(status, Wire.Json, context.RequestAborted);
        }
        catch (ArgumentException) { context.Response.StatusCode = 400; }
        catch (Exception ex) when (StorageError(ex)) { context.Response.StatusCode = 503; }
    }

    internal string DownloadHash(string path)
    {
        lock (gate)
        {
            var info = new FileInfo(path);
            long length = info.Length, written = info.LastWriteTimeUtc.Ticks;
            if (hashes.TryGetValue(path, out var cached) && cached.Length == length && cached.Written == written) return cached.Hash;
            using var download = File.OpenRead(path);
            string hash = Convert.ToHexString(SHA256.HashData(download));
            info.Refresh();
            if (info.Length != length || info.LastWriteTimeUtc.Ticks != written) throw new IOException("Download changed while its checksum was calculated.");
            hashes[path] = (length, written, hash);
            return hash;
        }
    }

    private Settings Current => (current ??= PrivateNestFile.Read<Settings>(statePath, 8192)) ?? new Settings(configuredRelay());
    private void Save(Settings next)
    {
        PrivateNestFile.Write(statePath, next, 8192);
        current = next;
    }
    private static bool StorageError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or JsonException;
}
