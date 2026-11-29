namespace BetterRemoteDesktop;

// Native-size desktop video avoids CPU resizing on qualified hardware Hosts.
// All viewers still consume one shared encoder and its existing media clock.
internal static class NativeVideoPolicy
{
    private const int TrialBitrateLimit = 4_500_000;
    internal static int BitrateLimit(Size source, HostVideoCapacity? capacity) => Math.Clamp(
        capacity?.Profiles.Where(p => p.Valid() && p.Hardware && p.Width >= source.Width && p.Height >= source.Height)
            .MinBy(p => p.Width * p.Height)?.Bitrate ?? TrialBitrateLimit,
        VideoRate.MinimumSharedBitrate, VideoRate.MaximumSoloBitrate);

    internal static int InitialBitrate(Size source, HostVideoCapacity? capacity) =>
        Math.Min(6_000_000, BitrateLimit(source, capacity));

    internal static bool CanUse(Size source, HostVideoCapacity? capacity, bool compatibleViewers,
        bool hardwareEncoder, bool hardwareFailed, bool focusedOrZoomed, bool explicitTrial = false,
        bool runtimeLimited = false) =>
        !runtimeLimited && !focusedOrZoomed && compatibleViewers && hardwareEncoder && !hardwareFailed && NativeVideoTrial.Fits(source) &&
        // Old sub-minimum measurements retain compatible video and its saved ceiling.
        (explicitTrial || capacity?.Profiles.Any(p => p.Valid() && p.Hardware &&
            p.Bitrate >= VideoRate.MinimumSharedBitrate &&
            p.Width >= source.Width && p.Height >= source.Height) == true);
}
