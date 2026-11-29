namespace BetterRemoteDesktop;

public sealed partial class Host
{
    internal const string WireGuardAddressSentinel = "wireguard";
    internal EmbeddedSsh.Configuration? SshConfiguration { private get; init; }
    private EmbeddedSsh? embeddedSsh;

    // Optional SSH startup is failure-isolated: a missing or rejected config
    // never disables the ordinary desktop Host.
    private async Task StartOptionalSsh(CancellationToken stop, Action<string>? log)
    {
        try
        {
            var config = SshConfiguration;
            if (config is null && !synthetic)
                config = SshConfigurationStore.ReadOptional(directory, enrollments, serviceMode: consoleDesktop is not null);
            if (config is null) return;
            if (string.Equals(config.Address, WireGuardAddressSentinel, StringComparison.OrdinalIgnoreCase))
            {
                string? wgIp = await wireGuardIpv4Ready.Task.WaitAsync(stop).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(wgIp))
                {
                    log?.Invoke("Optional SSH configured for WireGuard did not start (WireGuard tunnel inactive).");
                    return;
                }
                config = config with { Address = wgIp };
            }
            embeddedSsh = await EmbeddedSsh.Start(config, stop).ConfigureAwait(false);
            log?.Invoke($"Embedded SSH listening on {config.Address}:{config.Port}.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            try { embeddedSsh?.Abort(); } catch { }
            embeddedSsh = null;
            try { log?.Invoke("Optional SSH did not start (" + ex.GetType().Name + ": " + ex.Message + ")."); } catch { }
        }
    }

    private bool OptionalSshWaitsForWireGuard()
    {
        var config = SshConfiguration;
        if (config is null && !synthetic)
            config = SshConfigurationStore.ReadOptional(directory, enrollments, serviceMode: consoleDesktop is not null);
        return config is not null && string.Equals(config.Address, WireGuardAddressSentinel, StringComparison.OrdinalIgnoreCase);
    }

    private async Task RetireOptionalSsh()
    {
        if (embeddedSsh is not { } ssh) return;
        embeddedSsh = null;
        await ssh.DisposeAsync().ConfigureAwait(false);
    }
}
