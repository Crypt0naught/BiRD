using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace BetterRemoteDesktop;

public static class ClipboardSelfTest
{
    public static async Task VerifyRelayScreenshot(Stream host, Stream viewer, CancellationToken ct)
    {
        using var bitmap = new Bitmap(256, 256, PixelFormat.Format24bppRgb);
        var locked = bitmap.LockBits(new Rectangle(0, 0, 256, 256), ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try
        {
            var noise = new byte[locked.Stride * 256];
            new Random(1).NextBytes(noise);
            Marshal.Copy(noise, 0, locked.Scan0, noise.Length);
        }
        finally { bitmap.UnlockBits(locked); }
        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        byte[] expected = png.ToArray();
        using (var compressed = ClipboardCapture.Encode(bitmap, 1, jpeg: true))
        using (var decoded = Image.FromStream(compressed.Streams[0]))
            if (compressed.Offer.Parts[0].Name != ClipboardCapture.JpegPart ||
                compressed.Offer.Parts[0].Length >= expected.Length / 2 || decoded.Size != bitmap.Size)
                throw new InvalidDataException("Screenshot JPEG did not reduce transfer size at the original resolution.");
        using var source = NativeClipboard.Bytes(1, "image", expected);
        Task delivery = Host.DeliverScreenshot(host, source, ct, () => { }, () => Task.CompletedTask, closeAfterDelivery: true);
        try
        {
            var reply = await Wire.Read<System.Text.Json.JsonElement>(viewer, 65536, ct);
            if (!reply.GetProperty("ok").GetBoolean()) throw new InvalidDataException("The screenshot offer failed.");
            using var received = await ClipboardWire.Receive(viewer, source.Offer, ct);
            if (delivery.IsCompleted || expected.Length <= 65536 ||
                !((MemoryStream)received.Streams[0]).ToArray().SequenceEqual(expected))
                throw new InvalidDataException("The dedicated screenshot tunnel closed before the viewer finished reading.");
        }
        finally
        {
            await viewer.DisposeAsync();
            try { await delivery; }
            catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException) { }
        }
        Console.WriteLine("PASS the relay delivers a complete PNG before the dedicated screenshot channel closes");
    }

