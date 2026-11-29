using System.Diagnostics;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    // Uses the real TLS transport, dynamic metadata reader and Viewer playback
    // path. Synthetic capture means this never reads or controls the desktop.
    internal async Task TestFocusTransport(Connection connection, CancellationToken ct)
    {
        if (!synthetic) throw new InvalidOperationException("FWZ transport fixture requires a synthetic host.");
        using var completed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        completed.CancelAfter(TimeSpan.FromSeconds(15));
        // Earlier multi-viewer fixtures close their sockets asynchronously on
        // the host. Wait for their encoder/profile to be released before opening
        // this independent direct-profile scenario.
        while (true)
        {
            lock (focusStreamsGate) if (sharedVideo is null) break;
            await Task.Delay(10, completed.Token);
        }
        var setup = new VideoSessionSetup { EnableFocusVideo = true };
        var session = await setup.OpenVideo(connection, 1920, 0, null, completed.Token);
        await using var video = session.Video;
        int phase = 0;
        long focusedEpoch = 0, boostedFrameId = 0;
        bool passed = false;
        try { await VideoStream.Play(video, session.Format, Present, completed.Token); }
        catch (OperationCanceledException) when (passed && !ct.IsCancellationRequested) { }
        finally { focus.Enabled = false; }
        if (!passed) throw new InvalidOperationException("FWZ transport transition did not complete.");
        Console.WriteLine("PASS Viewer TLS playback: desktop, single 6 Mb/s FWZ keyframe, next-frame 3 Mb/s, new-target keyframe, restored desktop");

        void Present(DecodedFrame frame)
        {
            var format = frame.Format ?? throw new InvalidDataException("Missing shared-stream metadata.");
            if (phase == 0 && !format.Focused)
            {
                FocusVideoSelfTest.Check(format.FrameRate is 30 or 60, "transport starts in the direct motion profile");
                focus.Enabled = true;
                phase = 1;
            }
            else if (phase == 1 && format.Focused)
            {
                FocusVideoSelfTest.Check(frame.Bitrate == 6_000_000 && format.ExtendedBandwidth,
                    "Viewer accepts and decodes the first six-megabit FWZ packet");
                focusedEpoch = format.Epoch;
                boostedFrameId = format.FrameId;
                phase = 2;
            }
            else if (phase == 2)
            {
                FocusVideoSelfTest.Check(frame.Bitrate == 3_000_000 && format.Focused && format.Epoch == focusedEpoch &&
                    format.FrameId == boostedFrameId + 1, "the very next Viewer frame restores the steady rate without a reset");
                lock (inputGate) focus.Observe(new Rectangle(0, 0, 640, 480), Stopwatch.GetTimestamp(), 1);
                phase = 3;
            }
            else if (phase == 3 && frame.Bitrate == 6_000_000)
            {
                FocusVideoSelfTest.Check(format.Focused && format.Epoch > focusedEpoch,
                    "Viewer accepts a new target's boosted keyframe and decoder epoch");
                boostedFrameId = format.FrameId;
                phase = 4;
            }
            else if (phase == 4)
            {
                FocusVideoSelfTest.Check(frame.Bitrate == 3_000_000 && format.Focused && format.FrameId == boostedFrameId + 1,
                    "a new target also boosts only its first keyframe");
                focus.Enabled = false;
                phase = 5;
            }
            else if (phase == 5 && !format.Focused)
            {
                FocusVideoSelfTest.Check(format.FrameRate is 30 or 60,
                    "leaving FWZ restores direct-stream metadata");
                passed = true;
                completed.Cancel();
            }
        }
    }
}
