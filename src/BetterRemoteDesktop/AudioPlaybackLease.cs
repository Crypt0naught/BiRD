using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal sealed class AudioPlaybackLease(WindowsAudio.PlaybackEndpoint endpoint, Func<int, string?> readDefault,
    Action<int, string> setDefault, Action<string>? log) : IDisposable
{
    // Console and multimedia are playback roles. Leave a separately configured communications output alone.
    private readonly List<(int Role, string? Previous)> changed = [];
    internal WindowsAudio.PlaybackEndpoint Endpoint => endpoint;

    internal static AudioPlaybackLease? Acquire(Action<string>? log)
    {
        if (WindowsAudio.FindVirtualPlayback() is not { } target) return null;
        var lease = new AudioPlaybackLease(target, WindowsAudio.DefaultPlaybackId, WindowsAudio.SetDefaultPlayback, log);
        lease.Apply();
        return lease;
    }

    internal void Apply()
    {
        var previous = new[] { (Role: 0, Id: readDefault(0)), (Role: 1, Id: readDefault(1)) };
        try
        {
            foreach (var (role, id) in previous)
            {
                if (id == endpoint.Id) continue;
                changed.Add((role, id));
                setDefault(role, endpoint.Id);
            }
            if (previous.Any(item => readDefault(item.Role) != endpoint.Id))
                throw new InvalidOperationException("Windows did not select the virtual playback output.");
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var (role, id) in changed)
        {
            try
            {
                if (id is not null && readDefault(role) == endpoint.Id) setDefault(role, id);
            }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
            { log?.Invoke("Could not restore the Windows audio output: " + ex.Message); }
        }
        changed.Clear();
    }
}
