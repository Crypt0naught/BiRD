using System.Net.Sockets;
using System.Security.Authentication;
using System.Diagnostics;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

// Only retry the saved endpoint. No address discovery, policy override or input
// commands are part of a candidate connection. The owner adopts or disposes it.
internal sealed class ViewerRouteMigration(Connection connection, TimeProvider? clock = null,
    Func<bool>? proxyConfigured = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Func<bool> proxy = proxyConfigured ?? (() => ProxyTransport.EnvironmentProxy() is not null);
    private readonly Func<TimeSpan, CancellationToken, Task> wait = delay ?? Task.Delay;
    private long? directFailedAt;
    private int directFailures;
    private long? directRecoveryAt, directReadyAt;
    private Connection? activeDirect;
    private string? manualRoute;
    private LocalNetworkAddress[]? latestLocalNetworks = connection.LocalNetworks;
    private long lastLocalRefreshAt;
    private readonly object wakeGate = new();
    private TaskCompletionSource wakeSignal = NewWake();
    private string? lastProbeStatus;
    private long lastProbeAt;
    internal static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan IdleRecheckInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan RecoveryDelay = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan DirectRecoveryWindow = TimeSpan.FromSeconds(10);
    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal void Wake()
    {
        lock (wakeGate) wakeSignal.TrySetResult();
    }
    private Task WaitWake()
    {
        lock (wakeGate) return wakeSignal.Task;
    }
    private void ClearWake()
    {
        lock (wakeGate) if (wakeSignal.Task.IsCompleted) wakeSignal = NewWake();
    }
    internal string DescribeStatus(bool usingRelay)
    {
        if (!usingRelay) return "Connected directly";
        if (proxy()) return "Disabled (proxy configured)";
        if (manualRoute == "cloud") return "Paused (manual Cloud selection)";
        if (connection.Cloud.Length == 0) return "Unavailable (no relay)";
        if (connection.Route != "local-first" && manualRoute != "direct")
            return $"Disabled (saved route is {connection.Route})";
        if (CoolingDown && directFailedAt is { } failedAt)
        {
            int left = Math.Max(1, (int)Math.Ceiling((RecoveryBackoff - time.GetElapsedTime(failedAt)).TotalSeconds));
            string detail = lastProbeStatus is { Length: > 0 } ? $" · {lastProbeStatus}" : "";
            return $"Cooling down ({left}s left){detail}";
        }
        if (lastProbeStatus is { Length: > 0 })
        {
            string ago = lastProbeAt != 0 ? $" ({Math.Max(0, (int)time.GetElapsedTime(lastProbeAt).TotalSeconds)}s ago)" : "";
            return lastProbeStatus + ago;
        }
        return "Waiting for first direct LAN check";
    }
    internal bool Automatic => manualRoute != "cloud" && (connection.Route == "local-first" || manualRoute == "direct") && connection.Cloud.Length > 0 && !proxy();
    private TimeSpan RecoveryBackoff => TimeSpan.FromSeconds(Math.Min(60, RecoveryDelay.TotalSeconds * Math.Pow(2, Math.Min(5, Math.Max(0, directFailures - 1)))));
    internal bool CoolingDown => directFailedAt is { } at && time.GetElapsedTime(at) < RecoveryBackoff;
    internal TimeSpan DirectRecoveryRemaining => directRecoveryAt is { } at
        ? TimeSpan.FromTicks(Math.Max(0, (DirectRecoveryWindow - time.GetElapsedTime(at)).Ticks)) : TimeSpan.Zero;
    internal Connection OpeningConnection
    {
        get
        {
            ClearStableRecovery();
            if (Automatic && directRecoveryAt is not null)
            {
                if (DirectRecoveryRemaining > TimeSpan.Zero) return activeDirect ?? DirectConnection;
                FinishDirectRecovery();
            }
            return Automatic && CoolingDown ? connection with { Route = "cloud" } :
                manualRoute is { } route ? connection with { Route = route } : connection;
        }
    }
    internal Connection DirectConnection => connection with { Route = "direct" };
    internal bool CanTry(string route) => route == "direct" ? !proxy() : route == "cloud" && connection.Cloud.Length > 0;
    internal void SelectManualRoute(string route)
    { manualRoute = route; directFailedAt = directRecoveryAt = directReadyAt = null; activeDirect = null; directFailures = 0; }
    internal void DirectReady(Connection? target = null)
    {
        if (target is not null) activeDirect = connection with { Host = target.Host, Port = target.Port, Route = "direct" };
        directReadyAt = time.GetTimestamp();
    }
    internal void DirectFailed(bool recoverInPlace = false)
    {
        if (!Automatic) return;
        // A brief recovery does not restart the deadline. A stable direct stream
        // earns a fresh window for a later, separate interruption.
        ClearStableRecovery();
        directReadyAt = null;
        if (directRecoveryAt is not null)
        {
            if (DirectRecoveryRemaining == TimeSpan.Zero) FinishDirectRecovery();
            return;
        }
        if (recoverInPlace) directRecoveryAt = time.GetTimestamp();
        else FinishDirectRecovery();
    }
    private void FinishDirectRecovery()
    { directRecoveryAt = directReadyAt = null; activeDirect = null; directFailedAt = time.GetTimestamp(); directFailures++; }
    private void ClearStableRecovery()
    {
        if (directReadyAt is { } ready && time.GetElapsedTime(ready) >= DirectRecoveryWindow)
            directRecoveryAt = directFailedAt = null;
    }
    internal static bool RouteFailure(Exception ex) => Transient(ex) &&
        ex is not (HevcDecodeException or VideoDetailUnavailableException or VideoCodecFallbackException);
    internal static bool Transient(Exception ex) => ex is not (ProxyDeniedException or HostIdentityException or HostAccessException) &&
        ex is IOException or SocketException or OperationCanceledException;

    internal async Task<T> WaitForDirect<T>(Func<CancellationToken, Task<T>> open,
        Func<bool> idle, CancellationToken ct) where T : class, IAsyncDisposable
        => (await WaitForRoute((_, token) => open(token), idle, ct)).Session;

    internal async Task<ViewerRouteCandidate<T>> WaitForRoute<T>(Func<Connection, CancellationToken, Task<T>> open,
        Func<bool> idle, CancellationToken ct, ViewerManualRoutes? manual = null, Action<string>? notice = null) where T : class, IAsyncDisposable
    {
        var nextWait = ProbeInterval;
        while (true)
        {
            if (manual?.Current is null)
            {
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var interval = wait(nextWait, tick.Token);
                var woken = WaitWake();
                await (manual is null ? Task.WhenAny(interval, woken) : Task.WhenAny(interval, manual.Requested, woken));
                ClearWake();
                tick.Cancel();
                try { await interval; } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            nextWait = ProbeInterval;
            ct.ThrowIfCancellationRequested();
            var request = manual?.Current;
            string mode = request?.Route ?? "direct";
            if (request is not null)
            {
                if (!CanTry(mode)) { manual!.Finish(request); notice?.Invoke("That route is unavailable under the current connection or proxy settings."); continue; }
                if (!idle()) { notice?.Invoke("Waiting for input and transfers to finish before trying " + mode + "…"); await wait(TimeSpan.FromMilliseconds(100), ct); continue; }
                notice?.Invoke("Checking the " + mode + " connection. Your current connection stays open…");
            }
            else
            {
                if (!Automatic || CoolingDown) continue;
                if (!idle())
                {
                    lastProbeStatus = "Waiting for input, visibility, or transfer to settle";
                    lastProbeAt = 0;
                    nextWait = IdleRecheckInterval;
                    continue;
                }
            }
            T? candidate = null;
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromSeconds(10));
                var target = connection with { Route = mode };
                if (mode == "direct")
                {
                    lastProbeStatus = "Checking direct LAN connection…";
                    lastProbeAt = time.GetTimestamp();
                    if (connection.RefreshLocalNetworks is { } refresh &&
                        (latestLocalNetworks is not { Length: > 0 } || lastLocalRefreshAt == 0 ||
                         time.GetElapsedTime(lastLocalRefreshAt) >= TimeSpan.FromSeconds(30)))
                    {
                        lastLocalRefreshAt = time.GetTimestamp();
                        try
                        {
                            if (await refresh(attempt.Token) is { Length: > 0 } fresh)
                                latestLocalNetworks = fresh;
                        }
                        catch (Exception) when (!ct.IsCancellationRequested) { /* Keep existing hints on transient Nest refresh errors. */ }
                    }
                    if (latestLocalNetworks is { Length: > 0 } hints)
                    {
                        var local = await QuietLocalProbe.Shared.ProbeDirect(new(hints, connection.Port, connection.Fingerprint), attempt.Token);
                        if (!local.Verified)
                        {
                            lastLocalRefreshAt = 0;
                            lastProbeStatus = local.Description;
                            lastProbeAt = time.GetTimestamp();
                            if (request is not null) { manual!.Finish(request); notice?.Invoke(local.Description); }
                            continue;
                        }
                        target = target with { Host = local.Address!, LocalNetworks = hints };
                    }
                }
                candidate = await open(target, attempt.Token);
                ct.ThrowIfCancellationRequested();
                // Input, policy or the desktop may have changed while TLS/video
                // setup was in flight. Leave the established stream intact.
                if (!idle() || (request is null ? !Automatic || manual?.Current is not null : !ReferenceEquals(manual?.Current, request) || !CanTry(mode)))
                {
                    if (request is null)
                    {
                        lastProbeStatus = "Direct candidate deferred by active input";
                        lastProbeAt = time.GetTimestamp();
                        nextWait = IdleRecheckInterval;
                    }
                    continue;
                }
                lastProbeStatus = "Direct connection ready";
                lastProbeAt = time.GetTimestamp();
                var ready = candidate; candidate = null; return new(ready, request);
            }
            catch (ViewerMediaSuspendedException) when (!ct.IsCancellationRequested)
            { /* A hidden tab is not evidence that the candidate route failed. */ }
            catch (Exception ex) when (!ct.IsCancellationRequested && (ex is IOException or InvalidDataException or SocketException or
                OperationCanceledException or AuthenticationException or InvalidOperationException or ArgumentException || VideoCodecSupport.IsCodecFailure(ex)))
            {
                // A failed direct probe must not tear down a healthy relay stream,
                // and identity/access failures must never bypass authentication.
                lastLocalRefreshAt = 0;
                lastProbeStatus = $"Direct check failed: {ex.Message}";
                lastProbeAt = time.GetTimestamp();
                if (request is not null)
                {
                    if (ReferenceEquals(manual!.Current, request))
                    {
                        manual.Finish(request);
                        notice?.Invoke("Could not switch to " + mode + ". Your current connection was kept. " + ex.Message);
                    }
                }
                else DirectFailed();
            }
            finally { if (candidate is not null) await candidate.DisposeAsync(); }
        }
    }

    internal static async Task DisposeUnused<T>(Task<T>? pending, bool handedOff) where T : IAsyncDisposable
    {
        if (pending is null) return;
        try { var candidate = await pending; if (!handedOff) await candidate.DisposeAsync(); }
        catch (Exception) { /* The selected session task or cancellation owns the failure. */ }
    }
}

