namespace BetterRemoteDesktop.Client;

internal sealed partial class NestLibrary
{
    internal Connection WithConnectionActivity(Connection connection, Guid profileId)
    {
        var original = state;
        if (original?.Login is not { MustChange: false } login) return connection;
        var once = NestSessionActivity.Once(async ct =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (state is not { } current || current.Relay != original.Relay || current.Login?.Token != login.Token) return;
                var reply = await Send(NestProtocol.AccountUri(current.Relay), current.Login, new NestCommand("session-activity", Id: profileId), ct);
                if (reply.SessionExpires is { } expires && expires != current.Login.Expires)
                {
                    var next = current with { Login = current.Login with { Expires = expires } };
                    Persist(next); state = next;
                }
            }
            catch (Exception ex) when (IsNetworkError(ex) || IsStorageError(ex))
            { Warning = "The machine connected, but Nest could not record the login activity. Its expiry has not been extended."; }
            finally { gate.Release(); }
        });
        return connection with
        {
            OnAuthenticated = ct =>
            {
                // Rendering a working desktop must not wait for Nest storage/network.
                _ = ObserveActivity(once(ct));
                return Task.CompletedTask;
            },
            RefreshLocalNetworks = async ct =>
            {
                string? hostId = connection.Cloud is [var relay] ? relay.HostId : null;
                if (hostId is null) return null;
                await gate.WaitAsync(ct);
                try
                {
                    if (state is not { } current || current.Relay != original.Relay || current.Login?.Token != login.Token) return null;
                    var uri = NestProtocol.AccountUri(current.Relay);
                    if (current.Login.Role == "Admin")
                    {
                        var inv = await Send(uri, current.Login, new NestCommand("admin-machines"), ct);
                        var match = inv.Inventory?.FirstOrDefault(m => m.Id == hostId);
                        if (match?.LocalTarget?.Networks is { Length: > 0 } adminNets) return adminNets;
                    }
                    var reply = await Send(uri, current.Login, new NestCommand("list"), ct);
                    return reply.Profiles?.FirstOrDefault(p => p.Id == profileId || p.Endpoint.Cloud is [var r] && r.HostId == hostId)?.Endpoint.LocalNetworks;
                }
                catch (Exception ex) when (IsNetworkError(ex) || IsStorageError(ex)) { return null; }
                finally { gate.Release(); }
            }
        };
    }

    private async Task ObserveActivity(Task activity)
    {
        try { await activity; }
        catch (Exception) { Warning = "The machine connected, but Nest could not record the login activity. Its expiry has not been extended."; }
    }
}
