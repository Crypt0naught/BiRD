using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    private readonly object mediaHubIngestsGate = new();
    private readonly Dictionary<string, Task> mediaHubIngests = new(StringComparer.OrdinalIgnoreCase);
    private CancellationToken hostStopToken = CancellationToken.None;
    private int activeMediaHubIngests;

    internal int ActiveMediaHubIngestCount => Volatile.Read(ref activeMediaHubIngests);

    internal object HandleMediaHubIngestRequest(Request request)
    {
        bool allowed = MediaHubAllowed?.Invoke() ?? allowMediaHub();
        if (!allowed)
            throw new InvalidOperationException("Nest Media Hub is disabled on this host to preserve end-to-end encryption. Enable AllowMediaHub on the host to opt in.");

        var endpoints = CloudTransport.ReadHostEndpoints(directory);
        if (endpoints.Length == 0)
            throw new InvalidOperationException("This host is not enrolled with a Nest relay.");

        CloudEndpoint? selected = null;
        if (!string.IsNullOrWhiteSpace(request.Text))
        {
            string requested = request.Text.Trim();
            selected = endpoints.FirstOrDefault(e =>
                string.Equals(e.Url, requested, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.HostId, requested, StringComparison.OrdinalIgnoreCase));
        }
        selected ??= endpoints[0];
        selected.Validate();

        string key = $"{selected.Url}|{selected.HostId}";
        lock (mediaHubIngestsGate)
        {
            if (!mediaHubIngests.TryGetValue(key, out var existing) || existing.IsCompleted)
            {
                var endpoint = selected;
                Task? current = null;
                current = Task.Run(() => RunMediaHubIngestAsync(endpoint, key, () => current, hostStopToken));
                mediaHubIngests[key] = current;
            }
        }
        return new { accepted = true, protocol = "media-hub-v1", hostId = selected.HostId };
    }

    private async Task RunMediaHubIngestAsync(CloudEndpoint endpoint, string key, Func<Task?> self, CancellationToken stop)
    {
        ClientWebSocket? socket = null;
        WebSocketStream? stream = null;
        SharedFocusStream? shared = null;
        VideoSubscriber? subscriber = null;
        bool joined = false;
        bool countedIngest = false;
        try
        {
            socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
            var hello = new CloudHello("host", endpoint.HostId, endpoint.Key, MediaHubProtocol.IngestTraffic);
            socket.Options.SetRequestHeader("Authorization", CloudTransport.UpgradeScheme + " " +
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(hello, Wire.Json)));

            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(8));
                await socket.ConnectAsync(MediaHubProtocol.IngestUri(endpoint), connectCts.Token).ConfigureAwait(false);
            }
            stream = new WebSocketStream(socket);
            using (var setupCts = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                setupCts.CancelAfter(TimeSpan.FromSeconds(8));
                await Wire.Write(stream, hello, setupCts.Token).ConfigureAwait(false);
                var ready = await Wire.Read<Reply>(stream, CloudTransport.MaxHelloSize, setupCts.Token).ConfigureAwait(false);
                if (!ready.Ok) return;
            }

            // Attach a single clean high-bandwidth subscriber to SharedFocusStream so the Host encodes
            // and uploads ONCE over LAN/WireGuard to Nest instead of multiplying upload across every viewer.
            // Keep VideoRelay30=false so an active LAN Media Hub / Mosaic ingest never caps a concurrent
            // Direct LAN 60 FPS Windows Viewer on the same Host down to 30 FPS or 720p.
            var ingestReq = new Request(
                VideoStream.Operation,
                Width: VideoFormat.DetailWidth,
                VideoBitrate: 0,
                Monitor: DisplayLayout.All,
                VideoCodecs: ["h264"],
                FocusVideo: true,
                SharedVideo: true,
                VideoDetail: true,
                VideoRelay30: false,
                VideoHighBandwidth: true,
                VideoNativeSize: true,
                VideoFrameFeedback: true);

            long cursor = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                long currentDesktop = OnDesktop(() => desktopGeneration);
                try
                {
                    lock (focusStreamsGate)
                    {
                        bool created = sharedVideo is null;
                        shared = sharedVideo ??= new SharedFocusStream(this, ingestReq, currentDesktop);
                        subscriber = new VideoSubscriber(ingestReq);
                        try
                        {
                            cursor = shared.Join(observation: false, regions: false).Cursor;
                            shared.AddSubscriber(subscriber);
                            joined = true;
                            Interlocked.Increment(ref activeMediaHubIngests);
                            countedIngest = true;
                        }
                        catch
                        {
                            if (created && shared.Viewers == 0 && ReferenceEquals(sharedVideo, shared))
                            {
                                sharedVideo = null;
                                shared.Dispose();
                            }
                            throw;
                        }
                    }
                    break;
                }
                catch (DesktopChangedException) when (attempt < 2)
                {
                    // Windows switched desktops while opening the shared encoder; retry with the fresh generation.
                }
            }

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            // Monitor inbound Nest close / control signals concurrently so Nest shutting down the ingest
            // immediately cancels this Host ingest task and keyframe requests trigger an immediate IDR.
            Task readAcks = Task.Run(async () =>
            {
                byte[] ackBuf = new byte[8];
                try
                {
                    while (!sessionCts.Token.IsCancellationRequested)
                    {
                        await stream.ReadExactlyAsync(ackBuf, sessionCts.Token).ConfigureAwait(false);
                        long signal = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(ackBuf);
                        if (signal == MediaHubProtocol.KeyframeRequestSignal)
                        {
                            lock (focusStreamsGate)
                            {
                                shared!.RequestPresentationKeyframe();
                            }
                        }
                    }
                }
                catch { sessionCts.Cancel(); }
            }, CancellationToken.None);

            long lastSentFrame = 0;
            while (!sessionCts.Token.IsCancellationRequested)
            {
                FocusPacket? packet;
                int pollDelayMs;
                try
                {
                    lock (focusStreamsGate)
                    {
                        packet = shared!.Next(cursor);
                        pollDelayMs = shared.NextPollDelayMs(fastPoll: true);
                    }
                }
                catch (DesktopUnavailableException)
                {
                    lock (focusStreamsGate)
                    {
                        packet = shared!.DesktopInterrupted(cursor);
                        pollDelayMs = shared.NextPollDelayMs(fastPoll: true);
                    }
                }
                catch (DesktopChangedException)
                {
                    lock (focusStreamsGate)
                    {
                        packet = shared!.DesktopInterrupted(cursor);
                        pollDelayMs = shared.NextPollDelayMs(fastPoll: true);
                    }
                }
                if (packet is null)
                {
                    await Task.Delay(pollDelayMs, sessionCts.Token).ConfigureAwait(false);
                    continue;
                }
                cursor = packet.Format.FrameId;
                if (cursor <= lastSentFrame) continue;
                lastSentFrame = cursor;

                long sentAt = Stopwatch.GetTimestamp();
                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
                writeCts.CancelAfter(TimeSpan.FromSeconds(5));
                await VideoStream.WriteFormatAndPacket(stream, packet.Format, packet.Data, packet.Bitrate, packet.Timestamp, writeCts.Token).ConfigureAwait(false);

                // Feed clean LAN ingest delivery timing back to SharedFocusStream.
                long ackedAt = Stopwatch.GetTimestamp();
                lock (focusStreamsGate)
                {
                    shared.ObserveSubscriber(subscriber!, null, ackedAt, sentAt, packet.BoostedKeyframe, 0);
                }
            }

            try { await readAcks.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or WebSocketException or ObjectDisposedException)
        {
            // Expected on Nest Kill Switch, last opted-in viewer disconnect, or transient network drop.
        }
        catch (Exception ex)
        {
            WindowsHostService.Log($"Media Hub video ingest stopped ({ex.GetType().Name}: {ex.Message}).");
        }
        finally
        {
            if (countedIngest) Interlocked.Decrement(ref activeMediaHubIngests);
            if (joined && shared is not null && subscriber is not null)
            {
                lock (focusStreamsGate)
                {
                    shared.RemoveSubscriber(subscriber);
                    if (shared.Leave(observation: false, regions: false) == 0 && ReferenceEquals(sharedVideo, shared))
                    {
                        sharedVideo.Dispose();
                        sharedVideo = null;
                    }
                }
            }
            try { stream?.Dispose(); } catch { }
            try { socket?.Dispose(); } catch { }
            lock (mediaHubIngestsGate)
            {
                if (mediaHubIngests.TryGetValue(key, out var active) && ReferenceEquals(active, self()))
                    mediaHubIngests.Remove(key);
            }
        }
    }
}