internal sealed record ViewerRouteCandidate<T>(T Session, ViewerManualRoutes.Request? Request) : IAsyncDisposable where T : IAsyncDisposable
{ public ValueTask DisposeAsync() => Session.DisposeAsync(); }

internal sealed class ViewerManualRoutes
{
    internal sealed record Request(string Route);
    private readonly object gate = new();
    private Request? current;
    private TaskCompletionSource signal = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Request? Current { get { lock (gate) return current; } }
    internal Task Requested { get { lock (gate) return signal.Task; } }
    internal bool TryRequest(string route)
    {
        if (route is not ("direct" or "cloud")) return false;
        lock (gate)
        {
            if (current is not null) return false;
            current = new(route); signal.TrySetResult(); return true;
        }
    }
    internal void Finish(Request request)
    { lock (gate) if (ReferenceEquals(current, request)) { current = null; signal = NewSignal(); } }
    internal void Cancel() { lock (gate) { current = null; signal = NewSignal(); } }
}

internal sealed class ViewerRouteWork
{
    private int active;
    internal bool Idle => Volatile.Read(ref active) == 0;
    internal Scope Enter() => new(this);
    internal readonly struct Scope : IDisposable
    {
        private readonly ViewerRouteWork? owner;
        internal Scope(ViewerRouteWork owner) { this.owner = owner; Interlocked.Increment(ref owner.active); }
        public void Dispose() { if (owner is not null) Interlocked.Decrement(ref owner.active); }
    }
}

public sealed partial class Viewer
{
    private long routeActivityAt;
    private readonly ViewerRouteWork routeWork = new();
    private ViewerRouteMigration? activeMigration;
    private void RouteInputQueued() => routeActivityAt = Stopwatch.GetTimestamp();
    private bool RouteIdle(ChannelReader<InputWork> queue) => routeWork.Idle && media.Visible && Visible && frame is not null && inputs?.Reader == queue &&
        press is null && drag is null && !controlCommandPending && ClipboardTransferStarted == 0 && screenshotTransfer is null &&
        !clipboardTransferActive &&
        MouseButtons == MouseButtons.None && ModifierKeys == Keys.None && !queue.TryPeek(out _) &&
        Stopwatch.GetElapsedTime(routeActivityAt) >= TimeSpan.FromSeconds(2) &&
        Stopwatch.GetElapsedTime(lastDisplaySwitch) >= TimeSpan.FromSeconds(2);

    private static void DiscardPendingInputs(Channel<InputWork> queue)
    {
        queue.Writer.TryComplete();
        while (queue.Reader.TryRead(out var waiting)) waiting.Completion?.TrySetCanceled();
    }
}
