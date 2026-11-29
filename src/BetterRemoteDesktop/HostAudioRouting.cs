using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    private WindowsAudio.PlaybackEndpoint? controlledPlayback;

    private async Task WatchAudioRouting(CancellationToken ct, Action<string>? log)
    {
        if (log is null && consoleDesktop is not null) log = WindowsHostService.Log;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        IDisposable? lease = null;
        bool controlled = false;
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                bool next = HasController() && (consoleDesktop is null || activeDesktop == "Default");
                if (next == controlled) continue;
                controlled = next;
                if (!controlled) { Release(); continue; }
                try
                {
                    WindowsAudio.PlaybackEndpoint? endpoint;
                    if (consoleDesktop is null)
                    {
                        var local = AudioPlaybackLease.Acquire(log);
                        lease = local;
                        endpoint = local?.Endpoint;
                    }
                    else
                    {
                        var service = await ServiceAudioRoute.Open(ct);
                        lease = service;
                        endpoint = service?.Endpoint;
                    }
                    Volatile.Write(ref controlledPlayback, endpoint);
                    if (endpoint is not null) log?.Invoke("Remote audio output: " + endpoint.Name);
                }
                catch (Exception ex) when (ex is ExternalException or InvalidOperationException or IOException or OperationCanceledException or UnauthorizedAccessException)
                {
                    if (!ct.IsCancellationRequested) log?.Invoke("Could not select a virtual audio output: " + ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { Release(); }

        void Release()
        {
            try { lease?.Dispose(); }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException or IOException)
            { log?.Invoke("Could not release the virtual audio output: " + ex.Message); }
            finally { lease = null; Volatile.Write(ref controlledPlayback, null); }
        }
    }
}
