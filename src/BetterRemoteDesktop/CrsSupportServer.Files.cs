using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace BetterRemoteDesktop;

internal sealed partial class CrsSupportServer
{
    private static bool TryNormalizeLocalPath(string? raw, out string fullPath, out string? error)
    {
        fullPath = "";
        error = "A valid local drive path is required.";
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains('\0')) return false;
        string trimmed = raw.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            error = "UNC and device paths are not allowed.";
            return false;
        }
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            trimmed += @"\";
        try
        {
            fullPath = Path.GetFullPath(trimmed);
            if (fullPath.Length < 3 || !char.IsLetter(fullPath[0]) || fullPath[1] != ':' || fullPath[2] != '\\')
            {
                error = "Only local drive paths are supported.";
                return false;
            }
            // Reject NTFS Alternate Data Streams (any colon after drive letter).
            if (fullPath.IndexOf(':', 2) >= 0)
            {
                error = "Alternate data streams are not allowed.";
                return false;
            }
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    // Resolves symlinks, junctions, mount points, and 8.3 short names on the target or its deepest existing ancestor.
    private static bool TryCanonicalizeLocalPath(string fullPath, out string canonicalPath, out string? error)
    {
        canonicalPath = fullPath;
        error = null;

        // Walk up to deepest existing directory or file so non-existent targets (mkdir/upload/rename dest) still canonicalize their parent chain.
        string probe = fullPath.TrimEnd('\\');
        if (probe.Length == 2 && probe[1] == ':') probe += "\\";
        var tailSegments = new Stack<string>();
        while (!File.Exists(probe) && !Directory.Exists(probe))
        {
            string? parent = Path.GetDirectoryName(probe);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.OrdinalIgnoreCase))
                break;
            string leaf = Path.GetFileName(probe);
            if (!string.IsNullOrEmpty(leaf)) tailSegments.Push(leaf);
            probe = parent;
        }

        string resolvedBase = probe;
        if (File.Exists(probe) || Directory.Exists(probe))
        {
            IntPtr h = CreateFileW(probe, 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (h == IntPtr.Zero || h == new IntPtr(-1))
            {
                error = "Unable to resolve canonical local path.";
                return false;
            }
            try
            {
                if (!TryGetFinalPathFromHandle(h, out string finalPath, out error))
                    return false;
                resolvedBase = finalPath;
            }
            finally { CloseHandle(h); }

            // Expand any 8.3 short names on the resolved base.
            var longSb = new StringBuilder(1024);
            uint longLen = GetLongPathNameW(resolvedBase, longSb, (uint)longSb.Capacity);
            if (longLen >= longSb.Capacity)
            {
                longSb = new StringBuilder((int)longLen + 2);
                longLen = GetLongPathNameW(resolvedBase, longSb, (uint)longSb.Capacity);
            }
            if (longLen > 0 && longLen < longSb.Capacity)
                resolvedBase = longSb.ToString();
        }

        string combined = resolvedBase;
        while (tailSegments.Count > 0)
            combined = Path.Combine(combined, tailSegments.Pop());

        canonicalPath = Path.GetFullPath(combined);
        return true;
    }

    private static bool TryGetFinalPathFromHandle(IntPtr handle, out string finalPath, out string? error)
    {
        finalPath = "";
        error = null;
        var sb = new StringBuilder(1024);
        uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
        if (len >= sb.Capacity && len <= 32768)
        {
            sb = new StringBuilder((int)len + 2);
            len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
        }
        if (len == 0 || len >= sb.Capacity)
        {
            error = "Unable to resolve final path for handle.";
            return false;
        }
        string resolved = sb.ToString();
        if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            error = "Reparse point resolves to a network UNC path, which is not allowed.";
            return false;
        }
        if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal))
            resolved = resolved[4..];
        finalPath = resolved;
        return true;
    }

    private static bool IsSafeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string n = name.Trim();
        if (n is "." or ".." || n.Length > 240 || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            n.Contains('/') || n.Contains('\\') || n.Contains(':') || n.EndsWith('.') || n.EndsWith(' '))
            return false;
        int dot = n.IndexOf('.');
        string firstSegment = (dot >= 0 ? n[..dot] : n).TrimEnd(' ');
        return !ReservedDeviceNames.Contains(firstSegment);
    }

    private static bool IsExactOrUnder(string norm, string root) =>
        !string.IsNullOrEmpty(root) &&
        (norm.Equals(root, StringComparison.OrdinalIgnoreCase) ||
         norm.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase));

    private static bool IsAncestorOf(string norm, string root) =>
        !string.IsNullOrEmpty(root) &&
        root.StartsWith(norm + "\\", StringComparison.OrdinalIgnoreCase);

    // Blocks reading/downloading/listing BiRD & CRS private keys, tokens, and session state.
    internal static bool IsSecretStatePath(string path)
    {
        string norm = path.TrimEnd('\\');
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd('\\');
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\');
        string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\');

        string crsBirdDir = Path.Combine(localAppData, "CRS.ITMessenger", "BiRD").TrimEnd('\\');
        string birdUserDir = Path.Combine(localAppData, "BetterRemoteDesktop").TrimEnd('\\');
        string birdSvcDir = Path.Combine(pf, "BetterRemoteDesktop Service").TrimEnd('\\');
        string brdEndpointDir = Path.Combine(pf, "BRD Endpoint").TrimEnd('\\');
        string brdEndpointData = Path.Combine(pd, "BRD Endpoint").TrimEnd('\\');
        string birdSvcData = Path.Combine(pd, "BetterRemoteDesktop").TrimEnd('\\');

        if (IsExactOrUnder(norm, crsBirdDir) ||
            IsExactOrUnder(norm, birdUserDir) ||
            IsExactOrUnder(norm, birdSvcDir) ||
            IsExactOrUnder(norm, brdEndpointDir) ||
            IsExactOrUnder(norm, brdEndpointData) ||
            IsExactOrUnder(norm, birdSvcData))
            return true;

        // Also block other Windows user profiles' BiRD / CRS BiRD AppData folders (e.g., when elevated).
        if (norm.Contains(@"\AppData\Local\BetterRemoteDesktop", StringComparison.OrdinalIgnoreCase) &&
            (norm.EndsWith(@"\AppData\Local\BetterRemoteDesktop", StringComparison.OrdinalIgnoreCase) ||
             norm.Contains(@"\AppData\Local\BetterRemoteDesktop\", StringComparison.OrdinalIgnoreCase)))
            return true;
        if (norm.Contains(@"\AppData\Local\CRS.ITMessenger\BiRD", StringComparison.OrdinalIgnoreCase) &&
            (norm.EndsWith(@"\AppData\Local\CRS.ITMessenger\BiRD", StringComparison.OrdinalIgnoreCase) ||
             norm.Contains(@"\AppData\Local\CRS.ITMessenger\BiRD\", StringComparison.OrdinalIgnoreCase)))
            return true;

        string leaf = Path.GetFileName(norm);
        if (SecretFileNames.Contains(leaf) ||
            leaf.EndsWith(".nest", StringComparison.OrdinalIgnoreCase) ||
            leaf.EndsWith(".birdbackup", StringComparison.OrdinalIgnoreCase) ||
            leaf.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) ||
            leaf.EndsWith(".key", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    internal static bool IsProtectedWritePath(string path, bool blockAncestors = false)
    {
        string norm = path.TrimEnd('\\');
        if (norm.Length <= 2) return true; // Drive root e.g. C:\
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\');
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\');
        string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\');
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        string usersRoot = Path.GetDirectoryName(profile)?.TrimEnd('\\') ?? "";
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd('\\');
        string crsDir = Path.Combine(localAppData, "CRS.ITMessenger").TrimEnd('\\');
        string birdDir = Path.Combine(localAppData, "BetterRemoteDesktop").TrimEnd('\\');
        string birdSvcDir = Path.Combine(pf, "BetterRemoteDesktop Service").TrimEnd('\\');
        string brdEndpointDir = Path.Combine(pf, "BRD Endpoint").TrimEnd('\\');
        string brdEndpointData = Path.Combine(pd, "BRD Endpoint").TrimEnd('\\');

        bool IsExact(string root) =>
            !string.IsNullOrEmpty(root) && norm.Equals(root, StringComparison.OrdinalIgnoreCase);

        if (IsSecretStatePath(norm) ||
            IsExactOrUnder(norm, winDir) ||
            IsExactOrUnder(norm, crsDir) ||
            IsExactOrUnder(norm, birdDir) ||
            IsExactOrUnder(norm, birdSvcDir) ||
            IsExactOrUnder(norm, brdEndpointDir) ||
            IsExactOrUnder(norm, brdEndpointData) ||
            IsExact(pf) || IsExact(pf86) || IsExact(pd) || IsExact(usersRoot) || IsExact(profile))
            return true;

        if (blockAncestors &&
            (IsAncestorOf(norm, crsDir) ||
             IsAncestorOf(norm, birdDir) ||
             IsAncestorOf(norm, winDir) ||
             IsAncestorOf(norm, birdSvcDir) ||
             IsAncestorOf(norm, brdEndpointDir) ||
             IsAncestorOf(norm, brdEndpointData)))
            return true;

        return false;
    }

    private static (int Status, object Payload) BuildDirectoryListing(string? rawPath)
    {
        if (!TryNormalizeLocalPath(rawPath, out string fullPath, out var err))
            return (400, new { ok = false, error = err });
        if (!TryCanonicalizeLocalPath(fullPath, out string canonPath, out var canonErr))
            return (403, new { ok = false, error = canonErr });
        if (IsSecretStatePath(fullPath) || IsSecretStatePath(canonPath))
            return (403, new { ok = false, error = "Protected BiRD/CRS credential directories cannot be browsed." });
        if (!Directory.Exists(fullPath))
            return (404, new { ok = false, error = "Directory not found." });

        try
        {
            var dirInfo = new DirectoryInfo(fullPath);
            string? parent = dirInfo.Parent?.FullName;
            var dirs = new List<object>();
            var files = new List<object>();

            foreach (var fsi in dirInfo.EnumerateFileSystemInfos())
            {
                try
                {
                    if (IsSecretStatePath(fsi.FullName)) continue;
                    bool isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
                    bool hidden = (fsi.Attributes & FileAttributes.Hidden) != 0;
                    bool readOnly = (fsi.Attributes & FileAttributes.ReadOnly) != 0;
                    long size = isDir ? 0 : ((FileInfo)fsi).Length;
                    var entry = new
                    {
                        name = fsi.Name,
                        fullPath = fsi.FullName,
                        isDir,
                        size,
                        modifiedUtc = fsi.LastWriteTimeUtc.ToString("O"),
                        hidden,
                        readOnly
                    };
                    if (isDir) dirs.Add(entry);
                    else files.Add(entry);
                }
                catch { }
            }

            var entries = new List<object>(dirs.Count + files.Count);
            entries.AddRange(dirs);
            entries.AddRange(files);
            return (200, new { ok = true, path = fullPath, parent, entries });
        }
        catch (UnauthorizedAccessException)
        {
            return (403, new { ok = false, error = "Access denied to this folder." });
        }
        catch (Exception ex)
        {
            return (500, new { ok = false, error = ex.Message });
        }
    }

    private static async Task<bool> HandleFileDownloadAsync(Stream stream, string? rawPath, bool keepAlive, Action markStarted, CancellationToken ct)
    {
        if (!TryNormalizeLocalPath(rawPath, out string fullPath, out var err))
        {
            markStarted();
            await WriteJsonAsync(stream, 400, new { ok = false, error = err }, ct, keepAlive).ConfigureAwait(false);
            return keepAlive;
        }
        if (!TryCanonicalizeLocalPath(fullPath, out string canonPath, out var canonErr))
        {
            markStarted();
            await WriteJsonAsync(stream, 403, new { ok = false, error = canonErr }, ct, keepAlive).ConfigureAwait(false);
            return keepAlive;
        }
        if (IsSecretStatePath(fullPath) || IsSecretStatePath(canonPath))
        {
            markStarted();
            await WriteJsonAsync(stream, 403, new { ok = false, error = "Protected BiRD/CRS secret files cannot be downloaded." }, ct, keepAlive).ConfigureAwait(false);
            return keepAlive;
        }
        if (!File.Exists(fullPath))
        {
            markStarted();
            await WriteJsonAsync(stream, 404, new { ok = false, error = "File not found." }, ct, keepAlive).ConfigureAwait(false);
            return keepAlive;
        }

        FileStream fs;
        long totalLen;
        try
        {
            fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            totalLen = fs.Length;
        }
        catch (UnauthorizedAccessException)
        {
            markStarted();
            await WriteJsonAsync(stream, 403, new { ok = false, error = "Access denied reading file." }, ct, keepAlive).ConfigureAwait(false);
            return keepAlive;
        }
        catch (Exception ex)
        {
            markStarted();
            await WriteJsonAsync(stream, 500, new { ok = false, error = ex.Message }, ct, keepAlive).ConfigureAwait(false);
            return keepAlive;
        }

        using (fs)
        {
            // Verify final path directly from the opened file handle to eliminate symlink/TOCTOU bypasses.
            bool handleAdded = false;
            string handlePath;
            string? handleErr;
            try
            {
                fs.SafeFileHandle.DangerousAddRef(ref handleAdded);
                if (!TryGetFinalPathFromHandle(fs.SafeFileHandle.DangerousGetHandle(), out handlePath, out handleErr))
                {
                    markStarted();
                    await WriteJsonAsync(stream, 403, new { ok = false, error = handleErr ?? "Unable to verify opened file path." }, ct, keepAlive).ConfigureAwait(false);
                    return keepAlive;
                }
            }
            finally
            {
                if (handleAdded) fs.SafeFileHandle.DangerousRelease();
            }
            if (IsSecretStatePath(handlePath))
            {
                markStarted();
                await WriteJsonAsync(stream, 403, new { ok = false, error = "Protected BiRD/CRS secret files cannot be downloaded." }, ct, keepAlive).ConfigureAwait(false);
                return keepAlive;
            }
            if (totalLen > MaxFileTransferBytes)
            {
                markStarted();
                await WriteJsonAsync(stream, 413, new { ok = false, error = "File exceeds 256 MiB transfer limit." }, ct, keepAlive).ConfigureAwait(false);
                return keepAlive;
            }
            string fileName = Path.GetFileName(fullPath);
            string asciiFallback = SanitizeAsciiDispositionName(fileName);
            string utf8Encoded = Uri.EscapeDataString(fileName);
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 200 OK\r\n");
            sb.Append("Content-Type: application/octet-stream\r\n");
            sb.Append("Content-Disposition: attachment; filename=\"").Append(asciiFallback).Append("\"; filename*=UTF-8''").Append(utf8Encoded).Append("\r\n");
            sb.Append("Content-Length: ").Append(totalLen).Append("\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            sb.Append("X-Frame-Options: DENY\r\n");
            sb.Append("Referrer-Policy: no-referrer\r\n");
            sb.Append("Permissions-Policy: accelerometer=(), autoplay=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()\r\n");
            sb.Append("Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; sandbox\r\n");
            sb.Append(keepAlive ? "Connection: keep-alive\r\n\r\n" : "Connection: close\r\n\r\n");

            markStarted();
            using (var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                headTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), headTimeout.Token).ConfigureAwait(false);
            }

            byte[] buf = new byte[65536];
            long remaining = totalLen;
            while (remaining > 0)
            {
                using var chunkTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                chunkTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                int r = await fs.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, remaining)), chunkTimeout.Token).ConfigureAwait(false);
                if (r <= 0)
                {
                    // File shrank while streaming; close connection so Content-Length mismatch cannot desync keep-alive.
                    return false;
                }
                await stream.WriteAsync(buf.AsMemory(0, r), chunkTimeout.Token).ConfigureAwait(false);
                remaining -= r;
            }
            using var flushTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            flushTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            await stream.FlushAsync(flushTimeout.Token).ConfigureAwait(false);
            return keepAlive;
        }
    }

    private static string SanitizeAsciiDispositionName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (c >= 0x20 && c <= 0x7E && c is not ('"' or '\\' or ';'))
                sb.Append(c);
            else
                sb.Append('_');
        }
        return sb.Length == 0 ? "download.bin" : sb.ToString();
    }

    private static async Task<(bool KeepAlive, byte[] Trailing)> HandleFileUploadAsync(
        Stream stream,
        Dictionary<string, string> headers,
        byte[] leftover,
        string? rawDir,
        string? rawName,
        bool overwrite,
        bool keepAlive,
        Action markStarted,
        CancellationToken ct)
    {
        // On any early validation failure, disable keep-alive because the upload body has not been drained.
        if (!TryNormalizeLocalPath(rawDir, out string dirPath, out var err))
        {
            markStarted();
            await WriteJsonAsync(stream, 400, new { ok = false, error = err }, ct, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }
        if (!IsSafeFileName(rawName))
        {
            markStarted();
            await WriteJsonAsync(stream, 400, new { ok = false, error = "Invalid upload filename." }, ct, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }
        if (!Directory.Exists(dirPath))
        {
            markStarted();
            await WriteJsonAsync(stream, 404, new { ok = false, error = "Destination folder does not exist." }, ct, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }
        string destPath = Path.Combine(dirPath, rawName!.Trim());
        if (!TryCanonicalizeLocalPath(destPath, out string canonDest, out var canonErr))
        {
            markStarted();
            await WriteJsonAsync(stream, 403, new { ok = false, error = canonErr }, ct, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }
        if (IsProtectedWritePath(destPath) || IsProtectedWritePath(canonDest))
        {
            markStarted();
            await WriteJsonAsync(stream, 403, new { ok = false, error = "Cannot upload into a protected system or CRS directory." }, ct, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }
        if (!overwrite && File.Exists(destPath))
        {
            markStarted();
            await WriteJsonAsync(stream, 409, new { ok = false, error = "File already exists and overwrite is false." }, ct, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }
        if (!headers.TryGetValue("Content-Length", out var clStr) || !long.TryParse(clStr, out long contentLength) || contentLength < 0)
        {
            markStarted();
            await WriteJsonAsync(stream, 411, new { ok = false, error = "Content-Length header is required." }, ct, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }
        if (contentLength > MaxFileTransferBytes)
        {
            markStarted();
            await WriteJsonAsync(stream, 413, new { ok = false, error = "Upload exceeds 256 MiB limit." }, ct, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }

        string tempPath = Path.Combine(dirPath, $".crs-upload-{Guid.NewGuid():N}.tmp");
        byte[] trailing = [];
        try
        {
            long written = 0;
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                int fromLeftover = (int)Math.Min(leftover.Length, contentLength);
                if (fromLeftover > 0)
                {
                    await fs.WriteAsync(leftover.AsMemory(0, fromLeftover), ct).ConfigureAwait(false);
                    written += fromLeftover;
                }
                if (leftover.Length > fromLeftover)
                    trailing = leftover[fromLeftover..];
                byte[] buf = new byte[65536];
                while (written < contentLength)
                {
                    using var chunkTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    chunkTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                    int want = (int)Math.Min(buf.Length, contentLength - written);
                    int r = await stream.ReadAsync(buf.AsMemory(0, want), chunkTimeout.Token).ConfigureAwait(false);
                    if (r <= 0) throw new EndOfStreamException("Upload stream truncated.");
                    await fs.WriteAsync(buf.AsMemory(0, r), chunkTimeout.Token).ConfigureAwait(false);
                    written += r;
                }
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(tempPath, destPath, overwrite);
            markStarted();
            await WriteJsonAsync(stream, 200, new { ok = true, fullPath = destPath, size = written }, ct, keepAlive).ConfigureAwait(false);
            return (keepAlive, trailing);
        }
        catch (UnauthorizedAccessException)
        {
            markStarted();
            await WriteJsonAsync(stream, 403, new { ok = false, error = "Access denied writing to destination folder." }, ct, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            markStarted();
            await WriteJsonAsync(stream, 500, new { ok = false, error = ex.Message }, ct, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }
        finally
        {
            if (File.Exists(tempPath)) try { File.Delete(tempPath); } catch { }
        }
    }

    private sealed record MkdirRequest(string Path);
    private sealed record RenameRequest(string Path, string NewName);
    private sealed record DeleteRequest(string Path, bool Recursive = false);

    private static (int Status, object Payload) HandleMkdir(byte[] body)
    {
        var req = JsonSerializer.Deserialize<MkdirRequest>(body, Wire.Json);
        if (!TryNormalizeLocalPath(req?.Path, out string fullPath, out var err))
            return (400, new { ok = false, error = err });
        if (!TryCanonicalizeLocalPath(fullPath, out string canonPath, out var canonErr))
            return (403, new { ok = false, error = canonErr });
        if (IsProtectedWritePath(fullPath) || IsProtectedWritePath(canonPath))
            return (403, new { ok = false, error = "Cannot create folder in a protected system directory." });
        try
        {
            Directory.CreateDirectory(fullPath);
            return (200, new { ok = true, path = fullPath });
        }
        catch (UnauthorizedAccessException) { return (403, new { ok = false, error = "Access denied." }); }
        catch (Exception ex) { return (500, new { ok = false, error = ex.Message }); }
    }

    private static (int Status, object Payload) HandleRename(byte[] body)
    {
        var req = JsonSerializer.Deserialize<RenameRequest>(body, Wire.Json);
        if (!TryNormalizeLocalPath(req?.Path, out string fullPath, out var err))
            return (400, new { ok = false, error = err });
        if (!IsSafeFileName(req?.NewName))
            return (400, new { ok = false, error = "Invalid new name." });
        if (!TryCanonicalizeLocalPath(fullPath, out string canonPath, out var canonErr))
            return (403, new { ok = false, error = canonErr });
        if (IsProtectedWritePath(fullPath, blockAncestors: true) || IsProtectedWritePath(canonPath, blockAncestors: true))
            return (403, new { ok = false, error = "Protected system or CRS path cannot be renamed." });

        string? parent = Path.GetDirectoryName(fullPath.TrimEnd('\\'));
        if (string.IsNullOrWhiteSpace(parent))
            return (403, new { ok = false, error = "Cannot rename a drive root." });
        string nextPath = Path.Combine(parent, req!.NewName.Trim());
        if (!TryCanonicalizeLocalPath(nextPath, out string canonNext, out var nextErr))
            return (403, new { ok = false, error = nextErr });
        if (IsProtectedWritePath(nextPath, blockAncestors: true) || IsProtectedWritePath(canonNext, blockAncestors: true))
            return (403, new { ok = false, error = "Destination path is protected." });

        try
        {
            if (File.Exists(fullPath))
            {
                File.Move(fullPath, nextPath, overwrite: false);
                return (200, new { ok = true, path = fullPath, newPath = nextPath });
            }
            if (Directory.Exists(fullPath))
            {
                Directory.Move(fullPath, nextPath);
                return (200, new { ok = true, path = fullPath, newPath = nextPath });
            }
            return (404, new { ok = false, error = "Source path not found." });
        }
        catch (UnauthorizedAccessException) { return (403, new { ok = false, error = "Access denied." }); }
        catch (Exception ex) { return (500, new { ok = false, error = ex.Message }); }
    }

    private static (int Status, object Payload) HandleDelete(byte[] body)
    {
        var req = JsonSerializer.Deserialize<DeleteRequest>(body, Wire.Json);
        if (!TryNormalizeLocalPath(req?.Path, out string fullPath, out var err))
            return (400, new { ok = false, error = err });
        if (!TryCanonicalizeLocalPath(fullPath, out string canonPath, out var canonErr))
            return (403, new { ok = false, error = canonErr });
        if (IsProtectedWritePath(fullPath, blockAncestors: true) || IsProtectedWritePath(canonPath, blockAncestors: true))
            return (403, new { ok = false, error = "Protected system, drive root, or CRS path cannot be deleted." });
        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
                return (200, new { ok = true, path = fullPath, deleted = true });
            }
            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: req!.Recursive);
                return (200, new { ok = true, path = fullPath, deleted = true });
            }
            return (404, new { ok = false, error = "Path not found." });
        }
        catch (UnauthorizedAccessException) { return (403, new { ok = false, error = "Access denied." }); }
        catch (Exception ex) { return (500, new { ok = false, error = ex.Message }); }
    }

}
