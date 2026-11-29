using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestMediaHubSelfTest
{
    internal static async Task Run()
    {
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("FAIL: " + label);
            passed++;
            Console.WriteLine("PASS " + label);
        }

        // 1. Hardware probe evaluation + live probe checks
        MediaHubHardwareProbe.SelfTest();
        Check(true, "MediaHubHardwareProbe evaluates Supported, MediaFoundationMissing, VendorGpuMissingEncoder (NVIDIA/Intel/AMD), VirtualOrBasicAdapter, and NoGpuDetected with tailored resolutions");
        var liveHw = MediaHubHardwareProbe.Probe();
        Check(!string.IsNullOrWhiteSpace(liveHw.Summary) && !string.IsNullOrWhiteSpace(liveHw.Resolution),
            $"Live hardware probe succeeded: status={liveHw.Status} supported={liveHw.HardwareTranscodeSupported} summary='{liveHw.Summary}'");

        // 2. NV12 downscaler sanity check (1920x1080 -> 1280x720)
        byte[] srcNv12 = new byte[1920 * 1080 * 3 / 2];
        Array.Fill(srcNv12, (byte)128);
        srcNv12.AsSpan(0, 1920 * 1080).Fill(200);
        byte[] dstNv12 = new byte[1280 * 720 * 3 / 2];
        var swScale = Stopwatch.StartNew();
        MediaHubProtocol.ScaleNv12(srcNv12, 1920, 1080, dstNv12, 1280, 720);
        swScale.Stop();
        Check(dstNv12[0] == 200 && dstNv12[1280 * 720 - 1] == 200 && dstNv12[1280 * 720] == 128 && dstNv12[^1] == 128,
            $"NV12 bilinear downscaler preserves Y/UV planes accurately ({swScale.Elapsed.TotalMilliseconds:F1} ms)");

        // 2a-mosaic. NV12 mosaic sub-rect blitter & aspect-preserving FitAspectEven checks (4-up 960x540 and 9-up 640x360)
        {
            var fit4 = MediaHubProtocol.FitAspectEven(1920, 1080, 960, 540);
            var fit9 = MediaHubProtocol.FitAspectEven(1920, 1080, 640, 360);
            var fit43 = MediaHubProtocol.FitAspectEven(1024, 768, 960, 540);
            var fitPort = MediaHubProtocol.FitAspectEven(1080, 1920, 960, 540);
            var fitUltra = MediaHubProtocol.FitAspectEven(3440, 1440, 960, 540);
            Check(fit4 == (0, 0, 960, 540) && fit9 == (0, 0, 640, 360) &&
                (fit43.OffsetX & 1) == 0 && (fit43.FitW & 1) == 0 && fit43.FitH == 540 && fit43.FitW == 720 &&
                (fitPort.OffsetX & 1) == 0 && (fitPort.FitW & 1) == 0 && fitPort.FitH == 540 && fitPort.FitW < 400 &&
                (fitUltra.OffsetY & 1) == 0 && (fitUltra.FitH & 1) == 0 && fitUltra.FitW == 960 && fitUltra.FitH < 450,
                $"FitAspectEven aligns 16:9, 4:3, portrait, and ultrawide cleanly inside mosaic cells (4:3={fit43}, ultra={fitUltra})");

            byte[] canvas = new byte[1920 * 1080 * 3 / 2];
            MediaHubProtocol.FillNv12Rect(canvas, 1920, 1080, 0, 0, 1920, 1080);
            byte[] tileA = new byte[960 * 540 * 3 / 2];
            tileA.AsSpan(0, 960 * 540).Fill(210);
            tileA.AsSpan(960 * 540).Fill(160);
            MediaHubProtocol.CopyNv12TileIntoCanvas(tileA, 960, 540, canvas, 1920, 1080, 0, 0);
            byte[] tileD = new byte[960 * 540 * 3 / 2];
            MediaHubProtocol.FillNv12Rect(tileD, 960, 540, 0, 0, 960, 540);
            MediaHubProtocol.ScaleNv12IntoRect(srcNv12, 1920, 1080, tileD, 960, 540, 0, 0, 960, 540);
            MediaHubProtocol.CopyNv12TileIntoCanvas(tileD, 960, 540, canvas, 1920, 1080, 960, 540);

            int uvBase = 1920 * 1080;
            Check(canvas[0] == 210 && canvas[959] == 210 && canvas[960] == 16 &&
                canvas[540 * 1920 + 0] == 16 && canvas[540 * 1920 + 960] == 200 && canvas[1079 * 1920 + 1919] == 200 &&
                canvas[uvBase + 0] == 160 && canvas[uvBase + 960] == 128,
                "FillNv12Rect, ScaleNv12IntoRect, and CopyNv12TileIntoCanvas isolate quadrants with exact Y/UV alignment");
        }

        // 2a-gpu. Live D3D11 GPU zero-copy compositor & NVDEC -> VideoProcessor -> NVENC verification
        using (var gpu = D3D11Nv12Compositor.TryCreate(1920, 1080))
        {
            if (gpu is not null)
            {
                var encoders = await VideoCodecSupport.Encoders;
                var decoders = await VideoCodecSupport.Decoders;
                using var gpuEncoder = encoders.Open(1920, 1080, encode: true, hevc: false, frameRate: 30,
                    bitrate: 4_000_000, allowSoftwareEncoding: true, d3d11Device: gpu.Device);
                if (gpuEncoder.AcceptsGpuSurface)
                {
                    // Encode a 1280x720 bright tile, then decode it directly to VRAM on gpu.Device and blit to quadrant 3.
                    byte[] tileSrc = new byte[1280 * 720 * 3 / 2];
                    tileSrc.AsSpan(0, 1280 * 720).Fill(200);
                    tileSrc.AsSpan(1280 * 720).Fill(128);
                    using var srcEnc = encoders.Open(1280, 720, encode: true, hevc: false, frameRate: 30,
                        bitrate: 2_000_000, allowSoftwareEncoding: true);
                    byte[] encodedTile = srcEnc.ConvertFrame(tileSrc, 1)
                        ?? throw new InvalidOperationException("Failed to encode GPU mosaic test tile.");
                    using var tileDec = decoders.Open(1280, 720, encode: false, hevc: false, frameRate: 30, d3d11Device: gpu.Device);

                    // Blit quadrant 0 via UploadCpuNv12AndBlit (Y=180, UV=128) and quadrant 3 via GPU NVDEC (Y=200)
                    byte[] q0 = new byte[640 * 360 * 3 / 2];
                    q0.AsSpan(0, 640 * 360).Fill(180);
                    q0.AsSpan(640 * 360).Fill(128);
                    gpu.ClearCanvas();
                    gpu.UploadCpuNv12AndBlit(q0, 640, 360, new System.Drawing.Rectangle(0, 0, 960, 540));

                    bool usedGpuDecode = false;
                    if (tileDec.CanDecodeToGpuSurface)
                    {
                        usedGpuDecode = tileDec.DecodeToGpuSurface(encodedTile, 1, (tex, slice, crop) =>
                            gpu.BlitGpuNv12(tex, slice, crop, new System.Drawing.Rectangle(960, 540, 960, 540)));
                    }
                    else
                    {
                        byte[] decCpu = tileDec.ConvertFrame(encodedTile, 1)!;
                        gpu.UploadCpuNv12AndBlit(decCpu, 1280, 720, new System.Drawing.Rectangle(960, 540, 960, 540));
                    }

                    var swGpu = Stopwatch.StartNew();
                    gpu.SnapshotForEncode();
                    byte[]? gpuH264 = gpuEncoder.ConvertGpuTexture(gpu.EncodeTexture, 1);
                    swGpu.Stop();

                    byte[] readback = new byte[1920 * 1080 * 3 / 2];
                    gpu.ReadbackEncodeTextureForTest(readback);
                    int yQ0 = readback[200 * 1920 + 200];
                    int yQ1 = readback[200 * 1920 + 1400]; // untouched black quadrant (Y ~ 16)
                    int yQ2 = readback[800 * 1920 + 200];  // untouched black quadrant (Y ~ 16)
                    int yQ3 = readback[800 * 1920 + 1400]; // GPU-decoded bright quadrant (Y ~ 200)
                    Check(gpuH264 is { Length: > 20 } && MediaFoundationVideoCodec.HasAnnexBStart(gpuH264) &&
                        yQ0 is >= 170 and <= 190 && yQ1 is >= 12 and <= 24 &&
                        yQ2 is >= 12 and <= 24 && yQ3 is >= 188 and <= 212,
                        $"D3D11Nv12Compositor zero-copy GPU mosaic verified on {gpu.AdapterName} (nvdec={usedGpuDecode}, enc={swGpu.Elapsed.TotalMilliseconds:F2} ms, Y=[{yQ0},{yQ1},{yQ2},{yQ3}], bytes={gpuH264?.Length ?? 0})");
                }
            }
        }

        // 2b. Ring-buffer selection never emits orphaned P-frames after a gap and requests a fresh IDR
        {
            Check(MediaHubServer.Tier0HistoryCapacity >= 150 && MediaHubServer.TranscodeHistoryCapacity >= 60,
                $"MediaHubServer ring buffers sized for multi-second GOPs (tier0={MediaHubServer.Tier0HistoryCapacity}, transcode={MediaHubServer.TranscodeHistoryCapacity})");
            var dummyFmt = new VideoFormat(1920, 1080, 1920, 1080, 0, 0) { FocusVideo = true, Codec = "h264" };
            var ring = new MediaHubServer.FrameRingBuffer(MediaHubServer.Tier0HistoryCapacity);
            // Simulate viewer at cursor=10 while ring buffer only has P-frames 50..55 (no IDR yet)
            for (long seq = 50; seq <= 55; seq++)
                ring.Enqueue(new MediaHubServer.HubFrame(dummyFmt, [1], 1_000_000, seq * 1000, RandomAccess: false, Sequence: seq));
            var orphan = MediaHubServer.SelectNextFrame(ring, latestSeq: 55, cursor: 10, needRandomAccess: false, requireFreshIdr: false, out bool needKf1);
            Check(orphan is null && needKf1,
                "MediaHubServer.SelectNextFrame waits for IDR and requests keyframe instead of emitting orphaned P-frames after ring overrun");

            // Once an IDR arrives at seq=56 followed by P-frame 57, viewer jumps cleanly to IDR 56 and then reads 57 sequentially
            ring.Enqueue(new MediaHubServer.HubFrame(dummyFmt, [2], 1_000_000, 56_000, RandomAccess: true, Sequence: 56));
            ring.Enqueue(new MediaHubServer.HubFrame(dummyFmt, [3], 1_000_000, 57_000, RandomAccess: false, Sequence: 57));
            var resyncIdr = MediaHubServer.SelectNextFrame(ring, latestSeq: 57, cursor: 10, needRandomAccess: false, requireFreshIdr: false, out bool needKf2);
            var nextP = MediaHubServer.SelectNextFrame(ring, latestSeq: 57, cursor: 56, needRandomAccess: false, requireFreshIdr: false, out bool needKf3);
            Check(resyncIdr?.Sequence == 56 && resyncIdr.RandomAccess && !needKf2 && nextP?.Sequence == 57 && !needKf3,
                "MediaHubServer.SelectNextFrame resyncs cleanly on latest IDR and resumes sequential P-frames");

            // 2c. Per-viewer epoch mapper stays strictly monotonic across Tier 0 -> Tier 1 -> Tier 2 -> Tier 1 -> Tier 0 transitions
            var mapper = new MediaHubServer.ViewerEpochMapper();
            var t0a = new VideoFormat(1920, 1072, 1920, 1080, 0, 0) { FocusVideo = true, Codec = "h264", Epoch = 4 };
            var t1a = new VideoFormat(1280, 704, 1920, 1080, 0, 0) { FocusVideo = true, Codec = "h264", Epoch = 1_000_001 };
            var t2a = new VideoFormat(848, 464, 1920, 1080, 0, 0) { FocusVideo = true, Codec = "h264", Epoch = 2_000_001 };
            var t0b = t0a with { Epoch = 5 };
            long e1 = mapper.Next(0, t0a);
            long e2 = mapper.Next(0, t0a);
            long e3 = mapper.Next(1, t1a);
            long e4 = mapper.Next(1, t1a);
            long e5 = mapper.Next(2, t2a);
            long e6 = mapper.Next(3, t1a);
            long e7 = mapper.Next(4, t0a);
            long e8 = mapper.Next(4, t0b);
            Check(e1 == 1 && e2 == 1 && e3 == 2 && e4 == 2 && e5 == 3 && e6 == 4 && e7 == 5 && e8 == 6,
                $"MediaHubServer.ViewerEpochMapper keeps epochs strictly monotonic across tier step-downs and step-ups ({e1},{e2},{e3},{e4},{e5},{e6},{e7},{e8})");
        }

        string root = Path.Combine(Path.GetTempPath(), "brd-mediahub-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string nestDir = Path.Combine(root, "nest");
            string hostDir = Path.Combine(root, "host");
            Directory.CreateDirectory(nestDir);
            Directory.CreateDirectory(hostDir);

            int relayPort = FreePort();
            int adminPort = FreePort();
            int hostPort = FreePort();

            string relayUrl = $"ws://127.0.0.1:{relayPort}/relay";
            var enrollment = new Enrollment(Guid.NewGuid().ToString("N"), "HubHost", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", relayUrl, DateTimeOffset.UtcNow);
            var enrollmentIdle = new Enrollment(Guid.NewGuid().ToString("N"), "IdleTileHost", EndpointConfig.NewKey(), EndpointConfig.NewKey(), "physical", relayUrl, DateTimeOffset.UtcNow);
            string cfgPath = Path.Combine(nestDir, "endpoint.json");
            var config = new EndpointConfig(EndpointConfig.NewKey(), [enrollment, enrollmentIdle], [enrollment.Id, enrollmentIdle.Id], [], true, MaxConnections: 64)
            {
                MediaHubEnabled = false // Verify default OFF opt-in first!
            };
            config.Save(cfgPath);

            var hostIdentity = Identity.Create(hostDir, hostPort);
            var hostCloud = new CloudEndpoint("LocalNest", relayUrl, enrollment.Id, enrollment.HostKey);
            var viewerCloud = new CloudEndpoint("LocalNest", relayUrl, enrollment.Id, enrollment.ViewerKey);
            File.WriteAllText(CloudTransport.SettingsPath(hostDir), JsonSerializer.Serialize(new CloudHostSettings([hostCloud]), Wire.Json));

            var app = new RelayServer(cfgPath).Create("127.0.0.1", relayPort, adminPort);
            await app.StartAsync();
            try
            {
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };

                // 2. Verify /relay/media-hub-info is OFF by default
                var infoDisabled = await http.GetFromJsonAsync<MediaHubInfo>($"http://127.0.0.1:{relayPort}{MediaHubProtocol.InfoRoute}", Wire.Json);
                Check(infoDisabled is { Enabled: false }, "/relay/media-hub-info reports Enabled=false by default (strictly opt-in)");

                // 3. Enable Nest GPU Media Hub live via /admin/deployments
                using (var enableReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin/deployments")
                {
                    Content = JsonContent.Create(new DeploymentCommand("media-hub", MediaHubEnabled: true), options: Wire.Json)
                })
                {
                    enableReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.AdminKey);
                    using var enableResp = await http.SendAsync(enableReq);
                    var dep = await enableResp.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json);
                    Check(enableResp.IsSuccessStatusCode && dep?.MediaHubEnabled == true,
                        "Admin enables Nest GPU Media Hub live via /admin/deployments");
                }

                // Wait briefly for async GPU probe to report real RTX 4060 / MF backend
                MediaHubInfo? infoEnabled = null;
                for (int w = 0; w < 20; w++)
                {
                    infoEnabled = await http.GetFromJsonAsync<MediaHubInfo>($"http://127.0.0.1:{relayPort}{MediaHubProtocol.InfoRoute}", Wire.Json);
                    if (infoEnabled is { Enabled: true } && infoEnabled.GpuName != "Detecting GPU…") break;
                    await Task.Delay(250);
                }
                Check(infoEnabled is { Enabled: true, MaxTranscodeTiers: >= 2 } && infoEnabled.Mosaic == infoEnabled.HardwareTranscode,
                    $"/relay/media-hub-info advertises enabled Media Hub (hw={infoEnabled?.HardwareTranscode}, mosaic={infoEnabled?.Mosaic}, gpu={infoEnabled?.GpuName})");

                // 4. Start synthetic Host with a DesktopTestSource so host.desktopGeneration >= 1
                // (reproducing real Windows Service Hosts where desktopGeneration advances on first attach!).
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                string activeDesktopName = "Default";
                bool hostAllowMediaHub = false;
                var host = new Host(hostDir, IPAddress.Loopback, synthetic: true, awake: false, jiggle: false)
                {
                    DesktopTestSource = () => activeDesktopName,
                    MediaHubAllowed = () => hostAllowMediaHub
                };
                var hostTask = host.Run(stop.Token);
                for (int w = 0; w < 40; w++)
                {
                    using var hReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{adminPort}/admin/diagnostics/health");
                    hReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.AdminKey);
                    using var hResp = await http.SendAsync(hReq, stop.Token);
                    var h = await hResp.Content.ReadFromJsonAsync<NestDiagnosticsHealth>(Wire.Json, stop.Token);
                    if (h is { HostSlots: >= 2 }) break;
                    await Task.Delay(150, stop.Token);
                }

                var cloudConn = new Connection("127.0.0.1", hostPort, hostIdentity.Fingerprint, hostIdentity.Token)
                {
                    Route = "cloud",
                    Cloud = [viewerCloud]
                };

                // 4a. Direct relayUrl FetchInfoAsync (used by MediaHubSettingsDialog)
                var urlInfo = await MediaHubProtocol.FetchInfoAsync(relayUrl, stop.Token, bypassCache: true);
                Check(urlInfo is { Enabled: true }, "MediaHubProtocol.FetchInfoAsync(relayUrl) probes Nest directly without dummy CloudEndpoint");

                // 4a-s1. S1 regression: host-resource-sync with a forged/invalid UserToken MUST be rejected with 401
                bool syncRejected401 = false;
                try
                {
                    await NestCli.Send(relayUrl, new NestCommand(
                        "host-resource-sync",
                        HostId: enrollment.Id,
                        Resource: new NestResourceCommand("sync", Resources: [], UserToken: "forged-invalid-user-token")),
                        enrollment.HostKey, stop.Token);
                }
                catch (NestSessionProblem)
                {
                    syncRejected401 = true;
                }
                catch (NestRequestFailed ex) when (ex.Status == HttpStatusCode.Unauthorized)
                {
                    syncRejected401 = true;
                }
                Check(syncRejected401,
                    "Nest host-resource-sync rejects invalid UserToken with 401 Unauthorized");

                // 4b. Non-opted-in viewer stays 100% E2E (never touches Media Hub)
                var e2eSetup = new VideoSessionSetup { EnableFocusVideo = true, AllowHevc = false, ForceMediaHubForTest = false };
                await using (var e2eSession = await e2eSetup.Open(cloudConn, 1920, 0, stop.Token))
                {
                    Check(!e2eSession.Video.UsesMediaHub, "Non-opted-in viewer stays on direct E2E TLS and bypasses Media Hub");
                }

                // 4b-lan. Direct LAN (local-first & direct) MUST stay Direct even when Media Hub is opted-in!
                var localFirstConn = cloudConn with { Route = "local-first" };
                var directConn = cloudConn with { Route = "direct" };
                var lanHubSetup = new VideoSessionSetup { EnableFocusVideo = true, AllowHevc = false, ForceMediaHubForTest = true };
                await using (var lanOpen = await lanHubSetup.Open(localFirstConn, 1920, 0, stop.Token))
                {
                    Check(!lanOpen.Input.UsesRelay && !lanOpen.Video.UsesRelay && !lanOpen.Video.UsesMediaHub,
                        "Opted-in viewer on local-first LAN stays Direct and does not hijack video onto Cloud Media Hub (Open)");
                }
                await using (var lanInput = await lanHubSetup.OpenInput(localFirstConn, stop.Token))
                {
                    var lanVid = await lanHubSetup.OpenVideo(lanInput.Input.PinnedRoute, 1920, 0, null, stop.Token);
                    await using var v = lanVid.Video;
                    Check(!lanInput.Input.UsesRelay && !v.UsesRelay && !v.UsesMediaHub,
                        "Opted-in viewer on local-first LAN stays Direct via OpenInput + OpenVideo(PinnedRoute)");
                }
                await using (var directOpen = await lanHubSetup.Open(directConn, 1920, 0, stop.Token))
                {
                    Check(!directOpen.Input.UsesRelay && !directOpen.Video.UsesRelay && !directOpen.Video.UsesMediaHub,
                        "Explicit direct route stays Direct even when Media Hub is opted-in");
                }

                // 4b-host-opt-in. Verify default-deny on Host before Host opts in to Media Hub E2E bypass
                bool defaultHostRejected = false;
                try
                {
                    var unconfiguredHost = new Host(hostDir, IPAddress.Loopback, synthetic: true, awake: false, jiggle: false);
                    _ = unconfiguredHost.HandleMediaHubIngestRequest(new Request(MediaHubProtocol.IngestOp));
                }
                catch (InvalidOperationException)
                {
                    defaultHostRejected = true;
                }
                bool toggledHostRejected = false;
                try { _ = host.HandleMediaHubIngestRequest(new Request(MediaHubProtocol.IngestOp)); }
                catch (InvalidOperationException) { toggledHostRejected = true; }
                Check(defaultHostRejected && toggledHostRejected,
                    "Host rejects media-hub-ingest by default unless AllowMediaHub opt-in is explicitly enabled");
                hostAllowMediaHub = true;

                // 4c. OpenInput + concurrent InputLoop status polling while OpenVideo attaches to Media Hub (regression test for SslStream concurrency!)
                var concurrentSetup = new VideoSessionSetup { EnableFocusVideo = true, AllowHevc = false, ForceMediaHubForTest = true };
                await using (var inputOnly = await concurrentSetup.OpenInput(cloudConn, stop.Token))
                {
                    using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    int pollCount = 0;
                    Task inputLoop = Task.Run(async () =>
                    {
                        while (!pollCts.Token.IsCancellationRequested)
                        {
                            await inputOnly.Input.Call(new Request("status"), pollCts.Token);
                            Interlocked.Increment(ref pollCount);
                            await Task.Delay(15, pollCts.Token);
                        }
                    });
                    var openedHub = await concurrentSetup.OpenVideo(cloudConn, 1920, 0, null, stop.Token);
                    await using var hubVid = openedHub.Video;
                    pollCts.Cancel();
                    try { await inputLoop; } catch (OperationCanceledException) { }
                    Check(hubVid.UsesMediaHub && Volatile.Read(ref pollCount) >= 1 &&
                        host.GetTrayActivity().Contains("Media Hub", StringComparison.OrdinalIgnoreCase),
                        $"OpenVideo attaches to Media Hub without contending on active InputLoop SslStream (polls={Volatile.Read(ref pollCount)})");
                }

                // 4d. Two opted-in viewers connect through Nest GPU Media Hub (1x Host ingest, zero-copy Tier 0 passthrough)
                var hubSetupA = new VideoSessionSetup { EnableFocusVideo = true, AllowHevc = false, ForceMediaHubForTest = true };
                var hubSetupB = new VideoSessionSetup { EnableFocusVideo = true, AllowHevc = false, ForceMediaHubForTest = true };
                await using var viewerA = await hubSetupA.Open(cloudConn, 1920, 0, stop.Token);
                await using var viewerB = await hubSetupB.Open(cloudConn, 1920, 0, stop.Token);
                Check(viewerA.Video.UsesMediaHub && viewerB.Video.UsesMediaHub,
                    "Both opted-in viewers attach to Nest GPU Media Hub while keeping E2E input sessions");

                // Pump Fast Viewer A continuously in the background (Tier 0 passthrough) while Slow Viewer B triggers GPU transcode!
                int aFrames = 0;
                long aLastEpoch = -1;
                int aWidth = 0;
                bool aEverLeftTier0 = false;
                using var aPumpCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                Task aPump = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var f in FocusVideo.Frames(viewerA.Video, aPumpCts.Token))
                        {
                            Interlocked.Increment(ref aFrames);
                            Volatile.Write(ref aLastEpoch, f.Format!.Epoch);
                            Volatile.Write(ref aWidth, f.Format!.Width);
                            if (f.Format!.Width <= 1280) aEverLeftTier0 = true;
                        }
                    }
                    catch (OperationCanceledException) when (aPumpCts.IsCancellationRequested) { }
                });
                for (int w = 0; w < 50 && Volatile.Read(ref aFrames) < 5; w++)
                    await Task.Delay(100, stop.Token);
                Check(Volatile.Read(ref aFrames) >= 5 && Volatile.Read(ref aWidth) > 0,
                    $"Fast Viewer A decodes Tier 0 Passthrough frames cleanly ({Volatile.Read(ref aWidth)}px, epoch={Volatile.Read(ref aLastEpoch)})");

                // Simulate slow/cellular Viewer B by delaying acks (> 350 ms) and reporting skips so ONLY Viewer B switches to RTX 4060 GPU transcode!
                int bFrames = 0;
                bool bSwitchedToTranscode = false;
                int bTierWidth = 0;
                long bFirstEpoch = 0;
                long bTierEpoch = 0;
                await foreach (var f in FocusVideo.Frames(viewerB.Video, stop.Token, acknowledge: async (seq, ct) =>
                {
                    if (seq <= 5)
                    {
                        await Task.Delay(380, ct); // Simulate cellular RTT spike > 320 ms
                        viewerB.Video.SkipVideoFrame();
                    }
                    await viewerB.Video.AcknowledgeVideo(seq, ct);
                }))
                {
                    bFrames++;
                    if (bFirstEpoch == 0) bFirstEpoch = f.Format!.Epoch;
                    if (f.Format!.Width <= 1280 && f.Format.Epoch > bFirstEpoch)
                    {
                        bSwitchedToTranscode = true;
                        bTierWidth = f.Format.Width;
                        bTierEpoch = f.Format.Epoch;
                        break;
                    }
                    if (bFrames >= 40) break;
                }
                Check(bSwitchedToTranscode && bTierWidth is > 0 and <= 1280 && bTierEpoch > bFirstEpoch,
                    $"Slow Viewer B transparently switched in-band to GPU-transcoded tier ({bTierWidth}px, epoch={bFirstEpoch}->{bTierEpoch})");

                // Verify Fast Viewer A kept streaming continuously on Tier 0 passthrough without ever dropping to a transcoded tier,
                // INCLUDING across a mid-stream desktop switch (Default -> Winlogon -> Default)!
                activeDesktopName = "Winlogon";
                await Task.Delay(150, stop.Token);
                activeDesktopName = "Default";
                int aFramesBeforeWait = Volatile.Read(ref aFrames);
                for (int w = 0; w < 30 && Volatile.Read(ref aFrames) < aFramesBeforeWait + 3; w++)
                    await Task.Delay(100, stop.Token);
                aPumpCts.Cancel();
                await aPump;
                Check(Volatile.Read(ref aFrames) >= aFramesBeforeWait + 3 && !aEverLeftTier0 && Volatile.Read(ref aWidth) > 1280,
                    $"Fast Viewer A remained continuously isolated on Tier 0 passthrough across desktop switch ({Volatile.Read(ref aWidth)}px, frames={Volatile.Read(ref aFrames)}, epoch={Volatile.Read(ref aLastEpoch)}) while Viewer B ran on GPU transcode");

                // 4e. Media Hub GPU Mosaic (S6 unauthorized slot rejection, 4-up 2x2 live decode, 9-up 3x3 live decode)
                Uri mosaicUri = MediaHubProtocol.MosaicUri(viewerCloud);
                async Task WriteMosaicAckAsync(Stream s, long seq, CancellationToken ct)
                {
                    byte[] ack = new byte[8];
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(ack, seq);
                    await s.WriteAsync(ack, ct);
                }
                async Task<(ClientWebSocket Ws, WebSocketStream Stream, MosaicHelloReply Reply)> OpenMosaicAsync(MosaicRequest mReq, CancellationToken ct)
                {
                    var ws = new ClientWebSocket();
                    var hello = new CloudHello("viewer", enrollment.Id, enrollment.ViewerKey, MediaHubProtocol.MosaicTraffic);
                    ws.Options.SetRequestHeader("Authorization", CloudTransport.UpgradeScheme + " " +
                        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(hello, Wire.Json)));
                    await ws.ConnectAsync(mosaicUri, ct);
                    var wsStream = new WebSocketStream(ws);
                    await Wire.Write(wsStream, mReq, ct);
                    var reply = await Wire.Read<MosaicHelloReply>(wsStream, 16384, ct);
                    return (ws, wsStream, reply);
                }

                // 4e-s6. Unauthorized secondary slot MUST be rejected
                {
                    var badReq = new MosaicRequest(4, 1920, 1080, 30, 6_000_000,
                        [new MosaicSlot(enrollment.Id, enrollment.ViewerKey), new MosaicSlot(enrollmentIdle.Id, "forged-wrong-viewer-key")]);
                    var (ws, wsStream, reply) = await OpenMosaicAsync(badReq, stop.Token);
                    wsStream.Dispose(); ws.Dispose();
                    Check(!reply.Ok, "Media Hub /media-hub/mosaic rejects mosaic request containing any unauthorized slot (S6)");
                }

                // 4e-4up. 4-up (2x2) live mosaic with 1 active host ingest + 1 offline placeholder slot -> decodes valid 1920x1080 H.264
                {
                    var decoders = await VideoCodecSupport.Decoders.WaitAsync(stop.Token);
                    var req4 = new MosaicRequest(4, 1920, 1080, 30, 6_000_000,
                        [new MosaicSlot(enrollment.Id, enrollment.ViewerKey), new MosaicSlot(enrollmentIdle.Id, enrollmentIdle.ViewerKey)]);
                    var (ws, wsStream, reply) = await OpenMosaicAsync(req4, stop.Token);
                    try
                    {
                        Check(reply.Ok && reply.Format is { Width: 1920, Height: 1080, Timed: true } &&
                            reply.ReceivedTicks > 0 && reply.SentTicks >= reply.ReceivedTicks,
                            $"4-up Mosaic handshake succeeded (1920x1080@30, pipeline={reply.PipelineLatencyMs}ms, backend={reply.Format?.Encoder?.Name})");
                        await WriteMosaicAckAsync(wsStream, 0, stop.Token);
                        using var dec = decoders.Open(1920, 1080, encode: false, hevc: false, 30);
                        int decoded4 = 0;
                        bool tile0Lit = false, tile1Dark = false;
                        for (long seq = 1; seq <= 8; seq++)
                        {
                            var fmt = await Wire.Read<VideoFormat>(wsStream, 8192, stop.Token);
                            var (pkt, br, ts) = await VideoStream.ReadPacket(wsStream, stop.Token, fast: false, timed: fmt.Timed, extendedBandwidth: fmt.ExtendedBandwidth);
                            await WriteMosaicAckAsync(wsStream, seq, stop.Token);
                            byte[]? nv12 = dec.ConvertFrame(pkt, seq);
                            if (nv12 is not null && nv12.Length >= 1920 * 1080)
                            {
                                decoded4++;
                                // Sample center of top-left active tile (480, 270) vs top-right offline tile (1440, 270)
                                byte yActive = nv12[270 * 1920 + 480];
                                byte yIdle = nv12[270 * 1920 + 1440];
                                if (yActive > 30) tile0Lit = true;
                                if (yIdle <= 24) tile1Dark = true;
                                if (decoded4 >= 4 && tile0Lit && tile1Dark) break;
                            }
                        }
                        Check(decoded4 >= 3 && tile0Lit && tile1Dark,
                            $"4-up Mosaic decoded {decoded4} live 1920x1080 frames (active tile0 lit={tile0Lit}, offline tile1 dark={tile1Dark})");
                    }
                    finally { wsStream.Dispose(); ws.Dispose(); }
                }

                // 4e-9up. 9-up (3x3) live mosaic decodes valid 1920x1080@20 H.264 stream
                {
                    var decoders = await VideoCodecSupport.Decoders.WaitAsync(stop.Token);
                    var req9 = new MosaicRequest(9, 1920, 1080, 20, 5_000_000,
                        [new MosaicSlot(enrollment.Id, enrollment.ViewerKey), new MosaicSlot(enrollmentIdle.Id, enrollmentIdle.ViewerKey)]);
                    var (ws, wsStream, reply) = await OpenMosaicAsync(req9, stop.Token);
                    try
                    {
                        Check(reply.Ok && reply.Format is { Width: 1920, Height: 1080, FrameRate: 20 },
                            "9-up Mosaic handshake succeeded (1920x1080@20)");
                        await WriteMosaicAckAsync(wsStream, 0, stop.Token);
                        using var dec = decoders.Open(1920, 1080, encode: false, hevc: false, 20);
                        int decoded9 = 0;
                        for (long seq = 1; seq <= 5; seq++)
                        {
                            var fmt = await Wire.Read<VideoFormat>(wsStream, 8192, stop.Token);
                            var (pkt, _, _) = await VideoStream.ReadPacket(wsStream, stop.Token, fast: false, timed: fmt.Timed, extendedBandwidth: fmt.ExtendedBandwidth);
                            await WriteMosaicAckAsync(wsStream, seq, stop.Token);
                            if (dec.ConvertFrame(pkt, seq) is { Length: >= 1920 * 1080 }) decoded9++;
                            if (decoded9 >= 3) break;
                        }
                        Check(decoded9 >= 3, $"9-up Mosaic decoded {decoded9} live 1920x1080 frames cleanly");
                    }
                    finally { wsStream.Dispose(); ws.Dispose(); }
                }

                // 5. Emergency Kill Switch disables Media Hub immediately AND terminates BOTH active regular viewers AND active Mosaic streams!
                var killMosaicReq = new MosaicRequest(4, 1920, 1080, 30, 6_000_000,
                    [new MosaicSlot(enrollment.Id, enrollment.ViewerKey), new MosaicSlot(enrollmentIdle.Id, enrollmentIdle.ViewerKey)]);
                var (killMosaicWs, killMosaicStream, killMosaicReply) = await OpenMosaicAsync(killMosaicReq, stop.Token);
                Check(killMosaicReply.Ok, "Active Mosaic stream opened before Emergency Kill Switch test");
                await WriteMosaicAckAsync(killMosaicStream, 0, stop.Token);
                Task activeMosaicTerminated = Task.Run(async () =>
                {
                    try
                    {
                        for (long seq = 1; !stop.Token.IsCancellationRequested; seq++)
                        {
                            var fmt = await Wire.Read<VideoFormat>(killMosaicStream, 8192, stop.Token);
                            await VideoStream.ReadPacket(killMosaicStream, stop.Token, fast: false, timed: fmt.Timed, extendedBandwidth: fmt.ExtendedBandwidth);
                            await WriteMosaicAckAsync(killMosaicStream, seq, stop.Token);
                        }
                    }
                    catch { }
                    finally { killMosaicStream.Dispose(); killMosaicWs.Dispose(); }
                });
                Task activeViewerTerminated = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var _ in FocusVideo.Frames(viewerA.Video, stop.Token)) { }
                    }
                    catch { }
                });
                using (var killReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{adminPort}/admin/deployments")
                {
                    Content = JsonContent.Create(new DeploymentCommand("media-hub", MediaHubEnabled: false), options: Wire.Json)
                })
                {
                    killReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.AdminKey);
                    using var killResp = await http.SendAsync(killReq);
                    var dep = await killResp.Content.ReadFromJsonAsync<DeploymentReply>(Wire.Json);
                    Check(killResp.IsSuccessStatusCode && dep?.MediaHubEnabled == false,
                        "Emergency Kill Switch disables Nest GPU Media Hub live via /admin/deployments");
                }
                bool killedPromptly = await Task.WhenAny(Task.WhenAll(activeViewerTerminated, activeMosaicTerminated), Task.Delay(TimeSpan.FromSeconds(4), stop.Token)) != null &&
                    activeViewerTerminated.IsCompleted && activeMosaicTerminated.IsCompleted;
                Check(killedPromptly, "Emergency Kill Switch terminates active Media Hub viewer AND Mosaic streams immediately");
                var infoKilled = await http.GetFromJsonAsync<MediaHubInfo>($"http://127.0.0.1:{relayPort}{MediaHubProtocol.InfoRoute}", Wire.Json);
                Check(infoKilled is { Enabled: false }, "/relay/media-hub-info reports Enabled=false after Kill Switch");

                MediaHubProtocol.ClearInfoCache();
                var fallbackSetup = new VideoSessionSetup { EnableFocusVideo = true, AllowHevc = false, ForceMediaHubForTest = true };
                await using (var fallbackSession = await fallbackSetup.Open(cloudConn, 1920, 0, stop.Token))
                {
                    Check(!fallbackSession.Video.UsesMediaHub,
                        "Opted-in viewer automatically falls back to zero-knowledge E2E when Media Hub is killed");
                }

                stop.Cancel();
                try { await hostTask; } catch (OperationCanceledException) { }
            }
            finally { await app.StopAsync(); await app.DisposeAsync(); }

            Console.WriteLine($"Nest GPU Media Hub self-test passed: {passed} checks.");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
