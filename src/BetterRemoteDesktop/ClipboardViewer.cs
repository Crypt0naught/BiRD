using System.Diagnostics;

namespace BetterRemoteDesktop;

public sealed partial class Viewer
{
    private readonly ToolStripDropDownButton clipboardMenu = new() { Enabled = false, ShowDropDownArrow = false };
    private readonly ToolStripButton clipboardToggle = ToolButton(ViewerIcons.Icon.Clipboard, "Clipboard sync on",
        "Clipboard sync is on for this connection. Click to disable it.", enabled: false);
    private readonly ToolStripMenuItem clipboardAutomatic = new("Synchronize clipboard with all sessions") { CheckOnClick = true, Checked = true };
    private readonly ToolStripMenuItem clipboardSend = new("Send local clipboard to remote");
    private readonly ToolStripMenuItem clipboardGet = new("Copy remote clipboard to local");
    private readonly ToolStripLabel clipboardStatus = new("Clipboard synchronization is on.");
    private readonly ToolStripLabel screenshotStatus = new() { Visible = false };
    private uint clipboardLocal;
    private readonly ClipboardSyncState clipboardSync = new();
    private static readonly SemaphoreSlim clipboardPayloads = new(2, 2);
    private uint? clipboardRemote;
    private bool clipboardSupported;
    private bool clipboardShared;
    private ClipboardExchange.Copy? remoteCopyExchange;
    private string? screenshotKey;
    private CancellationTokenSource? screenshotTransfer;
    private Task<uint>? screenshotClipboardWrite;
    private readonly ModeCaptureIntent modeCaptureIntent = new();
    private Task modeCaptureTask = Task.CompletedTask;
    private static readonly TimeSpan ClipboardPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ClipboardFocusGrace = TimeSpan.FromSeconds(10);
    private long lastClipboardPoll;
    private long lastClipboardFocus;
    private (long At, uint LocalRevision)? pendingRemoteCopy;
    private CancellationTokenSource? clipboardTransfer;
    private bool clipboardTransferActive;
    private readonly SemaphoreSlim clipboardGate = new(1, 1);
    private Task? clipboardPolling;
    private int clipboardProgressCount;
    public long ClipboardTransferStarted { get; private set; }
    private bool CanShareClipboard => clipboardSupported && (clipboardShared || controlGranted);
    private bool AutomaticClipboard => clipboardAutomatic.Checked && CanShareClipboard;
    private bool CanPollClipboard => AutomaticClipboard;

    private void InitializeClipboard()
    {
        clipboardToggle.CheckOnClick = true;
        clipboardToggle.Checked = clipboardAutomatic.Checked;
        clipboardToggle.CheckedChanged += (_, _) => clipboardAutomatic.Checked = clipboardToggle.Checked;
        SetIcon(clipboardMenu, ViewerIcons.Icon.Clipboard, "Clipboard", "Synchronize text, images, and copied files across connected sessions, including view-only clients.");
        clipboardMenu.DropDownItems.AddRange([clipboardAutomatic, new ToolStripSeparator(), clipboardSend, clipboardGet,
            new ToolStripSeparator(), clipboardStatus]);
        clipboardAutomatic.CheckedChanged += (_, _) =>
        {
            clipboardSync.SetEnabled(clipboardAutomatic.Checked);
            clipboardToggle.Checked = clipboardAutomatic.Checked;
            clipboardToggle.AccessibleName = clipboardToggle.ToolTipText = clipboardAutomatic.Checked
                ? "Clipboard sync on for this connection · click to disable" : "Clipboard sync off for this connection · click to enable";
            clipboardTransfer?.Cancel();
            modeCaptureIntent.Cancel();
            screenshotTransfer?.Cancel();
            clipboardLocal = NativeClipboard.Revision;
            clipboardRemote = null;
            lastClipboardFocus = 0;
            pendingRemoteCopy = null;
            ClipboardExchange.Abandon(remoteCopyExchange);
            remoteCopyExchange = null;
            if (clipboardAutomatic.Checked) QueueClipboard("ui-clipboard-prime");
            SetClipboardStatus(clipboardAutomatic.Checked ? "Clipboard synchronization is on for this session, including while its tab is in the background."
                : "Automatic sharing is off. Send and Copy still work.");
        };
        clipboardSend.Click += (_, _) => QueueClipboard("ui-clipboard-send");
        clipboardGet.Click += (_, _) => QueueClipboard("ui-clipboard-get");
    }

