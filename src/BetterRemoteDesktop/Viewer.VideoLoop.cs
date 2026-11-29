using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using ToolbarIcon = BetterRemoteDesktop.ViewerIcons.Icon;

namespace BetterRemoteDesktop;

public sealed partial class Viewer
{
    private async Task RunVideo(VideoSession session, VideoSessionSetup setup, int width, Func<int> bitrate,
        Action<VideoFormat> firstFrame, Action<int> updateBitrate, CancellationToken ct, Action paused)
    {
        Remote? video = session.HasVideo ? session.Video : null;
        VideoFormat? format = session.HasVideo ? session.Format : null;
        var videoRoute = video?.PinnedRoute ?? session.Input.PinnedRoute;
        var preparedVideo = session.TakePreparedVideo();
        var fallback = new DirectVideoFallback();
        try
        {
            if (!media.Visible) await CloseVideo();
            await media.Run(async visible =>
            {
                bool lowerDetail = false;
                try
                {
                    while (true)
                    {
                        visible.ThrowIfCancellationRequested();
                        if (video is null)
                        {
                            int requestedWidth = fallback.Active ? Math.Min(width, VideoFormat.StandardWidth) : width;
                            (video, format) = await setup.OpenVideo(videoRoute, requestedWidth, lowerDetail ? 0 : bitrate(), selectedMonitor, visible);
                        }
                        using var display = CancellationTokenSource.CreateLinkedTokenSource(visible);
                        switchVideo = display.Cancel;
                        RelayUrl = video.RelayUrl ?? session.Input.RelayUrl;
                        string route = video.UsesMediaHub
                            ? (session.Input.UsesQuic ? "Nest GPU Media Hub · Control Cloud QUIC" : "Nest GPU Media Hub · Control Remote")
                            : (session.Input.UsesRelay, video.UsesRelay) switch
                        {
                            (false, false) => fallback.Active
                                ? (video.UsesQuic ? "Direct · QUIC · standard video" : "Direct · standard video")
                                : (video.UsesQuic ? "Direct · QUIC" : "Direct"),
                            (true, true) => video.UsesQuic ? "Remote · Cloud QUIC relay" : "Remote · Cloud relay",
                            (true, false) => video.UsesQuic ? "Mixed · Video Direct QUIC · Control Remote" : "Mixed · Video Direct · Control Remote",
                            _ => session.Input.UsesQuic ? "Mixed · Video Remote · Control Direct QUIC" : "Mixed · Video Remote · Control Direct"
                        };
                        SetNetworkStatus(session.Input.UsesRelay || video.UsesRelay ? ToolbarIcon.NetworkRemote : ToolbarIcon.NetworkDirect, route);
                        lowerDetail = false;
                        try
                        {
                            var readyVideo = preparedVideo; preparedVideo = null;
                            await RenderVideo(video, format!, firstFrame, updateBitrate, target =>
                            {
                                if (!fallback.Observe(!video.UsesRelay, format!, target, Stopwatch.GetTimestamp())) return;
                                lowerDetail = true;
                                display.Cancel();
                            }, display.Token, readyVideo);
                            throw new EndOfStreamException("Remote video ended.");
                        }
                        catch (OperationCanceledException) when (display.IsCancellationRequested && !visible.IsCancellationRequested) { }
                        finally { switchVideo = null; }
                        focusZoom.Enabled = false;
                        // A display/profile restart and a tab activation stay on
                        // this transport. Intentional suspension never enters
                        // the bounded transport recovery loop.
                        await CloseVideo();
                    }
                }
                finally { await CloseVideo(); }
            }, ct, paused);
        }
        finally
        {
            switchVideo = null;
            await CloseVideo();
        }

        async Task CloseVideo()
        {
            if (preparedVideo is not null) { await preparedVideo.DisposeAsync(); preparedVideo = null; }
            if (video is null) return;
            videoRoute = video.PinnedRoute;
            await video.DisposeAsync();
            video = null;
        }
    }

