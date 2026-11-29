namespace BetterRemoteDesktop;

public sealed partial class Host
{
    private readonly SemaphoreSlim screenshotSlot = new(1);
    private readonly ScreenshotVideoPriority screenshotVideoPriority = new();

    private async Task ServeScreenshot(Stream stream, Request request, ControlLease.Session session, long generation, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(ClipboardWire.ScreenshotTransferTimeout);
        var ct = deadline.Token;
        if (synthetic || !screenshotSlot.Wait(0))
        {
            await Wire.Write(stream, new Reply(false, synthetic ? "Clipboard disabled on synthetic test host." :
                "Another screenshot is still in progress."), ct);
            return;
        }
        try
        {
            ControlLease.Session? owner;
            lock (inputGate)
            {
                ExpireControl();
                owner = control.Owner;
                if (owner is null || (request.Token is null ? !ReferenceEquals(owner, session) :
                    !Wire.SecretEquals(request.Token, owner.ScreenshotKey))) owner = null;
                if (owner is not null)
                {
                    if (IsAgenticSession(owner) && IsSecureDesktopActive())
                        throw new InvalidOperationException("Automated agent sessions cannot capture Windows sign-in or UAC screens.");
                    viewerRegistry.RecordObservation(owner, "screenshot");
                }
            }
            if (owner is null)
            {
                await Wire.Write(stream, new Reply(false, "This connection does not have control."), ct);
                return;
            }
            using var priority = screenshotVideoPriority.Begin(System.Diagnostics.Stopwatch.GetTimestamp());
            void Check() { ct.ThrowIfCancellationRequested(); ClipboardPermission(owner, generation); }
            ClipboardBundle screenshot;
            try
            {
                Check();
                screenshot = await Task.Run(() => OnCaptureDesktop(() =>
                {
                    NativeClipboard.RequireNormalDesktop();
                    return ClipboardCapture.Grab(request, NativeClipboard.Revision);
                }), ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException or
                ArgumentException or System.Runtime.InteropServices.ExternalException or OperationCanceledException)
            {
                if (!ct.IsCancellationRequested) await Wire.Write(stream, new Reply(false, ex.Message), ct);
                return;
            }
            using (screenshot)
            {
                await DeliverScreenshot(stream, screenshot, ct, Check, () => Task.Run(() => OnCaptureDesktop(() =>
                {
                    Check();
                    // Clipboard writes can call the old clipboard owner. Keep that work off the input thread.
                    return NativeClipboard.Apply(screenshot, screenshot.Offer.Revision, ct, allowScreenshotJpeg: request.ScreenshotJpeg);
                }), ct), closeAfterDelivery: request.Token is not null);
            }
        }
        finally { screenshotSlot.Release(); }
    }

    internal static async Task DeliverScreenshot(Stream stream, ClipboardBundle screenshot, CancellationToken ct,
        Action check, Func<Task> copyToHost, bool closeAfterDelivery = false)
    {
        check();
        await Wire.Write(stream, new Reply(true, Data: screenshot.Offer), ct);
        await ClipboardWire.Send(stream, screenshot, ct, check);
        // The viewer already has the screenshot even if the host's clipboard is busy or changed during capture.
        try { await copyToHost(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or
            System.Runtime.InteropServices.ExternalException or OperationCanceledException) { }
        if (closeAfterDelivery)
        {
            // Wait for the viewer to finish reading and close its dedicated connection.
            // Closing from the host can abort the relay before it forwards the last bytes.
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
            drain.CancelAfter(TimeSpan.FromSeconds(15));
            try { _ = await stream.ReadAsync(new byte[1], drain.Token); }
            catch (OperationCanceledException) when (drain.IsCancellationRequested) { }
        }
    }

    private T OnCaptureDesktop<T>(Func<T> action)
    {
        using var captureDesktop = consoleDesktop is null ? null : new ConsoleDesktop();
        if (captureDesktop is null) return action();
        return captureDesktop.Invoke(() =>
        {
            if (!string.Equals(captureDesktop.Attach(), "Default", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Clipboard sharing pauses on Windows sign-in and UAC screens.");
            return action();
        });
    }
}
