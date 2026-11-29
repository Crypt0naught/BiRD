using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed record AndroidTvInstallReply(Guid Id, string State, string? Version = null, string? Error = null);

// One fixed operation. Device debugging consent comes from a new pairing code
// on a currently advertised TV. Nest's public account API never exposes ADB.
internal sealed class NestAndroidTvInstall(
    Func<IPEndPoint, string, Func<bool>, CancellationToken, Task<AndroidPayload>> install,
    CancellationToken stopping, Func<LocalSubnet[]>? networks = null)
{
    private sealed record Job(string Owner, DateTimeOffset At, AndroidTvInstallReply Reply);
    private readonly object gate = new();
    private readonly Dictionary<Guid, Job> jobs = new();
    private DateTimeOffset nextInstall;
    private bool active;

    internal (int Status, AndroidTvInstallReply Reply) Handle(NestCommand command, Func<(int Status, string? Owner)> authorize)
    {
        var (status, owner) = authorize();
        if (status != 200 || owner is null)
            return Error(status, status == 401 ? "Sign in to Nest again." : "A Nest Admin role is required to install Watcher on a TV.");
        if (command.Id == Guid.Empty) return Error(400, "A TV installation request ID is required.");

        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var old in jobs.Where(x => x.Value.Reply.State != "installing" && now - x.Value.At > TimeSpan.FromMinutes(10)).ToArray())
                jobs.Remove(old.Key);
            if (jobs.TryGetValue(command.Id, out var existing))
                return existing.Owner == owner ? (200, existing.Reply) : Error(404, "This TV installation request is unknown.");
            if (command.Op == "android-tv-install-status") return Error(404, "This TV installation request is unknown.");
            if (active || now < nextInstall || jobs.Count >= 60)
                return Error(429, "Another TV installation is running or just finished. Check its result before retrying.");
            if (!ValidPairing(command.AndroidTvPairingAddress, command.Code, (networks ?? LocalNetwork.Subnets)(), out var endpoint))
                return Error(400, "Enter the pairing address shown on a TV on Nest's local network and its six-digit code.");

            var reply = new AndroidTvInstallReply(command.Id, "installing");
            jobs.Add(command.Id, new(owner, now, reply));
            active = true;
            nextInstall = now.AddSeconds(10);
            string code = command.Code!;
            _ = Task.Run(() => Run(command.Id, owner, endpoint!, code, authorize));
            return (202, reply);
        }

        (int, AndroidTvInstallReply) Error(int code, string message) => (code, new(command.Id, "failed", Error: message));
    }

    internal static bool ValidPairing(string? address, string? code, LocalSubnet[] networks, out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (address is not { Length: > 0 and <= 80 } || code is not { Length: 6 } || !code.All(char.IsAsciiDigit) ||
            !IPEndPoint.TryParse(address, out var parsed) || parsed.Port == 0 ||
            networks.Any(n => n.Address.Equals(parsed.Address)) || !networks.Any(n => LocalNetwork.Contains(n, parsed.Address)))
            return false;
        endpoint = parsed;
        return true;
    }

    private async Task Run(Guid id, string owner, IPEndPoint endpoint, string code, Func<(int Status, string? Owner)> authorize)
    {
        var result = new AndroidTvInstallReply(id, "failed",
            Error: "Nest could not install Watcher on the TV. Check the TV and the Nest Android deployment status.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        bool StillAuthorized() => authorize() == (200, owner);
        try
        {
            if (!StillAuthorized()) throw new UnauthorizedAccessException();
            var payload = await install(endpoint, code, StillAuthorized, deadline.Token);
            result = new(id, "installed", payload.Version);
        }
        catch (AndroidTvInstallFailure ex) { result = new(id, "failed", Error: ex.Message); }
        catch (UnauthorizedAccessException) { result = new(id, "failed", Error: "The Nest administrator session is no longer authorized."); }
        catch (OperationCanceledException) { result = new(id, "failed", Error: "Installation timed out. Check the TV before trying again."); }
        catch (Exception ex) when (ex is IOException or ArgumentException or SocketException or Win32Exception or
            InvalidOperationException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        { /* Keep the generic result. Process output and local paths are private. */ }
        finally
        {
            lock (gate)
            {
                jobs[id] = new(owner, DateTimeOffset.UtcNow, result);
                active = false;
            }
        }
    }
}

internal sealed class AndroidTvInstallFailure(string message) : IOException(message);
