using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop.Presentation;

internal static class PresentationSelfTest
{
    internal static async Task Run()
    {
        int passed = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("FAIL: " + message);
            passed++;
            Console.WriteLine("PASS " + message);
        }

        // 1. Fmp4Muxer Annex-B parsing + box generation checks
        byte[] sps = [0x67, 0x64, 0x00, 0x28, 0xAC, 0xD9, 0x40, 0x78, 0x02, 0x27, 0xE5];
        byte[] pps = [0x68, 0xEB, 0xE3, 0xCB, 0x22, 0xC0];
        byte[] idr = [0x65, 0x88, 0x84, 0x00, 0x10, 0x20, 0x30, 0x40];
        byte[] filler = [0x0C, 0xFF, 0xFF, 0x80];
        byte[] annexB = [0, 0, 0, 1, .. sps, 0, 0, 1, .. pps, 0, 0, 0, 1, .. idr, 0, 0, 0, 1, .. filler];

        var au = Fmp4Muxer.ParseH264AnnexB(annexB);
        Check(au.IsKeyFrame && au.Sps is not null && au.Pps is not null &&
            au.Sps.AsSpan().SequenceEqual(sps) && au.Pps.AsSpan().SequenceEqual(pps),
            "Annex-B parser extracts SPS, PPS, and IDR keyframe flag across 3- and 4-byte start codes");
        Check(au.AvccPayload.Length == 4 + idr.Length &&
            BinaryPrimitives.ReadInt32BigEndian(au.AvccPayload) == idr.Length &&
            au.AvccPayload.AsSpan(4).SequenceEqual(idr),
            "Annex-B parser converts VCL NALs to 4-byte AVCC and strips filler NALs");
        Check(Fmp4Muxer.H264CodecString(au.Sps!) == "avc1.640028",
            "SPS profile/compat/level maps to exact MSE codec string avc1.640028");

        byte[] videoInit = Fmp4Muxer.BuildVideoInitSegment(1920, 1080, sps, pps);
        Check(ContainsAscii(videoInit, "ftyp") && ContainsAscii(videoInit, "moov") &&
            ContainsAscii(videoInit, "avc1") && ContainsAscii(videoInit, "avcC") && ContainsAscii(videoInit, "mvex"),
            "video fMP4 init segment contains ftyp, moov, avc1, avcC, and mvex boxes");

        byte[] audioInit = Fmp4Muxer.BuildAudioInitSegment();
        Check(ContainsAscii(audioInit, "ftyp") && ContainsAscii(audioInit, "mp4a") && ContainsAscii(audioInit, "esds"),
            "audio fMP4 init segment contains ftyp, mp4a, and esds boxes for AAC-LC");

        byte[] mediaSeg = Fmp4Muxer.BuildMediaSegment(1, 1, 90_000, 3000, au.AvccPayload, isSyncSample: true);
        Check(ContainsAscii(mediaSeg, "moof") && ContainsAscii(mediaSeg, "tfdt") && ContainsAscii(mediaSeg, "trun") &&
            ContainsAscii(mediaSeg, "mdat") && mediaSeg.AsSpan(mediaSeg.Length - au.AvccPayload.Length).SequenceEqual(au.AvccPayload),
            "fMP4 media segment builds valid moof/tfdt/trun/mdat with exact payload");

        // 2. Private LAN address filter checks
        Check(LocalPresentationServer.IsPrivateLanAddress(IPAddress.Loopback) &&
            LocalPresentationServer.IsPrivateLanAddress(IPAddress.Parse("192.168.10.225")) &&
            LocalPresentationServer.IsPrivateLanAddress(IPAddress.Parse("192.168.1.50")) &&
            LocalPresentationServer.IsPrivateLanAddress(IPAddress.Parse("172.16.0.1")) &&
            LocalPresentationServer.IsPrivateLanAddress(IPAddress.Parse("fc00::1")),
            "private LAN and loopback addresses are admitted");
        Check(!LocalPresentationServer.IsPrivateLanAddress(IPAddress.Parse("8.8.8.8")) &&
            !LocalPresentationServer.IsPrivateLanAddress(IPAddress.Parse("1.1.1.1")) &&
            !LocalPresentationServer.IsPrivateLanAddress(IPAddress.Parse("172.32.0.1")),
            "public internet IP addresses are rejected");

