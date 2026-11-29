namespace BetterRemoteDesktop;

public sealed partial class Viewer
{
    internal static void TestAudioIntent()
    {
        Exception? failure = null;
        using var pump = new Control();
        _ = pump.Handle;
        pump.BeginInvoke(async () =>
        {
            try { await ExerciseAudioIntent(); }
            catch (Exception ex) { failure = ex; }
            finally { Application.ExitThread(); }
        });
        Application.Run();
        if (failure is not null) throw new InvalidOperationException("Viewer audio intent test failed", failure);
    }

    private static async Task ExerciseAudioIntent()
    {
        int checks = 0;
        void Check(bool pass, string text)
        { if (!pass) throw new InvalidOperationException(text); checks++; Console.WriteLine("PASS " + text); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task Until(Func<bool> ready)
        { while (!ready()) await Task.Delay(5, deadline.Token); }

        foreach (bool cancelFirst in new[] { false, true })
        {
            await using var fixture = new AudioIntentFixture();
            using var session = new CancellationTokenSource();
            fixture.View.audio.Checked = true;
            Task attempt = fixture.View.SetAudioSession(session.Token);
            var first = fixture.Calls.Single();
            if (cancelFirst) session.Cancel();
            first.End.TrySetException(new IOException("Fixture transport ended"));
            await attempt.WaitAsync(deadline.Token);
            Check(fixture.View.audio.Checked && fixture.View.audioPlayback is null &&
                fixture.View.audio.ToolTipText?.Contains("stopped") == true,
                "transport error " + (cancelFirst ? "after" : "before") + " playback cancellation preserves listening intent and shows failure");
            await fixture.View.UpdateAudio();
            await fixture.View.SetAudioSession(session.Token);
            Check(fixture.Calls.Count == 1, "failed or canceled session cannot reopen audio through repeated updates");
            await fixture.View.SetAudioSession(null);
            Check(!fixture.View.audio.Enabled && fixture.View.audio.Checked && fixture.View.audio.ToolTipText?.Contains("waiting") == true,
                "session teardown shows waiting without muting the user");
            using var next = new CancellationTokenSource();
            Task resumed = fixture.View.SetAudioSession(next.Token);
            await fixture.View.SetAudioSession(next.Token);
            Check(fixture.Calls.Count == 2 && fixture.View.audio.Enabled, "new authenticated session makes exactly one audio attempt");
            await fixture.View.SetAudioSession(null);
            fixture.Calls[1].End.TrySetCanceled();
            await resumed.WaitAsync(deadline.Token);
        }

        foreach (string phase in new[] { "setup", "read" })
        {
            await using var fixture = new AudioIntentFixture();
            using var session = new CancellationTokenSource();
            fixture.View.audio.Checked = true;
            Task attempt = fixture.View.SetAudioSession(session.Token);
            // A setup/read deadline cancels its own linked operation, while the
            // user's playback lifetime is still alive. This is the reported race.
            using var timedOperation = CancellationTokenSource.CreateLinkedTokenSource(fixture.Calls[0].Playback.Token);
            timedOperation.CancelAfter(10);
            try { await Task.Delay(Timeout.Infinite, timedOperation.Token); }
            catch (OperationCanceledException ex) { fixture.Calls[0].End.TrySetException(ex); }
            await attempt.WaitAsync(deadline.Token);
            Check(!session.IsCancellationRequested && fixture.View.audio.Checked && fixture.View.audio.ToolTipText?.Contains("stopped") == true,
                phase + " timeout preserves intent while displaying a stopped state");
            await fixture.View.UpdateAudio();
            Check(fixture.Calls.Count == 1, phase + " timeout does not start a same-session retry loop");
        }

        await using (var fixture = new AudioIntentFixture())
        {
            using var session = new CancellationTokenSource();
            fixture.View.audio.Checked = true;
            Task attempt = fixture.View.SetAudioSession(session.Token);
            session.Cancel();
            fixture.Calls[0].End.TrySetCanceled(session.Token);
            await attempt.WaitAsync(deadline.Token);
            await fixture.View.UpdateAudio();
            Check(fixture.View.audio.Checked && fixture.View.audio.ToolTipText?.Contains("waiting") == true && fixture.Calls.Count == 1,
                "normal session cancellation preserves intent, reports waiting and does not reopen audio");
        }

        await using (var fixture = new AudioIntentFixture())
        {
            using var original = new CancellationTokenSource();
            using var replacement = new CancellationTokenSource();
            fixture.View.audio.Checked = true;
            Task old = fixture.View.SetAudioSession(original.Token);
            var stale = fixture.Calls.Single();
            await fixture.View.SetAudioSession(null);
            fixture.View.activeRoute = new Connection("127.0.0.1", 2, "", "") { Route = "cloud" };
            Task current = fixture.View.SetAudioSession(replacement.Token);
            var active = fixture.Calls[1];
            await fixture.View.SetAudioSession(replacement.Token);
            Check(stale.Playback.IsCancellationRequested && fixture.Calls.Count == 2 && active.Endpoint.Port == 2 && active.Endpoint.Route == "cloud",
                "route handoff retires the old attempt and starts once on the new session route");
            stale.End.TrySetException(new IOException("Late old failure"));
            await old.WaitAsync(deadline.Token);
            Check(fixture.View.audio.Checked && ReferenceEquals(fixture.View.audioPlayback, active.Playback) &&
                fixture.View.audio.ToolTipText == "Starting remote audio…" && !active.Playback.IsCancellationRequested,
                "late old failure cannot change new attempt identity, tooltip, intent or cancellation");

            fixture.View.media.SetVisible(true);
            fixture.View.OnVisibleChanged(EventArgs.Empty); // Hidden Viewer: actual tab visibility handler.
            using var display = new CancellationTokenSource();
            fixture.View.switchVideo = display.Cancel;
            fixture.View.SelectMonitor("fixture-monitor"); // Actual video-only switch path.
            await fixture.View.UpdateAudio();
            Check(!fixture.View.media.Visible && display.IsCancellationRequested && fixture.Calls.Count == 2 &&
                !active.Playback.IsCancellationRequested,
                "tab hiding and video-only display/profile cancellation leave the audio attempt running");
            active.End.TrySetException(new IOException("Current failure"));
            await current.WaitAsync(deadline.Token);
            fixture.View.OnVisibleChanged(EventArgs.Empty);
            fixture.View.SelectMonitor("another-fixture-monitor");
            await fixture.View.UpdateAudio();
            Check(fixture.Calls.Count == 2 && fixture.View.audio.Checked,
                "video-only changes do not reopen a failed audio attempt on the same session");

            fixture.View.audio.Checked = false;
            fixture.View.audio.Checked = true;
            Check(fixture.Calls.Count == 3, "explicit Audio off/on permits one user-requested attempt on the current session");
            var manual = fixture.Calls[2];
            fixture.View.audio.Checked = false;
            manual.End.TrySetException(new IOException("Late failure after mute"));
            await Until(() => fixture.View.audioPlayback is null);
            await fixture.View.SetAudioSession(null);
            using var mutedReconnect = new CancellationTokenSource();
            await fixture.View.SetAudioSession(mutedReconnect.Token);
            Check(!fixture.View.audio.Checked && manual.Playback.IsCancellationRequested && fixture.Calls.Count == 3 &&
                fixture.View.audio.ToolTipText?.Contains("off") == true,
                "user mute survives late failure and prevents audio on the next session");
        }
        Console.WriteLine($"Viewer audio intent checks passed: {checks}. Hidden production Viewer/STA lifecycle; injected transport completion, no remote connections or audio devices.");
    }

    private sealed class AudioIntentFixture : IAsyncDisposable
    {
        internal Viewer View { get; } = new(new Connection("127.0.0.1", 1, "", ""), "Audio intent fixture", tabbed: true);
        internal List<AudioIntentCall> Calls { get; } = [];
        internal AudioIntentFixture() => View.audioPlaybackTest = (endpoint, playback) =>
        {
            var call = new AudioIntentCall(endpoint, playback);
            Calls.Add(call);
            return call.End.Task;
        };
        public async ValueTask DisposeAsync()
        {
            await View.SetAudioSession(null);
            foreach (var call in Calls) call.End.TrySetCanceled();
            // Drain posted attempt completions before disposing their hidden UI.
            await Task.Yield();
            View.Dispose();
        }
    }

    private sealed record AudioIntentCall(Connection Endpoint, CancellationTokenSource Playback)
    {
        internal TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
