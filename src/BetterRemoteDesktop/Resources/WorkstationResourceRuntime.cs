using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

// Manages background WireGuard-bound listeners for the logged-in user's shared workstation
// resources and keeps peer-IP -> Nest-username authorization synchronized with the Host service.
public sealed class WorkstationResourceRuntime : IDisposable
{
    internal sealed record SavedResourceSession(string Relay, NestLogin Login);
    internal static string LocalSessionPath => Path.Combine(Identity.DefaultDirectory, "resources-nest-session.bin");

    public static WorkstationResourceRuntime Shared { get; } = new();

    private readonly WorkstationResourceServer server = new();
    private readonly CancellationTokenSource cts = new();
    private readonly SemaphoreSlim syncGate = new(1, 1);
    private int started;
    private volatile string electionRole = SessionBinaryElection.RoleViewer;
    private volatile bool sharingEnabled = true;
    private volatile HostResourceBridgeResponse? lastStatus;
    private volatile string? activeUserToken;
    private volatile string? activeUsername;
    private DateTimeOffset activeUserExpiresUtc = DateTimeOffset.MinValue;
    private long authGeneration;

    public HostResourceBridgeResponse? LastStatus => lastStatus;
    public bool SharingEnabled => sharingEnabled;
    public string? ActiveUserToken => activeUserToken;
    public bool HasActiveUserSession => !string.IsNullOrWhiteSpace(activeUserToken) && activeUserExpiresUtc > DateTimeOffset.UtcNow;

    public void EnsureStarted(string? role = null)
    {
        if (!string.IsNullOrWhiteSpace(role)) electionRole = role;
        if (Interlocked.Exchange(ref started, 1) != 0) return;
        server.SetPeerMissRefreshCallback(RefreshPeersFastAsync);
        TryLoadSavedUserSession();
        _ = Task.Run(() => BackgroundSyncLoopAsync(cts.Token), CancellationToken.None);
    }

    public void ReleaseListeners()
    {
        try { server.ApplyResources([]); } catch { }
    }

    private void ApplyAuthorizationIfCurrent(long gen, string? wgIpv4, Dictionary<string, string>? peerUsers, long tunnelGen)
    {
        if (gen < Volatile.Read(ref authGeneration)) return;
        server.UpdateAuthorization(wgIpv4, peerUsers, activeUsername, tunnelGen);
    }

    private async Task RefreshPeersFastAsync(CancellationToken ct)
    {
        try
        {
            TryLoadSavedUserSession();
            long gen = Interlocked.Increment(ref authGeneration);
            var reply = await HostResourceBridge.CallAsync(
                new HostResourceBridgeRequest("refresh-peers", UserToken: activeUserToken), ct).ConfigureAwait(false);
            if (reply.Ok && reply.PeerUsers is not null)
                ApplyAuthorizationIfCurrent(gen, reply.WireGuardIpv4 ?? lastStatus?.WireGuardIpv4, reply.PeerUsers, reply.TunnelGeneration);
        }
        catch { }
    }

    internal static (string Relay, NestLogin Login)? ReadBestSavedNestSession()
    {
        var now = DateTimeOffset.UtcNow;
        // 1. Primary Viewer saved Nest session (%LOCALAPPDATA%\BetterRemoteDesktop\ClientConnections.nest)
        try
        {
            var viewer = NestSavedAccount.ReadCurrent(NestSavedAccount.ViewerDirectory);
            if (viewer is { Login: { } login } && login.Expires > now)
                return (viewer.Relay, login);
        }
        catch { }
        // 2. Legacy/default directory fallback
        try
        {
            var legacy = NestSavedAccount.ReadCurrent(Identity.DefaultDirectory);
            if (legacy is { Login: { } login } && login.Expires > now)
                return (legacy.Relay, login);
        }
        catch { }
        // 3. Resources panel dedicated saved session
        try
        {
            var local = PrivateNestFile.Read<SavedResourceSession>(LocalSessionPath, 32 * 1024);
            if (local is { Login: { } login } && login.Expires > now)
                return (local.Relay, login);
        }
        catch { }
        return null;
    }

    private void TryLoadSavedUserSession()
    {
        if (HasActiveUserSession) return;
        var saved = ReadBestSavedNestSession();
        if (saved is { Login: { } login })
        {
            activeUserToken = login.Token;
            activeUsername = login.Username;
            activeUserExpiresUtc = login.Expires;
        }
    }

    public void SetActiveUserSession(NestLogin? login)
    {
        activeUserToken = login?.Token;
        activeUsername = login?.Username;
        activeUserExpiresUtc = login?.Expires ?? DateTimeOffset.MinValue;
    }

    public async Task BindUserSessionAsync(NestLogin login, CancellationToken ct)
    {
        activeUserToken = login.Token;
        activeUsername = login.Username;
        activeUserExpiresUtc = login.Expires;
        await syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long gen = Interlocked.Increment(ref authGeneration);
            var reply = await HostResourceBridge.CallAsync(
                new HostResourceBridgeRequest("bind-user", UserToken: login.Token), ct).ConfigureAwait(false);
            if (reply.Ok)
                ApplyAuthorizationIfCurrent(gen, reply.WireGuardIpv4 ?? lastStatus?.WireGuardIpv4, reply.PeerUsers, reply.TunnelGeneration);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        finally { syncGate.Release(); }
    }