    private async Task RenderVideo(Remote video, VideoFormat format, Action<VideoFormat> firstFrame, Action<int> updateBitrate,
        Action<int> observeBitrate, CancellationToken ct, PreparedVideo? prepared = null)
    {
        var bitmap = new Bitmap(format.Width, format.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        var interval = Stopwatch.StartNew();
        int framesShown = 0;
        long encodedBytes = 0;
        int displayedBitrate = 0;
        bool shownFirstFrame = false;
        if (video.VideoPlayoutClock is { } videoClock && video.VideoPlayoutSample is { } videoSample)
            video.VideoPlayoutClock = SharePlayoutClock(videoSample, videoClock.DelayMs);
        try
        {
            if (prepared is not null) await prepared.Play(Present, ct);
            else await VideoStream.Play(video, format, Present, ct);
        }
        finally
        {
            if (prepared is not null) await prepared.DisposeAsync();
            if (!ReferenceEquals(picture.Image, bitmap)) bitmap.Dispose();
        }

        void Present(DecodedFrame next)
        {
            ct.ThrowIfCancellationRequested();
            if (!media.Visible) return;
            var (pixels, _, targetBitrate, _, timestamp) = next;
            long continuePan = 0;
            if (next.Format is { } current)
            {
                bool desktopChanged = frame?.DesktopGeneration != current.DesktopGeneration;
                bool changed = desktopChanged || frame?.SourceBounds != current.SourceBounds;
                if (changed && current.PictureZoomRevision > 0 && frame is { PictureZoomRevision: > 0 } before &&
                    before.SourceBounds.Size == current.SourceBounds.Size) continuePan = current.PictureZoomRevision;
                if (desktopChanged || frame?.PictureZoomRevision != current.PictureZoomRevision && press is not null)
                    FinishDrag(null);
                format = current;
                if (bitmap.Width != current.Width || bitmap.Height != current.Height)
                {
                    var oldBitmap = bitmap;
                    bitmap = new Bitmap(current.Width, current.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    if (ReferenceEquals(picture.Image, oldBitmap)) picture.Image = bitmap;
                    oldBitmap.Dispose();
                }
                if (selectedMonitor != current.Monitor || !monitors.SequenceEqual(current.Monitors ?? [])) ShowMonitors(current);
                frame = current;
                picture.SourceBounds = current.SourceBounds;
                picture.Crop = null;
                focusedView = null;
                focusZoom.Checked = current.Focused && current.PictureZoomRevision == 0;
                monitorPicker.Enabled = !current.Focused && monitors.Length != 0 && (!sharedHost || controlGranted);
                if (changed) { lastDisplaySwitch = Stopwatch.GetTimestamp(); LayoutPicture(); }
            }
            Image? previousImage = !shownFirstFrame ? picture.Image : null;
            if (!shownFirstFrame)
            {
                picture.SourceBounds = format.SourceBounds;
                frame = format;
            }
            bool presentedGpu = picture.TryPresentNv12(pixels, format.Width, format.Height);
            if (!presentedGpu)
            {
                VideoPixels.RenderNv12(pixels, bitmap);
                if (!ReferenceEquals(picture.Image, bitmap)) picture.Image = bitmap;
            }
            else if (picture.Image is not null)
            {
                picture.Image = null;
            }
            audioClock.Show(timestamp);
            lastFrame = Stopwatch.GetTimestamp();
            if (continuePan != 0 && cursorOverPicture && press is null && CanSendInput()) _ = ContinuePicturePan(continuePan);
            if (!shownFirstFrame)
            {
                shownFirstFrame = true;
                LayoutPicture();
                if (previousImage is not null && !ReferenceEquals(previousImage, picture.Image))
                    previousImage.Dispose();
                firstFrame(format);
                monitorPicker.Enabled = !format.Focused && monitors.Length != 0 && (!sharedHost || controlGranted);
                status.Text = status.ToolTipText = "";
                UpdateVideoIndicators(format, next.Decoder, null, 0, targetBitrate);
                interval.Restart();
            }
            else { framesShown++; encodedBytes += next.EncodedBytes; }
            if (!presentedGpu) picture.Invalidate();
            if (displayedBitrate != targetBitrate)
            {
                displayedBitrate = targetBitrate;
                updateBitrate(targetBitrate);
            }
            if (interval.ElapsedMilliseconds >= 750)
            {
                double seconds = interval.Elapsed.TotalSeconds;
                UpdateVideoIndicators(format, next.Decoder, framesShown / seconds, encodedBytes * 8 / (1000 * seconds), targetBitrate);
                framesShown = 0;
                encodedBytes = 0;
                interval.Restart();
            }
            observeBitrate(targetBitrate);
        }
    }

    async Task InputLoop(Remote remote, ChannelReader<InputWork> queue, CancellationToken ct)
    {
        try { using (routeWork.Enter()) await RegisterViewer(remote, ct); }
        catch (InvalidOperationException ex) { status.Text = "Viewer registration deferred: " + ex.Message; }
        while (!ct.IsCancellationRequested)
        {
            if (AutomaticClipboard && ContainsFocus) lastClipboardFocus = Stopwatch.GetTimestamp();
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(remote.SupportsCursorShape && TrackingCursor ? TimeSpan.FromMilliseconds(100) :
                CanPollClipboard ? ClipboardPollInterval : (remote.SupportsControlHandoff || remote.SupportsViewerPresence) ? ControlPollInterval : TimeSpan.FromSeconds(8));
            InputWork pending;
            try
            {
                pending = await queue.ReadAsync(idle.Token);
                if (ReferenceEquals(pending.Command, HoverMarker))
                {
                    hoverQueued = false;
                    var hover = pendingHover;
                    pendingHover = null;
                    if (hover is not { } move || press is not null) continue;
                    // Skip a redundant hover roundtrip if a click or drag-start (which already positions the cursor) is queued right behind it.
                    if (queue.TryPeek(out var queuedNext) && queuedNext.Command.Op is "click" or DragGesture.Start) continue;
                    pending = new InputWork(new Request("move", X: move.Point.X, Y: move.Point.Y,
                        PictureZoomRevision: move.ZoomRevision, DesktopGeneration: move.DesktopGeneration), move.Queued);
                }
                if (pending.Command.Op == "scroll")
                {
                    int delta = pending.Command.Delta;
                    while (queue.TryPeek(out var nextScroll) && nextScroll.Command.Op == "scroll" &&
                        nextScroll.Completion is null && queue.TryRead(out nextScroll))
                        delta = Math.Clamp(delta + nextScroll.Command.Delta, -1200, 1200);
                    if (delta != pending.Command.Delta)
                        pending = pending with { Command = pending.Command with { Delta = delta } };
                }
                if (pending.Queued != 0 && (pending.Queued <= lastDisplaySwitch || Stopwatch.GetElapsedTime(pending.Queued).TotalSeconds > 1 ||
                    !CanSendInput()))
                {
                    if (pending.Drag is not null && ReferenceEquals(drag, pending.Drag)) FinishDrag(null);
                    else pending.Drag?.Finish(null);
                    continue;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Clipboard activity has its own cadence. Waking for clipboard
                // metadata must not turn hidden sessions into cursor/UI polls.
                bool poll = media.HostPollDue(remote.SupportsCursorShape && TrackingCursor,
                    remote.SupportsControlHandoff || remote.SupportsViewerPresence, Stopwatch.GetElapsedTime(lastControlCheck));
                pending = new InputWork(new Request(poll ? remote.SupportsControlHandoff ? ControlLease.Poll : "status" : "ui-idle"), 0);
            }
            var operation = pending.Command.Op;
            if (pending.Completion?.Task.IsCompleted == true) continue;
            // Routine lease/presence/cursor polls and idle wakeups are read-only and cancel cleanly on
            // route handoff, so they must not starve automatic Cloud -> Direct migration.
            bool passiveWork = operation is "ui-idle" or ControlLease.Poll or "status";
            using var inFlight = passiveWork ? default : routeWork.Enter();
            bool toggle = operation is ControlLease.Claim or ControlLease.Release;
            bool decision = operation is ControlLease.RequestTransfer or ControlLease.Approve or ControlLease.Decline;
            try
            {
                if (operation == "ui-idle") { /* Background clipboard and lease maintenance below. */ }
                else if (operation is "ui-clipboard-send" or "ui-clipboard-get" or "ui-clipboard-prime")
                    await SyncClipboard(remote, ct, pending.Command);
                else if (operation == FocusedWindowBounds.Operation) await SnapFocusedWindow(remote, ct);
                else if (pending.Drag is { } gesture) await SendDrag(remote, pending.Command, gesture, ct);
                else if (operation == ControlLease.Poll) await PollControl(remote, ct);
                else if (operation == "status") await PollPresence(remote, ct);
                else
                {
                    if (operation == "key" && pending.Command.Text is "Ctrl+V" or "Shift+Insert") await SyncClipboard(remote, ct, paste: true);
                    int copyGeneration = clipboardSync.Generation;
                    bool remoteCopy = AutomaticClipboard && operation == "key" && pending.Command.Text is "Ctrl+C" or "Ctrl+Insert";
                    if (remoteCopy) await PrimeClipboardBeforeCopy(remote, ct);
                    remoteCopy &= clipboardSync.IsCurrent(copyGeneration);
                    uint localBeforeCopy = remoteCopy ? NativeClipboard.Revision : 0;
                    var inputCopy = remoteCopy ? ClipboardExchange.Begin(localBeforeCopy) : null;
                    if (inputCopy is not null) remoteCopyExchange = inputCopy;
                    var command = pending.Command;
                    if (operation is (ControlLease.Claim or ControlLease.RequestTransfer) &&
                        remote.ControlChallenge is { } challenge && controlProofProvider is { } prove)
                        command = command with { ControlProof = await prove(challenge, ct) };
                    JsonElement reply;
                    try { reply = await CallInput(remote, command, ct); }
                    catch
                    {
                        ClipboardExchange.Finish(inputCopy, false);
                        if (ReferenceEquals(remoteCopyExchange, inputCopy)) remoteCopyExchange = null;
                        throw;
                    }
                    pending.Completion?.TrySetResult(true);
                    if (operation == SharedPictureZoom.Operation) ApplyPictureZoomResult(reply);
                    if (remoteCopy && clipboardSync.IsCurrent(copyGeneration) && ReferenceEquals(remoteCopyExchange, inputCopy))
                    {
                        long copied = Stopwatch.GetTimestamp();
                        lastClipboardFocus = copied;
                        pendingRemoteCopy = (copied, localBeforeCopy);
                        try { await SyncClipboard(remote, ct, afterRemoteCopy: true); }
                        catch (InvalidOperationException) { /* The next poll retries a busy clipboard. */ }
                    }
                    else ClipboardExchange.Finish(inputCopy, false);
                    if (toggle || decision) controlCommandPending = false;
                    if (decision) ShowControl(ReadControl(reply));
                    if (toggle)
                    {
                        if (remote.SupportsControlHandoff) await PollControl(remote, ct);
                        else SetControl(operation == ControlLease.Claim, true);
                        restoreControlAfterReconnect = false;
                    }
                }
            }
            catch (InvalidOperationException ex)
            {
                pending.Completion?.TrySetException(ex);
                if (toggle) restoreControlAfterReconnect = false;
                if (toggle || decision) controlCommandPending = false;
                if (remote.SupportsControlHandoff && (toggle || decision))
                {
                    controlError = ex.Message;
                    ShowControl(controlState);
                }
                else if (toggle || (supportsControl && ex.Message == "This connection does not have control."))
                    SetControl(false, true);
                status.Text = "Input rejected: " + ex.Message;
            }
            catch (Exception ex) when (pending.Completion is not null)
            {
                pending.Completion.TrySetException(ex);
                throw;
            }
            // Never stall queued interactive input (clicks, keys, scrolls, moves) behind background polls.
            bool inputWaiting = queue.TryPeek(out _);
            if (!inputWaiting || Stopwatch.GetElapsedTime(lastControlCheck) >= TimeSpan.FromSeconds(2))
                await PollControlIfDue(remote, ct);
            if (!inputWaiting && drag is null)
            {
                if (remote.SupportsSharedClipboard) PollClipboardInBackground(remote, ct);
                else
                    try { await SyncClipboard(remote, ct); }
                    catch (InvalidOperationException) { /* Older hosts serialize clipboard and input traffic. */ }
            }
        }
    }

    private void RestoreControlAfterReconnect()
    {
        if (!restoreControlAfterReconnect) return;
        if (!supportsControl || NestProtocol.IsPresentationKey(connection.Token))
        {
            restoreControlAfterReconnect = false;
            return;
        }
        // Claim only a free lease. RequestTransfer can displace a controller on
        // the same Nest account and must remain an explicit user action.
        QueueControl(new Request(ControlLease.Claim));
    }

    private void RememberControlForReconnect() => restoreControlAfterReconnect =
        !stop.IsCancellationRequested && (restoreControlAfterReconnect || controlGranted);

    private async Task SendDrag(Remote remote, Request start, DragGesture gesture, CancellationToken ct)
    {
        if (gesture.Finished && gesture.EndPoint is null) return;
        bool held = false;
        try
        {
            await CallInput(remote, start, ct);
            held = true;
            var point = new Point(start.X, start.Y);
            while (!gesture.Finished && CanSendInput())
            {
                var next = await gesture.Next(ct);
                if (gesture.Finished || !CanSendInput()) break;
                point = next ?? point;
                await CallInput(remote, new Request(DragGesture.Move, X: point.X, Y: point.Y,
                    PictureZoomRevision: start.PictureZoomRevision, DesktopGeneration: start.DesktopGeneration), ct);
                await PollControlIfDue(remote, ct);
            }
            if (remote.SupportsControlHandoff && !controlGranted) return;
            var end = CanSendInput() ? gesture.EndPoint : null;
            await CallInput(remote, end is { } target
                ? new Request(DragGesture.End, X: target.X, Y: target.Y,
                    PictureZoomRevision: start.PictureZoomRevision, DesktopGeneration: start.DesktopGeneration)
                : new Request(DragGesture.Cancel, DesktopGeneration: start.DesktopGeneration), ct);
        }
        catch (InvalidOperationException)
        {
            if (held)
                try { await CallInput(remote, new Request(DragGesture.Cancel, DesktopGeneration: start.DesktopGeneration), ct); }
                catch (InvalidOperationException) { /* The host may already have released the button. */ }
            throw;
        }
        finally
        {
            if (ReferenceEquals(drag, gesture)) FinishDrag(null);
        }
    }

    private Task PollControlIfDue(Remote remote, CancellationToken ct) =>
        Stopwatch.GetElapsedTime(lastControlCheck) >= ControlPollInterval
            ? remote.SupportsControlHandoff ? PollControl(remote, ct) : remote.SupportsViewerPresence ? PollPresence(remote, ct) : Task.CompletedTask
            : Task.CompletedTask;

    private async Task PollControl(Remote remote, CancellationToken ct)
    {
        lastControlCheck = Stopwatch.GetTimestamp();
        var reply = await CallInput(remote, new Request(ControlLease.Poll), ct);
        ShowPresence(ViewerPresence.Read(reply), Stopwatch.GetElapsedTime(lastControlCheck).TotalMilliseconds);
        ShowControl(ReadControl(reply));
    }

    private static ControlState ReadControl(JsonElement reply) =>
        reply.Deserialize<ControlState>(Wire.Json) ?? throw new InvalidDataException("Missing control state.");

    private async Task<JsonElement> CallInput(Remote remote, Request command, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(VideoStream.StallTimeout);
        var reply = await remote.Call(command, deadline.Token);
        if (remote.SupportsCursorShape) ReadRemoteCursor(reply);
        return reply;
    }
}