    internal static async Task Run(bool native = false)
    {
        int passed = 0;
        void Check(bool condition, string message) { if (!condition) throw new Exception("Clipboard self-test: " + message); passed++; }
        void Reject(Action action) { try { action(); } catch (Exception ex) when (ex is ArgumentException or InvalidDataException) { passed++; return; } throw new Exception("Clipboard validation accepted invalid input."); }
        var sharing = new ClipboardSyncState();
        int queued = sharing.Generation;
        Check(sharing.IsCurrent(queued), "new connections share by default");
        sharing.SetEnabled(false);
        Check(!sharing.IsCurrent(queued) && !sharing.IsCurrent(sharing.Generation), "disabled connections reject pending and newly queued automatic work");
        sharing.SetEnabled(true);
        Check(!sharing.IsCurrent(queued) && sharing.IsCurrent(sharing.Generation), "re-enabling cannot revive an old prime, paste, or remote copy continuation");
        for (int i = 0; i < 10; i++) sharing.Idle();
        Check(sharing.PollInterval == TimeSpan.FromSeconds(5), "idle polling is capped at five seconds");
        sharing.Activity();
        Check(sharing.PollInterval == TimeSpan.FromMilliseconds(500), "copy and paste restore responsive polling");
        Check(!sharing.PasteAlreadyShared(11, 29), "metadata priming alone cannot skip the first paste");
        sharing.RecordShared(11, 29);
        Check(sharing.PasteAlreadyShared(11, 29) && !sharing.PasteAlreadyShared(12, 29) &&
            !sharing.PasteAlreadyShared(11, 30), "paste skips payload only when both clipboards still match their acknowledged shared revisions");
        sharing.SetEnabled(false); sharing.SetEnabled(true);
        Check(!sharing.PasteAlreadyShared(11, 29), "off/on invalidates acknowledged content even if revision numbers are unchanged");
        sharing.RecordShared(11, 29); sharing.ForgetShared();
        Check(!sharing.PasteAlreadyShared(11, 29), "reconnection requires a fresh content acknowledgement");
        var abandonedCopy = ClipboardExchange.Begin(17);
        Task waitingPaste = ClipboardExchange.BeforePaste(() => 17, default);
        Check(!waitingPaste.IsCompleted, "paste waits for an active remote copy");
        ClipboardExchange.Abandon(abandonedCopy);
        await waitingPaste.WaitAsync(TimeSpan.FromSeconds(1));
        Check(!ClipboardExchange.CopyInProgress, "disabling a copying source releases other sessions' polls and queued paste");
        var oldCopy = ClipboardExchange.Begin(18);
        var newerCopy = ClipboardExchange.Begin(19);
        ClipboardExchange.Abandon(oldCopy);
        Check(ClipboardExchange.IsCurrent(newerCopy) && ClipboardExchange.CopyInProgress, "disabling an old source cannot clear another session's new copy");
        ClipboardExchange.Abandon(newerCopy);
        await VerifyCacheReservations(Check);
        Reject(() => new ClipboardOffer(1, "files", [new("../escape", 1)]).Validate());
        Reject(() => new ClipboardOffer(1, "files", [new("A.txt", 1), new("a.txt", 1)]).Validate());
        Reject(() => new ClipboardOffer(1, "text", [new("text.txt", 4 * 1024 * 1024 + 1)]).Validate());
        Reject(() => new ClipboardOffer(1, "files", [new("a", FileTransfer.MaximumLength), new("b", 1)]).Validate());
        new ClipboardOffer(1, "files", [new("large.bin", 2L * 1024 * 1024 * 1024)]).Validate();
        Check(FileTransfer.MaximumLength == 2L * 1024 * 1024 * 1024, "2 GiB file limit uses 64-bit lengths");
        Reject(() => new ClipboardOffer(1, "files", [new("large.bin", 2L * 1024 * 1024 * 1024 + 1)]).Validate());
        Reject(() => NativeClipboard.ValidatePng(new byte[24]));
        byte[] text = Encoding.UTF8.GetBytes("Shared clipboard — 日本語 😀\r\nsecond line");
        using (var source = NativeClipboard.Bytes(17, "text", text))
        using (var wire = new MemoryStream())
        {
            await ClipboardWire.Send(wire, source, default); wire.Position = 0;
            using var received = await ClipboardWire.Receive(wire, source.Offer, default);
            Check(((MemoryStream)received.Streams[0]).ToArray().SequenceEqual(text), "Unicode transfer roundtrip");
        }
        try
        {
            using var truncated = new MemoryStream([1, 2]);
            using var ignored = await ClipboardWire.Receive(truncated, new(1, "text", [new("text.txt", 3)]), default);
            throw new Exception("Truncated clipboard accepted.");
        }
        catch (EndOfStreamException) { passed++; }
        using (var bitmap = new Bitmap(12, 9))
        using (var encoded = new MemoryStream())
        {
            bitmap.SetPixel(1, 1, Color.Coral); bitmap.Save(encoded, ImageFormat.Png);
            NativeClipboard.ValidatePng(encoded.ToArray());
            using var source = NativeClipboard.Bytes(1, "image", encoded.ToArray());
            using var wire = new MemoryStream();
            await ClipboardWire.Send(wire, source, default); wire.Position = 0;
            using var copy = await ClipboardWire.Receive(wire, source.Offer, default);
            Check(((MemoryStream)copy.Streams[0]).ToArray().SequenceEqual(encoded.ToArray()), "image transfer preserves PNG bytes");
            using var screenshotWire = new MemoryStream();
            source.Streams[0].Position = 0;
            await Host.DeliverScreenshot(screenshotWire, source, default, () => { }, () =>
                throw new InvalidOperationException("The host clipboard is busy."));
            screenshotWire.Position = 0;
            var reply = await Wire.Read<System.Text.Json.JsonElement>(screenshotWire, 65536, default);
            Check(reply.GetProperty("ok").GetBoolean(), "host clipboard contention does not reject a captured screenshot");
            using var screenshot = await ClipboardWire.Receive(screenshotWire, source.Offer, default);
            Check(((MemoryStream)screenshot.Streams[0]).ToArray().SequenceEqual(encoded.ToArray()),
                "the viewer receives the original PNG when the host clipboard is busy");
            using var dedicated = new ScreenshotDrainStream();
            source.Streams[0].Position = 0;
            var delivery = Host.DeliverScreenshot(dedicated, source, default, () => { }, () => Task.CompletedTask, closeAfterDelivery: true);
            await dedicated.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Check(!delivery.IsCompleted, "the host keeps the dedicated screenshot channel open for the viewer");
            using var forwarded = new MemoryStream(dedicated.ToArray());
            await Wire.Read<System.Text.Json.JsonElement>(forwarded, 65536, default);
            using var received = await ClipboardWire.Receive(forwarded, source.Offer, default);
            Check(((MemoryStream)received.Streams[0]).ToArray().SequenceEqual(encoded.ToArray()), "the relay can drain the complete screenshot before the host closes");
            dedicated.Closed.SetResult(0);
            await delivery;
            using var jpeg = new MemoryStream();
            bitmap.Save(jpeg, ImageFormat.Jpeg);
            using var fallback = ClipboardCapture.FromJpeg(new Frame(Convert.ToBase64String(jpeg.ToArray()), 12, 9, 12, 9, 0, 0, 0, 1));
            NativeClipboard.ValidatePng(((MemoryStream)fallback.Streams[0]).ToArray());
            using var fallbackImage = Image.FromStream(fallback.Streams[0]);
            Check(fallback.Offer.Kind == "image" && fallbackImage.Size == bitmap.Size, "legacy focused capture becomes a clipboard PNG");
        }
        void PaintMonitor(Graphics graphics, Rectangle source, Point offset) => graphics.FillRectangle(
            source.X < 0 ? Brushes.CornflowerBlue : Brushes.Coral, new Rectangle(offset, source.Size));
        using (var screen = ClipboardCapture.Compose(DisplayLayout.TestPattern, null, PaintMonitor))
            Check(screen.Size == new Size(2080, 840) && screen.GetPixel(0, 0).ToArgb() == Color.CornflowerBlue.ToArgb() &&
                screen.GetPixel(800, 0).ToArgb() == Color.Black.ToArgb() && screen.GetPixel(800, 120).ToArgb() == Color.Coral.ToArgb(),
                "Print Screen preserves all monitor positions, including negative origins and gaps");
        using (var window = ClipboardCapture.Compose(DisplayLayout.TestPattern, new Rectangle(-100, -50, 200, 100), PaintMonitor))
            Check(window.Size == new Size(200, 100) && window.GetPixel(99, 50).ToArgb() == Color.CornflowerBlue.ToArgb() &&
                window.GetPixel(100, 49).ToArgb() == Color.Black.ToArgb() && window.GetPixel(100, 50).ToArgb() == Color.Coral.ToArgb(),
                "focused-window capture crops to the window across monitors");
        string? cachePath;
        using (var wire = new MemoryStream(new byte[] { 1, 2, 3, 4, 5 }))
        using (var files = await ClipboardWire.Receive(wire, new(1, "files", [new("a.txt", 2), new("b.bin", 3)]), default))
        {
            cachePath = files.DirectoryPath;
            Check(File.ReadAllBytes(files.FilePaths[0]).SequenceEqual(new byte[] { 1, 2 }) &&
                File.ReadAllBytes(files.FilePaths[1]).SequenceEqual(new byte[] { 3, 4, 5 }), "multi-file staging preserves bytes and names");
            Check(files.FilePaths.All(p => Path.GetFullPath(p).StartsWith(Path.GetFullPath(cachePath!) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)), "received files remain inside staging directory");
        }
        Check(!Directory.Exists(cachePath), "unpublished files cleaned up");
        if (!native)
        {
            Console.WriteLine($"Clipboard transfer tests passed: {passed}. Native clipboard checks require clipboardselftest --native and permission to create a separate window station.");
            return;
        }
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            IntPtr originalStation = GetProcessWindowStation(), originalDesktop = GetThreadDesktop(GetCurrentThreadId());
            IntPtr station = IntPtr.Zero, desktop = IntPtr.Zero;
            string phase = "create window station";
            try
            {
                // A separate window station has its own clipboard: never save, replace,
                // or inspect the user's real clipboard to perform these checks.
                station = CreateWindowStation("BRD-Clipboard-Test-" + Guid.NewGuid().ToString("N"), 0, 0x37f, IntPtr.Zero);
                if (station == IntPtr.Zero || !SetProcessWindowStation(station)) throw new System.ComponentModel.Win32Exception();
                phase = "create desktop";
                desktop = CreateDesktop("Default", null, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
                if (desktop == IntPtr.Zero || !SetThreadDesktop(desktop)) throw new System.ComponentModel.Win32Exception();
                phase = "native text";
                using (var bundle = NativeClipboard.Bytes(0, "text", text))
                {
                    uint published = NativeClipboard.ApplyOnCurrentDesktop(bundle);
                    Check(published == NativeClipboard.Revision, "published revision remains current after the clipboard owner closes");
                    Check(NativeClipboard.ApplyOnCurrentDesktop(bundle) == published && NativeClipboard.Revision == published,
                        "echoing identical text does not create a new clipboard revision");
                }
                using (var copy = NativeClipboard.CaptureOnCurrentDesktop())
                    Check(copy.Offer.Kind == "text" && ((MemoryStream)copy.Streams[0]).ToArray().SequenceEqual(text), "native Unicode clipboard roundtrip");
                phase = "delayed native text";
                const string delayedText = "wss://relay.example.test/relay";
                uint beforeCopy = NativeClipboard.Revision;
                Clipboard.SetDataObject(delayedText, copy: false);
                uint reported = NativeClipboard.RenderRevisionOnCurrentDesktop();
                Check(reported != beforeCopy, "poll detects a delayed link copy before fetching the clipboard");
                using (var copy = NativeClipboard.CaptureOnCurrentDesktop())
                    Check(copy.Offer.Kind == "text" && copy.Offer.Revision == reported &&
                        Encoding.UTF8.GetString(((MemoryStream)copy.Streams[0]).ToArray()) == delayedText,
                        "delayed text capture records the rendered revision");
                phase = "Nest copy button";
                Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, "Fixture handoff"), copy: true, retryTimes: 10, retryDelay: 60);
                using (var copy = NativeClipboard.CaptureOnCurrentDesktop())
                    Check(copy.Offer.Kind == "text" &&
                        Encoding.UTF8.GetString(((MemoryStream)copy.Streams[0]).ToArray()) == "Fixture handoff",
                        "Nest copy button writes Unicode text that BiRD can capture");
                uint stale = NativeClipboard.Revision;
                using (var newer = NativeClipboard.Bytes(0, "text", Encoding.UTF8.GetBytes("new copy"))) NativeClipboard.ApplyOnCurrentDesktop(newer);
                try
                {
                    using var old = NativeClipboard.Bytes(0, "text", text);
                    NativeClipboard.ApplyOnCurrentDesktop(old, stale); throw new Exception("Newer clipboard overwritten.");
                }
                catch (InvalidOperationException) { passed++; }
                using (var copy = NativeClipboard.CaptureOnCurrentDesktop())
                    Check(Encoding.UTF8.GetString(((MemoryStream)copy.Streams[0]).ToArray()) == "new copy", "conflict leaves clipboard unchanged");
                phase = "native image";
                using var image = new Bitmap(8, 7); image.SetPixel(3, 2, Color.FromArgb(127, 31, 73, 151));
                using var png = new MemoryStream(); image.Save(png, ImageFormat.Png);
                using (var bundle = NativeClipboard.Bytes(0, "image", png.ToArray()))
                {
                    uint published = NativeClipboard.ApplyOnCurrentDesktop(bundle);
                    Check(published == NativeClipboard.Revision, "image publication returns the final Windows revision");
                    for (int tab = 0; tab < 3; tab++)
                    {
                        using var echo = NativeClipboard.CaptureOnCurrentDesktop();
                        Check(NativeClipboard.ApplyOnCurrentDesktop(echo) == published && NativeClipboard.Revision == published,
                            "image echoed by multiple viewer tabs stays one clipboard publication");
                    }
                }
                using (var copy = NativeClipboard.CaptureOnCurrentDesktop())
                {
                    Check(copy.Offer.Kind == "image" && ((MemoryStream)copy.Streams[0]).ToArray().SequenceEqual(png.ToArray()), "native PNG clipboard preserves bytes and alpha");
                }
                phase = "file staging";
                var files = new ClipboardOffer(0, "files", [new("first.txt", 3), new("second.bin", 4)]);
                using var bytes = new MemoryStream(new byte[] {1, 2, 3, 4, 5, 6, 7});
                using var staged = ClipboardWire.Receive(bytes, files, default).GetAwaiter().GetResult();
                try
                {
                    phase = "delayed native file copy";
                    var paths = new System.Collections.Specialized.StringCollection();
                    paths.AddRange(staged.FilePaths);
                    var delayedFiles = new DataObject();
                    delayedFiles.SetFileDropList(paths);
                    uint beforeFiles = NativeClipboard.Revision;
                    Clipboard.SetDataObject(delayedFiles, copy: false);
                    uint fileRevision = NativeClipboard.RenderRevisionOnCurrentDesktop();
                    using (var delayed = NativeClipboard.CaptureOnCurrentDesktop())
                        Check(fileRevision != beforeFiles && delayed.Offer.Revision == fileRevision && delayed.Offer.Kind == "files",
                            "paste detects delayed Windows file clipboard data before forwarding the shortcut");
                    phase = "file staging";
                    uint published = NativeClipboard.ApplyOnCurrentDesktop(staged);
                    Check(published == NativeClipboard.Revision, "file publication returns the final Windows revision");
                    for (int tab = 0; tab < 3; tab++)
                    {
                        using var echo = NativeClipboard.CaptureOnCurrentDesktop();
                        using var echoWire = new MemoryStream();
                        ClipboardWire.Send(echoWire, echo, default).GetAwaiter().GetResult();
                        echoWire.Position = 0;
                        using var receivedEcho = ClipboardWire.Receive(echoWire, echo.Offer, default).GetAwaiter().GetResult();
                        Check(NativeClipboard.ApplyOnCurrentDesktop(receivedEcho) == published && NativeClipboard.Revision == published,
                            "file echoed by multiple tabs leaves the published drop list unchanged");
                    }
                    using var copy = NativeClipboard.CaptureOnCurrentDesktop();
                    Check(copy.Offer.Kind == "files" && copy.Offer.Parts.Length == 2, "native multi-file drop list");
                    Check(copy.Streams[0].ReadByte() == 1 && copy.Streams[1].ReadByte() == 4, "file clipboard contains received file bytes");
                }
                finally
                {
                    // No real application references this isolated clipboard.
                    staged.Published = false;
                }
                finished.SetResult();
            }
            catch (Exception ex) { finished.SetException(new Exception("Clipboard test " + phase + ": " + ex.Message, ex)); }
            finally
            {
                SetThreadDesktop(originalDesktop); SetProcessWindowStation(originalStation);
                if (desktop != IntPtr.Zero) CloseDesktop(desktop);
                if (station != IntPtr.Zero) CloseWindowStation(station);
            }
        }) { IsBackground = true, Name = "BRD isolated clipboard tests" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); await finished.Task; thread.Join();
        Console.WriteLine($"Clipboard self-tests passed: {passed} (isolated clipboard; no user clipboard access).");
    }

    private static async Task VerifyCacheReservations(Action<bool, string> check)
    {
        string parent = Path.Combine(Path.GetTempPath(), "brd-clipboard-budget-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(parent, "ClipboardCache");
        try
        {
            var attempts = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() =>
            {
                try { return ClipboardDisk.NewDirectoryAtRoot(root, 60, capacity: 200); }
                catch (IOException) { return null; }
            })));
            var reservations = attempts.OfType<string>().ToArray();
            check(reservations.Length == 3, "ten concurrent receivers cannot over-reserve the cache before writing bytes");
            File.WriteAllBytes(Path.Combine(reservations[0], "completed.bin"), new byte[60]);
            string remaining = ClipboardDisk.NewDirectoryAtRoot(root, 20, capacity: 200);
            check(Directory.Exists(remaining), "written bytes and their reservation are counted once");
            ClipboardDisk.DeleteFlatDirectory(reservations[1]);
            string replacement = ClipboardDisk.NewDirectoryAtRoot(root, 60, capacity: 200);
            check(Directory.Exists(replacement), "canceling a transfer releases its reserved capacity");
            using var locked = new FileStream(Path.Combine(root, ".capacity.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            bool refused = false;
            try { ClipboardDisk.NewDirectoryAtRoot(root, 0, capacity: 200); }
            catch (IOException) { refused = true; }
            check(refused, "cache reservation cannot bypass another process's exclusive capacity lock");
        }
        finally
        {
            // Only delete the unique test tree created above, never the user's clipboard cache.
            if (Directory.Exists(root))
            {
                foreach (string path in Directory.GetDirectories(root, "clip-*")) ClipboardDisk.DeleteFlatDirectory(path);
                foreach (string file in Directory.GetFiles(root)) File.Delete(file);
                Directory.Delete(root);
            }
            if (Directory.Exists(parent)) Directory.Delete(parent);
        }
    }

    private sealed class ScreenshotDrainStream : MemoryStream
    {
        internal readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<int> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Waiting.TrySetResult();
            return new(Closed.Task.WaitAsync(cancellationToken));
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowStation(string name, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessWindowStation(IntPtr station);
    [DllImport("user32.dll")] private static extern bool CloseWindowStation(IntPtr station);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateDesktop(string name, string? device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
