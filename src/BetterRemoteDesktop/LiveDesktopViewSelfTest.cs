using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    internal static async Task TestLiveDesktopFrames()
    {
        var host = new Host("", IPAddress.Loopback, true, false, false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var shared = new SharedFocusStream(host, new Request(VideoStream.Operation, Width: 640), 0);
        var joined = shared.Join(observation: true);
        long cursor = joined.Cursor;
        var first = await NextKeyframe();
        var next = await NextKeyframe();
        if (next.Format.FrameId <= first.Format.FrameId || shared.FrozenDesktopFrame(cursor) is not { Replayed: true })
            throw new InvalidOperationException("The observer did not receive fresh keyframes separately from desktop replays.");
        Console.WriteLine("PASS shared video produces fresh independently decodable frames while a live observer is attached");
        using var decoder = new FocusVideoSelfTest.Decoder();
        var preview = new LiveDesktopView.Observation(new(decoder.Decode(next.Format, next.Data, 1),
            next.Format.FrameId, next.Bitrate, next.Data.Length, next.Timestamp), next.Format, DateTimeOffset.UtcNow);
        using var previewStream = new MemoryStream(preview.Jpeg(320, quality: 55));
        using var image = Image.FromStream(previewStream);
        if (image.Width != 320 || image.Height >= next.Format.Height)
            throw new InvalidOperationException("The keyframe preview did not respect the requested width.");
        Console.WriteLine("PASS keyframe previews honor the lower polling resolution");

        var snapshot = host.CaptureLiveDesktopSnapshot(new(Guid.NewGuid(), 3840, true, 0));
        using var wire = new MemoryStream();
        await Wire.Write(wire, next.Format with { LiveSnapshotId = snapshot.Id }, timeout.Token);
        await Wire.Write(wire, snapshot, timeout.Token);
        wire.Position = 0;
        var marker = await Wire.Read<VideoFormat>(wire, 65536, timeout.Token);
        var received = await Wire.Read<LiveDesktopSnapshot>(wire, Wire.MaxReply, timeout.Token);
        if (received.Id != marker.LiveSnapshotId || received.Frame is not { Width: 1280 } jpeg ||
            Convert.FromBase64String(jpeg.Jpeg) is not [0xff, 0xd8, .., 0xff, 0xd9])
            throw new InvalidOperationException("The high-resolution snapshot did not survive video framing.");
        Console.WriteLine("PASS the snapshot marker and native-width JPEG round-trip through video framing");

        async Task<FocusPacket> NextKeyframe()
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (shared.Next(cursor) is { } packet)
                {
                    cursor = packet.Format.FrameId;
                    if (packet.RandomAccess && !packet.Replayed) return packet;
                }
                await Task.Delay(10, timeout.Token);
            }
        }
    }

    internal static async Task TestLiveDesktopView(bool native)
    {
        await TextFocusPreviewSelfTest.Run();
        static void Check(bool passed, string message)
        {
            if (!passed) throw new InvalidOperationException(message);
            Console.WriteLine("PASS " + message);
        }

        string root = Path.Combine(Path.GetTempPath(), "brd-live-view-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(native ? 70 : 45));
        var ct = timeout.Token;
        if (native) WindowsHostService.RequireAdministrator();
        await using var desktop = native ? await NativeLiveViewFixture.Open(ct) : null;
        Task? running = null;
        try
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            var identity = Identity.Create(root, port);
            string pairing = Path.Combine(root, "connection.json");
            var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            File.WriteAllText(pairing, JsonSerializer.Serialize(connection, Wire.Json));
            running = new Host(root, IPAddress.Loopback, !native, false, false)
            { DesktopTestSource = native ? null : () => "Default" }.Run(stop.Token);
            await using var human = await Remote.Open(connection, ct);
            await human.Call(new Request(ViewerRegistry.Register, Text: "Fixture human"), ct);
            await human.Call(new Request(ControlLease.Claim), ct);
            string controller = (await ReadPresence()).Controller!.Id;

            using var mcp = Start("mcp", "--connection", pairing);
            int requestId = 0;
            async Task<JsonElement> Rpc(string method, object args, bool expectToolError = false)
            {
                int id = ++requestId;
                await mcp.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = args }, Wire.Json));
                await mcp.StandardInput.FlushAsync(ct);
                string line = await mcp.StandardOutput.ReadLineAsync(ct) ?? throw new IOException("MCP stopped responding.");
                using var doc = JsonDocument.Parse(line);
                var reply = doc.RootElement;
                if (!reply.TryGetProperty("result", out var result) ||
                    (result.TryGetProperty("isError", out var error) && error.GetBoolean()) != expectToolError)
                    throw new IOException($"MCP request {id} failed: {line}");
                return result.Clone();
            }
            Task<JsonElement> Tool(string name, object arguments) => Rpc("tools/call", new { name, arguments });
            await Rpc("initialize", new { });
            var tools = await Rpc("tools/list", new { });
            Check(tools.GetProperty("tools").EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == "bird_live_view"),
                "MCP advertises live desktop viewing");
            var connected = await Tool("bird_connect", new { thread = Guid.NewGuid(), title = "Loopback fixture" });
            using var observer = JsonDocument.Parse(connected.GetProperty("content")[0].GetProperty("text").GetString()!);
            string handle = observer.RootElement.GetProperty("handle").GetString()!;
            string sessionId = observer.RootElement.GetProperty("sessionId").GetString()!;
            Check(Guid.TryParseExact(sessionId, "N", out _) && sessionId != handle,
                "MCP exposes the host session ID separately from its local handle");
            var first = await Tool("bird_live_view", new { handle, op = "start" });
            var firstSequence = ReadFrame(first, 960, requireWidth: !native);
            var firstImage = Metadata(first).GetProperty("imageId").GetGuid();
            if (desktop is not null)
            {
                Check(ShowsMarker(first, desktop.Marker, blue: false), "the first preview shows the real Windows fixture before its state changes");
                await desktop.ShowExpected(ct);
            }
            var next = await Tool("bird_live_view", new { handle, op = "frame", width = 320, afterSequence = firstSequence });
            if (desktop is not null)
            {
                long after = firstSequence;
                for (int attempt = 0; attempt < 5 && !ShowsMarker(next, desktop.Marker, blue: true); attempt++)
                {
                    if (next.GetProperty("content").GetArrayLength() > 1) after = ReadFrame(next, maxWidth: 320);
                    next = await Tool("bird_live_view", new { handle, op = "frame", width = 320, afterSequence = after });
                }
                Check(ShowsMarker(next, desktop.Marker, blue: true), "compact polling found the expected state on the real Windows desktop");
            }
            var nextSequence = ReadFrame(next, maxWidth: 320);
            int previewBytes = next.GetProperty("content")[1].GetProperty("data").GetBytesFromBase64().Length;
            Check(nextSequence > firstSequence, "MCP waits for a fresh keyframe on the existing video stream");
            foreach (string op in new[] { "snapshot", "fullscreen" })
            {
                var result = await Tool("bird_live_view", new { handle, op });
                var capture = result.GetProperty("content");
                using var metadata = JsonDocument.Parse(capture[0].GetProperty("text").GetString()!);
                int width = metadata.RootElement.GetProperty("width").GetInt32();
                byte[] bytes = capture[1].GetProperty("data").GetBytesFromBase64();
                Check(metadata.RootElement.GetProperty("snapshotId").TryGetGuid(out _) &&
                    (native ? width > 320 : width == 1280) && IsJpeg(bytes),
                    $"MCP {op} returns a {width}-pixel JPEG over the active stream");
                if (desktop is not null)
                {
                    int sourceWidth = metadata.RootElement.GetProperty("sourceWidth").GetInt32();
                    Check(ShowsMarker(result, desktop.Marker, blue: true) && width == Math.Min(3840, sourceWidth) &&
                        (op == "fullscreen" ? sourceWidth == desktop.Display.Width : sourceWidth < desktop.Display.Width),
                        $"real {op} has the expected pixels, native resolution and capture scope");
                    Console.WriteLine($"BYTES preview={previewBytes} {op}={bytes.Length}");
                }
            }
            if (!native)
            {
                var focused = await Tool("bird_live_view", new { handle, op = "text-focus" });
                Check(!Metadata(focused).GetProperty("focusedText").GetBoolean() &&
                    Metadata(focused).GetProperty("focusFallback").GetString() == "editable-caret-unavailable",
                    "MCP text focus falls back to a normal image when editability is unavailable");
                var tracked = await Tool("bird_live_view", new { handle, op = "frame" });
                Check(!Metadata(tracked).GetProperty("focusedText").GetBoolean(),
                    "MCP frame continues the selected caret-tracking mode");
                await Tool("bird_live_view", new { handle, op = "start" });
            }
            var resumed = await Tool("bird_live_view", new { handle, op = "frame", afterSequence = nextSequence });
            Check(ReadFrame(resumed, 960, requireWidth: !native) > nextSequence, "ordinary keyframes resume at the default width after in-stream captures");
            var resumedImage = Metadata(resumed);
            Guid imageId = resumedImage.GetProperty("imageId").GetGuid();
            var active = await ReadPresence();
            Check(active.LiveViews is [{ Connected: true, Source: "MCP" } mcpView] && mcpView.Actor.Id == sessionId && active.Controller?.Id == controller,
                "acknowledged MCP live view is visible while the human retains control");

            string output = Path.Combine(root, "latest.jpg");
            using var cli = Start("live-view", "--connection", pairing, "--out", output, "--width", "640", "--duration", "4");
            var stdout = cli.StandardOutput.ReadToEndAsync(ct);
            await cli.WaitForExitAsync(ct);
            var cliOutput = await stdout;
            Check(cli.ExitCode == 0 && IsJpeg(File.ReadAllBytes(output)), "CLI publishes a valid current JPEG and stops at its duration");
            using var cliResult = JsonDocument.Parse(cliOutput);
            var cliFrame = cliResult.RootElement.GetProperty("data").GetProperty("frame");
            Check(cliFrame.GetProperty("keyframe").GetBoolean() && cliFrame.GetProperty("sequence").GetInt64() > 1,
                "CLI replaces one output image only on a newer keyframe");
            if (!native)
            {
                using var focusedCli = Start("live-view", "--connection", pairing, "--out", Path.Combine(root, "focused.jpg"),
                    "--width", "640", "--duration", "2", "--text-focus");
                var focusedOutput = focusedCli.StandardOutput.ReadToEndAsync(ct);
                await focusedCli.WaitForExitAsync(ct);
                using var focusedResult = JsonDocument.Parse(await focusedOutput);
                var focusedMetadata = focusedResult.RootElement.GetProperty("data").GetProperty("frame");
                Check(focusedCli.ExitCode == 0 && !focusedMetadata.GetProperty("focusedText").GetBoolean() &&
                    focusedMetadata.GetProperty("focusFallback").GetString() == "editable-caret-unavailable",
                    "CLI text focus returns the final normal-preview image geometry when no editable caret is verified");
            }
            string metadataPath = Path.Combine(root, "latest.json");
            File.WriteAllText(metadataPath, cliOutput, System.Text.Encoding.Unicode);
            using var invalidClick = Start("click", "--connection", pairing, "--image-metadata", metadataPath,
                "--x", cliFrame.GetProperty("width").GetInt32().ToString(), "--y", "0");
            var clickOutput = await invalidClick.StandardOutput.ReadToEndAsync(ct);
            await invalidClick.WaitForExitAsync(ct);
            Check(invalidClick.ExitCode != 0 && clickOutput.Contains("Image coordinates must be inside", StringComparison.Ordinal),
                "CLI accepts redirected live-view JSON and rejects a point outside the JPEG");

            long epoch = Metadata(await Tool("bird_control", new { handle, op = "status" })).GetProperty("epoch").GetInt64();
            await RejectedClick(epoch, imageId, 0);
            await human.Call(new Request(ControlLease.Release), ct);
            epoch = Metadata(await Tool("bird_control", new { handle, op = "acquire", epoch })).GetProperty("epoch").GetInt64();
            if (desktop is not null)
            {
                await SelectItem(0);
                await SelectItem(2, ["ctrl"]);
                Check(await desktop.SelectionCount() == 2, "native Ctrl+Click selects two nonadjacent Windows list items");
                await SelectItem(0);
                await SelectItem(2, ["shift"]);
                Check(await desktop.SelectionCount() == 3, "native Shift+Click selects a Windows list range");
                await SelectItem(0);
                Check(await desktop.SelectionCount() == 1, "the next unmodified click has no retained modifier keys");
            }
            Check((await RejectedClick(epoch, firstImage, 0)).Contains("latest JPEG", StringComparison.Ordinal),
                "MCP rejects a superseded image ID even with control");
            Check((await RejectedClick(epoch, imageId, resumedImage.GetProperty("width").GetInt32())).Contains("inside the", StringComparison.Ordinal),
                "MCP rejects a point outside the JPEG before sending input");
            await Tool("bird_control", new { handle, op = "release" });
            await human.Call(new Request(ControlLease.Claim), ct);
            await Tool("bird_live_view", new { handle, op = "stop" });
            await Tool("bird_disconnect", new { handle });
            mcp.StandardInput.Close();
            await mcp.WaitForExitAsync(ct);

            ViewerPresence closed;
            do { await Task.Delay(50, ct); closed = await ReadPresence(); }
            while (closed.LiveViews?.Any(view => view.Connected) == true);
            Check(closed.LiveViews?.Select(view => view.Source).Order().SequenceEqual(native ? ["CLI", "MCP"] : ["CLI", "CLI", "MCP"]) == true && closed.Controller?.Id == controller,
                "closing live views retains one correctly attributed start per stream and preserves control");

            async Task<ViewerPresence> ReadPresence() => ViewerPresence.Read(await human.Call(new Request("status"), ct))!;
            async Task<string> RejectedClick(long epoch, Guid imageId, int x)
            {
                var reply = await Rpc("tools/call", new { name = "bird_input", arguments = new { handle, epoch, op = "click", imageId, x, y = 0 } },
                    expectToolError: true);
                return reply.GetProperty("content")[0].GetProperty("text").GetString()!;
            }
            async Task SelectItem(int index, string[]? modifiers = null)
            {
                Point point = await desktop!.SelectionPoint(index);
                await Tool("bird_input", new { handle, epoch, op = "click", x = point.X, y = point.Y, modifiers });
                await Task.Delay(100, ct);
            }
        }
        finally
        {
            await stop.CancelAsync();
            if (running is not null) await running;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        static bool IsJpeg(byte[] bytes) => bytes is [0xff, 0xd8, .., 0xff, 0xd9];

        static JsonElement Metadata(JsonElement result)
        {
            using var json = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
            return json.RootElement.Clone();
        }

        static bool ShowsMarker(JsonElement result, Point marker, bool blue)
        {
            var content = result.GetProperty("content");
            if (content.GetArrayLength() < 2) return false;
            using var json = JsonDocument.Parse(content[0].GetProperty("text").GetString()!);
            var bounds = json.RootElement;
            using var stream = new MemoryStream(content[1].GetProperty("data").GetBytesFromBase64());
            using var bitmap = new Bitmap(stream);
            int x = (marker.X - bounds.GetProperty("originX").GetInt32()) * bitmap.Width / bounds.GetProperty("sourceWidth").GetInt32();
            int y = (marker.Y - bounds.GetProperty("originY").GetInt32()) * bitmap.Height / bounds.GetProperty("sourceHeight").GetInt32();
            if (x < 0 || y < 0 || x >= bitmap.Width || y >= bitmap.Height) return false;
            var pixel = bitmap.GetPixel(x, y);
            return blue ? pixel.B > pixel.R + 65 && pixel.B > pixel.G + 65 : pixel.G > pixel.R + 65 && pixel.G > pixel.B + 65;
        }

        static long ReadFrame(JsonElement result, int maxWidth, bool requireWidth = false)
        {
            var content = result.GetProperty("content");
            Check(content[1].GetProperty("mimeType").GetString() == "image/jpeg" && IsJpeg(content[1].GetProperty("data").GetBytesFromBase64()),
                "MCP returns a valid image content item");
            using var metadata = JsonDocument.Parse(content[0].GetProperty("text").GetString()!);
            Check(metadata.RootElement.GetProperty("keyframe").GetBoolean() && metadata.RootElement.GetProperty("sourceWidth").GetInt32() > 0,
                "MCP frame identifies a keyframe and carries desktop coordinate metadata");
            int width = metadata.RootElement.GetProperty("width").GetInt32();
            Check(requireWidth ? width == maxWidth : width <= maxWidth, "MCP frame respects the preview width");
            return metadata.RootElement.GetProperty("sequence").GetInt64();
        }

        static Process Start(params string[] args)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
            string entry = Environment.GetCommandLineArgs()[0];
            if (entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(entry);
            foreach (string arg in args) start.ArgumentList.Add(arg);
            return Process.Start(start) ?? throw new IOException("Could not launch the loopback fixture.");
        }
    }

    private sealed class NativeLiveViewFixture : IAsyncDisposable
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Form? window;
        private ListBox? selections;
        internal Point Marker { get; private set; }
        internal Rectangle Display { get; private set; }

        internal static async Task<NativeLiveViewFixture> Open(CancellationToken ct)
        {
            var fixture = new NativeLiveViewFixture();
            var ui = new Thread(fixture.Run) { IsBackground = true };
            ui.SetApartmentState(ApartmentState.STA);
            ui.Start();
            try { await fixture.ready.Task.WaitAsync(ct); return fixture; }
            catch { await fixture.DisposeAsync(); throw; }
        }

        private void Run()
        {
            try
            {
                var screen = Screen.PrimaryScreen ?? throw new InvalidOperationException("No primary desktop display.");
                Display = screen.Bounds;
                using var form = new Form
                {
                    Text = "BiRD real desktop acceptance", TopMost = true, StartPosition = FormStartPosition.CenterScreen,
                    ClientSize = new Size(Math.Min(900, Display.Width - 100), Math.Min(540, Display.Height - 130)),
                    BackColor = Color.FromArgb(25, 190, 35)
                };
                selections = new ListBox { Location = new Point(25, 25), Size = new Size(250, 130), SelectionMode = SelectionMode.MultiExtended };
                selections.Items.AddRange(["Selection one", "Selection two", "Selection three", "Selection four"]);
                form.Controls.Add(selections);
                window = form;
                form.Shown += (_, _) =>
                {
                    form.Activate();
                    form.Refresh();
                    Marker = form.PointToScreen(new Point(form.ClientSize.Width / 2, form.ClientSize.Height / 2));
                    ready.TrySetResult();
                };
                Application.Run(form);
            }
            catch (Exception ex) { ready.TrySetException(ex); }
            finally { closed.TrySetResult(); }
        }

        internal async Task ShowExpected(CancellationToken ct)
        {
            var painted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var form = window!;
            form.BeginInvoke(() =>
            {
                form.Text = "BiRD real desktop acceptance — expected state";
                form.BackColor = Color.FromArgb(25, 65, 225);
                form.Activate();
                form.Refresh();
                painted.TrySetResult();
            });
            await painted.Task.WaitAsync(ct);
        }

        internal Task<Point> SelectionPoint(int index)
        {
            var result = new TaskCompletionSource<Point>(TaskCreationOptions.RunContinuationsAsynchronously);
            window!.BeginInvoke(() =>
            {
                var item = selections!.GetItemRectangle(index);
                result.SetResult(selections.PointToScreen(new Point(item.Left + 30, item.Top + item.Height / 2)));
            });
            return result.Task;
        }

        internal Task<int> SelectionCount()
        {
            var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            window!.BeginInvoke(() => result.SetResult(selections!.SelectedItems.Count));
            return result.Task;
        }

        public async ValueTask DisposeAsync()
        {
            if (window is { IsHandleCreated: true, IsDisposed: false } form) form.BeginInvoke(form.Close);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
