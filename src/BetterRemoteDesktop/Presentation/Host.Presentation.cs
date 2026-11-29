using BetterRemoteDesktop.Presentation;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    private LocalPresentationServer? presentationServer;
    private PresentationControlServer? presentationControl;

    internal LocalPresentationServer? PresentationServer => presentationServer;

    private void StartLocalPresentationControl(Action<string>? log = null)
    {
        if (synthetic || jobs is not null) return;
        try
        {
            var server = new LocalPresentationServer(new HostPresentationMediaSource(this, log));
            var controlServer = new PresentationControlServer(server);
            presentationServer = server;
            presentationControl = controlServer;
        }
        catch (Exception ex)
        {
            (log ?? (consoleDesktop is not null ? (Action<string>)WindowsHostService.Log : null))?.Invoke(
                $"Local presentation control could not start: {ex.Message}");
        }
    }

    private void StopLocalPresentationControl()
    {
        var ctrl = presentationControl; presentationControl = null;
        var srv = presentationServer; presentationServer = null;
        try { ctrl?.Dispose(); } catch { }
        try { srv?.Dispose(); } catch { }
    }

    private string AppendPresentationTrayActivity(string baseActivity)
    {
        var srv = presentationServer;
        if (srv is null || !srv.IsEnabled) return baseActivity;
        int n = srv.ViewerCount;
        string pres = n == 0 ? "Presenting (LAN)" : n == 1 ? "Presenting · 1 browser viewer" : $"Presenting · {n} browser viewers";
        return string.IsNullOrEmpty(baseActivity) ? pres : $"{baseActivity} · {pres}";
    }

    private sealed class HostPresentationMediaSource(Host host, Action<string>? log) : IPresentationMediaSource
    {
        public string HostName => Environment.MachineName;

        public bool TryOpenVideo(out IPresentationVideoFeed? feed)
        {
            feed = null;
            try
            {
                long desktop = host.OnDesktop(() => host.desktopGeneration);
                if (host.consoleDesktop is not null && host.activeDesktop != "Default")
                    return false;
                var request = new Request(VideoStream.Operation, Width: 1920, VideoBitrate: 6_000_000,
                    VideoDetail: true, VideoRelay30: true, VideoHighBandwidth: true, VideoNativeSize: true, LiveDesktopView: true);
                SharedFocusStream shared;
                long cursor;
                lock (host.focusStreamsGate)
                {
                    bool created = host.sharedVideo is null;
                    shared = host.sharedVideo ??= new SharedFocusStream(host, request, desktop);
                    try
                    {
                        (cursor, _) = shared.Join(observation: true, regions: false);
                    }
                    catch
                    {
                        if (created && shared.Viewers == 0)
                        {
                            host.sharedVideo = null;
                            shared.Dispose();
                        }
                        throw;
                    }
                }
                feed = new HostPresentationVideoFeed(host, shared, desktop, cursor);
                return true;
            }
            catch { return false; }
        }

        public bool TryOpenAudio(out AudioCapture.Subscription? subscription, out Task<bool>? ready) =>
            host.TrySubscribePresentationAudio(out subscription, out ready, log);

        public void Log(string message) =>
            (host.consoleDesktop is not null ? (Action<string>)WindowsHostService.Log : log)?.Invoke(message);
    }

    private sealed class HostPresentationVideoFeed(Host host, SharedFocusStream shared, long pinnedDesktop, long cursor) : IPresentationVideoFeed
    {
        private long cursor = cursor;
        private int disposed;

        public PresentationVideoFrame? TryNext(out bool desktopPaused)
        {
            desktopPaused = false;
            try
            {
                if (host.consoleDesktop is not null && host.activeDesktop != "Default")
                {
                    desktopPaused = true;
                    return null;
                }
                host.OnDesktop(() => true, pinnedDesktop);
                FocusPacket? packet;
                lock (host.focusStreamsGate) packet = shared.Next(cursor);
                if (packet is null) return null;
                ValidateVideoDesktop(packet, pinnedDesktop, followsDesktop: false);
                cursor = packet.Format.FrameId;
                return new PresentationVideoFrame(
                    packet.Data,
                    packet.Format.Width,
                    packet.Format.Height,
                    packet.Format.FrameRate,
                    packet.Format.Epoch,
                    packet.Timestamp,
                    packet.RandomAccess);
            }
            catch (DesktopUnavailableException) { desktopPaused = true; return null; }
            catch (DesktopChangedException)
            {
                // If Windows returned to the normal Default desktop (new generation), let the hub reopen on it.
                if (host.consoleDesktop is null || host.activeDesktop == "Default") throw;
                desktopPaused = true;
                return null;
            }
        }

        public void RequestKeyframe()
        {
            lock (host.focusStreamsGate) shared.RequestPresentationKeyframe();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (host.focusStreamsGate)
            {
                if (shared.Leave(observation: true, regions: false) == 0 && ReferenceEquals(host.sharedVideo, shared))
                {
                    host.sharedVideo = null;
                    shared.Dispose();
                }
            }
        }
    }
}