        // 3. Live LocalPresentationServer HTTP + PIN + CSRF + WebSocket + Disable checks
        var fakeMedia = new FakePresentationMediaSource(annexB);
        using var server = new LocalPresentationServer(fakeMedia, preferredPort: 0, manageFirewall: false, listenAddress: IPAddress.Loopback);
        string pipeName = "BiRD.PresentationSelfTest." + Guid.NewGuid().ToString("N");
        using var control = new PresentationControlServer(server, pipeName);

        Check(PresentationControlClient.TryGetStatus(out var s0, pipeName) && s0 is { Enabled: false },
            "named-pipe control reports Presentation disabled initially");

        var s1 = PresentationControlClient.Enable(requirePin: true, pin: "4829", pipeName: pipeName);
        Check(s1 is { Enabled: true, RequirePin: true, Pin: "4829", Port: > 0 } && !string.IsNullOrEmpty(s1.Url),
            "named-pipe control enables Presentation with 4-digit PIN and ephemeral URL");

        var uri = new Uri(s1.Url!);
        string baseUrl = $"http://127.0.0.1:{s1.Port}{uri.AbsolutePath}";

        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        var wrongToken = await http.GetAsync($"http://127.0.0.1:{s1.Port}/p/wrongtoken00");
        Check(wrongToken.StatusCode == HttpStatusCode.NotFound &&
            wrongToken.Headers.Contains("X-Content-Type-Options") &&
            wrongToken.Headers.Contains("X-Frame-Options") &&
            wrongToken.Headers.Contains("Permissions-Policy") &&
            wrongToken.Headers.TryGetValues("Content-Security-Policy", out var errCsp) &&
            errCsp.Any(v => v.Contains("frame-ancestors 'none'", StringComparison.Ordinal)),
            "unknown presentation token returns 404 with defense-in-depth headers");

        var page = await http.GetAsync(baseUrl);
        string html = await page.Content.ReadAsStringAsync();
        Check(page.StatusCode == HttpStatusCode.OK &&
            page.Headers.Contains("X-Content-Type-Options") &&
            page.Headers.Contains("X-Frame-Options") &&
            page.Headers.Contains("Referrer-Policy") &&
            page.Headers.Contains("Permissions-Policy") &&
            page.Headers.TryGetValues("Content-Security-Policy", out var pageCsp) &&
            pageCsp.Any(v => v.Contains("frame-ancestors 'none'", StringComparison.Ordinal)) &&
            html.Contains("needPin = true") && html.Contains("View Only"),
            "presentation page returns 200 with strict security headers and PIN gate");

        // Cross-origin WebSocket must be rejected with 403
        using (var badOriginWs = new ClientWebSocket())
        {
            badOriginWs.Options.SetRequestHeader("Origin", "https://evil.example");
            bool rejected = false;
            try { await badOriginWs.ConnectAsync(new Uri($"ws://127.0.0.1:{s1.Port}{uri.AbsolutePath}/ws"), CancellationToken.None); }
            catch (WebSocketException) { rejected = true; }
            Check(rejected, "cross-origin WebSocket upgrade is blocked");
        }

        // Unauthenticated WebSocket while PIN is required must be rejected
        using (var unauthedWs = new ClientWebSocket())
        {
            unauthedWs.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{s1.Port}");
            bool rejected = false;
            try { await unauthedWs.ConnectAsync(new Uri($"ws://127.0.0.1:{s1.Port}{uri.AbsolutePath}/ws"), CancellationToken.None); }
            catch (WebSocketException) { rejected = true; }
            Check(rejected, "unauthenticated WebSocket upgrade is rejected when PIN is enabled");
        }

        // Wrong PIN returns 401
        var badPin = await http.PostAsync(baseUrl + "/auth", new StringContent("{\"pin\":\"0000\"}", Encoding.UTF8, "application/json"));
        Check(badPin.StatusCode == HttpStatusCode.Unauthorized, "wrong PIN returns 401");

        // S6 regression: non-ASCII characters whose low byte equals "4829" (0x0134..0x0139) MUST be rejected with 401
        var aliasPin = await http.PostAsync(baseUrl + "/auth", new StringContent("{\"pin\":\"\\u0134\\u0138\\u0132\\u0139\"}", Encoding.UTF8, "application/json"));
        Check(aliasPin.StatusCode == HttpStatusCode.Unauthorized, "non-ASCII low-byte PIN aliasing is rejected with 401");

