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
    // --- 2. Printer Handler (IPP/2.0 + PWG Raster + Web Print Receiver) ---
    private static async Task HandlePrinterAsync(Stream stream, LocalWorkstationResource resource, HttpRequestData req, string? bindIpv4, CancellationToken ct)
    {
        if (req.Method is "GET" or "HEAD")
        {
            var enc = HtmlEncoder.Default;
            string html = "<!doctype html><html><head><meta charset='utf-8'><title>" + enc.Encode(resource.Name) + " — BiRD Printer</title>" +
                "<style>body{font-family:Segoe UI,sans-serif;max-width:720px;margin:24px auto;padding:0 16px;background:#11141a;color:#e6edf3}textarea{width:100%;height:140px;background:#0d1117;color:#e6edf3;border:1px solid #30363d;padding:8px}button{background:#238636;color:#fff;border:none;padding:8px 16px;border-radius:6px;cursor:pointer;margin-top:8px}</style></head><body>" +
                $"<h2>&#128424; {enc.Encode(resource.Name)}</h2><p>Windows Printer: <code>{enc.Encode(resource.Target)}</code></p>" +
                "<p>Send plain text or upload a text/image file to print directly on this workstation:</p>" +
                "<textarea id='t' placeholder='Type or paste text to print...'></textarea><br>" +
                "<button onclick='printText()'>Print Text</button> <input type='file' id='f' accept='.txt,.png,.jpg,.jpeg,.bmp'> <button onclick='printFile()'>Print File</button> <span id='st'></span>" +
                "<script>async function printText(){const t=document.getElementById('t').value;if(!t)return;document.getElementById('st').textContent='Printing...';const r=await fetch('/print?type=text',{method:'POST',body:t});document.getElementById('st').textContent=r.ok?'Sent to printer!':'Error '+r.status;}" +
                "async function printFile(){const i=document.getElementById('f');if(!i.files.length)return;const f=i.files[0];document.getElementById('st').textContent='Printing...';const r=await fetch('/print?name='+encodeURIComponent(f.name),{method:'POST',body:f});document.getElementById('st').textContent=r.ok?'Sent to printer!':'Error '+r.status;}</script></body></html>";
            byte[] bytes = Encoding.UTF8.GetBytes(html);
            await WriteSimpleResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", req.Method == "HEAD" ? [] : bytes, ct, bytes.Length).ConfigureAwait(false);
            return;
        }

        if (req.Method == "POST" && req.Path.StartsWith("/print", StringComparison.OrdinalIgnoreCase))
        {
            if (IsCrossSiteRequest(req.Headers))
            {
                await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Cross-site print blocked."), ct).ConfigureAwait(false);
                return;
            }
            if (req.Body.Length == 0)
            {
                await WriteSimpleResponseAsync(stream, 400, "Bad Request", "text/plain", Encoding.UTF8.GetBytes("Empty print payload."), ct).ConfigureAwait(false);
                return;
            }
            string? fileName = ParseQueryParam(req.Query, "name");
            string ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
            PrintPayloadToWindowsPrinter(resource.Target, req.Body, ext);
            await WriteSimpleResponseAsync(stream, 200, "OK", "text/plain", Encoding.UTF8.GetBytes("Printed."), ct).ConfigureAwait(false);
            return;
        }

        bool isIppContentType = req.Headers.TryGetValue("Content-Type", out var ctVal) &&
            ctVal.Contains("application/ipp", StringComparison.OrdinalIgnoreCase);
        if (req.Method == "POST" && isIppContentType && (req.Path.StartsWith("/ipp", StringComparison.OrdinalIgnoreCase) || req.Path == "/"))
        {
            if (IsCrossSiteRequest(req.Headers))
            {
                await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Cross-site IPP request blocked."), ct).ConfigureAwait(false);
                return;
            }
            req.Headers.TryGetValue("Host", out var hostHdr);
            byte[] ippReply = IppPrintServer.HandleIppRequest(resource, hostHdr, bindIpv4, req.Body,
                (targetPrinter, docBytes, docFormat) =>
                {
                    if (IppPrintServer.IsPwgRaster(docBytes))
                    {
                        var pages = IppPrintServer.DecodePwgRasterPages(docBytes);
                        try { IppPrintServer.PrintBitmapsToWindowsPrinter(targetPrinter, pages); }
                        finally { foreach (var p in pages) p.Dispose(); }
                    }
                    else
                    {
                        string ext = docFormat.Contains("png", StringComparison.OrdinalIgnoreCase) ? ".png"
                            : docFormat.Contains("jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg"
                            : "";
                        PrintPayloadToWindowsPrinter(targetPrinter, docBytes, ext);
                    }
                });
            await WriteSimpleResponseAsync(stream, 200, "OK", "application/ipp", ippReply, ct).ConfigureAwait(false);
            return;
        }

        await WriteSimpleResponseAsync(stream, 405, "Method Not Allowed", "text/plain", [], ct).ConfigureAwait(false);
    }

    private static void PrintPayloadToWindowsPrinter(string printerName, byte[] payload, string ext)
    {
        using var doc = new PrintDocument();
        doc.PrinterSettings.PrinterName = printerName;
        if (!doc.PrinterSettings.IsValid)
            throw new InvalidOperationException($"Windows printer '{printerName}' is not available.");
        doc.DocumentName = "BiRD Shared Print Job";

        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp")
        {
            using var ms = new MemoryStream(payload);
            using var image = Image.FromStream(ms);
            doc.PrintPage += (_, e) =>
            {
                if (e.Graphics is null) return;
                RectangleF area = e.MarginBounds;
                float scale = Math.Min(area.Width / image.Width, area.Height / image.Height);
                e.Graphics.DrawImage(image, area.Left, area.Top, image.Width * scale, image.Height * scale);
                e.HasMorePages = false;
            };
            doc.Print();
            return;
        }

        string text = Encoding.UTF8.GetString(payload);
        using var font = new Font("Consolas", 10f);
        int offset = 0;
        doc.PrintPage += (_, e) =>
        {
            if (e.Graphics is null) return;
            e.Graphics.MeasureString(text[offset..], font, e.MarginBounds.Size, StringFormat.GenericTypographic, out int charsFitted, out int _);
            if (charsFitted <= 0) charsFitted = Math.Min(text.Length - offset, 1);
            e.Graphics.DrawString(text.Substring(offset, charsFitted), font, Brushes.Black, e.MarginBounds, StringFormat.GenericTypographic);
            offset += charsFitted;
            e.HasMorePages = offset < text.Length;
        };
        doc.Print();
    }

    // --- 3. Local Web Reverse Proxy Handler ---
    internal static string RewriteSetCookieForHttpProxy(string setCookieHeader)
    {
        var parts = setCookieHeader.Split(';');
        var kept = new List<string>(parts.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            string trimmed = parts[i].Trim();
            if (i > 0 && string.Equals(trimmed, "secure", StringComparison.OrdinalIgnoreCase))
                continue;
            kept.Add(i == 0 ? trimmed : " " + trimmed);
        }
        return string.Join(";", kept);
    }

    internal static string RewriteLocationForProxy(string locationValue, Uri upstreamBase)
    {
        if (Uri.TryCreate(locationValue.Trim(), UriKind.Absolute, out var locUri) &&
            string.Equals(locUri.Host, upstreamBase.Host, StringComparison.OrdinalIgnoreCase) &&
            locUri.Port == upstreamBase.Port)
        {
            string rel = locUri.PathAndQuery;
            if (!string.IsNullOrEmpty(locUri.Fragment)) rel += locUri.Fragment;
            return string.IsNullOrEmpty(rel) ? "/" : rel;
        }
        return locationValue;
    }

    internal static string RewriteOriginOrRefererForUpstream(string value, string? incomingHostHeader, Uri upstreamBase)
    {
        if (string.IsNullOrWhiteSpace(incomingHostHeader) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var srcUri))
            return value;
        if (!string.Equals(srcUri.Authority, incomingHostHeader.Trim(), StringComparison.OrdinalIgnoreCase))
            return value;
        string upstreamOrigin = upstreamBase.GetLeftPart(UriPartial.Authority);
        if (string.IsNullOrEmpty(srcUri.PathAndQuery) || (srcUri.PathAndQuery == "/" && !value.TrimEnd().EndsWith('/')))
            return upstreamOrigin;
        return upstreamOrigin + srcUri.PathAndQuery;
    }

    private async Task HandleLocalWebProxyAsync(Stream stream, LocalWorkstationResource resource, HttpRequestData req, CancellationToken ct)
    {
        if (!HostResourceProtocol.ValidLocalWebTarget(resource.Target, out var baseUri) || baseUri is null)
        {
            await WriteSimpleResponseAsync(stream, 502, "Bad Gateway", "text/plain", Encoding.UTF8.GetBytes("Invalid local web target."), ct).ConfigureAwait(false);
            return;
        }

        if (req.Method is not ("GET" or "HEAD" or "OPTIONS") && IsCrossSiteRequest(req.Headers))
        {
            await WriteSimpleResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Cross-site proxy request blocked."), ct).ConfigureAwait(false);
            return;
        }
        if (string.IsNullOrEmpty(req.RawTarget) || !req.RawTarget.StartsWith('/') ||
            req.RawTarget.StartsWith("//", StringComparison.Ordinal) || req.RawTarget.Contains('\\') ||
            !Uri.TryCreate(baseUri, req.RawTarget, out var targetUri) ||
            !string.Equals(targetUri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(targetUri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
            targetUri.Port != baseUri.Port)
        {
            await WriteSimpleResponseAsync(stream, 400, "Bad Request", "text/plain", Encoding.UTF8.GetBytes("Invalid proxy request target."), ct).ConfigureAwait(false);
            return;
        }
        using var outbound = new HttpRequestMessage(new HttpMethod(req.Method), targetUri);
        if (req.Body.Length > 0)
        {
            outbound.Content = new ByteArrayContent(req.Body);
            if (req.Headers.TryGetValue("Content-Type", out var ctHeader))
                outbound.Content.Headers.TryAddWithoutValidation("Content-Type", ctHeader);
        }
        req.Headers.TryGetValue("Host", out var incomingHost);
        foreach (var (k, v) in req.Headers)
        {
            if (k.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                continue;
            string forwardedVal = k.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                                  k.Equals("Referer", StringComparison.OrdinalIgnoreCase)
                ? RewriteOriginOrRefererForUpstream(v, incomingHost, baseUri)
                : v;
            outbound.Headers.TryAddWithoutValidation(k, forwardedVal);
        }

        HttpClient client;
        try { client = ResolveProxyClient(baseUri, resource); }
        catch (ArgumentException)
        {
            await WriteSimpleResponseAsync(stream, 502, "Bad Gateway", "text/plain", Encoding.UTF8.GetBytes("Invalid upstream TLS certificate pin."), ct).ConfigureAwait(false);
            return;
        }

        using var upstream = await client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        byte[] respBody;
        if (req.Method == "HEAD")
        {
            respBody = [];
        }
        else
        {
            const int MaxProxyResponseBytes = 32 * 1024 * 1024;
            if (upstream.Content.Headers.ContentLength is > MaxProxyResponseBytes)
            {
                await WriteSimpleResponseAsync(stream, 502, "Bad Gateway", "text/plain", Encoding.UTF8.GetBytes("Upstream response exceeds proxy limit."), ct).ConfigureAwait(false);
                return;
            }
            using var upstreamStream = await upstream.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            byte[] buf = new byte[65536];
            int r;
            while ((r = await upstreamStream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + r > MaxProxyResponseBytes)
                {
                    await WriteSimpleResponseAsync(stream, 502, "Bad Gateway", "text/plain", Encoding.UTF8.GetBytes("Upstream response exceeds proxy limit."), ct).ConfigureAwait(false);
                    return;
                }
                ms.Write(buf, 0, r);
            }
            respBody = ms.ToArray();
        }
        var respHeaders = new List<(string, string)>();
        bool upstreamIsHttps = string.Equals(baseUri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
        foreach (var h in upstream.Headers)
        {
            if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                h.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                h.Key.Equals("Strict-Transport-Security", StringComparison.OrdinalIgnoreCase))
                continue;
            if (h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var cookie in h.Value)
                    respHeaders.Add(("Set-Cookie", upstreamIsHttps ? RewriteSetCookieForHttpProxy(cookie) : cookie));
                continue;
            }
            if (h.Key.Equals("Location", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var loc in h.Value)
                    respHeaders.Add(("Location", RewriteLocationForProxy(loc, baseUri)));
                continue;
            }
            respHeaders.Add((h.Key, string.Join(", ", h.Value)));
        }
        foreach (var h in upstream.Content.Headers)
        {
            if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            respHeaders.Add((h.Key, string.Join(", ", h.Value)));
        }
        await WriteHeadersAndBodyAsync(stream, (int)upstream.StatusCode, upstream.ReasonPhrase ?? "OK", respHeaders, respBody, ct).ConfigureAwait(false);
    }

    private static byte[] BuildDirectoryListingJson(LocalWorkstationResource resource, string dirFullPath, string relPath, bool readWrite)
    {
        var entries = new List<object>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(dirFullPath).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var di = new DirectoryInfo(dir);
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                entries.Add(new
                {
                    name = di.Name,
                    isDirectory = true,
                    size = 0L,
                    modifiedUtc = di.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture),
                    createdUtc = di.CreationTimeUtc.ToString("O", CultureInfo.InvariantCulture)
                });
            }
            foreach (var file in Directory.EnumerateFiles(dirFullPath).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var fi = new FileInfo(file);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (fi.Name.StartsWith(".bird-tmp-", StringComparison.OrdinalIgnoreCase)) continue;
                entries.Add(new
                {
                    name = fi.Name,
                    isDirectory = false,
                    size = fi.Length,
                    modifiedUtc = fi.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture),
                    createdUtc = fi.CreationTimeUtc.ToString("O", CultureInfo.InvariantCulture)
                });
            }
        }
        catch { }

        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            shareName = resource.Name,
            readWrite,
            path = relPath.Replace('\\', '/').Trim('/'),
            entries
        });
    }

    private static bool TryParseByteRange(string? rangeHeader, long totalLength, out long start, out long end)
    {
        start = 0;
        end = totalLength - 1;
        if (string.IsNullOrWhiteSpace(rangeHeader)) return false;
        string trimmed = rangeHeader.Trim();
        if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        string spec = trimmed["bytes=".Length..].Trim();
        int comma = spec.IndexOf(',');
        if (comma >= 0) spec = spec[..comma].Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0) return false;
        string left = spec[..dash].Trim();
        string right = spec[(dash + 1)..].Trim();

        if (totalLength <= 0) return false;
        if (left.Length == 0)
        {
            // Suffix range: bytes=-500
            if (!long.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out long suffix) || suffix <= 0)
                return false;
            start = Math.Max(0, totalLength - suffix);
            end = totalLength - 1;
            return true;
        }
        if (!long.TryParse(left, NumberStyles.Integer, CultureInfo.InvariantCulture, out start) || start < 0 || start >= totalLength)
            return false;
        if (right.Length == 0)
        {
            end = totalLength - 1;
            return true;
        }
        if (!long.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out end) || end < start)
            return false;
        if (end >= totalLength) end = totalLength - 1;
        return true;
    }

    private static async Task StreamFileResponseAsync(Stream stream, string filePath, string contentType, string? rangeHeader, CancellationToken stop)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
        long totalLength = fs.Length;
        bool hasRange = !string.IsNullOrWhiteSpace(rangeHeader);
        long start = 0;
        long end = totalLength > 0 ? totalLength - 1 : -1;

        if (hasRange)
        {
            if (!TryParseByteRange(rangeHeader, totalLength, out start, out end))
            {
                using var rangeTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                rangeTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                await WriteHeadersAndBodyAsync(stream, 416, "Range Not Satisfiable", [
                    ("Content-Range", $"bytes */{totalLength}"),
                    ("Accept-Ranges", "bytes"),
                    ("Content-Type", "text/plain")
                ], [], rangeTimeout.Token).ConfigureAwait(false);
                return;
            }
        }

        long sendLength = totalLength == 0 ? 0 : (end - start + 1);
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        bool activeContent = ext is ".html" or ".htm" or ".xhtml" or ".svg" or ".xml";
        bool isPdf = ext == ".pdf";
        var sb = new StringBuilder();
        sb.Append(hasRange ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        if (hasRange)
            sb.Append("Content-Range: bytes ").Append(start).Append('-').Append(end).Append('/').Append(totalLength).Append("\r\n");
        sb.Append("Content-Length: ").Append(sendLength).Append("\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("X-Frame-Options: DENY\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("Permissions-Policy: accelerometer=(), autoplay=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()\r\n");
        sb.Append(isPdf
            ? "Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'\r\n"
            : "Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; sandbox\r\n");
        if (activeContent)
            sb.Append("Content-Disposition: attachment\r\n");
        sb.Append("Connection: close\r\n\r\n");

        using (var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            headTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), headTimeout.Token).ConfigureAwait(false);
        }

        if (sendLength > 0)
        {
            if (start > 0) fs.Seek(start, SeekOrigin.Begin);
            byte[] buf = new byte[65536];
            long remaining = sendLength;
            while (remaining > 0)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                int toRead = (int)Math.Min(buf.Length, remaining);
                int r = await fs.ReadAsync(buf.AsMemory(0, toRead), idle.Token).ConfigureAwait(false);
                if (r <= 0) break;
                await stream.WriteAsync(buf.AsMemory(0, r), idle.Token).ConfigureAwait(false);
                remaining -= r;
            }
        }
        using var flushTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        flushTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        await stream.FlushAsync(flushTimeout.Token).ConfigureAwait(false);
    }

    private static Task WriteSimpleResponseAsync(Stream stream, int code, string reason, string contentType, byte[] body, CancellationToken ct, long? overrideContentLength = null) =>
        WriteHeadersAndBodyAsync(stream, code, reason, [("Content-Type", contentType), ("X-Content-Type-Options", "nosniff")], body, ct, overrideContentLength);

    private static async Task WriteHeadersAndBodyAsync(Stream stream, int code, string reason, List<(string Name, string Value)> headers, byte[] body, CancellationToken ct, long? overrideContentLength = null)
    {
        bool hasContentTypeOptions = false, hasFrameOptions = false, hasReferrer = false, hasPermissions = false, hasCsp = false;
        bool isHtml = false;
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(reason).Append("\r\n");
        foreach (var (name, value) in headers)
        {
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && value.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)) isHtml = true;
            else if (name.Equals("X-Content-Type-Options", StringComparison.OrdinalIgnoreCase)) hasContentTypeOptions = true;
            else if (name.Equals("X-Frame-Options", StringComparison.OrdinalIgnoreCase)) hasFrameOptions = true;
            else if (name.Equals("Referrer-Policy", StringComparison.OrdinalIgnoreCase)) hasReferrer = true;
            else if (name.Equals("Permissions-Policy", StringComparison.OrdinalIgnoreCase)) hasPermissions = true;
            else if (name.Equals("Content-Security-Policy", StringComparison.OrdinalIgnoreCase)) hasCsp = true;
            sb.Append(name).Append(": ").Append(value).Append("\r\n");
        }
        if (!hasContentTypeOptions) sb.Append("X-Content-Type-Options: nosniff\r\n");
        if (!hasFrameOptions) sb.Append("X-Frame-Options: DENY\r\n");
        if (!hasReferrer) sb.Append("Referrer-Policy: no-referrer\r\n");
        if (!hasPermissions) sb.Append("Permissions-Policy: accelerometer=(), autoplay=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()\r\n");
        if (!hasCsp)
        {
            sb.Append(isHtml
                ? "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'\r\n"
                : "Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'\r\n");
        }
        sb.Append("Content-Length: ").Append(overrideContentLength ?? body.Length).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string? ParseQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (string.Equals(Uri.UnescapeDataString(part[..eq]), key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return null;
    }

    private static string GuessContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".txt" or ".log" or ".md" => "text/plain; charset=utf-8",
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".zip" => "application/zip",
        _ => "application/octet-stream"
    };

}
