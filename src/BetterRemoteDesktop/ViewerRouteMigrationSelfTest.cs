using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

internal static class ViewerRouteMigrationSelfTest
{
    private static int checks;
    internal static async Task Run()
    {
        var clock = new Clock();
        var saved = new Connection("advertised.example.test", 47990, new string('A', 64), "fixture-access")
        { Route = "local-first", Cloud = [new("Fixture relay", "ws://127.0.0.1:1/relay", "fixture", "fixture-relay-access")] };
        var route = new ViewerRouteMigration(saved, clock, () => false);
        Check(route.Automatic && route.OpeningConnection == saved, "local-first keeps its initial direct-then-relay policy");
        Check(!new ViewerRouteMigration(saved with { Route = "cloud" }, proxyConfigured: () => false).Automatic &&
            !new ViewerRouteMigration(saved with { Route = "direct" }, proxyConfigured: () => false).Automatic &&
            !new ViewerRouteMigration(saved with { Cloud = [] }, proxyConfigured: () => false).Automatic,
            "explicit Cloud-only, Direct-only and absent relay settings never enable automatic migration");
        Check(!new ViewerRouteMigration(saved, proxyConfigured: () => true).Automatic, "mandatory proxy policy disables LAN migration");
        Check(route.DirectConnection.Host == saved.Host && route.DirectConnection.Port == saved.Port &&
            route.DirectConnection.Fingerprint == saved.Fingerprint && route.DirectConnection.Token == saved.Token &&
            route.DirectConnection.Cloud.SequenceEqual(saved.Cloud) && route.DirectConnection.Route == "direct",
            "direct candidates use only the saved target, TLS pin and existing authorization");
        route.DirectFailed();
        Check(route.OpeningConnection.Route == "cloud", "failed direct session recovers over relay rather than repeatedly choosing broken direct video");
        clock.Advance(TimeSpan.FromSeconds(31));
        Check(!route.CoolingDown && route.OpeningConnection == saved, "direct recovery cooldown expires without permanently changing the saved route");
        route.DirectFailed(); clock.Advance(TimeSpan.FromSeconds(31));
        Check(route.CoolingDown, "repeated legacy direct failures double the backoff instead of probing every thirty seconds");
        clock.Advance(TimeSpan.FromSeconds(30));
        Check(!route.CoolingDown, "exponential direct retry backoff eventually permits recovery");
        Check(!ViewerRouteMigration.Transient(new HostIdentityException(new AuthenticationException())) &&
            !ViewerRouteMigration.Transient(new HostAccessException(new Exception())) &&
            !ViewerRouteMigration.Transient(new ProxyDeniedException("Fixture denied")), "identity, access and mandatory-proxy refusals do not become recovery fallback");

        TestDirectRecoveryWindow(saved);

        int retryWaits = 0, retryOpens = 0;
        var retryClock = new Clock();
        var retry = new ViewerRouteMigration(saved, retryClock, () => false, (_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (++retryWaits == 3) retryClock.Advance(TimeSpan.FromSeconds(31));
            return Task.CompletedTask;
        });
        using var retryLimit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using (var recovered = await retry.WaitForDirect<Candidate>(_ =>
        {
            if (++retryOpens == 1) throw new SocketException((int)SocketError.ConnectionRefused);
            return Task.FromResult(new Candidate());
        }, () => true, retryLimit.Token))
            Check(retryWaits == 3 && retryOpens == 2 && !recovered.Disposed,
                "failed background probes stay isolated and wait through cooldown before retrying");

        var work = new ViewerRouteWork();
        using (default(ViewerRouteWork.Scope)) { }
        Check(work.Idle, "default passive route-work scope leaves migration idle");
        var dequeued = Channel.CreateUnbounded<string>(); dequeued.Writer.TryWrite("in-flight command"); dequeued.Reader.TryRead(out _);
        var outstanding = work.Enter(); int waits = 0, opens = 0;
        var waitIntervals = new List<TimeSpan>();
        var operationRoute = new ViewerRouteMigration(saved, proxyConfigured: () => false, delay: (interval, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            waitIntervals.Add(interval);
            if (++waits == 2) { Check(opens == 0 && !dequeued.Reader.TryPeek(out _), "an already-dequeued pending command blocks migration despite an empty queue and elapsed idle threshold"); outstanding.Dispose(); }
            return Task.CompletedTask;
        });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var accepted = await operationRoute.WaitForDirect(_ => { opens++; return Task.FromResult(new Candidate()); }, () => work.Idle, limit.Token);
        Check(opens == 1 && waits == 2 && waitIntervals.Count == 2 &&
            waitIntervals[0] == ViewerRouteMigration.ProbeInterval &&
            waitIntervals[1] == ViewerRouteMigration.IdleRecheckInterval && !accepted.Disposed,
            "migration waits for outstanding work, rechecks promptly once busy clears, and transfers ownership of one ready candidate");
        await accepted.DisposeAsync();

        var first = new Candidate(); var second = new Candidate(); bool idle = true; opens = waits = 0;
        route = new(saved, proxyConfigured: () => false, delay: (_, _) => { if (++waits == 2) idle = true; return Task.CompletedTask; });
        accepted = await route.WaitForDirect(_ => { opens++; if (opens == 1) idle = false; return Task.FromResult(opens == 1 ? first : second); }, () => idle, limit.Token);
        Check(first.Disposed && ReferenceEquals(accepted, second) && !second.Disposed, "input starting during candidate setup discards that candidate without disturbing the active session");
        await accepted.DisposeAsync();

        using (var canceled = new CancellationTokenSource())
        {
            var unused = new Candidate(); route = new(saved, proxyConfigured: () => false, delay: (_, _) => Task.CompletedTask);
            bool refused = false;
            try { await route.WaitForDirect(_ => { canceled.Cancel(); return Task.FromResult(unused); }, () => true, canceled.Token); }
            catch (OperationCanceledException) { refused = true; }
            Check(refused && unused.Disposed, "closing during authenticated candidate preparation disposes the unused connection");
        }
        var late = new TaskCompletionSource<Candidate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = ViewerRouteMigration.DisposeUnused(late.Task, handedOff: false);
        var orphan = new Candidate(); late.SetResult(orphan); await cleanup;
        Check(orphan.Disposed, "a candidate completing after another session task wins is disposed");
        var adopted = new Candidate(); await ViewerRouteMigration.DisposeUnused(Task.FromResult(adopted), handedOff: true);
        Check(!adopted.Disposed, "candidate cleanup never disposes a session already handed to its new owner"); await adopted.DisposeAsync();

        bool proxy = false; var blocked = new Candidate();
        using (var canceled = new CancellationTokenSource())
        {
            waits = 0; route = new(saved, proxyConfigured: () => proxy, delay: (_, _) => { if (++waits == 2) canceled.Cancel(); return Task.CompletedTask; });
            try { await route.WaitForDirect(_ => { proxy = true; return Task.FromResult(blocked); }, () => true, canceled.Token); }
            catch (OperationCanceledException) { }
            Check(blocked.Disposed, "a proxy-policy change during candidate setup prevents the switch");
        }
        await TestAuthenticatedTransport();
        Viewer.TestRouteQueueCleanup();
        Console.WriteLine($"Route migration self-test passed: {checks} checks.");
    }

