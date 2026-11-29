using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record MediaHubInfo(
    bool Enabled,
    bool HardwareTranscode,
    string? GpuName = null,
    int MaxTranscodeTiers = 2,
    bool Mosaic = false);

public sealed record MosaicSlot(string HostId, string Key);

public sealed record MosaicRequest(
    int Layout,
    int Width,
    int Height,
    int Fps,
    int Bitrate,
    MosaicSlot[] Slots);

internal sealed record MosaicHelloReply(
    bool Ok,
    VideoFormat? Format = null,
    long ReceivedTicks = 0,
    long SentTicks = 0,
    int PipelineLatencyMs = 0,
    string? Error = null);

public sealed record ViewerMediaHubSettings(bool Enabled = false)
{
    private static readonly string SettingsDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterRemoteDesktop");
    private static readonly string SettingsPath = Path.Combine(SettingsDirectory, "media-hub-settings.json");

    public static ViewerMediaHubSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new ViewerMediaHubSettings(false);
            return JsonSerializer.Deserialize<ViewerMediaHubSettings>(File.ReadAllText(SettingsPath), Wire.Json)
                ?? new ViewerMediaHubSettings(false);
        }
        catch { return new ViewerMediaHubSettings(false); }
    }

    public static void Save(ViewerMediaHubSettings settings)
    {
        Directory.CreateDirectory(SettingsDirectory);
        string tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Wire.Json));
        File.Move(tmp, SettingsPath, overwrite: true);
    }
}

public static class MediaHubProtocol
{
    public const string InfoRoute = "/relay/media-hub-info";
    public const string IngestRoute = "/media-hub/ingest";
    public const string ViewerRoute = "/media-hub/video";
    public const string MosaicRoute = "/media-hub/mosaic";
    public const string IngestOp = "media-hub-ingest";
    public const string IngestTraffic = "media-hub-ingest";
    public const string ViewerTraffic = "media-hub";
    public const string MosaicTraffic = "media-hub-mosaic";
    public const long KeyframeRequestSignal = 1L;

    public const string PrivacyDisclosure =
        "Routes remote cloud video and multi-view (4-up / 9-up) mosaic grids through your Nest server for GPU-accelerated passthrough, adaptive transcoding, and single-stream compositing. " +
        "While active, the video stream is processed by the Nest server strictly in volatile memory; Nest contains no screen capture, screenshot, " +
        "or recording capabilities, so your content remains safe within Nest administration. Keyboard, mouse, clipboard, and control " +
        "input always remain end-to-end encrypted directly with the Host.";

    private static readonly ConcurrentDictionary<string, (MediaHubInfo? Info, long CachedAtTicks)> InfoCache = new(StringComparer.OrdinalIgnoreCase);

    internal static void ClearInfoCache() => InfoCache.Clear();

    private static Uri BuildInfoUri(Uri uri) => new UriBuilder(uri)
    {
        Scheme = uri.Scheme is "wss" or "https" ? "https" : "http",
        Path = InfoRoute,
        Query = "",
        Fragment = ""
    }.Uri;

    public static Uri InfoUri(CloudEndpoint endpoint) => BuildInfoUri(endpoint.Validate());

    public static Uri IngestUri(CloudEndpoint endpoint)
    {
        var uri = endpoint.Validate();
        return new UriBuilder(uri) { Path = IngestRoute, Query = "", Fragment = "" }.Uri;
    }

    public static Uri ViewerUri(CloudEndpoint endpoint)
    {
        var uri = endpoint.Validate();
        return new UriBuilder(uri) { Path = ViewerRoute, Query = "", Fragment = "" }.Uri;
    }

    public static Uri MosaicUri(CloudEndpoint endpoint)
    {
        var uri = endpoint.Validate();
        return new UriBuilder(uri) { Path = MosaicRoute, Query = "", Fragment = "" }.Uri;
    }

    public static async Task<MediaHubInfo?> FetchInfoAsync(CloudEndpoint endpoint, CancellationToken ct, bool bypassCache = false)
        => await FetchInfoAsync(InfoUri(endpoint), ct, bypassCache).ConfigureAwait(false);

