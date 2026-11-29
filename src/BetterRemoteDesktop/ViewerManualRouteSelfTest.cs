using System.Security.Authentication;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

internal static class ViewerManualRouteSelfTest
{
    internal static async Task Run()
    {
        var saved = new Connection("saved.example.test", 47990, new string('A', 64), "fixture-token")
        { Route = "cloud", Cloud = [new("Fixture", "ws://127.0.0.1:1/relay", "fixture", "fixture-key")] };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requests = new ViewerManualRoutes(); requests.TryRequest("direct");
        var policy = new ViewerRouteMigration(saved, proxyConfigured: () => false, delay: (_, _) => Task.CompletedTask);
        await using (var ready = await policy.WaitForRoute((target, _) =>
        {
            Check(target == saved with { Route = "direct" }, "explicit direct attempts use the exact saved host, TLS pin and authorization even when saved policy is Cloud only");
            return Task.FromResult(new Candidate());
        }, () => true, limit.Token, requests))
        {
            Check(ReferenceEquals(ready.Request, requests.Current) && !ready.Session.Disposed, "a prepared manual candidate remains pending until its owner adopts it");
            policy.SelectManualRoute(ready.Request!.Route); requests.Finish(ready.Request);
            Check(saved.Route == "cloud" && policy.OpeningConnection.Route == "direct", "manual selection changes only the running session's route preference");
            policy.DirectFailed();
            Check(policy.OpeningConnection.Route == "cloud", "a manually selected direct session still recovers through relay after a direct failure");
            policy.SelectManualRoute("cloud"); Check(!policy.Automatic && policy.OpeningConnection.Route == "cloud", "manual Cloud selection suppresses automatic migration back to direct for this session");
        }
        requests = new(); policy = new(saved, proxyConfigured: () => false, delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        var wake = policy.WaitForRoute((_, _) => Task.FromResult(new Candidate()), () => true, limit.Token, requests);
        requests.TryRequest("direct");
        await using (var ready = await wake) Check(ready.Request?.Route == "direct", "clicking a route wakes a sleeping automatic-probe timer immediately");

        requests = new(); requests.TryRequest("direct"); bool idle = false; int waits = 0, opens = 0;
        var first = new Candidate(); var second = new Candidate();
        policy = new(saved, proxyConfigured: () => false, delay: (_, _) => { waits++; idle = true; return Task.CompletedTask; });
        await using (var ready = await policy.WaitForRoute((_, _) =>
        { if (++opens == 1) idle = false; return Task.FromResult(opens == 1 ? first : second); }, () => idle, limit.Token, requests))
            Check(waits == 2 && opens == 2 && first.Disposed && ReferenceEquals(ready.Session, second), "manual switches wait for outstanding work and discard candidates when input resumes during preparation");

        requests = new(); requests.TryRequest("direct"); var originalRequest = requests.Current; opens = 0;
        first = new(); second = new(); policy = new(saved, proxyConfigured: () => false, delay: (_, _) => Task.CompletedTask);
        await using (var ready = await policy.WaitForRoute((_, _) =>
        {
            if (++opens == 1) { requests.Cancel(); requests.TryRequest("direct"); }
            return Task.FromResult(opens == 1 ? first : second);
        }, () => true, limit.Token, requests))
            Check(first.Disposed && ReferenceEquals(ready.Session, second) && !ReferenceEquals(ready.Request, originalRequest),
                "Cancel followed by the same new route cannot adopt an older in-flight candidate");

        requests = new(); opens = 0; first = new(); second = new();
        policy = new(saved with { Route = "local-first" }, proxyConfigured: () => false, delay: (_, _) => Task.CompletedTask);
        await using (var ready = await policy.WaitForRoute((target, _) =>
        {
            if (++opens == 1) requests.TryRequest("cloud");
            return Task.FromResult(opens == 1 ? first : second);
        }, () => true, limit.Token, requests))
            Check(first.Disposed && ready.Request?.Route == "cloud" && ReferenceEquals(ready.Session, second), "an explicit manual request takes priority over an automatic candidate already being prepared");

        using (var failed = CancellationTokenSource.CreateLinkedTokenSource(limit.Token))
        {
            requests = new(); requests.TryRequest("direct"); int attempts = 0; bool kept = false;
            policy = new(saved, proxyConfigured: () => false, delay: (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
            try
            {
                await policy.WaitForRoute<Candidate>((_, _) => { attempts++; throw new HostIdentityException(new AuthenticationException("Fixture pin refused")); },
                    () => true, failed.Token, requests, message => { kept = message.Contains("current connection was kept"); if (kept) failed.Cancel(); });
            }
            catch (OperationCanceledException) when (failed.IsCancellationRequested) { }
            Check(attempts == 1 && kept && requests.Current is null, "manual TLS refusal reports retained connection, clears the request and does not retry or bypass identity");
        }
        using (var blocked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token))
        {
            requests = new(); requests.TryRequest("direct"); opens = 0;
            policy = new(saved, proxyConfigured: () => true, delay: (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
            try { await policy.WaitForRoute((_, _) => { opens++; return Task.FromResult(new Candidate()); }, () => true, blocked.Token, requests, _ => blocked.Cancel()); }
            catch (OperationCanceledException) when (blocked.IsCancellationRequested) { }
            Check(opens == 0 && requests.Current is null && policy.CanTry("cloud"), "manual direct switching respects mandatory proxy policy while Cloud remains available");
        }
        requests = new();
        Check(!requests.TryRequest("unknown") && requests.TryRequest("cloud") && !requests.TryRequest("direct"), "only one explicit valid route request can be pending");
        Console.WriteLine("Manual route switch self-test passed.");
    }
    private sealed class Candidate : IAsyncDisposable
    { internal bool Disposed; public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; } }
    internal static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}

public sealed partial class Viewer
{
    internal static void TestManualRouteUi()
    {
        var previousContext = SynchronizationContext.Current;
        var connection = new Connection("127.0.0.1", 1, new string('A', 64), "fixture-token")
        { Cloud = [new("Fixture", "ws://127.0.0.1:1/relay", "fixture", "fixture-key")] };
        using var viewer = new Viewer(connection, "Fixture", tabbed: true);
        viewer.activeRoute = connection with { Host = "192.0.2.27", Route = "direct" };
        ViewerManualRouteSelfTest.Check(viewer.HostAboutConnection.Host == "192.0.2.27" && viewer.SavedDirectAddress == "127.0.0.1:1",
            "About reads the active local route while retaining the original direct address for diagnosis");
        viewer.activeRoute = null;
        ViewerManualRouteSelfTest.Check(!viewer.RequestRouteSwitch("direct"), "offline Viewer refuses a manual switch");
        var queue = Channel.CreateUnbounded<InputWork>(); viewer.inputs = queue; viewer.frame = new(64, 64, 64, 64, 0, 0);
        viewer.routeMenu.GetType().GetMethod("OnOpening", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(viewer.routeMenu, [new System.ComponentModel.CancelEventArgs()]);
        ViewerManualRouteSelfTest.Check(viewer.routeIndicator.AccessibleRole != AccessibleRole.StaticText && viewer.tryCloud.Enabled && viewer.tryDirect.Enabled,
            "connected Viewer offers accessible route button and both available route actions");
        viewer.tryCloud.PerformClick();
        ViewerManualRouteSelfTest.Check(viewer.manualRoutes.Current?.Route == "cloud" && !queue.Reader.TryPeek(out _) && !viewer.controlGranted,
            "route action queues only a transport request without input or control acquisition");
        ViewerManualRouteSelfTest.Check(viewer.routeIndicator.Text == "Waiting…" && viewer.RouteDescription.Contains("Waiting to try cloud"),
            "pending route switch is visible on the toolbar and session description");
        viewer.SetRouteNotice("Could not switch to direct. Your current connection was kept. Saved address unavailable.");
        ViewerManualRouteSelfTest.Check(viewer.routeIndicator.Text == "Switch not completed" && viewer.RouteDescription.Contains("Saved address unavailable"),
            "failed route switch retains visible feedback and its actionable reason");
        viewer.routeMenu.GetType().GetMethod("OnOpening", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(viewer.routeMenu, [new System.ComponentModel.CancelEventArgs()]);
        viewer.cancelRoute.PerformClick();
        ViewerManualRouteSelfTest.Check(viewer.manualRoutes.Current is null && viewer.status.Text?.Contains("canceled") == true, "pending switch has a cancel action which keeps the session");
        viewer.inputs = null; viewer.frame = null;
        SynchronizationContext.SetSynchronizationContext(previousContext);
    }
}
