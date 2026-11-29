using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static partial class NestCli
{
    internal static async Task RunWireGuard(string command, Options options, CancellationToken ct)
    {
        string stateDir = options.Flag("service")
            ? WindowsHostService.StateDirectory
            : options.Get("state", Identity.DefaultDirectory);

        if (command == "wg-init")
        {
            var (priv, pub) = WireGuardKeyPair.LoadOrCreateProtected(stateDir, machineScope: options.Flag("service"));
            CryptographicOperations.ZeroMemory(priv);
            Program.Print(new { state = Path.GetFullPath(stateDir), publicKey = pub });
            return;
        }

        if (command == "wg-configure")
        {
            bool service = options.Flag("service");
            if (service) WindowsHostService.RequireAdministrator();
            if (options.Flag("disable"))
            {
                string disabledPath = Host.WriteWireGuardDisabled(stateDir, protectForService: service);
                Program.Print(new { disabled = true, path = disabledPath, state = Path.GetFullPath(stateDir) });
                return;
            }
            string? explicitDll = options.Has("wireguard-dll") ? options.Required("wireguard-dll") : null;
            string dll = Host.ResolveWireGuardDllPath(explicitDll);
            ushort port = WireGuardConfig.ValidatePort(options.Int("port", WireGuardConfig.SuggestedDefaultPort));
            string? advertised = options.Has("address") ? WireGuardConfig.ValidateEndpointHost(options.Required("address")) : null;
            string adapter = options.Get("adapter", WireGuardConfig.DefaultAdapterName);
            var cfg = new WireGuardHostConfiguration(explicitDll is null ? null : dll, port, advertised, adapter);

            string path = Host.WriteWireGuardConfiguration(stateDir, cfg, protectForService: service);
            var (priv, pub) = WireGuardKeyPair.LoadOrCreateProtected(stateDir, machineScope: service);
            CryptographicOperations.ZeroMemory(priv);
            Program.Print(new { path, wireGuardDll = dll, cfg.ListenPort, cfg.AdvertisedHost, cfg.AdapterName, publicKey = pub });
            return;
        }

        if (command == "wg-p2p")
        {
            WindowsHostService.RequireAdministrator();
            string dll = Host.ResolveWireGuardDllPath(options.Has("wireguard-dll") ? options.Required("wireguard-dll") : null);
            ushort listenPort = WireGuardConfig.ValidatePort(options.Int("port", WireGuardConfig.SuggestedDefaultPort));
            string adapter = options.Get("adapter", "BiRD-WG-P2P");
            string localIp = options.Required("address");
            string pool = options.Get("pool", WireGuardConfig.DefaultPrivatePool);
            string peerKey = options.Required("peer-key").Trim();
            string peerIp = options.Required("peer-ip").Trim();
            string? peerEndpoint = options.Has("peer-endpoint") ? options.Required("peer-endpoint").Trim() : null;
            ushort peerPort = peerEndpoint is not null ? WireGuardConfig.ValidatePort(options.Int("peer-port", listenPort)) : (ushort)0;
            int duration = options.Int("duration", 45);
            string? statusFile = options.Has("out") ? Path.GetFullPath(options.Required("out")) : null;
            string? revokeSignal = options.Has("signal") ? Path.GetFullPath(options.Required("signal")) : null;

            var (priv, pub) = WireGuardKeyPair.LoadOrCreateProtected(stateDir, machineScope: false);
            var peer = new WireGuardPeerSpec("p2p-peer", peerKey, peerIp, peerEndpoint, peerPort, 10);
            var spec = new WireGuardInterfaceSpec(adapter, listenPort, pool, localIp, [peer]);
            WireGuardTunnel? tunnel = null;
            try
            {
                tunnel = WireGuardTunnel.Start(spec, priv, dll);
                bool revoked = false;
                var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(duration, 5, 300));
                WireGuardStatusSnapshot latest = tunnel.ReadStatus();
                while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
                {
                    if (!revoked && revokeSignal is not null && File.Exists(revokeSignal))
                    {
                        tunnel.UpdatePeers([]);
                        revoked = true;
                    }
                    latest = tunnel.ReadStatus();
                    if (statusFile is not null)
                        File.WriteAllText(statusFile, JsonSerializer.Serialize(new { up = true, revoked, localPublicKey = pub, status = latest }, Wire.Json));
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
                Program.Print(new { up = false, revoked, localPublicKey = pub, finalStatus = latest });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                tunnel?.Dispose();
                CryptographicOperations.ZeroMemory(priv);
            }
            return;
        }

        var session = ReadSession(options.Required("session"));
        string device = options.Get("device", Environment.MachineName);

        if (command == "wg-peers")
        {
            var reply = await Send(session.Relay, new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("peers", DeviceId: device)), session.Login.Token, ct).ConfigureAwait(false);
            Program.Print(reply.WireGuard ?? throw new IOException("Nest did not return WireGuard peers."));
            return;
        }

        if (command == "wg-revoke")
        {
            var reply = await Send(session.Relay, new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("revoke",
                    DeviceId: options.Has("target") ? null : device,
                    TargetOwnerId: options.Has("target") ? options.Required("target") : null)),
                session.Login.Token, ct).ConfigureAwait(false);
            Program.Print(new { revoked = true, reply.WireGuard?.PrivatePool, reply.WireGuard?.DefaultUdpPort });
            return;
        }

        if (command == "wg-register")
        {
            var (priv, pub) = WireGuardKeyPair.LoadOrCreateProtected(stateDir, machineScope: false);
            CryptographicOperations.ZeroMemory(priv);
            string? host = options.Has("address") ? WireGuardConfig.ValidateEndpointHost(options.Required("address")) : null;
            ushort port = host is not null
                ? WireGuardConfig.ValidatePort(options.Int("port", WireGuardConfig.SuggestedDefaultPort))
                : (ushort)0;
            var reply = await Send(session.Relay, new NestCommand("wireguard",
                WireGuard: new NestWireGuardCommand("register", pub, host, port, device)), session.Login.Token, ct).ConfigureAwait(false);
            Program.Print(reply.WireGuard ?? throw new IOException("Nest did not return a WireGuard lease."));
            return;
        }

        if (command == "wg-up")
        {
            WindowsHostService.RequireAdministrator();
            string dll = Host.ResolveWireGuardDllPath(options.Has("wireguard-dll") ? options.Required("wireguard-dll") : null);
            ushort listenPort = WireGuardConfig.ValidatePort(options.Int("port", WireGuardConfig.SuggestedDefaultPort));
            string adapter = options.Get("adapter", WireGuardConfig.DefaultAdapterName);
            string? host = options.Has("address") ? WireGuardConfig.ValidateEndpointHost(options.Required("address")) : null;

            var (priv, pub) = WireGuardKeyPair.LoadOrCreateProtected(stateDir, machineScope: false);
            WireGuardTunnel? tunnel = null;
            try
            {
                var reply = await Send(session.Relay, new NestCommand("wireguard",
                    WireGuard: new NestWireGuardCommand("register", pub, host, host is not null ? listenPort : (ushort)0, device)),
                    session.Login.Token, ct).ConfigureAwait(false);
                var wg = reply.WireGuard ?? throw new IOException("Nest did not return a WireGuard lease.");
                if (string.IsNullOrWhiteSpace(wg.AssignedIpv4)) throw new IOException("Nest did not assign a WireGuard IPv4 address.");

                var spec = new WireGuardInterfaceSpec(adapter, listenPort, wg.PrivatePool, wg.AssignedIpv4, wg.Peers ?? [], host);
                tunnel = WireGuardTunnel.Start(spec, priv, dll);
                Program.Print(new { up = true, adapter, listenPort, ipv4 = wg.AssignedIpv4, peerCount = spec.Peers.Length });

                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        var refresh = await Send(session.Relay, new NestCommand("wireguard",
                            WireGuard: new NestWireGuardCommand("peers", DeviceId: device)), session.Login.Token, ct).ConfigureAwait(false);
                        if (refresh.WireGuard?.Peers is { } peers) tunnel.UpdatePeers(peers);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch { /* Keep existing tunnel up across transient Nest polls. */ }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                tunnel?.Dispose();
                CryptographicOperations.ZeroMemory(priv);
            }
            return;
        }

        throw new ArgumentException("Unknown WireGuard command.");
    }
}
