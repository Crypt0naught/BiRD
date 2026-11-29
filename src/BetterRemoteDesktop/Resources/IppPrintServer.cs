using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Runtime.InteropServices;
using System.Text;

namespace BetterRemoteDesktop;

// Pure-managed RFC 8010/8011 IPP/2.0 + PWG 5102.4 Raster server for BiRD shared printers.
// Allows Windows 10/11 workstations to install any BiRD shared printer natively using the
// built-in Microsoft IPP Class Driver (zero third-party drivers, zero UAC via BiRD service).
internal static class IppPrintServer
{
    private const ushort OpPrintJob = 0x0002;
    private const ushort OpValidateJob = 0x0004;
    private const ushort OpCreateJob = 0x0005;
    private const ushort OpSendDocument = 0x0006;
    private const ushort OpCancelJob = 0x0008;
    private const ushort OpGetJobAttributes = 0x0009;
    private const ushort OpGetJobs = 0x000A;
    private const ushort OpGetPrinterAttributes = 0x000B;

    private const ushort StatusOk = 0x0000;
    private const ushort StatusBadRequest = 0x0400;
    private const ushort StatusNotFound = 0x0406;
    private const ushort StatusOperationNotSupported = 0x0501;

    private const byte TagOperationAttributes = 0x01;
    private const byte TagJobAttributes = 0x02;
    private const byte TagEndOfAttributes = 0x03;
    private const byte TagPrinterAttributes = 0x04;

    private const byte ValInteger = 0x21;
    private const byte ValBoolean = 0x22;
    private const byte ValEnum = 0x23;
    private const byte ValResolution = 0x32;
    private const byte ValRangeOfInteger = 0x33;
    private const byte ValTextWithoutLang = 0x41;
    private const byte ValNameWithoutLang = 0x42;
    private const byte ValKeyword = 0x44;
    private const byte ValUri = 0x45;
    private const byte ValCharset = 0x47;
    private const byte ValNaturalLanguage = 0x48;
    private const byte ValMimeMediaType = 0x49;

    private static readonly long ServerStartTicks = Environment.TickCount64;
    private static int nextJobId = 1;
    private static readonly ConcurrentDictionary<int, TrackedIppJob> Jobs = new();

    private sealed class TrackedIppJob(int id, string name)
    {
        public int Id { get; } = id;
        public string Name { get; } = name;
        public int State { get; set; } = 3; // 3=pending, 5=processing, 7=canceled, 9=completed
        public DateTimeOffset CreatedUtc { get; } = DateTimeOffset.UtcNow;
    }

    internal sealed record ParsedIppRequest(
        byte MajorVersion,
        byte MinorVersion,
        ushort OperationId,
        uint RequestId,
        Dictionary<string, string> Attributes,
        int DocumentOffset);

