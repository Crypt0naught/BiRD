using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Buffers.Binary;

namespace BetterRemoteDesktop;

public static class SelfTest
{
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Use the assembly only when testing under dotnet.")]
    internal static (string Executable, string[] Arguments) GetSelfCommand(string[] args, string? executable = null)
    {
        string exe = executable ?? Environment.ProcessPath!;
        if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
            return (exe, [typeof(Program).Assembly.Location, .. args]);
        return (exe, args);
    }

    internal static System.Diagnostics.ProcessStartInfo CreateSelfStartInfo(
        string[] args, bool redirectInput = false, string? executable = null)
    {
        var (exe, fullArgs) = GetSelfCommand(args, executable);
        var start = new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in fullArgs) start.ArgumentList.Add(arg);
        return start;
    }

    private static async Task TestCliActivity(Remote observer, Host host, string pairing, CancellationToken ct)
    {
        var start = CreateSelfStartInfo(["status", "--connection", pairing]);
        using var process = System.Diagnostics.Process.Start(start) ?? throw new IOException("Could not start the CLI activity fixture.");
        var output = process.StandardOutput.ReadToEndAsync(ct); var errors = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct); await output; await errors;
        Assert(process.ExitCode == 0, "ordinary CLI status works without an agent flag");
        ViewerPresence? presence = null;
        for (int i = 0; i < 50; i++)
        {
            presence = ViewerPresence.Read(await observer.Call(new Request("status"), ct));
            if (presence?.Activity is { Connected: false }) break;
            await Task.Delay(20, ct);
        }
        Assert(presence is { Activity.Actor.ClientKind: "cli", Activity.Connected: false, BadgeActive: false, Controller: null },
            "one-shot CLI badge survives disconnect without acquiring control");
        var registry = (ViewerRegistry)typeof(Host).GetField("viewerRegistry", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(host)!;
        Assert(registry.ToolActivities is [{ Kind: "codex-tool", Source: "cli", Tool: "status", Id: not null }],
            "actual CLI entry point records one named tool without its pairing or arguments");
    }

    public static async Task Run(bool network = false)
    {
        await Host.TestLocalInputBlock();
        NestHandoffSelfTest.Run();
        await LocalRoutingSelfTest.Run();
        string root = Path.Combine(Path.GetTempPath(), "brd-selftest-" + Guid.NewGuid().ToString("N"));
        var tests = new List<string>();
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        Task? hosting = null;
        try
        {
            var reserve = new TcpListener(IPAddress.Loopback, 0); reserve.Start();
            int port = ((IPEndPoint)reserve.LocalEndpoint).Port; reserve.Stop();
            var identity = Identity.Create(root, port);
            string occupied = Path.Combine(root, "occupied"); Directory.CreateDirectory(occupied);
            File.WriteAllText(Path.Combine(occupied, "keep.txt"), "preserve");
            bool existingRejected = false;
            try { Identity.Create(occupied, port); } catch (InvalidOperationException) { existingRejected = true; }
            Assert(existingRejected && File.ReadAllText(Path.Combine(occupied, "keep.txt")) == "preserve", "existing state directory protected");
            tests.Add("identity initialization preserves unrelated existing directories");
            var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            var relay = new CloudEndpoint("Test relay", "ws://127.0.0.1/relay", "test-host", "synthetic-viewer-key");
            var saved = connection with { Cloud = [relay], Route = "local-first" };
            string exported = Path.Combine(root, "saved-connection.json");
            Identity.ExportSavedConnection(saved, exported);
            var imported = Program.LoadConnection(exported);
            Assert(imported with { Cloud = saved.Cloud } == saved && imported.Cloud.SequenceEqual(saved.Cloud) &&
                new FileInfo(exported).GetAccessControl().AreAccessRulesProtected, "saved pairing round trip and private permissions");
            var pasted = Program.ParseConnection(File.ReadAllText(exported));
            Assert(pasted with { Cloud = saved.Cloud } == saved && pasted.Cloud.SequenceEqual(saved.Cloud), "pasted connection JSON preserves routing and enrollment");
            string seedKey = NestProtocol.BirdSeedKeyPrefix + new string('A', 64);
            string blocked = Path.Combine(root, "seed-connection.json");
            foreach (var seed in new[] { saved with { Token = seedKey }, saved with { Cloud = [relay with { Key = seedKey }] } })
            {
                bool rejected = false;
                try { Identity.ExportSavedConnection(seed, blocked); }
                catch (InvalidOperationException) { rejected = true; }
                Assert(rejected && !File.Exists(blocked), "Bird Seed access cannot be exported as a saved pairing");
            }
            tests.Add("saved pairings export privately and exclude Bird Seed access");
            var host = new Host(root, IPAddress.Loopback, true, false, false);
            hosting = host.Run(stop.Token, Console.Error.WriteLine);
            await using var client = await Remote.Open(connection, timeout.Token);
            var status = await client.Call(new Request("status"), timeout.Token);
            Assert(!client.SupportsClipboard && client.ScreenshotKey is null, "synthetic host does not advertise clipboard or screenshot capture");
            Assert(!client.SupportsCursorShape, "synthetic hosts do not advertise native cursor tracking");
            foreach (string operation in new[] { ClipboardWire.Info, ClipboardWire.Get, ClipboardWire.Put, ClipboardWire.Screen, ClipboardWire.Window, ClipboardWire.View })
                await MustFail(async () => { await client.Call(new Request(operation), timeout.Token); }, "Clipboard disabled");
            tests.Add("synthetic hosts refuse clipboard operations and screenshot capture");
            Assert(status.GetProperty("synthetic").GetBoolean(), "synthetic host status"); tests.Add("TLS pinned, token authenticated, status response");
            await TestCliActivity(client, host, exported, timeout.Token);
            tests.Add("one-shot CLI automatically reports normal-badge activity without taking input control");
            var about = (await client.Call(new Request(BrdHostAbout.Operation), timeout.Token)).Deserialize<BrdHostAbout>(Wire.Json);
            Assert(about is { Updates.State: BrdUpdateState.Disabled } && about.Version == BrdHostAbout.RunningVersion &&
                status.GetProperty("version").GetString() == about.Version, "desktop About reports the actual host build and update support");
            tests.Add("authenticated host About version and update status");
            var data = await client.Call(new Request("screenshot", Width: 640, Quality: 50), timeout.Token);
            var frame = data.Deserialize<Frame>(Wire.Json)!;
            using (var stream = new MemoryStream(Convert.FromBase64String(frame.Jpeg)))
            using (var image = Image.FromStream(stream)) Assert(image.Width == 640 && image.Height == 360 && frame.SourceWidth == 1280, "JPEG dimensions and source coordinates");
            tests.Add("JPEG decode, resize, source-pixel metadata");
            await MustFail(async () => { await client.Call(new Request("click", X: 10, Y: 10), timeout.Token); }, "Input disabled"); tests.Add("synthetic host refuses input");
            await MustFail(async () => { await client.Call(new Request("screenshot", Width: int.MaxValue), timeout.Token); }, "width");
            await MustFail(async () => { await client.Call(new Request("unknown"), timeout.Token); }, "Unknown operation");
            tests.Add("invalid capture parameters and unknown operations rejected");
            await MustFail(async () => { await using var bad = await Remote.Open(connection with { Token = new string('0', 64) }, timeout.Token); }, "Authentication failed");
            tests.Add("incorrect token rejected");
            bool pinRejected = false;
            try { await using var bad = await Remote.Open(connection with { Fingerprint = new string('0', 64) }, timeout.Token); }
            catch (AuthenticationException) { pinRejected = true; }
            Assert(pinRejected, "certificate mismatch must fail TLS"); tests.Add("incorrect certificate pin rejected");
            using (var malformed = new MemoryStream())
            {
                byte[] header = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(header, int.MaxValue); malformed.Write(header); malformed.Position = 0;
                bool rejected = false;
                try { await Wire.Read<Request>(malformed, 32768, timeout.Token); } catch (InvalidDataException) { rejected = true; }
                Assert(rejected, "oversize length rejected before allocation");
            }
            tests.Add("oversize frame rejected before allocation");
            var point = Viewer.MapPoint(new Point(500, 400), new Size(1000, 800), frame);
            Assert(point is { X: 640, Y: 360 }, "letterboxed source coordinate mapping");
            Assert(Viewer.MapPoint(new Point(500, 10), new Size(1000, 800), frame) is null, "letterbox click ignored");
            var desktop = new VideoFormat(960, 528, 1920, 1080, -1920, 0);
            var wideViewport = new Size(2560, 1080);
            Assert(Viewer.FitPicture(wideViewport, desktop.SourceBounds.Size) == new RectangleF(320, 0, 1920, 1080) &&
                Viewer.MapPoint(new Point(319, 540), wideViewport, desktop) is null &&
                Viewer.MapPoint(new Point(320, 540), wideViewport, desktop) == new Point(-1920, 540),
                "full-screen fit uses source dimensions even when the encoder changes the aspect ratio");
            var crop = new Rectangle(-1500, 120, 480, 800);
            Assert(Viewer.FitPicture(wideViewport, crop.Size) == new RectangleF(956, 0, 648, 1080) &&
                Viewer.MapPoint(new Point(1280, 540), wideViewport, desktop, crop: crop) == new Point(-1260, 520) &&
                Viewer.MapPoint(new Point(1604, 540), wideViewport, desktop, crop: crop) is null &&
                Viewer.MapPoint(new Point(1604, 540), wideViewport, desktop, clamp: true, crop: crop) == new Point(-1021, 520),
                "focused-window fit maps clicks and clamped drags within the crop");
            tests.Add("viewer aspect ratio, source-coordinate mapping, and letterbox exclusion");
            Assert(Desktop.ParseChord("Ctrl+Shift+S").Length == 3, "key chord parser");
            bool badKey = false; try { Desktop.ParseChord("DefinitelyNotAKey"); } catch (ArgumentException) { badKey = true; }
            Assert(badKey, "invalid key rejected"); tests.Add("key parsing without injecting input");
            for (int i = 0; i < 8; i++) await client.Call(new Request("screenshot", Width: 640, Quality: 30), timeout.Token);
            tests.Add("repeated requests over one TLS connection");
            await client.Call(new Request("status"), timeout.Token);
            TestCodec();
            tests.Add("Media Foundation H.264 low-latency encode and decode");
            await TestCodecNegotiation(connection, status, timeout.Token);
            tests.Add("startup codec probes, legacy H.264, and mutually supported codec selection");
            using (var capture = new VideoCapture(synthetic: true, maxWidth: 640))
            {
                var first = capture.Grab(1);
                Assert(first is not null && capture.Grab(1) is null, "stationary capture is not reconverted");
                Assert(ReferenceEquals(first, capture.Grab(1, heartbeat: true)), "heartbeat reuses cached pixels");
                Assert(capture.Grab(2) is not null, "motion wakes the stream");
                Assert(capture.Grab(2, followChanges: true) is not null && capture.Grab(2, followChanges: true) is null,
                    "a changed picture gets one follow-up access unit for a buffered decoder");
            }
            tests.Add("unchanged capture skips conversion and keeps a reusable heartbeat");
            await TestPush(connection, timeout.Token);
            tests.Add("host pushes H.264 over pinned TLS and limits unacknowledged frames");
            await TestMonitors(connection, timeout.Token);
            tests.Add("negative-origin monitor selection, View All, gap exclusion, and video-only switching");
            TestVisualTarget();
            await MustFail(async () => { await client.Call(new Request(VisualTarget.Operation), timeout.Token); }, "Input disabled");
            tests.Add("visual click matches unique motion, preserves stationary coordinates, and rejects ambiguity");
            var gesture = new DragGesture();
            gesture.Update(new Point(10, 10));
            gesture.Update(new Point(30, 40));
            Assert(await gesture.Next(timeout.Token) == new Point(30, 40), "drag keeps the latest unsent pointer position");
            gesture.Finish(new Point(50, 60));
            gesture.Finish(null);
            Assert(await gesture.Next(timeout.Token) is null && gesture.EndPoint == new Point(50, 60), "drag preserves its terminal position");
            await MustFail(async () => { await client.Call(new Request(DragGesture.Start, X: 10, Y: 10), timeout.Token); }, "Input disabled");
            tests.Add("drag coalesces pointer moves, preserves release, and stays disabled on synthetic hosts");
            TestInputReleases();
            tests.Add("partial keyboard and mouse injection retain only unreleased inputs for retry");
            TestControlHandoff();
            TestSameAccountHandoff();
            tests.Add("exclusive control requests, decline, release-before-handoff, and disconnect cleanup");
            TestControlIdle();
            tests.Add("15-minute input idle timeout is independent of control heartbeats and link loss");
            TestConsoleDispatcher();
            tests.Add("service desktop work stays on one windowless thread and propagates failures");
            SecureAttentionSelfTest.Run();
            tests.Add("service setup enables secure attention and preserves existing policy allowances");
            await TestFiles(client, timeout.Token);
            tests.Add("file transfer rejects unsafe names, detects truncation, and defaults off");
            await TestReconnect(timeout.Token);
            tests.Add("reconnect deadline, fresh sessions, and fatal errors");
            await TestDetailVideo(connection, timeout.Token);
            tests.Add("fast direct video preserves source pixels and adapts bandwidth and cadence");
            await TestAudioPackets(timeout.Token);
            tests.Add("Opus and PCM audio, timed video framing, and the viewer’s host clock");
            await TestBridgeHalfCloseDrain(timeout.Token);
            tests.Add("CloudTransport.Bridge drains reverse WebSocket frames cleanly after sender half-close");
            await TestViewerPresence(connection, timeout.Token);
            tests.Add("viewer identities and accurate counts across authenticated input, video and status channels");
            await FocusVideoSelfTest.Run(connection, timeout.Token);
            await host.TestFocusTransport(connection, timeout.Token);
            await Host.TestSharedPresence();
            tests.Add("FWZ focus tracking, shared encoding and Viewer TLS playback through boosted transitions");
            if (network) await VideoNetworkTest.Run(connection);
            TestSignedUpdates(root);
            tests.Add("signed updates reject altered content, wrong products, and expired manifests");
            Assert(!host.DrainForUpdate(true), "the host refuses to drain with an active viewer channel");
            await client.DisposeAsync();
            for (int i = 0; i < 30 && !host.DrainForUpdate(true); i++) await Task.Delay(50, timeout.Token);
            Assert(host.DrainForUpdate(true), "the host can drain once all viewer channels close");
            try
            {
                await using var blockedViewer = await Remote.Open(connection, timeout.Token);
                throw new Exception("The draining host accepted a new viewer.");
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException) { }
            host.DrainForUpdate(false);
            await using (var resumed = await Remote.Open(connection, timeout.Token))
                Assert((await resumed.Call(new Request("status"), timeout.Token)).GetProperty("synthetic").GetBoolean(), "host resumes accepting viewers after the update is canceled");
            tests.Add("service update drain waits for active viewers and blocks new admissions");
            Program.Print(new { tests = tests.Count, passed = tests });
        }
        finally
        {
            stop.Cancel(); if (hosting is not null) await hosting;
            // Only this test's freshly generated, uniquely named directory is removed.
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void TestSignedUpdates(string root)
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string key = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
        var now = DateTimeOffset.UtcNow;
        byte[] package = "fixture viewer package"u8.ToArray();
        var release = new BrdUpdateRelease(BrdUpdate.Viewer, 2, now.AddHours(1), package.Length, Convert.ToHexString(SHA256.HashData(package)));
        byte[] manifest = Sign(release);
        Assert(BrdUpdate.VerifyManifest(manifest, BrdUpdate.Viewer, key, now) == release, "valid signed release");
        string file = Path.Combine(root, "signed-fixture.exe");
        File.WriteAllBytes(file, package);
        BrdUpdate.VerifyPackage(file, release);
        package[0] ^= 1;
        File.WriteAllBytes(file, package);
        Reject(() => BrdUpdate.VerifyPackage(file, release));
        Reject(() => BrdUpdate.VerifyManifest(manifest, BrdUpdate.Service, key, now));
        Reject(() => BrdUpdate.VerifyManifest(manifest, BrdUpdate.Viewer, key, now.AddHours(2)));
        var envelope = JsonSerializer.Deserialize<BrdUpdateEnvelope>(manifest, Wire.Json)!;
        envelope.Signature[0] ^= 1;
        Reject(() => BrdUpdate.VerifyManifest(JsonSerializer.SerializeToUtf8Bytes(envelope, Wire.Json), BrdUpdate.Viewer, key, now));

        byte[] Sign(BrdUpdateRelease item)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(item, Wire.Json);
            return JsonSerializer.SerializeToUtf8Bytes(new BrdUpdateEnvelope(payload, signer.SignData(payload, HashAlgorithmName.SHA256)), Wire.Json);
        }

        static void Reject(Action action)
        {
            try { action(); } catch (InvalidDataException) { return; }
            throw new Exception("Unsafe update metadata or package was accepted.");
        }
    }

    private sealed class ControlClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        internal void Advance(TimeSpan elapsed) => ticks += elapsed.Ticks;
    }

    private static void TestConsoleDispatcher()
    {
        const string eventName = @"Global\BRD-Console-test";
        var launch = Options.Parse(["--listen", "127.0.0.1", "--supervisor", "42", "--signal", eventName]);
        Assert(launch.RequiredInt("supervisor") == 42 && launch.Required("signal") == eventName,
            "the service accepts the arguments its supervisor sends");
        using var desktop = new ConsoleDesktop();
        int caller = Environment.CurrentManagedThreadId;
        int worker = desktop.Invoke(() => desktop.Invoke(() => Environment.CurrentManagedThreadId));
        Assert(worker != caller, "console operations use the dedicated desktop thread");
        bool failed = false;
        try { desktop.Invoke<int>(() => throw new InvalidOperationException("desktop unavailable")); }
        catch (InvalidOperationException ex) when (ex.Message == "desktop unavailable") { failed = true; }
        Assert(failed && desktop.Invoke(() => Environment.CurrentManagedThreadId) == worker,
            "a failed desktop operation leaves the dispatcher usable");
    }

    static void TestControlHandoff()
    {
        var clock = new ControlClock();
        var lease = new ControlLease(clock);
        var first = new ControlLease.Session();
        var second = new ControlLease.Session();
        var third = new ControlLease.Session();
        Ask(first);
        Ask(second);
        var request = lease.State(first).Incoming!;
        Assert(lease.State(second) is { Granted: false, Waiting: true, Incoming: null }, "only the controller sees the request ID");
        Ask(second);
        Assert(lease.State(first).Incoming == request, "duplicate request keeps the same ID");
        MustReject(() => Ask(third));
        MustReject(() => lease.Decide(third, request, true, () => throw new Exception("unexpected release")));
        lease.Decide(first, request, false, () => throw new Exception("decline must preserve existing input"));
        Assert(lease.Owner == first && lease.State(second) is { Granted: false, Waiting: false, Notice: "Control request declined." },
            "decline preserves the owner and notifies the requester");

        Ask(second);
        MustReject(() => lease.Decide(first, request, true, () => throw new Exception("unexpected release")));
        request = lease.State(first).Incoming!;
        bool canRelease = false;
        var released = new List<string>();
        var inputs = new InputReleases<string>(events =>
        {
            if (!canRelease) return events[0] == "Ctrl down" ? 2 : 0;
            Assert(lease.Owner == first, "native releases precede ownership change");
            released.AddRange(events);
            return events.Length;
        });
        Assert(!inputs.Tap(["Ctrl down", "Shift down"], ["Shift up", "Ctrl up"]), "simulated partial key chord");
        inputs.Remember("Mouse up");
        void ReleaseInputs()
        {
            if (!inputs.Retry()) throw new InvalidOperationException("Windows blocked the releases.");
        }
        MustReject(() => lease.Decide(first, request, true, ReleaseInputs));
        Assert(lease.Owner == first && lease.State(second).Waiting, "failed release keeps the owner and request");
        canRelease = true;
        lease.Decide(first, request, true, ReleaseInputs);
        Assert(lease.Owner == second && !lease.State(first).Granted && lease.State(second).Granted &&
            released.SequenceEqual(["Shift up", "Ctrl up", "Mouse up"]), "approval releases keys and mouse before granting");

        Ask(first);
        lease.Drop(first);
        Assert(lease.Owner == second && lease.State(second).Incoming is null, "disconnected requester is removed");
        Ask(first);
        lease.Drop(second);
        Assert(lease.Owner is null && !lease.State(first).Waiting, "owner disconnect cancels pending request");
        Ask(second);
        Ask(first);
        for (int i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            lease.Heartbeat(first);
            lease.Heartbeat(second);
            lease.Expire();
        }
        Assert(lease.Owner == second && lease.State(first).Notice == "Control request expired.", "request deadline applies to live viewers");

        void Ask(ControlLease.Session session) =>
            lease.Ask(session, null, _ => throw new InvalidOperationException("Unsigned requests must wait for approval."));

        static void MustReject(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Expected a control operation to be rejected.");
        }
    }

    static void TestSameAccountHandoff()
    {
        var clock = new ControlClock();
        var lease = new ControlLease(clock);
        var owner = new ControlLease.Session();
        var otherDevice = new ControlLease.Session();
        var differentAccount = new ControlLease.Session();
        var enrollment = new CloudEndpoint("test", "wss://nest.example/relay", "machine", new string('A', 64));
        string ownerNonce = new('1', 64), viewerNonce = new('2', 64);
        var now = DateTimeOffset.UtcNow;
        var ownerProof = NestControlProof.Issue(enrollment.HostId, enrollment.Key, "Account", ownerNonce, now);
        var viewerProof = NestControlProof.Issue(enrollment.HostId, enrollment.Key, "Account", viewerNonce, now);
        Assert(ownerProof.Verify([enrollment], viewerNonce, now) is null &&
            viewerProof.Verify([enrollment], viewerNonce, now.AddMinutes(1)) is null &&
            (viewerProof with { Account = "SomeoneElse" }).Verify([enrollment], viewerNonce, now) is null &&
            (viewerProof with { HostId = "other-machine" }).Verify([enrollment], viewerNonce, now) is null &&
            viewerProof.Verify([enrollment with { Key = new string('B', 64) }], viewerNonce, now) is null,
            "wrong connection, expiry, identity, host and enrollment key invalidate a proof");
        var ownerAccount = ownerProof.Verify([enrollment], ownerNonce, now);
        var verified = viewerProof.Verify([enrollment], viewerNonce, now);
        Assert(verified is not null && verified == ownerAccount, "fresh proofs from two connections identify the same account");
        lease.Take(owner, ownerAccount);
        lease.Ask(differentAccount, verified! with { Nest = new Uri("https://other-nest.example/relay") },
            _ => throw new Exception("a matching name at a different Nest must wait for approval"));
        string manualRequest = lease.State(owner).Incoming!;
        bool blocked = false;
        try { lease.Ask(otherDevice, verified, _ => throw new InvalidOperationException("Windows blocked the releases.")); }
        catch (InvalidOperationException) { blocked = true; }
        Assert(blocked && lease.Owner == owner && lease.State(owner).Incoming == manualRequest,
            "failed releases preserve the original owner and pending request");
        bool released = false;
        lease.Ask(otherDevice, verified, old =>
        {
            Assert(old == owner && lease.Owner == owner, "release held input while the old viewer still owns the lease");
            released = true;
        });
        Assert(released && lease.Owner == otherDevice && !lease.State(owner).Granted && lease.State(otherDevice).Granted &&
            !lease.State(differentAccount).Waiting, "same-account request transfers exactly one lease and cancels stale approvals");
        lease.Ask(owner, verified! with { Name = "SomeoneElse" }, _ => throw new Exception("different accounts require approval"));
        Assert(lease.Owner == otherDevice && lease.State(owner).Waiting, "different account follows the approval flow");
    }

    static void TestControlIdle()
    {
        var clock = new ControlClock();
        var lease = new ControlLease(clock);
        var viewer = new ControlLease.Session();
        lease.Take(viewer);
        KeepAliveFor(TimeSpan.FromMinutes(10));
        lease.InputApplied(viewer);
        KeepAliveFor(ControlLease.IdleTimeout - TimeSpan.FromSeconds(1));
        Assert(lease.Owner == viewer, "real input starts a fresh idle interval");
        lease.Take(viewer);
        KeepAliveFor(TimeSpan.FromSeconds(1));
        Assert(lease.Owner is null && lease.State(viewer).Notice == "Control released after 15 minutes of inactivity.",
            "heartbeats and repeated claims cannot prevent idle expiry");
        lease.Take(viewer);
        clock.Advance(ControlLease.Timeout);
        Assert(lease.Expire() == viewer && lease.Owner is null, "a silent connection loses control after 15 seconds");

        void KeepAliveFor(TimeSpan duration)
        {
            while (duration > TimeSpan.Zero)
            {
                var step = duration > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : duration;
                duration -= step;
                clock.Advance(step);
                lease.Heartbeat(viewer);
                lease.Expire();
            }
        }
    }
    static async Task TestFiles(Remote client, CancellationToken ct)
    {
        foreach (var name in new[] { "..", "../secret", @"..\secret", "name:stream", "NUL.txt", "name." })
        {
            bool rejected = false;
            try { FileTransfer.ValidateName(name); }
            catch (ArgumentException) { rejected = true; }
            Assert(rejected, "unsafe filename rejected");
        }
        Assert(FileTransfer.ValidateName("report 01.txt") == "report 01.txt", "regular filename accepted");
        using var source = new MemoryStream([1, 2, 3, 4]);
        using var output = new MemoryStream();
        await FileTransfer.CopyExactly(source, output, 4, null, ct);
        Assert(output.ToArray().SequenceEqual(new byte[] { 1, 2, 3, 4 }), "binary bytes round trip");
        bool truncated = false;
        try { await FileTransfer.CopyExactly(source, output, 1, null, ct); }
        catch (EndOfStreamException) { truncated = true; }
        Assert(truncated, "premature transfer close rejected");
        await MustFail(async () => { await client.ListFiles(ct); }, "sharing is disabled");
        await MustFail(async () => { await client.Call(new Request(ControlLease.Claim), ct); }, "Input disabled");
    }
    static void TestInputReleases()
    {
        var returns = new Queue<int>([2, 1, 0, 1, 1, 1]);
        var batches = new List<string[]>();
        var state = new InputReleases<string>(events => { batches.Add(events); return returns.Dequeue(); });
        Assert(!state.Tap(["Ctrl down", "Shift down", "F9 down"], ["F9 up", "Shift up", "Ctrl up"]), "partially injected chord reports failure");
        Assert(!state.Retry() && batches[1].SequenceEqual(["Shift up", "Ctrl up"]), "only pressed modifiers are released");
        Assert(!state.Retry() && batches[2].SequenceEqual(["Ctrl up"]), "a blocked release remains pending");
        Assert(state.Retry() && !state.HasPending && batches[3].SequenceEqual(["Ctrl up"]), "retry clears the remaining modifier");
        Assert(!state.Tap(["character down"], ["character up"]), "partially injected Unicode character reports failure");
        Assert(state.Retry() && batches[5].SequenceEqual(["character up"]), "only key-up is retried");
    }
    static void TestVisualTarget()
    {
        var format = new VideoFormat(320, 176, 640, 352, 0, 0);
        byte[] pixels = new byte[format.Width * format.Height];
        void Square(int centerX)
        {
            for (int y = 87; y <= 93; y++) pixels.AsSpan(y * format.Width + centerX - 3, 7).Fill(200);
        }
        var original = new Point(160, 180);
        Square(80);
        var patch = VisualTarget.Describe(pixels, format, original);
        Assert(patch is { CanFollow: true }, "distinct target can follow");
        Assert(VisualTarget.Resolve(pixels, format, original, patch!) == original, "stationary target preserves the coordinate");
        pixels.AsSpan().Clear();
        Square(160);
        Assert(VisualTarget.Resolve(pixels, format, original, patch!) == new Point(320, 180), "unique moving target is followed");
        Square(210);
        Assert(VisualTarget.Resolve(pixels, format, original, patch!) is null, "ambiguous live target is rejected");
        Assert(VisualTarget.Describe(new byte[pixels.Length], format, original) is null, "flat patch is rejected");
    }
    static async Task TestCodecNegotiation(Connection connection, JsonElement hostStatus, CancellationToken ct)
    {
        var encoders = hostStatus.GetProperty("videoEncoders").Deserialize<string[]>(Wire.Json)!;
        var decoders = await VideoCodecSupport.Decoders.WaitAsync(ct);
        Assert(encoders.Contains("h264") && decoders.H264, "startup H.264 encode and decode probes");
        await using (var incompatible = await Remote.Open(connection, ct))
            await MustFail(async () => { await incompatible.BeginVideo(ct, codecs: ["av1"]); }, "no usable video codec");

        var setup = new VideoSessionSetup();
        var (video, format) = await setup.OpenVideo(connection, 960, 0, null, ct);
        await using (video)
        {
            Assert(format.FocusVideo && !format.IsHevc, "shared H.264 codec selected for all viewers");
            Assert(format.Encoder is { Name.Length: > 0 }, "stream advertises the selected encoder backend");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            int decoded = 0;
            try
            {
                await VideoStream.Play(video, format, frame =>
                {
                    Assert(frame.Sequence == ++decoded && frame.Pixels[0] != 0 && frame.Decoder.Name.Length > 0,
                        "negotiated video decodes in order and reports its decoder backend");
                    if (decoded == 3) stop.Cancel();
                }, stop.Token);
            }
            catch (OperationCanceledException) when (decoded == 3) { }
        }
        if (encoders.Contains(VideoCodecSupport.HevcId) && !decoders.Hevc)
        {
            // Exercise the host's HEVC wire path even on machines with no viewer decoder.
            await using var hevcViewer = await Remote.Open(connection, ct);
            var hevc = await hevcViewer.BeginVideo(ct, codecs: [VideoCodecSupport.HevcId, "h264"]);
            var (packet, _) = await hevcViewer.ReadVideo(ct);
            Assert(!hevc.IsHevc && MediaFoundationVideoCodec.HasAnnexBStart(packet), "shared host uses H.264 even when HEVC is offered");
            await hevcViewer.AcknowledgeVideo(1, ct);
        }
    }
    static async Task TestDetailVideo(Connection connection, CancellationToken ct)
    {
        await WaitForNoViewers(connection, ct);
        var setup = new VideoSessionSetup { AllowHevc = false };
        var (viewer, format) = await setup.OpenVideo(connection, VideoFormat.DetailWidth, 0, null, ct);
        await using var owned = viewer;
        Assert(format.Width == 1280 && format.Height == 720, "direct detail keeps the full synthetic desktop resolution");
        using var decoder = new MediaFoundationVideoCodec(format.Width, format.Height, encode: false, frameRate: format.FrameRate);
        var (packet, bitrate) = await viewer.ReadVideo(ct);
        var decoded = decoder.ConvertFrame(packet, 1);
        Assert(format.FrameRate is 30 or 60 && bitrate is >= 2_200_000 and <= 6_000_000 && decoded?.Length == format.Width * format.Height * 3 / 2,
            "fast direct detail decodes a full-resolution frame at the higher starting bitrate");
        await viewer.AcknowledgeVideo(1, ct);

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        long tick = System.Diagnostics.Stopwatch.Frequency;
        var rate = new VideoRate(20, 5_000_000, detail: true, fastProfile: true);
        Assert(rate.Fps == 30 && rate.Observe(180, start, start) && rate.Bitrate == 3_000_000,
            "fast direct profile lowers bandwidth when delivery slows");
        Assert(!rate.Observe(300, start + tick / 40, start - tick / 40) && rate.Bitrate == 3_000_000,
            "late receipts from a previous rate do not trigger repeated congestion cuts");
        for (int i = 1; i <= 50; i++)
        {
            long now = start + i * tick / 10;
            rate.Observe(21, now, now);
        }
        Assert(rate.Fps == 60 && rate.Bitrate == VideoRate.MaximumSoloBitrate,
            "a healthy single Direct viewer can reach 60 FPS at the 10 Mbps ceiling");
        Assert(rate.SetSharing(true, start + 6 * tick) && rate.Bitrate == 5_000_000,
            "Direct returns to the shared ceiling when a second viewer joins");

        var cloud = new VideoRate(60, 2_200_000, relay30: true, extendedBandwidth: true, maxFrameRate: 30);
        var legacyCloud = new VideoRate(60, 2_200_000, relay30: true);
        for (int i = 1; i <= 65; i++)
        {
            long now = start + i * tick / 10;
            cloud.Observe(70, now, now);
            legacyCloud.Observe(70, now, now);
        }
        Assert(cloud.Bitrate == VideoRate.MaximumSoloBitrate && cloud.Fps == 30 && legacyCloud.Bitrate == 3_000_000,
            "a healthy solo Cloud viewer reaches 10 Mbps only with negotiated support");
        Assert(cloud.SetSharing(true, start + 7 * tick) && cloud.Bitrate == 3_000_000 && cloud.Fps == 30,
            "Cloud returns to its shared ceiling while retaining the 30 FPS target");
        Assert(!cloud.SetSharing(false, start + 8 * tick) && cloud.Bitrate == 3_000_000,
            "a returning solo viewer must probe for headroom before raising bitrate");

        var fastFormat = format with { FrameRate = 60 };
        var moving = new DirectVideoFallback();
        for (int i = 0; i < 48; i++)
            Assert(!moving.Observe(true, fastFormat, VideoRate.FastMinimumBitrate, start + i * tick / 6), "short dips preserve detail");
        Assert(moving.Observe(true, fastFormat, VideoRate.FastMinimumBitrate, start + 8 * tick) && moving.Active,
            "a moving Direct stream at the 6 FPS floor switches to standard video");
        var idle = new DirectVideoFallback();
        var relay = new DirectVideoFallback();
        var healthy = new DirectVideoFallback();
        for (int i = 0; i < 60; i++)
        {
            Assert(!idle.Observe(true, fastFormat, VideoRate.FastMinimumBitrate, start + i * tick * 3 / 4), "idle heartbeats preserve detail");
            Assert(!relay.Observe(false, fastFormat, VideoRate.FastMinimumBitrate, start + i * tick / 6), "Cloud is unaffected");
            Assert(!healthy.Observe(true, fastFormat, 1_800_000, start + i * tick / 6), "higher Direct tiers preserve detail");
        }
    }

    static async Task TestAudioPackets(CancellationToken ct)
    {
        await OpusAudioSelfTest.Run();
        long timestamp = AudioStream.ClockNow;
        byte[] samples = [0, 128, 255, 127];
        using var audio = new MemoryStream();
        await AudioStream.Write(audio, timestamp, samples, ct);
        audio.Position = 0;
        var restored = await AudioStream.Read(audio, ct);
        Assert(restored.Timestamp == timestamp && restored.Samples.SequenceEqual(samples), "timestamped stereo PCM round trip");
        Assert(WindowsAudio.Sample(samples.AsSpan(0, 2), false) == short.MinValue, "signed PCM samples survive conversion");
        byte[] video = new byte[17];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(video, 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(video.AsSpan(4), VideoRate.LegacyFastMaximumBitrate);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(video.AsSpan(8), timestamp);
        video[16] = 42;
        using var stream = new MemoryStream(video);
        var frame = await VideoStream.ReadPacket(stream, ct, fast: true, timed: true);
        Assert(frame.Data.SequenceEqual(new byte[] { 42 }) && frame.Timestamp == timestamp, "timed video frame preserves host timestamp");
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(video.AsSpan(4), VideoRate.MaximumSoloBitrate);
        stream.Position = 0;
        Assert((await VideoStream.ReadPacket(stream, ct, timed: true, extendedBandwidth: true)).Bitrate == VideoRate.MaximumSoloBitrate,
            "the negotiated Cloud format accepts a 10 Mbps target");
        stream.Position = 0;
        try
        {
            await VideoStream.ReadPacket(stream, ct, timed: true);
            throw new InvalidOperationException("Legacy Cloud accepted an extended bitrate.");
        }
        catch (InvalidDataException) { }
        var clock = new VideoAudioClock();
        Assert(clock.Estimate == 0, "audio waits for a displayed video frame");
        clock.Show(timestamp);
        Assert(clock.Estimate >= timestamp, "audio extrapolates from the last displayed frame");
        clock.Reset();
        Assert(clock.Estimate == 0, "disconnect clears the playback clock");
    }

    static async Task TestBridgeHalfCloseDrain(CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var leftClientTcp = new TcpClient { NoDelay = true };
        var leftAcceptTask = listener.AcceptTcpClientAsync(ct);
        await leftClientTcp.ConnectAsync(IPAddress.Loopback, port, ct);
        using var leftServerTcp = await leftAcceptTask;

        using var rightClientTcp = new TcpClient { NoDelay = true };
        var rightAcceptTask = listener.AcceptTcpClientAsync(ct);
        await rightClientTcp.ConnectAsync(IPAddress.Loopback, port, ct);
        using var rightServerTcp = await rightAcceptTask;

        using var leftPeerWs = System.Net.WebSockets.WebSocket.CreateFromStream(leftClientTcp.GetStream(), isServer: false, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
        using var leftBridgeWs = System.Net.WebSockets.WebSocket.CreateFromStream(leftServerTcp.GetStream(), isServer: true, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
        using var rightBridgeWs = System.Net.WebSockets.WebSocket.CreateFromStream(rightClientTcp.GetStream(), isServer: false, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
        using var rightPeerWs = System.Net.WebSockets.WebSocket.CreateFromStream(rightServerTcp.GetStream(), isServer: true, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);

        await using var leftPeer = new WebSocketStream(leftPeerWs);
        await using var leftBridge = new WebSocketStream(leftBridgeWs);
        await using var rightBridge = new WebSocketStream(rightBridgeWs);
        await using var rightPeer = new WebSocketStream(rightPeerWs);

        byte[] reqBytes = "REQUEST-HALF-CLOSE"u8.ToArray();
        byte[] respBytes = "RESPONSE-AFTER-HALF-CLOSE-PAYLOAD"u8.ToArray();

        Task bridgeTask = CloudTransport.Bridge(leftBridge, rightBridge, ct);
        Task serverTask = Task.Run(async () =>
        {
            byte[] buf = new byte[64];
            int total = 0;
            while (total < reqBytes.Length)
            {
                int r = await rightPeer.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
                if (r <= 0) break;
                total += r;
            }
            Assert(buf.AsSpan(0, total).SequenceEqual(reqBytes), "bridge forwarded request before half-close");
            // Wait for close from left side to propagate, then send the reverse response payload.
            Assert(await rightPeer.ReadAsync(buf, ct) == 0, "bridge forwarded sender EOF to destination");
            await Task.Delay(80, ct);
            await rightPeer.WriteAsync(respBytes, ct);
            await rightPeer.SendCloseOutputOnlyAsync(ct);
        }, ct);

        await leftPeer.WriteAsync(reqBytes, ct);
        await leftPeer.SendCloseOutputOnlyAsync(ct);

        using var received = new MemoryStream();
        byte[] rx = new byte[64];
        while (true)
        {
            int r = await leftPeer.ReadAsync(rx, ct);
            if (r <= 0) break;
            received.Write(rx, 0, r);
        }

        await Task.WhenAll(bridgeTask, serverTask).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert(received.ToArray().AsSpan().SequenceEqual(respBytes),
            "CloudTransport.Bridge preserves reverse WebSocket response payload after client half-close");
    }

    static async Task TestPush(Connection connection, CancellationToken ct)
    {
        await WaitForNoViewers(connection, ct);
        await using var viewer = await Remote.Open(connection, ct);
        var format = await viewer.BeginVideo(ct);
        Assert(format.Width == 960 && format.Height == 528 && format.SourceWidth == 1280 && !format.IsHevc, "legacy stream geometry and codec");
        using var decoder = new MediaFoundationVideoCodec(format.Width, format.Height, encode: false);
        using var bitmap = new Bitmap(format.Width, format.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        var (first, _) = await viewer.ReadVideo(ct);
        VideoPixels.RenderNv12(decoder.ConvertFrame(first, 1)!, bitmap);
        var blue = bitmap.GetPixel(60, 222);
        Assert(blue.B > blue.R + 50, "decoded synthetic moving rectangle and RGB conversion");
        for (int frame = 2; frame <= 12; frame++)
        {
            var (bytes, _) = await viewer.ReadVideo(ct);
            Assert(decoder.ConvertFrame(bytes, frame) is not null, "pipelined shared frame decodes");
        }
        var pending = viewer.ReadVideo(ct);
        Assert(await Task.WhenAny(pending, Task.Delay(200, ct)) != pending, "bounded subscriber window waits for a receipt");
        await viewer.AcknowledgeVideo(1, ct);
        var (next, _) = await pending;
        Assert(decoder.ConvertFrame(next, 13) is not null, "subscriber resumes after receipt");
        for (int frame = 2; frame <= 13; frame++) await viewer.AcknowledgeVideo(frame, ct);
        await using var second = await Remote.Open(connection, ct);
        var secondFormat = await second.BeginVideo(ct, width: 640, bitrate: 220_000);
        Assert(secondFormat.Width == format.Width, "spectator follows the existing shared profile");
        var (spectatorPacket, target) = await second.ReadVideo(ct);
        Assert(target > 0 && MediaFoundationVideoCodec.HasAnnexBStart(spectatorPacket), "spectator receives encoded shared video");
        await second.AcknowledgeVideo(1, ct);
        await using var third = await Remote.Open(connection, ct);
        var thirdFormat = await third.BeginVideo(ct, width: 320);
        Assert(thirdFormat.Width == format.Width, "third spectator joins the same stream");
    }
    static async Task TestMonitors(Connection connection, CancellationToken ct)
    {
        await WaitForNoViewers(connection, ct);
        var setup = new VideoSessionSetup();
        await using var input = await Remote.Open(connection, ct);
        var (initialVideo, initial) = await setup.OpenVideo(connection, 640, 0, null, ct);
        await using (initialVideo)
            Assert(initial.Monitor == "test-primary" && initial.Monitors?.Length == 2,
                "monitor list and primary default travel over the wire");
        await WaitForNoViewers(connection, ct);
        var (second, secondary) = await setup.OpenVideo(connection, 640, 0, "test-left", ct);
        await using (second)
        {
            Assert(secondary.SourceBounds == new Rectangle(-800, -120, 800, 600), "secondary monitor keeps its Windows origin");
            var center = Viewer.MapPoint(new Point(secondary.Width / 2, secondary.Height / 2),
                new Size(secondary.Width, secondary.Height), secondary);
            Assert(center == new Point(-400, 180), "input maps to a secondary monitor left of and above primary");
        }

        await WaitForNoViewers(connection, ct);
        var (combined, all) = await setup.OpenVideo(connection, 640, 0, DisplayLayout.All, ct);
        await using (combined)
        {
            Assert(all.Monitor == DisplayLayout.All && all.SourceBounds == new Rectangle(-800, -120, 2080, 840),
                "View All preserves the virtual desktop arrangement");
            var pixels = await ReadFirstFrame(combined, all, ct);
            var viewport = new Size(all.Width, all.Height);
            Point OnFrame(Point p) => new((p.X - all.OriginX) * all.Width / all.SourceWidth,
                (p.Y - all.OriginY) * all.Height / all.SourceHeight);
            int Luma(Point p) { var point = OnFrame(p); return pixels[point.Y * all.Width + point.X]; }
            var gap = new Point(400, -60);
            Assert(Luma(gap) <= 20 && Luma(new Point(400, 450)) > 26 && Luma(new Point(-500, 380)) > 26,
                "both monitors have video and physical gaps remain black");
            Assert(Viewer.MapPoint(OnFrame(gap), viewport, all, clamp: true) is null,
                "View All never maps clicks or drags into a monitor gap");
            Assert(Viewer.MapPoint(OnFrame(new Point(-500, 380)), viewport, all) is { X: < 0 },
                "View All maps valid input to its original display");
        }
        await WaitForNoViewers(connection, ct);
        var (fallback, primary) = await setup.OpenVideo(connection, 640, 0, "removed-monitor", ct);
        await using (fallback)
            Assert(primary.Monitor == "test-primary", "a missing display falls back to primary");
        Assert((await input.Call(new Request("status"), ct)).GetProperty("synthetic").GetBoolean(),
            "the original input connection remains usable across video switches");
    }

    static async Task TestViewerPresence(Connection connection, CancellationToken ct)
    {
        await WaitForNoViewers(connection, ct);
        await using var status = await Remote.Open(connection, ct);
        Assert(ViewerPresence.Read(await status.Call(new Request("status"), ct))?.Count == 0, "status probes are not viewers");
        await using (var first = await new VideoSessionSetup().Open(connection, 640, 550_000, ct))
        await using (var second = await new VideoSessionSetup().Open(connection, 320, 120_000, ct))
        {
            await first.Input.Call(new Request(ViewerRegistry.Register, Text: "First viewer"), ct);
            await second.Input.Call(new Request(ViewerRegistry.Register, Text: "Second viewer",
                ControlProof: new NestControlProof("unknown", "Impersonated", long.MaxValue, new string('A', 64))), ct);
            var presence = ViewerPresence.Read(await status.Call(new Request("status"), ct))!;
            Assert(presence.Count == 2 && presence.Controller is null, "two video viewers, no automatic control claim");
            Assert(presence.Viewers.Select(v => v.Name).Order().SequenceEqual(new[] { "First viewer", "Second viewer" }) &&
                presence.Viewers.All(v => !v.Verified), "input identities bind to video and forged proof is not trusted");
            await MustFail(async () => { await first.Input.Call(new Request(ViewerRegistry.Register, Text: "bad\nname"), ct); }, "Invalid viewer name");
        }
        await WaitForNoViewers(connection, ct);
    }

    static async Task WaitForNoViewers(Connection connection, CancellationToken ct)
    {
        await using var status = await Remote.Open(connection, ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        while ((await status.Call(new Request("status"), limit.Token)).GetProperty("viewerCount").GetInt32() != 0)
            await Task.Delay(30, limit.Token);
    }

    static async Task<byte[]> ReadFirstFrame(Remote video, VideoFormat format, CancellationToken ct)
    {
        using var decoder = new MediaFoundationVideoCodec(format.Width, format.Height, encode: false, hevc: format.IsHevc);
        int limit = format.IsHevc ? 2 : 1;
        for (int sequence = 1; sequence <= limit; sequence++)
        {
            var (packet, _) = await video.ReadVideo(ct);
            var pixels = decoder.ConvertFrame(packet, sequence);
            await video.AcknowledgeVideo(sequence, ct);
            if (pixels is not null) return pixels;
        }
        throw new InvalidOperationException("No decoded frame received.");
    }

    static async Task TestReconnect(CancellationToken ct)
    {
        int attempts = 0;
        await VideoReconnect.Run((connected, _) =>
        {
            if (++attempts == 1) throw new IOException("temporary outage");
            connected();
            return Task.CompletedTask;
        }, _ => { }, ct, TimeSpan.FromSeconds(2));
        Assert(attempts == 2, "temporary failures are retried");
        int finalAttempts = 0;
        try
        {
            await VideoReconnect.Run((_, token) => Task.Delay(Timeout.Infinite, token),
                remaining => { if (remaining == TimeSpan.Zero) finalAttempts++; }, ct,
                TimeSpan.FromMilliseconds(200));
            throw new Exception("Recovery did not time out.");
        }
        catch (TimeoutException) { }
        Assert(finalAttempts == 1, "the recovery boundary gets one bounded final attempt");
        attempts = 0;
        try
        {
            await VideoReconnect.Run((_, _) =>
            {
                attempts++;
                throw new AuthenticationException("certificate pin mismatch");
            }, _ => { }, ct);
            throw new Exception("Authentication failure was ignored.");
        }
        catch (AuthenticationException) { }
        Assert(attempts == 1, "authentication failure is not retried");
    }
    static void TestCodec()
    {
        const int width = 320, height = 176;
        using var encoder = new MediaFoundationVideoCodec(width, height, encode: true);
        using var decoder = new MediaFoundationVideoCodec(width, height, encode: false);
        var pixels = new byte[width * height * 3 / 2];
        pixels.AsSpan().Fill(128);
        for (int i = 0; i < 8; i++)
        {
            if (i == 4) encoder.SetBitrate(300_000);
            byte luma = (byte)(32 + i * 20);
            pixels.AsSpan(0, width * height).Fill(luma);
            var compressed = encoder.ConvertFrame(pixels, i) ?? throw new InvalidDataException("Encoder buffered a frame.");
            var decoded = decoder.ConvertFrame(compressed, i) ?? throw new InvalidDataException("Decoder buffered a frame.");
            Assert(Math.Abs(decoded[width * 10 + 10] - luma) < 12, "decoded frame contains expected luma");
        }
    }
    static void Assert(bool condition, string message) { if (!condition) throw new Exception("Self-test failed: " + message); }
    static async Task MustFail(Func<Task> action, string message)
    {
        try { await action(); } catch (InvalidOperationException ex) when (ex.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new Exception("Expected rejection: " + message);
    }
}