        // Correct PIN returns 200 and sets HttpOnly cookie
        var goodPin = await http.PostAsync(baseUrl + "/auth", new StringContent("{\"pin\":\"4829\"}", Encoding.UTF8, "application/json"));
        Check(goodPin.StatusCode == HttpStatusCode.OK && cookies.GetCookies(new Uri(baseUrl)).Count == 1,
            "correct 4-digit PIN returns 200 and issues session cookie");

        // Authenticated WebSocket receives fMP4 video init (0x01) + media segment (0x02)
        using (var ws = new ClientWebSocket())
        {
            ws.Options.Cookies = cookies;
            ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{s1.Port}");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{s1.Port}{uri.AbsolutePath}/ws"), cts.Token);

            bool gotInit = false, gotMedia = false, gotStatus = false;
            byte[] recvBuf = new byte[65536];
            while (!(gotInit && gotMedia && gotStatus) && !cts.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(recvBuf, cts.Token);
                if (r.MessageType == WebSocketMessageType.Text)
                {
                    string txt = Encoding.UTF8.GetString(recvBuf, 0, r.Count);
                    if (txt.Contains("\"state\":\"live\"")) gotStatus = true;
                }
                else if (r.MessageType == WebSocketMessageType.Binary && r.Count > 2)
                {
                    if (recvBuf[0] == 1 && ContainsAscii(recvBuf.AsSpan(0, r.Count), "avc1.640028") && ContainsAscii(recvBuf.AsSpan(0, r.Count), "moov"))
                        gotInit = true;
                    if (recvBuf[0] == 2 && ContainsAscii(recvBuf.AsSpan(0, r.Count), "moof") && ContainsAscii(recvBuf.AsSpan(0, r.Count), "mdat"))
                        gotMedia = true;
                }
            }
            Check(gotInit && gotMedia && gotStatus,
                "authenticated browser WebSocket receives live status, fMP4 init (avc1.640028), and fMP4 media segment");

            Check(PresentationControlClient.TryGetStatus(out var sLive, pipeName) && sLive is { Enabled: true, Viewers: 1 },
                "status reports 1 connected browser viewer");

            // Disable presentation shuts down listener and ends active browser sessions
            var sOff = PresentationControlClient.Disable(pipeName);
            Check(sOff is { Enabled: false, Viewers: 0 }, "named-pipe Disable shuts down Presentation cleanly");
        }

        // Verify port is truly closed after Disable
        bool portClosed = false;
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync(IPAddress.Loopback, s1.Port);
        }
        catch (SocketException) { portClosed = true; }
        Check(portClosed, "TCP presentation port is completely closed after Disable");

        // Rate-limit check on fresh enable
        var s2 = PresentationControlClient.Enable(requirePin: true, pin: "1357", pipeName: pipeName);
        string url2 = $"http://127.0.0.1:{s2.Port}{new Uri(s2.Url!).AbsolutePath}/auth";
        HttpStatusCode lastCode = HttpStatusCode.OK;
        for (int i = 0; i < 6; i++)
        {
            var r = await http.PostAsync(url2, new StringContent("{\"pin\":\"9999\"}", Encoding.UTF8, "application/json"));
            lastCode = r.StatusCode;
        }
        Check(lastCode == HttpStatusCode.TooManyRequests, "PIN verification enforces per-IP 429 rate limiting after 5 failures");
        PresentationControlClient.Disable(pipeName);

        Console.WriteLine($"Presentation self-test checks passed: {passed}.");
    }

    private static bool ContainsAscii(ReadOnlySpan<byte> haystack, string needle)
    {
        byte[] n = Encoding.ASCII.GetBytes(needle);
        return haystack.IndexOf(n) >= 0;
    }

    private sealed class FakePresentationMediaSource(byte[] annexB) : IPresentationMediaSource
    {
        public string HostName => "SelfTestHost";
        public bool TryOpenVideo(out IPresentationVideoFeed? feed)
        {
            feed = new FakeVideoFeed(annexB);
            return true;
        }
        public bool TryOpenAudio(out AudioCapture.Subscription? subscription, out Task<bool>? ready)
        {
            subscription = null;
            ready = null;
            return false;
        }
        public void Log(string message) { }
    }

    private sealed class FakeVideoFeed(byte[] annexB) : IPresentationVideoFeed
    {
        private int count;
        public PresentationVideoFrame? TryNext(out bool desktopPaused)
        {
            desktopPaused = false;
            if (count++ > 10) return null;
            return new PresentationVideoFrame(annexB, 1920, 1080, 30, 1, AudioStream.ClockNow, RandomAccess: true);
        }
        public void RequestKeyframe() { }
        public void Dispose() { }
    }
}