    private static void TestDirectRecoveryWindow(Connection saved)
    {
        var clock = new Clock();
        var policy = new ViewerRouteMigration(saved, clock, () => false);
        policy.DirectReady();
        clock.Advance(TimeSpan.FromSeconds(20));
        policy.DirectFailed(recoverInPlace: true);
        Check(policy.OpeningConnection.Route == "direct" && policy.DirectRecoveryRemaining == TimeSpan.FromSeconds(10),
            "an interrupted direct session gets ten seconds of direct-only recovery before cloud fallback");
        clock.Advance(TimeSpan.FromSeconds(3)); policy.DirectFailed();
        Check(policy.OpeningConnection.Route == "direct" && policy.DirectRecoveryRemaining == TimeSpan.FromSeconds(7),
            "failed direct reopening attempts cannot restart the ten-second deadline");
        policy.DirectReady(); clock.Advance(TimeSpan.FromSeconds(2)); policy.DirectFailed(recoverInPlace: true);
        Check(policy.DirectRecoveryRemaining == TimeSpan.FromSeconds(5),
            "a briefly recovered but unstable direct stream keeps the original fallback deadline");
        clock.Advance(TimeSpan.FromSeconds(4.999));
        Check(policy.OpeningConnection.Route == "direct", "cloud fallback is forbidden before the whole grace window expires");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Check(policy.OpeningConnection.Route == "cloud" && policy.DirectRecoveryRemaining == TimeSpan.Zero,
            "cloud fallback becomes available at the ten-second boundary");
        clock.Advance(TimeSpan.FromSeconds(31));
        Check(policy.OpeningConnection == saved,
            "retries within one direct recovery window count as one outage for background backoff");

        policy.DirectReady(); policy.DirectFailed(recoverInPlace: true);
        clock.Advance(TimeSpan.FromSeconds(2)); policy.DirectReady();
        clock.Advance(TimeSpan.FromSeconds(10));
        Check(policy.OpeningConnection == saved && policy.DirectRecoveryRemaining == TimeSpan.Zero,
            "a stable recovered direct stream cannot inherit an expired fallback timer during a later video restart");
        policy.DirectFailed(recoverInPlace: true);
        Check(policy.DirectRecoveryRemaining == TimeSpan.FromSeconds(10),
            "ten seconds of healthy direct video earns a fresh recovery window for a later outage");
        policy.SelectManualRoute("cloud");
        Check(policy.OpeningConnection.Route == "cloud" && policy.DirectRecoveryRemaining == TimeSpan.Zero,
            "an explicit cloud selection cancels direct recovery immediately");
        var directOnly = new ViewerRouteMigration(saved with { Route = "direct" }, clock, () => false);
        directOnly.DirectFailed(recoverInPlace: true);
        Check(directOnly.OpeningConnection.Route == "direct" && directOnly.DirectRecoveryRemaining == TimeSpan.Zero,
            "direct-only policy never gains cloud fallback");
        Check(!ViewerRouteMigration.RouteFailure(new HevcDecodeException(new InvalidDataException())) &&
            !ViewerRouteMigration.RouteFailure(new VideoDetailUnavailableException(new InvalidOperationException())) &&
            !ViewerRouteMigration.RouteFailure(new VideoCodecFallbackException("Synthetic codec fallback", new InvalidOperationException())) &&
            ViewerRouteMigration.RouteFailure(new SocketException((int)SocketError.ConnectionReset)) &&
            ViewerRouteMigration.RouteFailure(new VideoStartupTimeoutException()),
            "codec and profile recovery retain their route while transport and video delivery failures use the recovery window");
        var local = new ViewerRouteMigration(saved, clock, () => false);
        local.DirectReady(saved with { Host = "192.0.2.27", Port = 48001, Token = "must-not-replace-authorization" });
        local.DirectFailed(recoverInPlace: true);
        Check(local.OpeningConnection == saved with { Host = "192.0.2.27", Port = 48001, Route = "direct" } &&
            local.DirectConnection == saved with { Route = "direct" },
            "direct recovery retries the actual verified LAN endpoint while preserving saved credentials and background discovery policy");
    }