    private void UpdateClipboardButtons()
    {
        clipboardMenu.Enabled = CanShareClipboard;
        clipboardToggle.Enabled = CanShareClipboard;
        if (!controlGranted || !AutomaticClipboard)
        {
            modeCaptureIntent.Cancel();
            screenshotTransfer?.Cancel();
        }
    }

    private void QueueClipboard(string operation)
    {
        if (!CanShareClipboard || inputs is null) return;
        FinishDrag(null);
        if (!inputs.Writer.TryWrite(new InputWork(new Request(operation, Length: clipboardSync.Generation), 0)))
            SetClipboardStatus("The input queue is busy. Try the clipboard action again.");
    }

    private void SetClipboardStatus(string message)
    {
        if (IsDisposed) return;
        clipboardStatus.Text = clipboardMenu.ToolTipText = message;
    }

    private void QueueModeScreenshot(string operation, bool before, bool after)
    {
        var ticket = modeCaptureIntent.Change(operation, before, after);
        if (before != after) screenshotTransfer?.Cancel();
        if (ticket is null) return;
        if (!AutomaticClipboard || !controlGranted || screenshotKey is null || inputs is null)
        {
            ReportScreenshot("View changed. Enable clipboard sync and control to copy a screenshot.");
            return;
        }
        var previous = modeCaptureTask;
        var queue = inputs;
        int generation = clipboardSync.Generation;
        string key = screenshotKey;
        modeCaptureTask = Run();
        async Task Run()
        {
            try
            {
                await previous;
                if (Current()) await TakeScreenshot(ticket.Operation, Current);
            }
            catch (Exception ex) { ReportScreenshot("Screenshot could not be copied: " + ex.Message); }
        }
        bool Current() => !IsDisposed && !stop.IsCancellationRequested && controlGranted && AutomaticClipboard &&
            ReferenceEquals(inputs, queue) && screenshotKey == key && clipboardSync.IsCurrent(generation) && modeCaptureIntent.IsCurrent(ticket);
    }

