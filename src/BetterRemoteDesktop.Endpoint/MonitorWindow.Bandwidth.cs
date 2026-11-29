using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private async Task ConfigureBandwidth()
    {
        var item = navigation.Controls.OfType<RadioButton>().Single(button => button.Text == "Configuration");
        item.Checked = true;
        await ReadConfiguration();
    }

    private static async Task<(double Download, double Upload)> MeasureInternetSpeed(CancellationToken ct)
    {
        const int downloadBytes = 8 * 1024 * 1024, uploadBytes = 4 * 1024 * 1024;
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        using var download = new HttpRequestMessage(HttpMethod.Get, $"https://speed.cloudflare.com/__down?bytes={downloadBytes}");
        download.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        var timer = Stopwatch.StartNew();
        using var downloaded = await http.SendAsync(download, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        downloaded.EnsureSuccessStatusCode();
        using var input = await downloaded.Content.ReadAsStreamAsync(limit.Token);
        var buffer = new byte[65536];
        int total = 0, read;
        while ((read = await input.ReadAsync(buffer, limit.Token)) != 0)
        {
            total += read;
            if (total > downloadBytes) throw new IOException("Unexpected speed test response size.");
        }
        if (total != downloadBytes) throw new IOException("Incomplete download measurement.");
        double down = total * 0.000008 / timer.Elapsed.TotalSeconds;
        using var upload = new HttpRequestMessage(HttpMethod.Post, "https://speed.cloudflare.com/__up")
        { Content = new ByteArrayContent(RandomNumberGenerator.GetBytes(uploadBytes)) };
        upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        timer.Restart();
        using var uploaded = await http.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        uploaded.EnsureSuccessStatusCode();
        return (down, uploadBytes * 0.000008 / timer.Elapsed.TotalSeconds);
    }
}
