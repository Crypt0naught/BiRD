using System.Collections.Concurrent;
using System.Drawing.Printing;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed partial class WorkstationResourceServer
{
    private static string NormalizeRootPath(string root)
    {
        string full = Path.GetFullPath(root);
        string? driveRoot = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(driveRoot) && string.Equals(full, driveRoot, StringComparison.OrdinalIgnoreCase))
            return driveRoot;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static async Task HandleFileShareStreamingPutAsync(Stream stream, LocalWorkstationResource resource, HttpRequestHead head, CancellationToken stop)
    {
        using var ctrlTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        ctrlTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        string root = NormalizeRootPath(resource.Target);
        if (IsCrossSiteRequest(head.Headers))
        {
            await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Cross-site upload blocked."), ctrlTimeout.Token).ConfigureAwait(false);
            return;
        }
        if (!Directory.Exists(root))
        {
            await WriteSimpleResponseAsync(stream, 404, "Not Found", "text/plain", Encoding.UTF8.GetBytes("Share folder not found."), ctrlTimeout.Token).ConfigureAwait(false);
            return;
        }
        if (resource.AccessMode != HostResourceProtocol.AccessReadWrite)
        {
            if (head.Headers.TryGetValue("Content-Length", out var roCl) &&
                long.TryParse(roCl, NumberStyles.Integer, CultureInfo.InvariantCulture, out long roLen) &&
                roLen is > 0 and <= 65536)
            {
                try
                {
                    byte[] drain = new byte[(int)roLen];
                    using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    drainCts.CancelAfter(TimeSpan.FromSeconds(2));
                    await stream.ReadExactlyAsync(drain, drainCts.Token).ConfigureAwait(false);
                }
                catch { }
            }
            await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("This share is read-only."), ctrlTimeout.Token).ConfigureAwait(false);
            return;
        }

        string relPath = Uri.UnescapeDataString(head.Path).TrimStart('/');
        if (relPath.StartsWith("DavWWWRoot", StringComparison.OrdinalIgnoreCase))
            relPath = relPath["DavWWWRoot".Length..].TrimStart('/');
        if (!TryResolveConfinedPath(root, relPath, out string? fullPath) || string.IsNullOrEmpty(fullPath))
        {
            await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Invalid path."), ctrlTimeout.Token).ConfigureAwait(false);
            return;
        }
        if (Directory.Exists(fullPath))
        {
            await WriteSimpleResponseAsync(stream, 409, "Conflict", "text/plain", Encoding.UTF8.GetBytes("Target is a directory."), ctrlTimeout.Token).ConfigureAwait(false);
            return;
        }

        bool isChunked = head.Headers.TryGetValue("Transfer-Encoding", out var te) &&
            te.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        bool hasContentLength = head.Headers.TryGetValue("Content-Length", out var clText) &&
            long.TryParse(clText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long expectedLength) && expectedLength >= 0;

        if ((isChunked || (hasContentLength && long.Parse(clText!, CultureInfo.InvariantCulture) > 0)) &&
            head.Headers.TryGetValue("Expect", out var expect) &&
            expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ctrlTimeout.Token).ConfigureAwait(false);
            await stream.FlushAsync(ctrlTimeout.Token).ConfigureAwait(false);
        }

        string parent = Path.GetDirectoryName(fullPath)!;
        if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
        string tmpPath = Path.Combine(parent, $".bird-tmp-{Guid.NewGuid():N}");
        bool committed = false;
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                if (isChunked)
                {
                    await StreamChunkedBodyToFileAsync(stream, fs, stop).ConfigureAwait(false);
                }
                else if (hasContentLength)
                {
                    long remaining = long.Parse(clText!, CultureInfo.InvariantCulture);
                    byte[] buf = new byte[65536];
                    while (remaining > 0)
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        idle.CancelAfter(TimeSpan.FromSeconds(60));
                        int toRead = (int)Math.Min(buf.Length, remaining);
                        int r = await stream.ReadAsync(buf.AsMemory(0, toRead), idle.Token).ConfigureAwait(false);
                        if (r == 0) throw new EndOfStreamException("Upload truncated before Content-Length reached.");
                        await fs.WriteAsync(buf.AsMemory(0, r), idle.Token).ConfigureAwait(false);
                        remaining -= r;
                    }
                }
                using var flushTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                flushTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                await fs.FlushAsync(flushTimeout.Token).ConfigureAwait(false);
            }
            File.Move(tmpPath, fullPath, overwrite: true);
            committed = true;
            using var respTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            respTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            await WriteSimpleResponseAsync(stream, 201, "Created", "text/plain", [], respTimeout.Token).ConfigureAwait(false);
        }
        finally
        {
            if (!committed)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static async Task StreamChunkedBodyToFileAsync(Stream stream, FileStream fs, CancellationToken stop)
    {
        byte[] one = new byte[1];
        byte[] buf = new byte[65536];
        var line = new StringBuilder(32);

        async Task<string?> ReadLineAsync()
        {
            line.Clear();
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            while (line.Length < 128)
            {
                int r = await stream.ReadAsync(one, idle.Token).ConfigureAwait(false);
                if (r == 0) return null;
                char c = (char)one[0];
                if (c == '\n')
                {
                    if (line.Length > 0 && line[^1] == '\r') line.Length--;
                    return line.ToString();
                }
                line.Append(c);
            }
            throw new InvalidDataException("Chunk header line too long.");
        }

        while (true)
        {
            string? sizeLine = await ReadLineAsync().ConfigureAwait(false);
            if (sizeLine is null) break;
            int semi = sizeLine.IndexOf(';');
            string hex = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
            if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long chunkSize) || chunkSize < 0)
                throw new InvalidDataException("Invalid chunked encoding size.");
            if (chunkSize == 0)
            {
                while (true)
                {
                    string? trailer = await ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrEmpty(trailer)) break;
                }
                break;
            }
            long rem = chunkSize;
            while (rem > 0)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                int toRead = (int)Math.Min(buf.Length, rem);
                int r = await stream.ReadAsync(buf.AsMemory(0, toRead), idle.Token).ConfigureAwait(false);
                if (r == 0) throw new EndOfStreamException("Chunked upload truncated.");
                await fs.WriteAsync(buf.AsMemory(0, r), idle.Token).ConfigureAwait(false);
                rem -= r;
            }
            _ = await ReadLineAsync().ConfigureAwait(false);
        }
    }

    private static async Task<byte[]> ReadChunkedBodyAsync(Stream stream, int maxBodyBytes, CancellationToken ct)
    {
        using var body = new MemoryStream();
        byte[] one = new byte[1];
        var line = new StringBuilder(32);

        async Task<string?> ReadLineAsync()
        {
            line.Clear();
            while (line.Length < 128)
            {
                int r = await stream.ReadAsync(one, ct).ConfigureAwait(false);
                if (r == 0) return null;
                char c = (char)one[0];
                if (c == '\n')
                {
                    if (line.Length > 0 && line[^1] == '\r') line.Length--;
                    return line.ToString();
                }
                line.Append(c);
            }
            throw new InvalidDataException("Chunk header line too long.");
        }

        while (true)
        {
            string? sizeLine = await ReadLineAsync().ConfigureAwait(false);
            if (sizeLine is null) break;
            int semi = sizeLine.IndexOf(';');
            string hex = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
            if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int chunkSize) || chunkSize < 0)
                throw new InvalidDataException("Invalid chunked encoding size.");
            if (chunkSize == 0)
            {
                // Consume optional trailer headers until blank line.
                while (true)
                {
                    string? trailer = await ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrEmpty(trailer)) break;
                }
                break;
            }
            if (body.Length + chunkSize > maxBodyBytes)
                throw new InvalidDataException("Chunked request payload exceeds 64 MiB limit.");
            byte[] chunk = new byte[chunkSize];
            await stream.ReadExactlyAsync(chunk, ct).ConfigureAwait(false);
            body.Write(chunk, 0, chunk.Length);
            _ = await ReadLineAsync().ConfigureAwait(false); // Trailing CRLF after chunk data
        }
        return body.ToArray();
    }

    // --- 1. File Share Handler (WebDAV + JSON API + HTML Browser) ---
    private static async Task HandleFileShareAsync(Stream stream, LocalWorkstationResource resource, HttpRequestData req, CancellationToken ct, CancellationToken stop)
    {
        string root = NormalizeRootPath(resource.Target);
        if (!Directory.Exists(root))
        {
            await WriteSimpleResponseAsync(stream, 404, "Not Found", "text/plain", Encoding.UTF8.GetBytes("Share folder not found."), ct).ConfigureAwait(false);
            return;
        }

        bool readWrite = resource.AccessMode == HostResourceProtocol.AccessReadWrite;
        string relPath = Uri.UnescapeDataString(req.Path).TrimStart('/');
        if (relPath.StartsWith("DavWWWRoot", StringComparison.OrdinalIgnoreCase))
            relPath = relPath["DavWWWRoot".Length..].TrimStart('/');

        if (!TryResolveConfinedPath(root, relPath, out string? fullPath))
        {
            await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Invalid path."), ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "OPTIONS")
        {
            string allow = readWrite
                ? "OPTIONS, GET, HEAD, PROPFIND, PROPPATCH, PUT, DELETE, MKCOL, MOVE, LOCK, UNLOCK, POST"
                : "OPTIONS, GET, HEAD, PROPFIND";
            await WriteHeadersAndBodyAsync(stream, 200, "OK", [
                ("Allow", allow),
                ("DAV", readWrite ? "1, 2" : "1"),
                ("MS-Author-Via", "DAV"),
                ("Accept-Ranges", "bytes")
            ], [], ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "PROPFIND")
        {
            bool depthZero = req.Headers.TryGetValue("Depth", out var depthVal) &&
                string.Equals(depthVal.Trim(), "0", StringComparison.Ordinal);
            string xml = BuildWebDavPropfindXml(root, fullPath!, req.Path, depthZero);
            if (xml.Length == 0)
            {
                await WriteSimpleResponseAsync(stream, 404, "Not Found", "text/plain", [], ct).ConfigureAwait(false);
                return;
            }
            await WriteSimpleResponseAsync(stream, 207, "Multi-Status", "application/xml; charset=utf-8", Encoding.UTF8.GetBytes(xml), ct).ConfigureAwait(false);
            return;
        }

        if (req.Method is "GET" or "HEAD")
        {
            if (Directory.Exists(fullPath))
            {
                bool wantJson = string.Equals(ParseQueryParam(req.Query, "format"), "json", StringComparison.OrdinalIgnoreCase);
                if (wantJson)
                {
                    byte[] json = BuildDirectoryListingJson(resource, fullPath!, relPath, readWrite);
                    await WriteSimpleResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", req.Method == "HEAD" ? [] : json, ct, json.Length).ConfigureAwait(false);
                    return;
                }
                byte[] html = Encoding.UTF8.GetBytes(BuildDirectoryListingHtml(resource, root, fullPath!, relPath, readWrite));
                await WriteSimpleResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", req.Method == "HEAD" ? [] : html, ct, html.Length).ConfigureAwait(false);
                return;
            }
            if (File.Exists(fullPath))
            {
                var info = new FileInfo(fullPath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", [], ct).ConfigureAwait(false);
                    return;
                }
                string mime = GuessContentType(fullPath);
                if (req.Method == "HEAD")
                {
                    await WriteHeadersAndBodyAsync(stream, 200, "OK", [
                        ("Content-Type", mime),
                        ("Accept-Ranges", "bytes"),
                        ("Last-Modified", info.LastWriteTimeUtc.ToString("R", CultureInfo.InvariantCulture)),
                        ("X-Content-Type-Options", "nosniff")
                    ], [], ct, info.Length).ConfigureAwait(false);
                    return;
                }
                req.Headers.TryGetValue("Range", out string? rangeHeader);
                await StreamFileResponseAsync(stream, fullPath, mime, rangeHeader, stop).ConfigureAwait(false);
                return;
            }
            await WriteSimpleResponseAsync(stream, 404, "Not Found", "text/plain", Encoding.UTF8.GetBytes("File not found."), ct).ConfigureAwait(false);
            return;
        }

        if (!readWrite)
        {
            await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("This share is read-only."), ct).ConfigureAwait(false);
            return;
        }
        if (IsCrossSiteRequest(req.Headers))
        {
            await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Cross-site write blocked."), ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "MKCOL")
        {
            Directory.CreateDirectory(fullPath!);
            await WriteSimpleResponseAsync(stream, 201, "Created", "text/plain", [], ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "PUT")
        {
            if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
            {
                await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Cannot overwrite share root."), ct).ConfigureAwait(false);
                return;
            }
            string parent = Path.GetDirectoryName(fullPath!)!;
            if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
            await File.WriteAllBytesAsync(fullPath!, req.Body, ct).ConfigureAwait(false);
            await WriteSimpleResponseAsync(stream, 201, "Created", "text/plain", [], ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "DELETE")
        {
            if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
            {
                await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Cannot delete share root."), ct).ConfigureAwait(false);
                return;
            }
            if (File.Exists(fullPath)) File.Delete(fullPath);
            else if (Directory.Exists(fullPath))
                Directory.Delete(fullPath, recursive: true);
            await WriteSimpleResponseAsync(stream, 204, "No Content", "text/plain", [], ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "MOVE")
        {
            if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
            {
                await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Cannot move share root."), ct).ConfigureAwait(false);
                return;
            }
            if (!req.Headers.TryGetValue("Destination", out var destRaw) || string.IsNullOrWhiteSpace(destRaw))
            {
                await WriteSimpleResponseAsync(stream, 400, "Bad Request", "text/plain", Encoding.UTF8.GetBytes("Missing Destination header."), ct).ConfigureAwait(false);
                return;
            }
            string destRawTrimmed = destRaw.Trim();
            string destPathText;
            int schemeIdx = destRawTrimmed.IndexOf("://", StringComparison.Ordinal);
            if (schemeIdx > 0)
            {
                int pathStart = destRawTrimmed.IndexOf('/', schemeIdx + 3);
                destPathText = pathStart >= 0 ? destRawTrimmed[pathStart..] : "/";
            }
            else
            {
                destPathText = destRawTrimmed;
            }
            string destRel = Uri.UnescapeDataString(destPathText).TrimStart('/');
            if (destRel.StartsWith("DavWWWRoot", StringComparison.OrdinalIgnoreCase))
                destRel = destRel["DavWWWRoot".Length..].TrimStart('/');
            if (!TryResolveConfinedPath(root, destRel, out string? destFull) || string.IsNullOrEmpty(destFull) ||
                string.Equals(destFull, root, StringComparison.OrdinalIgnoreCase) ||
                destFull.StartsWith(fullPath! + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Invalid destination path."), ct).ConfigureAwait(false);
                return;
            }
            bool overwrite = !req.Headers.TryGetValue("Overwrite", out var ov) || !string.Equals(ov.Trim(), "F", StringComparison.OrdinalIgnoreCase);
            bool existed = File.Exists(destFull) || Directory.Exists(destFull);
            if (existed && !overwrite)
            {
                await WriteSimpleResponseAsync(stream, 412, "Precondition Failed", "text/plain", [], ct).ConfigureAwait(false);
                return;
            }
            if (File.Exists(fullPath))
            {
                string? destParent = Path.GetDirectoryName(destFull);
                if (!string.IsNullOrEmpty(destParent) && !Directory.Exists(destParent)) Directory.CreateDirectory(destParent);
                File.Move(fullPath, destFull, overwrite: overwrite);
                await WriteSimpleResponseAsync(stream, existed ? 204 : 201, existed ? "No Content" : "Created", "text/plain", [], ct).ConfigureAwait(false);
                return;
            }
            if (Directory.Exists(fullPath))
            {
                if (existed && overwrite)
                {
                    if (Directory.Exists(destFull)) Directory.Delete(destFull, recursive: true);
                    else if (File.Exists(destFull)) File.Delete(destFull);
                }
                Directory.Move(fullPath, destFull);
                await WriteSimpleResponseAsync(stream, existed ? 204 : 201, existed ? "No Content" : "Created", "text/plain", [], ct).ConfigureAwait(false);
                return;
            }
            await WriteSimpleResponseAsync(stream, 404, "Not Found", "text/plain", [], ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "LOCK")
        {
            string token = "opaquelocktoken:" + Guid.NewGuid().ToString("D");
            string lockXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:prop xmlns:D=\"DAV:\"><D:lockdiscovery><D:activelock>" +
                "<D:locktype><D:write/></D:locktype><D:lockscope><D:exclusive/></D:lockscope><D:depth>0</D:depth>" +
                "<D:timeout>Second-600</D:timeout><D:locktoken><D:href>" + token + "</D:href></D:locktoken>" +
                "</D:activelock></D:lockdiscovery></D:prop>";
            await WriteHeadersAndBodyAsync(stream, 200, "OK", [
                ("Content-Type", "application/xml; charset=utf-8"),
                ("Lock-Token", "<" + token + ">")
            ], Encoding.UTF8.GetBytes(lockXml), ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "UNLOCK")
        {
            await WriteSimpleResponseAsync(stream, 204, "No Content", "text/plain", [], ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "PROPPATCH")
        {
            string href = string.IsNullOrEmpty(req.Path) ? "/" : req.Path;
            string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\"><D:response><D:href>" +
                HtmlEncoder.Default.Encode(href) + "</D:href><D:propstat><D:prop/><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>";
            await WriteSimpleResponseAsync(stream, 207, "Multi-Status", "application/xml; charset=utf-8", Encoding.UTF8.GetBytes(xml), ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "POST")
        {
            // Simple browser upload support (?upload=<filename>)
            string? fileName = ParseQueryParam(req.Query, "upload");
            if (string.IsNullOrWhiteSpace(fileName) || fileName != Path.GetFileName(fileName) ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !Directory.Exists(fullPath))
            {
                await WriteSimpleResponseAsync(stream, 400, "Bad Request", "text/plain", Encoding.UTF8.GetBytes("Invalid upload target."), ct).ConfigureAwait(false);
                return;
            }
            string dest = Path.Combine(fullPath!, fileName);
            if (!TryResolveConfinedPath(root, Path.GetRelativePath(root, dest), out string? safeDest))
            {
                await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", [], ct).ConfigureAwait(false);
                return;
            }
            await File.WriteAllBytesAsync(safeDest!, req.Body, ct).ConfigureAwait(false);
            await WriteSimpleResponseAsync(stream, 201, "Created", "text/plain", Encoding.UTF8.GetBytes("Uploaded."), ct).ConfigureAwait(false);
            return;
        }

        await WriteSimpleResponseAsync(stream, 405, "Method Not Allowed", "text/plain", [], ct).ConfigureAwait(false);
    }

    internal static bool TryResolveConfinedPath(string root, string relativePath, out string? resolved)
    {
        resolved = null;
        string normalizedRoot = NormalizeRootPath(root);
        if (relativePath.Contains('\0')) return false;
        string rootPrefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot : normalizedRoot + Path.DirectorySeparatorChar;
        string combined = string.IsNullOrEmpty(relativePath)
            ? normalizedRoot
            : Path.GetFullPath(Path.Combine(rootPrefix, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
            !combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        // Walk existing segments inside root to reject reparse points / symlink escapes.
        string check = combined;
        while (check.Length >= normalizedRoot.Length)
        {
            if (File.Exists(check) || Directory.Exists(check))
            {
                if ((File.GetAttributes(check) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            if (check.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)) break;
            string? parent = Path.GetDirectoryName(check);
            if (string.IsNullOrEmpty(parent) || parent == check) break;
            check = parent;
        }

        resolved = combined;
        return true;
    }

    private static string BuildWebDavPropfindXml(string root, string targetPath, string requestPath, bool depthZero = false)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\">");
        string baseHref = string.IsNullOrEmpty(requestPath) ? "/" : requestPath;
        if (Directory.Exists(targetPath))
        {
            if (!baseHref.EndsWith('/')) baseHref += "/";
            AppendDavEntry(sb, baseHref, Path.GetFileName(targetPath), isDir: true, 0, Directory.GetCreationTimeUtc(targetPath), Directory.GetLastWriteTimeUtc(targetPath));
            if (!depthZero)
            {
                foreach (var dir in Directory.EnumerateDirectories(targetPath))
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                    string name = Path.GetFileName(dir);
                    AppendDavEntry(sb, baseHref + Uri.EscapeDataString(name) + "/", name, isDir: true, 0, Directory.GetCreationTimeUtc(dir), Directory.GetLastWriteTimeUtc(dir));
                }
                foreach (var file in Directory.EnumerateFiles(targetPath))
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    var info = new FileInfo(file);
                    AppendDavEntry(sb, baseHref + Uri.EscapeDataString(info.Name), info.Name, isDir: false, info.Length, info.CreationTimeUtc, info.LastWriteTimeUtc);
                }
            }
        }
        else if (File.Exists(targetPath))
        {
            var info = new FileInfo(targetPath);
            AppendDavEntry(sb, baseHref, info.Name, isDir: false, info.Length, info.CreationTimeUtc, info.LastWriteTimeUtc);
        }
        else return "";
        sb.Append("</D:multistatus>");
        return sb.ToString();
    }

    private static void AppendDavEntry(StringBuilder sb, string href, string displayName, bool isDir, long length, DateTime createdUtc, DateTime modifiedUtc)
    {
        sb.Append("<D:response><D:href>").Append(HtmlEncoder.Default.Encode(href)).Append("</D:href><D:propstat><D:prop>");
        sb.Append("<D:displayname>").Append(HtmlEncoder.Default.Encode(displayName)).Append("</D:displayname>");
        sb.Append("<D:creationdate>").Append(createdUtc.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("</D:creationdate>");
        sb.Append("<D:getlastmodified>").Append(modifiedUtc.ToString("R")).Append("</D:getlastmodified>");
        if (isDir) sb.Append("<D:resourcetype><D:collection/></D:resourcetype>");
        else sb.Append("<D:resourcetype/><D:getcontentlength>").Append(length).Append("</D:getcontentlength>");
        sb.Append("</D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>");
    }

    private static string BuildDirectoryListingHtml(LocalWorkstationResource resource, string root, string dir, string relPath, bool readWrite)
    {
        var enc = HtmlEncoder.Default;
        string title = enc.Encode(resource.Name);
        string current = "/" + relPath.Trim('/');
        if (!current.EndsWith('/')) current += "/";
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>");
        sb.Append($"<title>{title} — BiRD File Share</title>");
        sb.Append("<style>body{font-family:Segoe UI,sans-serif;max-width:900px;margin:24px auto;padding:0 16px;background:#11141a;color:#e6edf3}a{color:#58a6ff;text-decoration:none}a:hover{text-decoration:underline}table{width:100%;border-collapse:collapse;margin-top:14px}th,td{text-align:left;padding:8px 10px;border-bottom:1px solid #262c36}th{color:#8b949e}.badge{background:#1f6feb;color:#fff;padding:2px 8px;border-radius:12px;font-size:12px}</style></head><body>");
        sb.Append($"<h2>{title} <span class='badge'>{(readWrite ? "Read / Write" : "Read Only")}</span></h2><p>Path: <code>{enc.Encode(current)}</code></p>");
        if (readWrite)
        {
            sb.Append("<div style='margin:12px 0;padding:10px;background:#161b22;border:1px solid #30363d;border-radius:6px'>");
            sb.Append("<input type='file' id='f'> <button onclick='up()'>Upload File</button> <span id='st'></span></div>");
            sb.Append("<script>async function up(){const i=document.getElementById('f');if(!i.files.length)return;const f=i.files[0];document.getElementById('st').textContent='Uploading...';const r=await fetch(location.pathname+'?upload='+encodeURIComponent(f.name),{method:'POST',body:f});if(r.ok)location.reload();else document.getElementById('st').textContent='Failed: '+r.status;}</script>");
        }
        sb.Append("<table><thead><tr><th>Name</th><th>Size</th><th>Modified</th></tr></thead><tbody>");
        if (!string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
            sb.Append("<tr><td><a href='../'>.. (Parent)</a></td><td>—</td><td>—</td></tr>");
        foreach (var d in Directory.EnumerateDirectories(dir).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;
            string n = Path.GetFileName(d);
            sb.Append($"<tr><td>&#128193; <a href='{Uri.EscapeDataString(n)}/'>{enc.Encode(n)}/</a></td><td>—</td><td>{Directory.GetLastWriteTime(d):yyyy-MM-dd HH:mm}</td></tr>");
        }
        foreach (var f in Directory.EnumerateFiles(dir).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) continue;
            var fi = new FileInfo(f);
            sb.Append($"<tr><td>&#128196; <a href='{Uri.EscapeDataString(fi.Name)}'>{enc.Encode(fi.Name)}</a></td><td>{fi.Length:N0} B</td><td>{fi.LastWriteTime:yyyy-MM-dd HH:mm}</td></tr>");
        }
        sb.Append("</tbody></table></body></html>");
        return sb.ToString();
    }

}