    public async Task UnbindUserSessionAsync(CancellationToken ct)
    {
        string? prevToken = activeUserToken;
        activeUserToken = null;
        activeUsername = null;
        activeUserExpiresUtc = DateTimeOffset.MinValue;
        if (string.IsNullOrWhiteSpace(prevToken)) return;
        await syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long gen = Interlocked.Increment(ref authGeneration);
            var reply = await HostResourceBridge.CallAsync(
                new HostResourceBridgeRequest("unbind-user", UserToken: prevToken), ct).ConfigureAwait(false);
            if (reply.Ok)
                ApplyAuthorizationIfCurrent(gen, reply.WireGuardIpv4 ?? lastStatus?.WireGuardIpv4, reply.PeerUsers, reply.TunnelGeneration);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        finally { syncGate.Release(); }
    }

    public async Task<HostResourceBridgeResponse> SetSharingEnabledAsync(bool enabled, CancellationToken ct)
    {
        sharingEnabled = enabled;
        return await RefreshStatusAsync(ct).ConfigureAwait(false);
    }

    public async Task<HostResourceBridgeResponse> RefreshStatusAsync(CancellationToken ct)
    {
        TryLoadSavedUserSession();
        await syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long gen = Interlocked.Increment(ref authGeneration);
            HostResourceBridgeResponse status;
            try
            {
                status = await HostResourceBridge.CallAsync(
                    new HostResourceBridgeRequest("status", UserToken: activeUserToken), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                status = new HostResourceBridgeResponse(false, "BiRD Host service is not reachable locally: " + ex.Message,
                    HostName: Environment.MachineName);
            }
            // Fault-tolerance: NEVER wipe existing WireGuard bind address or peer authorizations on a
            // transient named-pipe error/timeout; preserve last known good authorization until the service replies.
            if (status.Ok)
            {
                lastStatus = status;
                ApplyAuthorizationIfCurrent(gen, status.WireGuardIpv4, status.PeerUsers, status.TunnelGeneration);
            }
            bool isLeader = SessionBinaryElection.RefreshLeadership(electionRole);
            var local = WorkstationResourceCatalog.Load();
            server.ApplyResources(isLeader && sharingEnabled ? local : []);
            return status;
        }
        finally { syncGate.Release(); }
    }

    public async Task<HostResourceBridgeResponse> SaveAndSyncAsync(List<LocalWorkstationResource> resources, CancellationToken ct)
    {
        TryLoadSavedUserSession();
        await syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            WorkstationResourceCatalog.Save(resources);
            bool isLeader = SessionBinaryElection.RefreshLeadership(electionRole);
            var boundPorts = server.ApplyResources(isLeader && sharingEnabled ? resources : []);
            var nestItems = resources
                .Where(r => r.SharedWith.Length > 0)
                .Select(r =>
                {
                    var effective = boundPorts.TryGetValue(r.Id, out var actualPort) && actualPort > 0
                        ? r with { Port = actualPort }
                        : r;
                    return WorkstationResourceCatalog.ToNestItem(effective);
                })
                .ToArray();

            string? userToken = activeUserToken;
            if (string.IsNullOrWhiteSpace(userToken))
            {
                return new HostResourceBridgeResponse(false, "Saved locally. Sign in to Nest to sync shared resources.",
                    HostName: Environment.MachineName);
            }

            HostResourceBridgeResponse reply;
            long gen = Interlocked.Increment(ref authGeneration);
            try
            {
                reply = await HostResourceBridge.CallAsync(
                    new HostResourceBridgeRequest("sync", nestItems, UserToken: userToken), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                reply = new HostResourceBridgeResponse(false, "Saved locally, but could not sync to Nest: " + ex.Message,
                    HostName: Environment.MachineName);
            }
            if (reply.Ok)
            {
                lastStatus = reply;
                ApplyAuthorizationIfCurrent(gen, reply.WireGuardIpv4, reply.PeerUsers, reply.TunnelGeneration);
                server.ApplyResources(isLeader && sharingEnabled ? resources : []);
            }
            return reply;
        }
        finally { syncGate.Release(); }
    }

    private async Task BackgroundSyncLoopAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
        bool wasLeader = false;
        long lastStatusTicks = 0;
        try
        {
            do
            {
                try
                {
                    bool isLeader = SessionBinaryElection.RefreshLeadership(electionRole);
                    if (!isLeader)
                    {
                        if (wasLeader)
                        {
                            wasLeader = false;
                            server.ApplyResources([]);
                        }
                        continue;
                    }

                    bool newlyElected = !wasLeader;
                    wasLeader = true;
                    long now = Environment.TickCount64;
                    if (newlyElected || lastStatusTicks == 0 || (now - lastStatusTicks) >= 15_000)
                    {
                        await RefreshStatusAsync(stop).ConfigureAwait(false);
                        lastStatusTicks = Environment.TickCount64;
                    }
                    else if (sharingEnabled)
                    {
                        // Retry binding any desired port that was momentarily held while an older binary yielded.
                        var local = WorkstationResourceCatalog.Load();
                        server.ApplyResources(local);
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch { }
            }
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        try { cts.Cancel(); } catch { }
        server.Dispose();
        cts.Dispose();
        syncGate.Dispose();
    }
}