    internal static ParsedIppRequest? ParseRequest(byte[] body)
    {
        if (body.Length < 9) return null;
        byte major = body[0];
        byte minor = body[1];
        ushort op = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(2, 2));
        uint reqId = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(4, 4));
        var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int pos = 8;
        string? lastName = null;
        while (pos < body.Length)
        {
            byte tag = body[pos++];
            if (tag == TagEndOfAttributes)
                return new ParsedIppRequest(major, minor, op, reqId, attrs, pos);
            if (tag <= 0x0F)
            {
                // Delimiter tag (group boundary)
                lastName = null;
                continue;
            }
            if (pos + 2 > body.Length) return null;
            int nameLen = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(pos, 2));
            pos += 2;
            if (pos + nameLen + 2 > body.Length) return null;
            string name = nameLen > 0 ? Encoding.UTF8.GetString(body, pos, nameLen) : (lastName ?? "");
            pos += nameLen;
            int valLen = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(pos, 2));
            pos += 2;
            if (pos + valLen > body.Length) return null;
            if (!string.IsNullOrEmpty(name))
            {
                lastName = name;
                string val = tag switch
                {
                    ValInteger or ValEnum when valLen == 4 => BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(pos, 4)).ToString(),
                    ValBoolean when valLen == 1 => body[pos] != 0 ? "true" : "false",
                    _ => Encoding.UTF8.GetString(body, pos, valLen)
                };
                attrs.TryAdd(name, val);
            }
            pos += valLen;
        }
        return null;
    }

    internal static byte[] HandleIppRequest(
        LocalWorkstationResource resource,
        string? requestHostHeader,
        string? bindIpv4,
        byte[] requestBody,
        Action<string, byte[], string> printCallback)
    {
        var req = ParseRequest(requestBody);
        if (req is null)
            return BuildSimpleReply(1, 1, StatusBadRequest, 1);

        byte respMajor = req.MajorVersion >= 2 ? (byte)2 : (byte)1;
        byte respMinor = req.MajorVersion >= 2 ? (byte)0 : (byte)1;
        string hostAuthority = !string.IsNullOrWhiteSpace(requestHostHeader)
            ? requestHostHeader.Trim()
            : $"{bindIpv4 ?? "127.0.0.1"}:{resource.Port}";
        string printerUri = $"http://{hostAuthority}/ipp/print";

        PruneOldJobs();

        switch (req.OperationId)
        {
            case OpGetPrinterAttributes:
                return BuildGetPrinterAttributesReply(respMajor, respMinor, req.RequestId, resource, printerUri);

            case OpValidateJob:
                return BuildSimpleReply(respMajor, respMinor, StatusOk, req.RequestId);

            case OpCreateJob:
            {
                int jobId = Interlocked.Increment(ref nextJobId);
                string jobName = req.Attributes.GetValueOrDefault("job-name") ?? "BiRD Print Job";
                var job = new TrackedIppJob(jobId, jobName) { State = 4 }; // pending-held awaiting Send-Document
                Jobs[jobId] = job;
                return BuildJobStatusReply(respMajor, respMinor, req.RequestId, printerUri, job);
            }

            case OpPrintJob:
            {
                int jobId = Interlocked.Increment(ref nextJobId);
                string jobName = req.Attributes.GetValueOrDefault("job-name") ?? "BiRD Print Job";
                var job = new TrackedIppJob(jobId, jobName) { State = 5 };
                Jobs[jobId] = job;
                int docLen = requestBody.Length - req.DocumentOffset;
                if (docLen > 0)
                {
                    byte[] docBytes = new byte[docLen];
                    Buffer.BlockCopy(requestBody, req.DocumentOffset, docBytes, 0, docLen);
                    string format = req.Attributes.GetValueOrDefault("document-format") ?? "application/octet-stream";
                    printCallback(resource.Target, docBytes, format);
                }
                job.State = 9; // completed
                return BuildJobStatusReply(respMajor, respMinor, req.RequestId, printerUri, job);
            }

            case OpSendDocument:
            {
                int jobId = req.Attributes.TryGetValue("job-id", out var jidText) && int.TryParse(jidText, out var parsedId)
                    ? parsedId
                    : Interlocked.Increment(ref nextJobId);
                var job = Jobs.GetOrAdd(jobId, id => new TrackedIppJob(id, "BiRD Print Job"));
                job.State = 5;
                int docLen = requestBody.Length - req.DocumentOffset;
                if (docLen > 0)
                {
                    byte[] docBytes = new byte[docLen];
                    Buffer.BlockCopy(requestBody, req.DocumentOffset, docBytes, 0, docLen);
                    string format = req.Attributes.GetValueOrDefault("document-format") ?? "application/octet-stream";
                    printCallback(resource.Target, docBytes, format);
                }
                job.State = 9; // completed
                return BuildJobStatusReply(respMajor, respMinor, req.RequestId, printerUri, job);
            }

            case OpGetJobAttributes:
            {
                if (req.Attributes.TryGetValue("job-id", out var jidText) && int.TryParse(jidText, out var jid) &&
                    Jobs.TryGetValue(jid, out var job))
                    return BuildJobStatusReply(respMajor, respMinor, req.RequestId, printerUri, job);
                return BuildSimpleReply(respMajor, respMinor, StatusNotFound, req.RequestId);
            }

            case OpGetJobs:
                return BuildSimpleReply(respMajor, respMinor, StatusOk, req.RequestId);

            case OpCancelJob:
            {
                if (req.Attributes.TryGetValue("job-id", out var jidText) && int.TryParse(jidText, out var jid) &&
                    Jobs.TryGetValue(jid, out var job))
                    job.State = 7; // canceled
                return BuildSimpleReply(respMajor, respMinor, StatusOk, req.RequestId);
            }

            default:
                return BuildSimpleReply(respMajor, respMinor, StatusOperationNotSupported, req.RequestId);
        }
    }

    private static void PruneOldJobs()
    {
        if (Jobs.Count <= 64) return;
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(15);
        foreach (var kv in Jobs)
        {
            if (kv.Value.CreatedUtc < cutoff) Jobs.TryRemove(kv.Key, out _);
        }
    }

    private static byte[] BuildSimpleReply(byte major, byte minor, ushort status, uint requestId)
    {
        using var ms = new MemoryStream();
        WriteHeader(ms, major, minor, status, requestId);
        ms.WriteByte(TagOperationAttributes);
        WriteStringAttr(ms, ValCharset, "attributes-charset", "utf-8");
        WriteStringAttr(ms, ValNaturalLanguage, "attributes-natural-language", "en");
        ms.WriteByte(TagEndOfAttributes);
        return ms.ToArray();
    }

    private static byte[] BuildJobStatusReply(byte major, byte minor, uint requestId, string printerUri, TrackedIppJob job)
    {
        using var ms = new MemoryStream();
        WriteHeader(ms, major, minor, StatusOk, requestId);
        ms.WriteByte(TagOperationAttributes);
        WriteStringAttr(ms, ValCharset, "attributes-charset", "utf-8");
        WriteStringAttr(ms, ValNaturalLanguage, "attributes-natural-language", "en");
        ms.WriteByte(TagJobAttributes);
        WriteIntAttr(ms, ValInteger, "job-id", job.Id);
        WriteStringAttr(ms, ValUri, "job-uri", $"{printerUri}/{job.Id}");
        WriteIntAttr(ms, ValEnum, "job-state", job.State);
        WriteStringAttr(ms, ValKeyword, "job-state-reasons", job.State == 9 ? "job-completed-successfully" : "none");
        WriteStringAttr(ms, ValNameWithoutLang, "job-name", job.Name);
        ms.WriteByte(TagEndOfAttributes);
        return ms.ToArray();
    }

    private static byte[] BuildGetPrinterAttributesReply(byte major, byte minor, uint requestId, LocalWorkstationResource resource, string printerUri)
    {
        int uptimeSeconds = Math.Max(1, (int)((Environment.TickCount64 - ServerStartTicks) / 1000));
        using var ms = new MemoryStream();
        WriteHeader(ms, major, minor, StatusOk, requestId);
        ms.WriteByte(TagOperationAttributes);
        WriteStringAttr(ms, ValCharset, "attributes-charset", "utf-8");
        WriteStringAttr(ms, ValNaturalLanguage, "attributes-natural-language", "en");

        ms.WriteByte(TagPrinterAttributes);
        WriteStringAttr(ms, ValUri, "printer-uri-supported", printerUri);
        WriteStringAttr(ms, ValKeyword, "uri-security-supported", "none");
        WriteStringAttr(ms, ValKeyword, "uri-authentication-supported", "none");
        WriteStringAttr(ms, ValNameWithoutLang, "printer-name", resource.Name);
        WriteStringAttr(ms, ValTextWithoutLang, "printer-info", resource.Name);
        WriteStringAttr(ms, ValTextWithoutLang, "printer-make-and-model", "BiRD Shared Printer");
        WriteStringAttr(ms, ValUri, "printer-uuid", $"urn:uuid:{resource.Id:D}");
        WriteBoolAttr(ms, "printer-is-accepting-jobs", true);
        WriteIntAttr(ms, ValEnum, "printer-state", 3); // idle
        WriteStringAttr(ms, ValKeyword, "printer-state-reasons", "none");
        WriteIntAttr(ms, ValInteger, "queued-job-count", 0);
        WriteIntAttr(ms, ValInteger, "printer-up-time", uptimeSeconds);

        WriteMultiStringAttr(ms, ValKeyword, "ipp-versions-supported", ["1.1", "2.0"]);
        WriteMultiIntAttr(ms, ValEnum, "operations-supported", [
            OpPrintJob, OpValidateJob, OpCreateJob, OpSendDocument, OpCancelJob,
            OpGetJobAttributes, OpGetJobs, OpGetPrinterAttributes
        ]);
        WriteStringAttr(ms, ValCharset, "charset-configured", "utf-8");
        WriteStringAttr(ms, ValCharset, "charset-supported", "utf-8");
        WriteStringAttr(ms, ValNaturalLanguage, "natural-language-configured", "en");
        WriteStringAttr(ms, ValNaturalLanguage, "generated-natural-language-supported", "en");

        // Advertise PWG Raster so Windows Microsoft IPP Class Driver renders any document cleanly at 300 DPI.
        WriteStringAttr(ms, ValMimeMediaType, "document-format-default", "image/pwg-raster");
        WriteMultiStringAttr(ms, ValMimeMediaType, "document-format-supported", [
            "image/pwg-raster", "application/octet-stream", "text/plain"
        ]);
        WriteResolutionAttr(ms, "pwg-raster-document-resolution-supported", 300, 300);
        WriteStringAttr(ms, ValKeyword, "pwg-raster-document-sheet-back", "normal");
        WriteMultiStringAttr(ms, ValKeyword, "pwg-raster-document-type-supported", ["srgb_8", "sgray_8"]);

        WriteBoolAttr(ms, "color-supported", true);
        WriteStringAttr(ms, ValKeyword, "print-color-mode-default", "color");
        WriteMultiStringAttr(ms, ValKeyword, "print-color-mode-supported", ["color", "monochrome"]);
        WriteResolutionAttr(ms, "printer-resolution-default", 300, 300);
        WriteResolutionAttr(ms, "printer-resolution-supported", 300, 300);

        WriteStringAttr(ms, ValKeyword, "media-default", "na_letter_8.5x11in");
        WriteStringAttr(ms, ValKeyword, "media-ready", "na_letter_8.5x11in");
        WriteMultiStringAttr(ms, ValKeyword, "media-supported", [
            "na_letter_8.5x11in", "iso_a4_210x297mm", "na_legal_8.5x14in"
        ]);
        WriteIntAttr(ms, ValInteger, "media-left-margin-supported", 423);
        WriteIntAttr(ms, ValInteger, "media-right-margin-supported", 423);
        WriteIntAttr(ms, ValInteger, "media-top-margin-supported", 423);
        WriteIntAttr(ms, ValInteger, "media-bottom-margin-supported", 423);

        WriteStringAttr(ms, ValKeyword, "sides-default", "one-sided");
        WriteStringAttr(ms, ValKeyword, "sides-supported", "one-sided");
        WriteIntAttr(ms, ValInteger, "copies-default", 1);
        WriteRangeAttr(ms, "copies-supported", 1, 99);
        WriteIntAttr(ms, ValEnum, "orientation-requested-default", 3); // portrait
        WriteMultiIntAttr(ms, ValEnum, "orientation-requested-supported", [3, 4]);
        WriteIntAttr(ms, ValEnum, "print-quality-default", 4); // normal
        WriteIntAttr(ms, ValEnum, "print-quality-supported", 4);
        WriteStringAttr(ms, ValKeyword, "compression-supported", "none");
        WriteStringAttr(ms, ValKeyword, "pdl-override-supported", "attempted");
        WriteBoolAttr(ms, "multiple-document-jobs-supported", false);

        ms.WriteByte(TagEndOfAttributes);
        return ms.ToArray();
    }

    // --- PWG 5102.4 Raster Decoder ("RaS2") -> System.Drawing.Bitmap pages ---
    internal static bool IsPwgRaster(ReadOnlySpan<byte> data) =>
        data.Length >= 4 + 1796 && data[0] == (byte)'R' && data[1] == (byte)'a' && data[2] == (byte)'S' && data[3] == (byte)'2';

    internal static List<Bitmap> DecodePwgRasterPages(ReadOnlySpan<byte> data)
    {
        if (!IsPwgRaster(data))
            throw new InvalidDataException("Data is not a valid PWG Raster (RaS2) stream.");

        var pages = new List<Bitmap>();
        const long MaxTotalDecodedBytes = 256L * 1024 * 1024;
        long totalDecodedBytes = 0;
        int pos = 4; // Skip "RaS2" sync word
        try
        {
            while (pos + 1796 <= data.Length)
            {
                var hdr = data.Slice(pos, 1796);
                pos += 1796;

                uint width = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(372, 4));
                uint height = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(376, 4));
                uint bitsPerColor = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(384, 4));
                uint bitsPerPixel = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(388, 4));
                uint bytesPerLine = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(392, 4));
                uint colorSpace = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(400, 4));

                if (width is 0 or > 12000 || height is 0 or > 16000 || bitsPerPixel is not (1 or 8 or 24))
                    throw new InvalidDataException($"Unsupported PWG Raster page geometry ({width}x{height}, bpp={bitsPerPixel}).");
                ulong minRowBytes = ((ulong)width * bitsPerPixel + 7UL) / 8UL;
                ulong maxRowBytes = (ulong)width * 4UL;
                if (bytesPerLine < minRowBytes || bytesPerLine > maxRowBytes)
                    throw new InvalidDataException($"Invalid PWG Raster bytesPerLine ({bytesPerLine}) for {width}px @ {bitsPerPixel}bpp.");
                if (pages.Count >= 100)
                    throw new InvalidDataException("PWG Raster page limit (100 pages) exceeded.");
                long pageRgbBytes = (long)width * height * 3L;
                if (totalDecodedBytes + pageRgbBytes > MaxTotalDecodedBytes)
                    throw new InvalidDataException("PWG Raster total decoded memory budget (256 MiB) exceeded.");
                totalDecodedBytes += pageRgbBytes;

                int bppBytes = Math.Max(1, (int)((bitsPerPixel + 7) / 8));
                var bmp = new Bitmap((int)width, (int)height, PixelFormat.Format24bppRgb);
                pages.Add(bmp);

                var rect = new Rectangle(0, 0, (int)width, (int)height);
                var locked = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int dstStride = Math.Abs(locked.Stride);
                    byte[] rowBuf = new byte[Math.Max((int)bytesPerLine, (int)width * bppBytes)];
                    byte[] bgrRow = new byte[dstStride];
                    int y = 0;

                    while (y < (int)height && pos < data.Length)
                    {
                        int lineRepeat = data[pos++] + 1;
                        int rowOffset = 0;
                        int targetRowBytes = (int)bytesPerLine;

                        while (rowOffset < targetRowBytes && pos < data.Length)
                        {
                            sbyte count = unchecked((sbyte)data[pos++]);
                            if (count >= 0)
                            {
                                int repeatPixels = count + 1;
                                if (pos + bppBytes > data.Length) break;
                                var pixel = data.Slice(pos, bppBytes);
                                pos += bppBytes;
                                for (int r = 0; r < repeatPixels && rowOffset + bppBytes <= targetRowBytes; r++)
                                {
                                    pixel.CopyTo(rowBuf.AsSpan(rowOffset, bppBytes));
                                    rowOffset += bppBytes;
                                }
                            }
                            else
                            {
                                int literalPixels = -count;
                                int literalBytes = literalPixels * bppBytes;
                                int avail = Math.Min(literalBytes, Math.Min(data.Length - pos, targetRowBytes - rowOffset));
                                if (avail > 0)
                                {
                                    data.Slice(pos, avail).CopyTo(rowBuf.AsSpan(rowOffset, avail));
                                    rowOffset += avail;
                                    pos += Math.Min(literalBytes, data.Length - pos);
                                }
                                else break;
                            }
                        }

                        ConvertRasterRowToBgr24(rowBuf, bgrRow, (int)width, (int)bitsPerColor, (int)bitsPerPixel, colorSpace);
                        for (int r = 0; r < lineRepeat && y < (int)height; r++, y++)
                        {
                            IntPtr dstPtr = IntPtr.Add(locked.Scan0, y * locked.Stride);
                            Marshal.Copy(bgrRow, 0, dstPtr, Math.Min(bgrRow.Length, (int)width * 3));
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(locked);
                }
            }
            return pages;
        }
        catch
        {
            foreach (var b in pages) b.Dispose();
            throw;
        }
    }

    private static void ConvertRasterRowToBgr24(byte[] src, byte[] dstBgr, int width, int bitsPerColor, int bitsPerPixel, uint colorSpace)
    {
        if (bitsPerPixel == 24 && bitsPerColor == 8)
        {
            // sRGB8 / RGB8 -> BGR24
            for (int x = 0; x < width; x++)
            {
                int s = x * 3;
                int d = x * 3;
                dstBgr[d] = src[s + 2];     // B
                dstBgr[d + 1] = src[s + 1]; // G
                dstBgr[d + 2] = src[s];     // R
            }
            return;
        }
        if (bitsPerPixel == 8 && bitsPerColor == 8)
        {
            // sGray8 (18) / White (0) vs Black (3, inverted)
            bool invert = colorSpace == 3;
            for (int x = 0; x < width; x++)
            {
                byte v = invert ? (byte)(255 - src[x]) : src[x];
                int d = x * 3;
                dstBgr[d] = v;
                dstBgr[d + 1] = v;
                dstBgr[d + 2] = v;
            }
            return;
        }
        if (bitsPerPixel == 1)
        {
            bool invert = colorSpace == 3;
            for (int x = 0; x < width; x++)
            {
                bool bit = ((src[x >> 3] >> (7 - (x & 7))) & 1) != 0;
                byte v = (invert ? !bit : bit) ? (byte)255 : (byte)0;
                int d = x * 3;
                dstBgr[d] = v;
                dstBgr[d + 1] = v;
                dstBgr[d + 2] = v;
            }
            return;
        }
        // Fallback: white row
        Array.Fill(dstBgr, (byte)255);
    }

    internal static void PrintBitmapsToWindowsPrinter(string printerName, IReadOnlyList<Bitmap> pages)
    {
        if (pages.Count == 0) return;
        using var doc = new PrintDocument();
        doc.PrinterSettings.PrinterName = printerName;
        if (!doc.PrinterSettings.IsValid)
            throw new InvalidOperationException($"Windows printer '{printerName}' is not available.");
        doc.DocumentName = "BiRD Shared Print Job";
        int pageIndex = 0;
        doc.PrintPage += (_, e) =>
        {
            if (e.Graphics is null || pageIndex >= pages.Count) return;
            var bmp = pages[pageIndex++];
            RectangleF area = e.PageBounds;
            float scale = Math.Min(area.Width / bmp.Width, area.Height / bmp.Height);
            float drawW = bmp.Width * scale;
            float drawH = bmp.Height * scale;
            float x = area.Left + (area.Width - drawW) / 2f;
            float y = area.Top + (area.Height - drawH) / 2f;
            e.Graphics.DrawImage(bmp, x, y, drawW, drawH);
            e.HasMorePages = pageIndex < pages.Count;
        };
        doc.Print();
    }

    internal static string FormatLocalInstalledPrinterName(string hostName, string printerName)
    {
        static string Clean(string s, int max)
        {
            var sb = new StringBuilder(Math.Min(s.Length, max));
            foreach (char c in s.Trim())
            {
                if (char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '(' or ')')
                    sb.Append(c);
                if (sb.Length >= max) break;
            }
            return sb.ToString().Trim();
        }
        string h = Clean(hostName, 24);
        string p = Clean(printerName, 44);
        if (h.Length == 0) h = "Host";
        if (p.Length == 0) p = "Printer";
        return $"BiRD - {h} - {p}";
    }

    private static void WriteHeader(MemoryStream ms, byte major, byte minor, ushort status, uint requestId)
    {
        Span<byte> hdr = stackalloc byte[8];
        hdr[0] = major;
        hdr[1] = minor;
        BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(2, 2), status);
        BinaryPrimitives.WriteUInt32BigEndian(hdr.Slice(4, 4), requestId);
        ms.Write(hdr);
    }

    private static void WriteStringAttr(MemoryStream ms, byte valueTag, string name, string value)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] valBytes = Encoding.UTF8.GetBytes(value);
        Span<byte> len = stackalloc byte[2];
        ms.WriteByte(valueTag);
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)nameBytes.Length);
        ms.Write(len);
        ms.Write(nameBytes);
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)valBytes.Length);
        ms.Write(len);
        ms.Write(valBytes);
    }

    private static void WriteMultiStringAttr(MemoryStream ms, byte valueTag, string name, string[] values)
    {
        for (int i = 0; i < values.Length; i++)
            WriteStringAttr(ms, valueTag, i == 0 ? name : "", values[i]);
    }

    private static void WriteIntAttr(MemoryStream ms, byte valueTag, string name, int value)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        Span<byte> buf = stackalloc byte[4];
        ms.WriteByte(valueTag);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(0, 2), (ushort)nameBytes.Length);
        ms.Write(buf.Slice(0, 2));
        ms.Write(nameBytes);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(0, 2), 4);
        ms.Write(buf.Slice(0, 2));
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        ms.Write(buf);
    }

    private static void WriteMultiIntAttr(MemoryStream ms, byte valueTag, string name, int[] values)
    {
        for (int i = 0; i < values.Length; i++)
            WriteIntAttr(ms, valueTag, i == 0 ? name : "", values[i]);
    }

    private static void WriteBoolAttr(MemoryStream ms, string name, bool value)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        Span<byte> len = stackalloc byte[2];
        ms.WriteByte(ValBoolean);
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)nameBytes.Length);
        ms.Write(len);
        ms.Write(nameBytes);
        BinaryPrimitives.WriteUInt16BigEndian(len, 1);
        ms.Write(len);
        ms.WriteByte(value ? (byte)1 : (byte)0);
    }

    private static void WriteResolutionAttr(MemoryStream ms, string name, int xDpi, int yDpi)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        Span<byte> buf = stackalloc byte[9];
        ms.WriteByte(ValResolution);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(0, 2), (ushort)nameBytes.Length);
        ms.Write(buf.Slice(0, 2));
        ms.Write(nameBytes);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(0, 2), 9);
        ms.Write(buf.Slice(0, 2));
        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(0, 4), xDpi);
        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(4, 4), yDpi);
        buf[8] = 3; // 3 = dots per inch
        ms.Write(buf);
    }

    private static void WriteRangeAttr(MemoryStream ms, string name, int lower, int upper)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        Span<byte> buf = stackalloc byte[8];
        ms.WriteByte(ValRangeOfInteger);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(0, 2), (ushort)nameBytes.Length);
        ms.Write(buf.Slice(0, 2));
        ms.Write(nameBytes);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(0, 2), 8);
        ms.Write(buf.Slice(0, 2));
        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(0, 4), lower);
        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(4, 4), upper);
        ms.Write(buf);
    }
}