    private static async Task TestAuthenticatedTransport()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-route-fixture-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource();
        Task? hosting = null;
        try
        {
            var reserve = new TcpListener(IPAddress.Loopback, 0); reserve.Start(); int port = ((IPEndPoint)reserve.LocalEndpoint).Port; reserve.Stop();
            var identity = Identity.Create(root, port);
            hosting = new Host(root, IPAddress.Loopback, true, false, false).Run(stop.Token);
            var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            Remote? existing = null;
            while (existing is null)
            {
                try { existing = await Remote.Open(connection, limit.Token); }
                catch (SocketException) { await Task.Delay(50, limit.Token); }
            }
            await using (existing)
            {
                foreach (var incorrect in new[] { connection with { Fingerprint = new string('0', 64) }, connection with { Token = new string('0', 64) } })
                {
                    using var endProbe = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                    var policy = new ViewerRouteMigration(incorrect with { Route = "local-first", Cloud = [new("Fixture", "ws://127.0.0.1:1/relay", "fixture", "fixture")] },
                        proxyConfigured: () => false, delay: (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
                    bool refused = false;
                    try
                    {
                        await policy.WaitForDirect(async ct =>
                        {
                            try { return await Remote.Open(policy.DirectConnection, ct); }
                            catch { endProbe.Cancel(); throw; }
                        }, () => true, endProbe.Token);
                    }
                    catch (Exception ex) when (ex is HostIdentityException or HostAccessException) { refused = true; }
                    var stillWorking = await existing.Call(new Request("status"), limit.Token);
                    Check(refused && stillWorking.GetProperty("synthetic").GetBoolean(), "real TLS/authentication refusal leaves the existing authenticated session usable");
                }
                var directPolicy = new ViewerRouteMigration(connection with { Route = "local-first", Cloud = [new("Fixture", "ws://127.0.0.1:1/relay", "fixture", "fixture")] },
                    proxyConfigured: () => false, delay: (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
                await using var candidate = await directPolicy.WaitForDirect(ct => Remote.Open(directPolicy.DirectConnection, ct), () => true, limit.Token);
                var status = await candidate.Call(new Request("status"), limit.Token);
                Check(!candidate.UsesRelay && status.GetProperty("synthetic").GetBoolean() && status.GetProperty("presence").GetProperty("controller").ValueKind == System.Text.Json.JsonValueKind.Null,
                    "real saved-target direct candidate authenticates without claiming control or sending input");

                var originalSetup = new VideoSessionSetup { EnableFocusVideo = true, AllowHevc = false };
                await using var original = await originalSetup.Open(connection with { Route = "local-first",
                    Cloud = directPolicy.DirectConnection.Cloud }, 640, 550_000, limit.Token);
                Check(original.Video.PinnedRoute == connection with { Route = "direct", Cloud = directPolicy.DirectConnection.Cloud },
                    "video replacement pins the authenticated active direct endpoint instead of rerunning local-first fallback");
                var preparedSetup = new VideoSessionSetup { EnableFocusVideo = true, AllowHevc = false };
                await using var prepared = await directPolicy.WaitForDirect(ct => preparedSetup.OpenPrepared(directPolicy.DirectConnection, 640, 550_000, ct), () => true, limit.Token);
                Check(ReferenceEquals(original.Setup, originalSetup) && ReferenceEquals(prepared.Setup, preparedSetup) &&
                    !ReferenceEquals(original.Setup, prepared.Setup) && original.Input.ViewerLink != prepared.Input.ViewerLink &&
                    !prepared.Input.UsesRelay && !prepared.Video.UsesRelay,
                    "full candidate video setup uses independent input/video authentication and viewer linkage beside the existing stream");
                await ReadFrame(original, limit.Token);
                await ReadFrame(prepared, limit.Token, preparedCandidate: true);
                Check((await original.Input.Call(new Request("status"), limit.Token)).GetProperty("presence").GetProperty("controller").ValueKind == System.Text.Json.JsonValueKind.Null,
                    "both prepared and existing video sessions decode synthetic frames without taking control");
            }
        }
        finally
        {
            stop.Cancel();
            if (hosting is not null) try { await hosting; } catch (OperationCanceledException) { }
            if (Directory.Exists(root))
            {
                if (Path.GetDirectoryName(Path.GetFullPath(root)) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
                    !Path.GetFileName(root).StartsWith("bird-route-fixture-", StringComparison.Ordinal)) throw new IOException("Unexpected fixture cleanup path.");
                Directory.Delete(root, recursive: true);
            }
        }
    }
    private static async Task ReadFrame(VideoSession session, CancellationToken ct, bool preparedCandidate = false)
    {
        using var played = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var frames = new List<long>();
        var prepared = session.TakePreparedVideo();
        if (preparedCandidate) Check(prepared is not null, "the real authenticated candidate owns a decoded first frame before the original connection closes");
        try
        {
            if (prepared is not null) await prepared.Play(Present, played.Token);
            else await VideoStream.Play(session.Video, session.Format, Present, played.Token);
        }
        catch (OperationCanceledException) when (frames.Count != 0 && !ct.IsCancellationRequested) { }
        finally { if (prepared is not null) await prepared.DisposeAsync(); }
        if (frames.Count == 0) throw new InvalidOperationException("No synthetic video frame decoded.");
        if (preparedCandidate) Check(frames.SequenceEqual([1L, 2L]), "prepared TLS video presents its buffered frame and decodes the following frame with continuous reader and receipts");
        void Present(DecodedFrame frame)
        { frames.Add(frame.Sequence); if (frames.Count == (preparedCandidate ? 2 : 1)) played.Cancel(); }
    }
    private sealed class Candidate : IAsyncDisposable
    { internal bool Disposed; public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; } }
    private sealed class Clock : TimeProvider
    { private long ticks; public override long TimestampFrequency => TimeSpan.TicksPerSecond; public override long GetTimestamp() => ticks; internal void Advance(TimeSpan amount) => ticks += amount.Ticks; }
    internal static void Check(bool ok, string message)
    { if (!ok) throw new InvalidOperationException(message); checks++; Console.WriteLine("PASS " + message); }
}

public sealed partial class Viewer
{
    internal static void TestRouteQueueCleanup()
    {
        var queue = Channel.CreateUnbounded<InputWork>();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Writer.TryWrite(new InputWork(new Request("text", Text: "fixture-never-replayed"), 1, Completion: completion));
        DiscardPendingInputs(queue);
        ViewerRouteMigrationSelfTest.Check(completion.Task.IsCanceled && !queue.Reader.TryRead(out _) &&
            !queue.Writer.TryWrite(new InputWork(new Request("text", Text: "late-fixture"), 2)),
            "session handoff cancels queued completions and closes old writers rather than replaying input");
    }
}
