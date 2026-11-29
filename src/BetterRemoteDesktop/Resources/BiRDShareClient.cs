using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Xml.Linq;

namespace BetterRemoteDesktop;

public sealed record BiRDShareEntry(
    string Name,
    bool IsDirectory,
    long Size,
    DateTimeOffset ModifiedUtc,
    DateTimeOffset CreatedUtc);

public sealed record BiRDShareListing(
    string ShareName,
    bool ReadWrite,
    string Path,
    IReadOnlyList<BiRDShareEntry> Entries);

public sealed record BiRDTransferProgress(
    string CurrentItem,
    long BytesTransferred,
    long TotalBytes,
    int FilesCompleted,
    int TotalFiles,
    double BytesPerSecond);

// Direct 64-bit streaming client for BiRD's WireGuard-bound file-share server.
// Replaces Windows WebClient (DavWWWRoot) with zero 50 MB / 4 GB caps and zero RAM buffering.
public sealed class BiRDShareClient : IDisposable
{
    private readonly HttpClient http;
    private readonly Uri baseUri;
    private bool disposed;

    public string ShareName { get; }
    public bool ReadWrite { get; }
    public Uri BaseUri => baseUri;

    public BiRDShareClient(string baseUrl, string shareName, bool readWrite)
    {
        string normalized = baseUrl.Trim().TrimEnd('/') + "/";
        baseUri = new Uri(normalized, UriKind.Absolute);
        ShareName = shareName;
        ReadWrite = readWrite;

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false
        };
        http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("BiRDShareClient/1.0");
    }

    public Uri BuildUri(string relativePath, string? query = null)
    {
        string clean = NormalizeRelativePath(relativePath);
        string encoded = string.IsNullOrEmpty(clean)
            ? ""
            : string.Join("/", clean.Split('/').Select(Uri.EscapeDataString));
        string url = baseUri.AbsoluteUri + encoded;
        if (!string.IsNullOrEmpty(query))
            url += query.StartsWith('?') ? query : "?" + query;
        return new Uri(url, UriKind.Absolute);
    }

    public static string NormalizeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return "";
        var parts = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);
        foreach (var p in parts)
        {
            if (p == ".") continue;
            if (p == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); continue; }
            stack.Add(p);
        }
        return string.Join("/", stack);
    }

    public static string CombineRelativePath(string parent, string child)
    {
        string p = NormalizeRelativePath(parent);
        string c = child.Replace('\\', '/').Trim('/');
        return string.IsNullOrEmpty(p) ? c : string.IsNullOrEmpty(c) ? p : p + "/" + c;
    }

    public async Task<BiRDShareListing> ListDirectoryAsync(string relativePath, CancellationToken ct)
    {
        string clean = NormalizeRelativePath(relativePath);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(20));

        // Prefer fast JSON listing (?format=json); fall back to WebDAV PROPFIND for older BiRD hosts.
        using var jsonReq = new HttpRequestMessage(HttpMethod.Get, BuildUri(clean, "format=json"));
        using var jsonResp = await http.SendAsync(jsonReq, HttpCompletionOption.ResponseContentRead, reqCts.Token).ConfigureAwait(false);
        if (jsonResp.IsSuccessStatusCode &&
            jsonResp.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            using var doc = await JsonDocument.ParseAsync(await jsonResp.Content.ReadAsStreamAsync(reqCts.Token).ConfigureAwait(false), cancellationToken: reqCts.Token).ConfigureAwait(false);
            var root = doc.RootElement;
            string shareName = root.TryGetProperty("shareName", out var sn) ? sn.GetString() ?? ShareName : ShareName;
            bool rw = root.TryGetProperty("readWrite", out var rwEl) ? rwEl.GetBoolean() : ReadWrite;
            var entries = new List<BiRDShareEntry>();
            if (root.TryGetProperty("entries", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    string name = el.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    if (!IsSafeEntryName(name)) continue;
                    bool isDir = el.TryGetProperty("isDirectory", out var dEl) && dEl.GetBoolean();
                    long size = el.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long sv) ? sv : 0;
                    DateTimeOffset mod = el.TryGetProperty("modifiedUtc", out var mEl) && DateTimeOffset.TryParse(mEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var mv) ? mv : DateTimeOffset.UtcNow;
                    DateTimeOffset cre = el.TryGetProperty("createdUtc", out var cEl) && DateTimeOffset.TryParse(cEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var cv) ? cv : mod;
                    entries.Add(new BiRDShareEntry(name, isDir, size, mod, cre));
                }
            }
            return new BiRDShareListing(shareName, rw, clean, entries);
        }

        if (jsonResp.StatusCode == HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException("Access denied by host share.");
        if (jsonResp.StatusCode == HttpStatusCode.NotFound)
            throw new DirectoryNotFoundException("Remote folder not found.");

        // Fallback: WebDAV PROPFIND Depth: 1 (compatible with older BiRD hosts)
        return await ListDirectoryViaPropfindAsync(clean, reqCts.Token).ConfigureAwait(false);
    }

    private async Task<BiRDShareListing> ListDirectoryViaPropfindAsync(string cleanPath, CancellationToken ct)
    {
        using var propReq = new HttpRequestMessage(new HttpMethod("PROPFIND"), BuildUri(cleanPath));
        propReq.Headers.TryAddWithoutValidation("Depth", "1");
        using var resp = await http.SendAsync(propReq, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var doc = XDocument.Parse(xml);
        XNamespace d = "DAV:";
        string selfTrimmed = "/" + cleanPath.Trim('/');
        if (selfTrimmed == "/") selfTrimmed = "";

        var entries = new List<BiRDShareEntry>();
        foreach (var r in doc.Descendants(d + "response"))
        {
            string href = Uri.UnescapeDataString(r.Element(d + "href")?.Value ?? "").TrimEnd('/');
            if (href.StartsWith("/DavWWWRoot", StringComparison.OrdinalIgnoreCase))
                href = href["/DavWWWRoot".Length..];
            if (string.Equals(href, selfTrimmed, StringComparison.OrdinalIgnoreCase)) continue;
            string name = href.Contains('/') ? href[(href.LastIndexOf('/') + 1)..] : href;
            if (!IsSafeEntryName(name) || name.StartsWith(".bird-tmp-", StringComparison.OrdinalIgnoreCase)) continue;

            var prop = r.Descendants(d + "prop").FirstOrDefault();
            bool isDir = prop?.Element(d + "resourcetype")?.Element(d + "collection") is not null;
            long size = long.TryParse(prop?.Element(d + "getcontentlength")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sv) ? sv : 0;
            DateTimeOffset mod = DateTimeOffset.TryParse(prop?.Element(d + "getlastmodified")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var mv) ? mv : DateTimeOffset.UtcNow;
            entries.Add(new BiRDShareEntry(name, isDir, isDir ? 0 : size, mod, mod));
        }
        entries.Sort((a, b) => a.IsDirectory != b.IsDirectory
            ? (a.IsDirectory ? -1 : 1)
            : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return new BiRDShareListing(ShareName, ReadWrite, cleanPath, entries);
    }

    public async Task<int> ReadRangeAsync(string relativePath, long offset, byte[] buffer, int count, CancellationToken ct)
    {
        if (count <= 0) return 0;
        long end = offset + count - 1;
        using var req = new HttpRequestMessage(HttpMethod.Get, BuildUri(relativePath));
        req.Headers.Range = new RangeHeaderValue(offset, end);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            return 0;
        resp.EnsureSuccessStatusCode();

        using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.OK && offset > 0)
        {
            // Fallback for older BiRD hosts without Range support: skip to offset cleanly.
            byte[] skipBuf = new byte[65536];
            long toSkip = offset;
            while (toSkip > 0)
            {
                int r = await body.ReadAsync(skipBuf.AsMemory(0, (int)Math.Min(skipBuf.Length, toSkip)), ct).ConfigureAwait(false);
                if (r == 0) return 0;
                toSkip -= r;
            }
        }

        int totalRead = 0;
        while (totalRead < count)
        {
            int r = await body.ReadAsync(buffer.AsMemory(totalRead, count - totalRead), ct).ConfigureAwait(false);
            if (r == 0) break;
            totalRead += r;
        }
        return totalRead;
    }

    public async Task DownloadFileAsync(string relativePath, string localDestinationPath, IProgress<BiRDTransferProgress>? progress, CancellationToken ct)
    {
        string? parent = Path.GetDirectoryName(localDestinationPath);
        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            Directory.CreateDirectory(parent);

        using var req = new HttpRequestMessage(HttpMethod.Get, BuildUri(relativePath));
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? 0;
        string itemName = Path.GetFileName(localDestinationPath);
        string tmp = localDestinationPath + $".bird-dl-{Guid.NewGuid():N}";
        bool done = false;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long copied = 0;
            long lastReportTicks = 0;
            using (var remote = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            using (var local = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                byte[] buf = new byte[65536];
                while (true)
                {
                    int r = await remote.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (r == 0) break;
                    await local.WriteAsync(buf.AsMemory(0, r), ct).ConfigureAwait(false);
                    copied += r;
                    long nowTicks = Environment.TickCount64;
                    if (progress is not null && nowTicks - lastReportTicks >= 80)
                    {
                        lastReportTicks = nowTicks;
                        double bps = sw.Elapsed.TotalSeconds > 0.05 ? copied / sw.Elapsed.TotalSeconds : 0;
                        progress.Report(new BiRDTransferProgress(itemName, copied, totalBytes, 0, 1, bps));
                    }
                }
                await local.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(tmp, localDestinationPath, overwrite: true);
            done = true;
            double finalBps = sw.Elapsed.TotalSeconds > 0.01 ? copied / sw.Elapsed.TotalSeconds : copied;
            progress?.Report(new BiRDTransferProgress(itemName, copied, totalBytes > 0 ? totalBytes : copied, 1, 1, finalBps));
        }
        finally
        {
            if (!done) { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
        }
    }

    public async Task DownloadDirectoryRecursiveAsync(string remoteRelDir, string localDestDir, IProgress<BiRDTransferProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(localDestDir);
        var files = new List<(string RemotePath, string LocalPath, long Size)>();
        await CollectRemoteFilesAsync(remoteRelDir, localDestDir, files, ct).ConfigureAwait(false);

        long totalBytes = files.Sum(f => f.Size);
        long doneBytes = 0;
        int doneFiles = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        foreach (var (remotePath, localPath, size) in files)
        {
            ct.ThrowIfCancellationRequested();
            long fileStartDone = doneBytes;
            var subProgress = new Progress<BiRDTransferProgress>(p =>
            {
                long cur = fileStartDone + p.BytesTransferred;
                double bps = sw.Elapsed.TotalSeconds > 0.05 ? cur / sw.Elapsed.TotalSeconds : p.BytesPerSecond;
                progress?.Report(new BiRDTransferProgress(p.CurrentItem, cur, totalBytes, doneFiles, files.Count, bps));
            });
            await DownloadFileAsync(remotePath, localPath, subProgress, ct).ConfigureAwait(false);
            doneBytes += size;
            doneFiles++;
            double totalBps = sw.Elapsed.TotalSeconds > 0.05 ? doneBytes / sw.Elapsed.TotalSeconds : 0;
            progress?.Report(new BiRDTransferProgress(Path.GetFileName(localPath), doneBytes, totalBytes, doneFiles, files.Count, totalBps));
        }
    }

    internal static bool IsSafeEntryName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name is "." or "..") return false;
        if (name.IndexOfAny(['/', '\\', '\0']) >= 0) return false;
        if (Path.IsPathRooted(name)) return false;
        if (!string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal)) return false;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        return true;
    }

    private async Task CollectRemoteFilesAsync(string remoteRelDir, string localDir, List<(string RemotePath, string LocalPath, long Size)> files, CancellationToken ct)
    {
        Directory.CreateDirectory(localDir);
        string fullLocalRoot = Path.GetFullPath(localDir);
        string rootPrefix = fullLocalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullLocalRoot : fullLocalRoot + Path.DirectorySeparatorChar;
        var listing = await ListDirectoryAsync(remoteRelDir, ct).ConfigureAwait(false);
        foreach (var entry in listing.Entries)
        {
            if (!IsSafeEntryName(entry.Name))
                throw new InvalidDataException($"Remote share returned an unsafe entry name: '{entry.Name}'.");
            string childRemote = CombineRelativePath(remoteRelDir, entry.Name);
            string childLocal = Path.GetFullPath(Path.Combine(fullLocalRoot, entry.Name));
            if (!childLocal.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Remote entry escapes destination folder: '{entry.Name}'.");
            if (entry.IsDirectory)
                await CollectRemoteFilesAsync(childRemote, childLocal, files, ct).ConfigureAwait(false);
            else
                files.Add((childRemote, childLocal, entry.Size));
        }
    }

    public async Task UploadFileAsync(string localSourcePath, string remoteRelativePath, IProgress<BiRDTransferProgress>? progress, CancellationToken ct)
    {
        var fi = new FileInfo(localSourcePath);
        if (!fi.Exists) throw new FileNotFoundException("Local file not found.", localSourcePath);

        long totalBytes = fi.Length;
        string itemName = fi.Name;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        using var fs = new FileStream(localSourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
        using var content = new ProgressStreamContent(fs, totalBytes, copied =>
        {
            double bps = sw.Elapsed.TotalSeconds > 0.05 ? copied / sw.Elapsed.TotalSeconds : 0;
            progress?.Report(new BiRDTransferProgress(itemName, copied, totalBytes, 0, 1, bps));
        });
        using var req = new HttpRequestMessage(HttpMethod.Put, BuildUri(remoteRelativePath)) { Content = content };
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException("This share is read-only.");
        resp.EnsureSuccessStatusCode();
        double finalBps = sw.Elapsed.TotalSeconds > 0.01 ? totalBytes / sw.Elapsed.TotalSeconds : totalBytes;
        progress?.Report(new BiRDTransferProgress(itemName, totalBytes, totalBytes, 1, 1, finalBps));
    }

    public async Task UploadDirectoryRecursiveAsync(string localSourceDir, string remoteBaseDir, IProgress<BiRDTransferProgress>? progress, CancellationToken ct)
    {
        string folderName = Path.GetFileName(localSourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string remoteTargetRoot = CombineRelativePath(remoteBaseDir, folderName);
        await CreateDirectoryAsync(remoteTargetRoot, ct).ConfigureAwait(false);

        var allDirs = Directory.EnumerateDirectories(localSourceDir, "*", SearchOption.AllDirectories)
            .OrderBy(d => d.Length)
            .ToList();
        foreach (var dir in allDirs)
        {
            string rel = Path.GetRelativePath(localSourceDir, dir).Replace('\\', '/');
            await CreateDirectoryAsync(CombineRelativePath(remoteTargetRoot, rel), ct).ConfigureAwait(false);
        }

        var allFiles = Directory.EnumerateFiles(localSourceDir, "*", SearchOption.AllDirectories)
            .Select(p => new FileInfo(p))
            .ToList();
        long totalBytes = allFiles.Sum(f => f.Length);
        long doneBytes = 0;
        int doneFiles = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        foreach (var fi in allFiles)
        {
            ct.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(localSourceDir, fi.FullName).Replace('\\', '/');
            string remoteFile = CombineRelativePath(remoteTargetRoot, rel);
            long baseDone = doneBytes;
            var subProgress = new Progress<BiRDTransferProgress>(p =>
            {
                long cur = baseDone + p.BytesTransferred;
                double bps = sw.Elapsed.TotalSeconds > 0.05 ? cur / sw.Elapsed.TotalSeconds : p.BytesPerSecond;
                progress?.Report(new BiRDTransferProgress(fi.Name, cur, totalBytes, doneFiles, allFiles.Count, bps));
            });
            await UploadFileAsync(fi.FullName, remoteFile, subProgress, ct).ConfigureAwait(false);
            doneBytes += fi.Length;
            doneFiles++;
            double totalBps = sw.Elapsed.TotalSeconds > 0.05 ? doneBytes / sw.Elapsed.TotalSeconds : 0;
            progress?.Report(new BiRDTransferProgress(fi.Name, doneBytes, totalBytes, doneFiles, allFiles.Count, totalBps));
        }
    }

    public async Task CreateDirectoryAsync(string remoteRelativePath, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(new HttpMethod("MKCOL"), BuildUri(remoteRelativePath));
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.MethodNotAllowed) return; // Already exists
        if (resp.StatusCode == HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException("This share is read-only.");
        resp.EnsureSuccessStatusCode();
    }

    public async Task DeleteAsync(string remoteRelativePath, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, BuildUri(remoteRelativePath));
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return;
        if (resp.StatusCode == HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException("This share is read-only.");
        resp.EnsureSuccessStatusCode();
    }

    public async Task MoveAsync(string fromRelativePath, string toRelativePath, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(new HttpMethod("MOVE"), BuildUri(fromRelativePath));
        req.Headers.TryAddWithoutValidation("Destination", BuildUri(toRelativePath).AbsoluteUri);
        req.Headers.TryAddWithoutValidation("Overwrite", "T");
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException("This share is read-only.");
        resp.EnsureSuccessStatusCode();
    }

    private sealed class ProgressStreamContent(Stream source, long length, Action<long> onBytes) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await SerializeToStreamAsync(stream, context, CancellationToken.None).ConfigureAwait(false);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            byte[] buf = new byte[65536];
            long copied = 0;
            long lastReport = 0;
            while (true)
            {
                int r = await source.ReadAsync(buf, ct).ConfigureAwait(false);
                if (r == 0) break;
                await stream.WriteAsync(buf.AsMemory(0, r), ct).ConfigureAwait(false);
                copied += r;
                long now = Environment.TickCount64;
                if (now - lastReport >= 80)
                {
                    lastReport = now;
                    onBytes(copied);
                }
            }
            onBytes(copied);
        }

        protected override bool TryComputeLength(out long computedLength)
        {
            computedLength = length;
            return true;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        http.Dispose();
    }
}