    private async Task TakeScreenshot(string operation, Func<bool> stillCurrent)
    {
        if (!stillCurrent() || screenshotKey is not { } key) return;
        if (screenshotClipboardWrite is { IsCompleted: false })
        {
            ReportScreenshot("Windows is still finishing the previous clipboard write.");
            return;
        }
        var request = new Request(operation, Token: key, ScreenshotJpeg: true);
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        transfer.CancelAfter(ClipboardWire.ScreenshotTransferTimeout + TimeSpan.FromSeconds(15));
        screenshotTransfer = transfer;
        var copyExchange = ClipboardExchange.Begin(NativeClipboard.Revision);
        ChangeClipboardProgress(1);
        UpdateClipboardButtons();
        ReportScreenshot("Copying remote screenshot…");
        try
        {
            uint revision = NativeClipboard.Revision;
            await using var remote = await Remote.Open(SessionConnection, transfer.Token);
            transfer.Token.ThrowIfCancellationRequested();
            if (!stillCurrent()) return;
            var screenshot = await remote.GetClipboard(transfer.Token, request);
            uint remoteRevision = screenshot.Offer.Revision;
            // Native clipboard messages can block. Keep them off the viewer's UI and input loop.
            var token = transfer.Token;
            var write = Task.Run(() =>
            {
                using (screenshot)
                {
                    token.ThrowIfCancellationRequested();
                    return NativeClipboard.Apply(screenshot, revision, token, allowScreenshotJpeg: true,
                        stillCurrent: () => stillCurrent() && ClipboardExchange.IsCurrent(copyExchange));
                }
            });
            screenshotClipboardWrite = write;
            try { clipboardLocal = await write.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _ = write.ContinueWith(failed => { _ = failed.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }
            ClipboardExchange.Finish(copyExchange, true);
            if (!transfer.IsCancellationRequested && stillCurrent())
            {
                clipboardRemote = remoteRevision;
                ReportScreenshot(operation == ClipboardWire.Window
                    ? "Focused window copied to this computer’s clipboard."
                    : "Remote screenshot copied to this computer’s clipboard.");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or
            InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.Net.Sockets.SocketException or
            System.Security.Authentication.AuthenticationException or System.Runtime.InteropServices.ExternalException)
        {
            ReportScreenshot(ex is OperationCanceledException ? "Screenshot canceled or timed out." : ex.Message);
        }
        finally
        {
            ClipboardExchange.Finish(copyExchange, false);
            screenshotTransfer = null;
            ChangeClipboardProgress(-1);
            if (!IsDisposed) UpdateClipboardButtons();
        }
    }

    private void ReportScreenshot(string message)
    {
        if (IsDisposed) return;
        SetClipboardStatus(message);
        screenshotStatus.Text = message;
        screenshotStatus.Available = TopLevel && !IsFullScreen;
    }

    private async Task SyncClipboard(Remote remote, CancellationToken ct, Request? explicitRequest = null,
        bool paste = false, bool afterRemoteCopy = false)
    {
        int generation = explicitRequest?.Op == "ui-clipboard-prime" ? checked((int)explicitRequest.Length) : clipboardSync.Generation;
        if (explicitRequest is null && !paste && !afterRemoteCopy)
        { if (!clipboardGate.Wait(0)) return; }
        else await clipboardGate.WaitAsync(ct);
        try { await SyncClipboardCore(remote, ct, explicitRequest, paste, afterRemoteCopy, generation); }
        finally { clipboardGate.Release(); }
    }

    private void PollClipboardInBackground(Remote remote, CancellationToken ct)
    {
        if (clipboardPolling is { IsCompleted: false }) return;
        clipboardPolling = Poll();
        async Task Poll()
        {
            try { await SyncClipboard(remote, ct); }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException or
                System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException)
            { if (!stop.IsCancellationRequested) SetClipboardStatus(ex is OperationCanceledException ? "Clipboard synchronization canceled." : ex.Message); }
        }
    }

    private async Task SyncClipboardCore(Remote remote, CancellationToken ct, Request? explicitRequest,
        bool paste, bool afterRemoteCopy, int generation)
    {
        string? explicitAction = explicitRequest?.Op;
        var copyExchange = remoteCopyExchange;
        if (screenshotTransfer is not null || !CanShareClipboard) return;
        bool managed = explicitAction is not ("ui-clipboard-send" or "ui-clipboard-get");
        if (managed && !clipboardSync.IsCurrent(generation)) return;
        bool automatic = managed && !paste;
        if (automatic && ClipboardExchange.CopyInProgress && remoteCopyExchange is null) return;
        if (automatic && (!AutomaticClipboard || (!afterRemoteCopy && !CanPollClipboard))) return;
        bool localChanged = NativeClipboard.Revision != clipboardLocal;
        if (localChanged || paste || afterRemoteCopy) clipboardSync.Activity();
        if (explicitAction is null && automatic && !localChanged && !afterRemoteCopy && lastClipboardPoll != 0 &&
            Stopwatch.GetElapsedTime(lastClipboardPoll) < clipboardSync.PollInterval) return;
        lastClipboardPoll = Stopwatch.GetTimestamp();
        bool resumable = remote.SupportsTransferResume;
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(resumable ? stop.Token : ct);
        clipboardTransfer = transfer;
        // Passive background polls only query remote clipboard revision metadata until an actual
        // send or pull starts, so they must not starve automatic Cloud -> Direct handover.
        bool activeTransfer = !clipboardShared || !automatic || localChanged || paste || afterRemoteCopy;
        if (activeTransfer) clipboardTransferActive = true;
        bool showingProgress = false;
        bool payloadSlot = false;
        try
        {
            // A separate connection makes cancellation safe and keeps input/control polling responsive.
            await using var channel = clipboardShared ? await Remote.Open(SessionConnection, transfer.Token) : null;
            if (channel is not null) remote = channel;
            if (paste) await ClipboardExchange.BeforePaste(() => NativeClipboard.Revision, transfer.Token);
            uint local = NativeClipboard.Revision;
            if (pendingRemoteCopy is { } copy && Stopwatch.GetElapsedTime(copy.At) >= ClipboardFocusGrace)
            {
                pendingRemoteCopy = null;
                ClipboardExchange.Finish(remoteCopyExchange, false);
                remoteCopyExchange = null;
            }
            bool pullOnly = automatic && pendingRemoteCopy is not null;
            // A local copy made after the viewer lost focus or sent Copy takes precedence.
            if (pullOnly && local != (pendingRemoteCopy?.LocalRevision ?? clipboardLocal)) return;
            // A paste sends a new local copy. With no new copy, let the host paste its own clipboard.
            if (paste && local == clipboardLocal) local = NativeClipboard.RenderRevision();
            bool sendForPaste = paste;
            if (paste && local == clipboardLocal && clipboardRemote is not null)
            {
                using var metadata = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token);
                metadata.CancelAfter(TimeSpan.FromSeconds(8));
                var info = await remote.Call(new Request(ClipboardWire.Info), metadata.Token);
                transfer.Token.ThrowIfCancellationRequested();
                if (clipboardSync.PasteAlreadyShared(NativeClipboard.Revision, info.GetProperty("revision").GetUInt32())) return;
            }

            if (explicitAction == "ui-clipboard-send" || sendForPaste ||
                (explicitAction is null && !pullOnly && local != clipboardLocal))
            {
                await BeginProgress();
                // Another session may have published while this transfer waited for capacity.
                transfer.Token.ThrowIfCancellationRequested();
                ClipboardBundle captured;
                try { captured = NativeClipboard.Capture(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
                {
                    if (!paste) clipboardLocal = NativeClipboard.Revision;
                    throw new InvalidOperationException(ex.Message, ex);
                }
                using var bundle = captured;
                if (bundle.Offer.Kind == "none")
                {
                    clipboardLocal = bundle.Offer.Revision;
                    SetClipboardStatus("No supported text, picture, or files on the local clipboard.");
                    return;
                }
                uint sentRevision = await remote.SendClipboard(bundle, transfer.Token);
                transfer.Token.ThrowIfCancellationRequested();
                clipboardRemote = sentRevision;
                clipboardLocal = bundle.Offer.Revision;
                clipboardSync.RecordShared(clipboardLocal, sentRevision);
                clipboardSync.Activity();
                SetClipboardStatus("Local clipboard copied to remote.");
                return;
            }
            if (explicitAction != "ui-clipboard-get")
            {
                using var metadata = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token);
                metadata.CancelAfter(TimeSpan.FromSeconds(8));
                var info = await remote.Call(new Request(ClipboardWire.Info), metadata.Token);
                transfer.Token.ThrowIfCancellationRequested();
                uint revision = info.GetProperty("revision").GetUInt32();
                if (clipboardRemote is null || clipboardRemote == revision)
                {
                    clipboardRemote = revision;
                    if (pendingRemoteCopy is null) clipboardSync.Idle();
                    return;
                }
            }
            // Keep the last successful revision when the clipboard is briefly busy so the next poll retries.
            await BeginProgress();
            using var incoming = await remote.GetClipboard(transfer.Token);
            // Never replace a newer local copy made while a large transfer was in flight.
            if (!CanShareClipboard && !resumable) throw new InvalidOperationException("Clipboard sharing is no longer available.");
            if (screenshotTransfer is not null) return;
            // A local Windows app can briefly hold the clipboard open when switching away from the viewer.
            // Keep the write off the input/UI thread and retry without replacing a newer local copy.
            uint appliedRevision = await Task.Run(() => NativeClipboard.Apply(incoming, local, transfer.Token,
                stillCurrent: () => (!managed || clipboardSync.IsCurrent(generation)) &&
                    (!ClipboardExchange.CopyInProgress || (copyExchange is { } activeCopy && ClipboardExchange.IsCurrent(activeCopy)))));
            transfer.Token.ThrowIfCancellationRequested();
            clipboardLocal = appliedRevision;
            clipboardRemote = incoming.Offer.Revision;
            // Unsupported/empty remote content leaves the local clipboard untouched.
            if (incoming.Offer.Kind == "none") clipboardSync.ForgetShared();
            else clipboardSync.RecordShared(appliedRevision, incoming.Offer.Revision);
            clipboardSync.Activity();
            ClipboardExchange.Finish(copyExchange, true);
            if (ReferenceEquals(remoteCopyExchange, copyExchange))
            { pendingRemoteCopy = null; remoteCopyExchange = null; }
            SetClipboardStatus(incoming.Offer.Kind == "none" ? "Remote clipboard has no supported content." : "Remote clipboard copied locally.");
        }
        catch (InvalidOperationException ex) { SetClipboardStatus(ex.Message); throw; }
        catch (OperationCanceledException) when (transfer.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (!clipboardShared) abortInput?.Invoke(); // An older host uses the input stream; never reuse a partial frame.
            SetClipboardStatus("Clipboard transfer canceled.");
            if (paste && clipboardAutomatic.Checked)
                throw new InvalidOperationException("Clipboard synchronization changed before paste completed. Paste again.");
        }
        catch (Exception ex) when (clipboardShared && ex is IOException or System.Net.Sockets.SocketException or
            System.Security.Authentication.AuthenticationException)
        {
            SetClipboardStatus("Clipboard synchronization will retry: " + ConnectionIssue.Describe(ex).Title);
            if (paste) throw new InvalidOperationException("The clipboard did not reach this computer. Paste again after synchronization succeeds.");
        }
        finally
        {
            clipboardTransferActive = false;
            clipboardTransfer = null;
            if (payloadSlot) clipboardPayloads.Release();
            if (showingProgress) ChangeClipboardProgress(-1);
        }

        async Task BeginProgress()
        {
            clipboardTransferActive = true;
            await clipboardPayloads.WaitAsync(transfer.Token);
            payloadSlot = true;
            transfer.Token.ThrowIfCancellationRequested();
            showingProgress = true;
            ChangeClipboardProgress(1);
        }
    }

    private void ChangeClipboardProgress(int delta)
    {
        clipboardProgressCount += delta;
        long next = clipboardProgressCount == 0 ? 0 : ClipboardTransferStarted != 0
            ? ClipboardTransferStarted : Stopwatch.GetTimestamp();
        if (next == ClipboardTransferStarted) return;
        ClipboardTransferStarted = next;
        SessionIndicatorsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task PrimeClipboardBeforeCopy(Remote remote, CancellationToken ct)
    {
        if (clipboardRemote is not null) return;
        try { await SyncClipboard(remote, ct, new Request("ui-clipboard-prime", Length: clipboardSync.Generation)); }
        catch (InvalidOperationException) { /* Clipboard contention does not prevent the copy shortcut. */ }
    }
}

// Pure state used by the viewer and safe tests; generations invalidate work across an off/on cycle.
internal sealed class ClipboardSyncState
{
    private int generation;
    private int enabled = 1;
    private int idleMilliseconds = 500;
    private (uint Local, uint Remote)? shared;
    internal int Generation => Volatile.Read(ref generation);
    internal TimeSpan PollInterval => TimeSpan.FromMilliseconds(idleMilliseconds);
    internal bool IsCurrent(int captured) => Volatile.Read(ref enabled) != 0 && captured == Generation;
    internal void SetEnabled(bool value)
    {
        Volatile.Write(ref enabled, value ? 1 : 0);
        Interlocked.Increment(ref generation);
        ForgetShared();
        Activity();
    }
    internal void Activity() => idleMilliseconds = 500;
    internal void Idle() => idleMilliseconds = Math.Min(5000, idleMilliseconds * 2);
    internal void ForgetShared() => shared = null;
    internal void RecordShared(uint local, uint remote) => shared = (local, remote);
    internal bool PasteAlreadyShared(uint local, uint remote) => shared is { } pair && local == pair.Local && remote == pair.Remote;
}
