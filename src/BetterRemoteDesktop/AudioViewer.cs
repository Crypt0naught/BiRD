namespace BetterRemoteDesktop;

public sealed partial class Viewer
{
    private readonly ToolStripButton audio = ToolButton(ViewerIcons.Icon.Headphones, "Audio",
        "Play the remote desktop’s sound on this viewer.", toggle: true, enabled: false);
    private readonly VideoAudioClock audioClock = new();
    private readonly object playoutClockGate = new();
    private AudioPlayout.Clock? sharedPlayoutClock;
    private CancellationToken? audioLifetime;
    private CancellationToken? audioAttemptLifetime;
    private CancellationTokenSource? audioPlayback;
    // Test seam replaces transport/device I/O, while exercising the real UI lifetime.
    private Func<Connection, CancellationTokenSource, Task>? audioPlaybackTest = null;
    private bool supportsAudioRestart, audioRestartPending;
    private WindowsAudio.SyncSnapshot? audioSyncSnapshot;
    private bool audioScheduledActive;
    private readonly ContextMenuStrip audioMenu = new();

    private void InitializeAudioMenu()
    {
        var resync = new ToolStripMenuItem("Resync local audio") {
            ToolTipText = "Reset this viewer's audio clock and output buffer without affecting the Host or other viewers." };
        var repair = new ToolStripMenuItem("Restart shared audio") {
            ToolTipText = "Reopen the host's audio capture for all listeners without disconnecting their viewers." };
        AppAppearance.StyleStrip(audioMenu);
        audioMenu.Items.Add(resync);
        audioMenu.Items.Add(repair);
        audioMenu.Opening += (_, _) =>
        {
            resync.Enabled = audio.Checked && audioLifetime is { IsCancellationRequested: false };
            repair.Enabled = supportsAudioRestart && controlGranted && inputs is not null && !audioRestartPending;
        };
        audio.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right && audio.Owner is { } owner) audioMenu.Show(owner, new Point(audio.Bounds.Left, audio.Bounds.Bottom)); };
        resync.Click += async (_, _) =>
        {
            if (!audio.Checked || audioLifetime is not { IsCancellationRequested: false }) return;
            audioPlayback?.Cancel();
            audioPlayback = null;
            audioAttemptLifetime = null;
            status.Text = "Resyncing local audio…";
            await UpdateAudio();
        };
        repair.Click += async (_, _) =>
        {
            audioRestartPending = true;
            try
            {
                await RestartSharedAudio(stop.Token);
                status.Text = "Shared audio restarted. Viewers remain connected.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException)
            { status.Text = "Audio restart: " + ex.Message; }
            finally { audioRestartPending = false; }
        };
        Disposed += (_, _) => audioMenu.Dispose();
    }

    public async Task RestartSharedAudio(CancellationToken ct)
    {
        if (!supportsAudioRestart) throw new InvalidOperationException("Update this Host to support shared audio restart.");
        if (!controlGranted || inputs is not { } queue) throw new InvalidOperationException("Take control before restarting shared audio.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = deadline.Token.Register(() => completion.TrySetCanceled(deadline.Token));
        if (!queue.Writer.TryWrite(new InputWork(new Request(AudioCapture.RestartOperation), 0, Completion: completion)))
            throw new InvalidOperationException("The input connection is busy. Try again.");
        await completion.Task.WaitAsync(deadline.Token);
    }

    private Task SetAudioSession(CancellationToken? lifetime)
    {
        audioLifetime = lifetime;
        return UpdateAudio();
    }

    private async Task UpdateAudio()
    {
        audio.Enabled = audioLifetime.HasValue;
        bool play = audio.Checked && audioLifetime is { IsCancellationRequested: false };
        if (!play)
        {
            audioPlayback?.Cancel();
            audioPlayback = null;
            if (!audio.Checked) audioAttemptLifetime = null;
            audio.ToolTipText = audio.Checked ? "Remote audio is waiting for a connection."
                : "Remote audio is off. Click to listen.";
            return;
        }
        // A failure ends this attempt, not the user's listening choice. Only a
        // new authenticated session (or an explicit off/on click) permits another.
        if (audioAttemptLifetime == audioLifetime) return;
        audioPlayback?.Cancel();
        using var playback = CancellationTokenSource.CreateLinkedTokenSource(audioLifetime!.Value);
        audioPlayback = playback;
        audioAttemptLifetime = audioLifetime;
        var endpoint = SessionConnection;
        audio.ToolTipText = "Starting remote audio…";
        try
        {
            await (audioPlaybackTest is { } test ? test(endpoint, playback) : PlayRemoteAudio(endpoint, playback));
        }
        catch (OperationCanceledException) when (playback.IsCancellationRequested)
        {
            if (!IsDisposed && ReferenceEquals(audioPlayback, playback))
                audio.ToolTipText = "Remote audio is waiting for a connection.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException or
            System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException or System.Runtime.InteropServices.ExternalException or
            DllNotFoundException or EntryPointNotFoundException)
        {
            if (!IsDisposed && ReferenceEquals(audioPlayback, playback))
                audio.ToolTipText = "Remote audio stopped: " + ex.Message + " Waiting for reconnection; turn Audio off and on to try again now.";
        }
        finally
        {
            if (ReferenceEquals(audioPlayback, playback)) audioPlayback = null;
        }
    }

    private AudioPlayout.Clock SharePlayoutClock(MediaClockSample sample, int delayMs)
    {
        lock (playoutClockGate)
        {
            if (sharedPlayoutClock is null)
            {
                sharedPlayoutClock = new AudioPlayout.Clock(sample, delayMs);
                return sharedPlayoutClock;
            }
            sharedPlayoutClock.Observe(sample, AudioStream.ClockNow);
            return sharedPlayoutClock.WithDelayMs(delayMs);
        }
    }

    private void ResetSharedPlayoutClock()
    {
        lock (playoutClockGate) sharedPlayoutClock = null;
    }

    private Task PlayRemoteAudio(Connection endpoint, CancellationTokenSource playback) =>
        Task.Run(async () =>
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(playback.Token);
            setup.CancelAfter(TimeSpan.FromSeconds(8));
            await using var remote = await Remote.Open(endpoint, setup.Token, progress: null, audio: true);
            var (rate, output, followsOutput, codec, synchronized) = await remote.BeginAudio(setup.Token);
            var playout = synchronized is null ? null : SharePlayoutClock(synchronized, remote.AudioPlayoutDelayMs);
            using var clockLifetime = CancellationTokenSource.CreateLinkedTokenSource(playback.Token);
            Task refresh = Task.CompletedTask;
            try
            {
                await AudioStream.Play(remote, rate, codec, audioClock, playback.Token, playout, scheduled =>
                {
                    Volatile.Write(ref audioScheduledActive, scheduled);
                    if (scheduled && playout is not null)
                        refresh = remote.RefreshPlayoutClock(playout, audio: true, clockLifetime.Token);
                    if (IsDisposed || !IsHandleCreated) return;
                    BeginInvoke(() =>
                    {
                        if (!ReferenceEquals(audioPlayback, playback)) return;
                        string description = followsOutput ? "Remote audio follows the host’s playback output. Click to mute."
                            : string.IsNullOrWhiteSpace(output) ? "Remote audio on. Click to mute." : $"Remote audio from {output}. Click to mute.";
                        string codecLabel = codec switch
                        {
                            AacAudio.Codec => $"AAC-LC · {rate / 1000.0:0.#} kHz · ",
                            OpusAudio.Codec => "Opus · ",
                            _ => ""
                        };
                        audio.ToolTipText = (scheduled ? "Shared timing · " : "Local timing · ") + codecLabel + description;
                    });
                }, snapshot => Volatile.Write(ref audioSyncSnapshot, snapshot));
            }
            finally
            {
                Volatile.Write(ref audioScheduledActive, false);
                Volatile.Write(ref audioSyncSnapshot, null);
                clockLifetime.Cancel();
                await refresh;
            }
        });
}
