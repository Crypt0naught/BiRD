using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    internal static int TestNativeFocus(string output)
    {
        Directory.CreateDirectory(output);
        var checks = new List<string>();
        int result = 1;
        using var parent = new Form { Text = "BiRD FWZ validation", StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(80, 100, 680, 440), BackColor = Color.DarkSlateBlue };
        parent.Controls.Add(new Label { Text = "FWZ native test — parent window", ForeColor = Color.White,
            Font = new Font("Segoe UI", 22), AutoSize = true, Location = new Point(25, 65) });
        parent.Shown += async (_, _) =>
        {
            try
            {
                ShowWindow(GetConsoleWindow(), 0);
                parent.Activate();
                var host = new Host("", System.Net.IPAddress.Loopback, false, false, false);
                host.encoders = await VideoCodecSupport.Encoders;
                host.focus.Enabled = true;
                using var shared = new SharedFocusStream(host, new Request(VideoStream.Operation, Width: 960, VideoBitrate: 900_000), 0);
                var first = shared.Join();
                using var firstDecoder = new FocusVideoSelfTest.Decoder();
                using var secondDecoder = new FocusVideoSelfTest.Decoder();
                long cursor = first.Cursor, sequence = 0;
                var second = shared.Join();
                await Check("parent", () => ClipboardCapture.FocusedWindow().Bounds, screenshot: true);
                await Check("parent-settled", () => ClipboardCapture.FocusedWindow().Bounds, bitrate: 900_000);
                using var screenshotPriority = host.screenshotVideoPriority.Begin(Stopwatch.GetTimestamp());
                await Check("screenshot-priority", () => ClipboardCapture.FocusedWindow().Bounds, bitrate: 350_000);
                foreach (var operation in new[] { ClipboardWire.Screen, ClipboardWire.Window })
                {
                    using var screenshot = ClipboardCapture.Grab(new Request(operation, ScreenshotJpeg: true), 0);
                    var original = ((MemoryStream)screenshot.Streams[0]).ToArray();
                    using var wire = new MemoryStream();
                    await ClipboardWire.Send(wire, screenshot, default);
                    wire.Position = 0;
                    using var received = await ClipboardWire.Receive(wire, screenshot.Offer, default);
                    if (!((MemoryStream)received.Streams[0]).ToArray().SequenceEqual(original))
                        throw new Exception("Screenshot priority changed capture bytes.");
                    using var image = Image.FromStream(received.Streams[0]);
                    var expected = operation == ClipboardWire.Screen ? DisplayLayout.AllBounds(DisplayLayout.Read()) :
                        Rectangle.Intersect(ClipboardCapture.FocusedWindow().Bounds, DisplayLayout.AllBounds(DisplayLayout.Read()));
                    if (image.Size != expected.Size) throw new Exception("Screenshot priority reduced capture resolution.");
                    checks.Add(operation + ": original-resolution screenshot bytes preserved while video yields");
                }
                screenshotPriority.Dispose();
                await Check("screenshot-complete", () => ClipboardCapture.FocusedWindow().Bounds, bitrate: 900_000);
                using (var dialog = new Form { Text = "FWZ modal dialog", StartPosition = FormStartPosition.Manual,
                    Bounds = new Rectangle(240, 210, 360, 220), BackColor = Color.Teal, ShowInTaskbar = false })
                {
                    dialog.Controls.Add(new Label { Text = "Dialog in focus", ForeColor = Color.White,
                        Font = new Font("Segoe UI", 20), AutoSize = true, Location = new Point(20, 50) });
                    Exception? dialogFailure = null;
                    dialog.Shown += async (_, _) =>
                    {
                        try { await Check("dialog", () => ClipboardCapture.FocusedWindow().Bounds, bitrate: 1_800_000, screenshot: true); }
                        catch (Exception ex) { dialogFailure = ex; }
                        finally { dialog.Close(); }
                    };
                    dialog.ShowDialog(parent);
                    if (dialogFailure is not null) throw dialogFailure;
                }
                parent.Activate();
                await Check("dialog-closed-parent", () => ClipboardCapture.FocusedWindow().Bounds, bitrate: 1_800_000, screenshot: true);
                await Check("parent-before-same-size-switch", () => ClipboardCapture.FocusedWindow().Bounds, bitrate: 900_000);
                using (var sameSize = new Form { Text = "FWZ same-size target", StartPosition = FormStartPosition.Manual,
                    Bounds = parent.Bounds, BackColor = Color.DarkOliveGreen })
                {
                    sameSize.Show(); sameSize.Activate();
                    await Check("same-size-new-window", () => ClipboardCapture.FocusedWindow().Bounds, bitrate: 1_800_000, screenshot: true);
                    sameSize.Close(); parent.Activate();
                }
                parent.Bounds = new Rectangle(130, 75, 760, 510);
                await Check("moved-resized-parent", () => ClipboardCapture.FocusedWindow().Bounds);
                parent.Hide();
                SetForegroundWindow(GetShellWindow());
                await Check("desktop-fallback", () => DisplayLayout.AllBounds(DisplayLayout.Read()));
                if (!host.focus.Enabled) throw new Exception("Desktop fallback disabled FWZ.");
                parent.Show(); parent.Activate();
                // Windows can reject Activate after this process gives the foreground
                // to the shell. Restore focus with actual input to our own visible form.
                parent.TopMost = true;
                try
                {
                    await Task.Delay(220);
                    var point = parent.PointToScreen(new Point(30, 30));
                    if (WindowFromPoint(point) != parent.Handle)
                        throw new Exception("The test window is covered; cannot safely restore focus.");
                    Desktop.Click(point.X, point.Y, "left");
                }
                finally { parent.TopMost = false; }
                await Check("next-active-window", () => ClipboardCapture.FocusedWindow().Bounds, bitrate: 1_800_000, screenshot: true);
                host.focus.Enabled = false;
                await Check("explicit-off", () => Desktop.Bounds, focused: false);
                result = 0;

                async Task Check(string name, Func<Rectangle> expected, bool focused = true, int? bitrate = null, bool screenshot = false)
                {
                    await Task.Delay(220);
                    var bounds = expected();
                    if (focused) bounds = FocusVideo.AlignCapture(bounds, DisplayLayout.AllBounds(DisplayLayout.Read()),
                        VideoFormat.DetailWidth, VideoFormat.DetailHeight);
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    while (true)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        if (shared.Next(cursor) is { } packet)
                        {
                            var mirror = shared.Next(cursor);
                            if (!ReferenceEquals(packet, mirror)) throw new Exception("Subscribers did not share the encoded frame.");
                            packet.Format.Validate();
                            var decoded = firstDecoder.Decode(packet.Format, packet.Data, ++sequence);
                            secondDecoder.Decode(packet.Format, packet.Data, sequence);
                            cursor = packet.Format.FrameId;
                            if (packet.Format.SourceBounds == bounds && packet.Format.Focused == focused &&
                                (bitrate is null || packet.Bitrate == bitrate) && (!screenshot || packet.ScreenshotKeyframe))
                            {

                                // Inspect the received video, including codec artifacts, rather than a fresh source capture.
                                using var image = new Bitmap(packet.Format.Width, packet.Format.Height);
                                VideoPixels.RenderNv12(decoded, image);
                                image.Save(Path.Combine(output, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                                checks.Add(name + ": shared encoded view " + bounds + ", target bitrate " + packet.Bitrate +
                                    ", screenshot-sourced keyframe " + packet.ScreenshotKeyframe);
                                return;
                            }
                        }
                        await Task.Delay(30);
                    }
                }
            }
            catch (Exception ex) { checks.Add("FAILED: " + ex); }
            finally
            {
                File.WriteAllText(Path.Combine(output, "native-result.json"), JsonSerializer.Serialize(new { passed = result == 0, checks }, Wire.Json));
                parent.Close();
            }
        };
        Application.Run(parent);
        return result;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
}