    public static async Task<MediaHubInfo?> FetchInfoAsync(string relayUrl, CancellationToken ct, bool bypassCache = false)
    {
        if (string.IsNullOrWhiteSpace(relayUrl) || !Uri.TryCreate(relayUrl.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("wss" or "ws" or "https" or "http"))
            return null;
        return await FetchInfoAsync(BuildInfoUri(uri), ct, bypassCache).ConfigureAwait(false);
    }

    private static async Task<MediaHubInfo?> FetchInfoAsync(Uri infoUri, CancellationToken ct, bool bypassCache)
    {
        if (ProxyTransport.EnvironmentProxy() is not null) return null;
        string cacheKey = infoUri.AbsoluteUri;
        long now = Environment.TickCount64;
        if (!bypassCache && InfoCache.TryGetValue(cacheKey, out var cached) && (now - cached.CachedAtTicks) < 30_000)
            return cached.Info;

        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2.5) };
            using var resp = await http.GetAsync(infoUri, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                InfoCache[cacheKey] = (null, now);
                return null;
            }
            var info = await resp.Content.ReadFromJsonAsync<MediaHubInfo>(Wire.Json, ct).ConfigureAwait(false);
            InfoCache[cacheKey] = (info, now);
            return info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            InfoCache[cacheKey] = (null, now);
            return null;
        }
    }

    // Fast, allocation-free, single-threaded bilinear NV12 downscaler (Y plane + interleaved UV plane).
    // Safe to call from any dedicated transcode worker thread without GDI/WinForms dependencies.
    public static void ScaleNv12(ReadOnlySpan<byte> src, int srcW, int srcH, Span<byte> dst, int dstW, int dstH)
    {
        if (srcW == dstW && srcH == dstH)
        {
            src[..(dstW * dstH * 3 / 2)].CopyTo(dst);
            return;
        }
        ScaleNv12IntoRect(src, srcW, srcH, dst, dstW, dstH, 0, 0, dstW, dstH);
    }

    // Broadcast-black NV12 fill (Y=16, UV=128) for an even-aligned rectangle inside a canvas.
    public static void FillNv12Rect(Span<byte> canvas, int canvasW, int canvasH, int x, int y, int w, int h)
    {
        x = Math.Clamp(x & ~1, 0, canvasW & ~1);
        y = Math.Clamp(y & ~1, 0, canvasH & ~1);
        w = Math.Clamp(w & ~1, 0, (canvasW & ~1) - x);
        h = Math.Clamp(h & ~1, 0, (canvasH & ~1) - y);
        if (w <= 0 || h <= 0) return;

        for (int row = y; row < y + h; row++)
            canvas.Slice(row * canvasW + x, w).Fill(16);

        int uvBase = canvasW * canvasH;
        int uvY0 = y >> 1;
        int uvY1 = (y + h) >> 1;
        for (int row = uvY0; row < uvY1; row++)
            canvas.Slice(uvBase + row * canvasW + x, w).Fill(128);
    }

    // Computes an even-aligned aspect-preserving target rectangle centered inside a mosaic cell.
    public static (int OffsetX, int OffsetY, int FitW, int FitH) FitAspectEven(int srcW, int srcH, int cellW, int cellH)
    {
        int maxW = Math.Max(2, cellW & ~1);
        int maxH = Math.Max(2, cellH & ~1);
        if (srcW <= 0 || srcH <= 0) return (0, 0, maxW, maxH);
        double scale = Math.Min((double)maxW / srcW, (double)maxH / srcH);
        int fitW = Math.Clamp(((int)Math.Round(srcW * scale)) & ~1, 2, maxW);
        int fitH = Math.Clamp(((int)Math.Round(srcH * scale)) & ~1, 2, maxH);
        int offX = ((maxW - fitW) / 2) & ~1;
        int offY = ((maxH - fitH) / 2) & ~1;
        return (offX, offY, fitW, fitH);
    }

    // Fast row-wise copy of a tile-sized NV12 buffer into an even-aligned cell in a larger NV12 canvas.
    public static void CopyNv12TileIntoCanvas(
        ReadOnlySpan<byte> tile, int tileW, int tileH,
        Span<byte> canvas, int canvasW, int canvasH, int cellX, int cellY)
    {
        if (tileW <= 0 || tileH <= 0 || cellX < 0 || cellY < 0 || cellX + tileW > canvasW || cellY + tileH > canvasH)
            return;
        for (int r = 0; r < tileH; r++)
            tile.Slice(r * tileW, tileW).CopyTo(canvas.Slice((cellY + r) * canvasW + cellX, tileW));

        int tileUvBase = tileW * tileH;
        int canvasUvBase = canvasW * canvasH;
        int uvH = tileH >> 1;
        int uvCellY = cellY >> 1;
        for (int r = 0; r < uvH; r++)
            tile.Slice(tileUvBase + r * tileW, tileW).CopyTo(canvas.Slice(canvasUvBase + (uvCellY + r) * canvasW + cellX, tileW));
    }

    // Allocation-free bilinear NV12 scaler directly into an even-aligned sub-rectangle of a target NV12 buffer.
    public static void ScaleNv12IntoRect(
        ReadOnlySpan<byte> src, int srcW, int srcH,
        Span<byte> dst, int dstStrideW, int dstStrideH,
        int dstX, int dstY, int dstW, int dstH)
    {
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0) return;
        dstX &= ~1; dstY &= ~1; dstW &= ~1; dstH &= ~1;
        if (dstX < 0 || dstY < 0 || dstX + dstW > dstStrideW || dstY + dstH > dstStrideH) return;

        if (srcW == dstW && srcH == dstH)
        {
            CopyNv12TileIntoCanvas(src, srcW, srcH, dst, dstStrideW, dstStrideH, dstX, dstY);
            return;
        }

        int xStep = (int)(((long)srcW << 16) / dstW);
        int yStep = (int)(((long)srcH << 16) / dstH);
        int maxSrcX = srcW - 1;
        int maxSrcY = srcH - 1;

        for (int dy = 0; dy < dstH; dy++)
        {
            int syFixed = dy * yStep;
            int sy0 = Math.Min(syFixed >> 16, maxSrcY);
            int sy1 = Math.Min(sy0 + 1, maxSrcY);
            int fy = (syFixed >> 8) & 0xFF;
            int ify = 256 - fy;
            int row0 = sy0 * srcW;
            int row1 = sy1 * srcW;
            int dstRow = (dstY + dy) * dstStrideW + dstX;

            int sxFixed = 0;
            for (int dx = 0; dx < dstW; dx++)
            {
                int sx0 = Math.Min(sxFixed >> 16, maxSrcX);
                int sx1 = Math.Min(sx0 + 1, maxSrcX);
                int fx = (sxFixed >> 8) & 0xFF;
                int ifx = 256 - fx;

                int top = src[row0 + sx0] * ifx + src[row0 + sx1] * fx;
                int bot = src[row1 + sx0] * ifx + src[row1 + sx1] * fx;
                dst[dstRow + dx] = (byte)((top * ify + bot * fy + 32768) >> 16);
                sxFixed += xStep;
            }
        }

        int srcUvOffset = srcW * srcH;
        int dstUvOffset = dstStrideW * dstStrideH;
        int srcUvW = srcW >> 1;
        int srcUvH = srcH >> 1;
        int dstUvW = dstW >> 1;
        int dstUvH = dstH >> 1;
        int uvXStep = (int)(((long)srcUvW << 16) / dstUvW);
        int uvYStep = (int)(((long)srcUvH << 16) / dstUvH);
        int maxUvX = srcUvW - 1;
        int maxUvY = srcUvH - 1;
        int dstUvY = dstY >> 1;

        for (int dy = 0; dy < dstUvH; dy++)
        {
            int syFixed = dy * uvYStep;
            int sy0 = Math.Min(syFixed >> 16, maxUvY);
            int sy1 = Math.Min(sy0 + 1, maxUvY);
            int fy = (syFixed >> 8) & 0xFF;
            int ify = 256 - fy;
            int row0 = srcUvOffset + sy0 * srcW;
            int row1 = srcUvOffset + sy1 * srcW;
            int dstRow = dstUvOffset + (dstUvY + dy) * dstStrideW + dstX;

            int sxFixed = 0;
            for (int dx = 0; dx < dstUvW; dx++)
            {
                int sx0 = Math.Min(sxFixed >> 16, maxUvX) << 1;
                int sx1 = Math.Min((sxFixed >> 16) + 1, maxUvX) << 1;
                int fx = (sxFixed >> 8) & 0xFF;
                int ifx = 256 - fx;

                int uTop = src[row0 + sx0] * ifx + src[row0 + sx1] * fx;
                int uBot = src[row1 + sx0] * ifx + src[row1 + sx1] * fx;
                int vTop = src[row0 + sx0 + 1] * ifx + src[row0 + sx1 + 1] * fx;
                int vBot = src[row1 + sx0 + 1] * ifx + src[row1 + sx1 + 1] * fx;

                int dstIdx = dstRow + (dx << 1);
                dst[dstIdx] = (byte)((uTop * ify + uBot * fy + 32768) >> 16);
                dst[dstIdx + 1] = (byte)((vTop * ify + vBot * fy + 32768) >> 16);
                sxFixed += uvXStep;
            }
        }
    }
}
