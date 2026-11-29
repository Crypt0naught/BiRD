namespace BetterRemoteDesktop;

internal static class AacAudio
{
    internal const string Codec = "aac-lc";
    internal const int Rate = 48_000, LegacyRate = 44_100, Channels = 2, Frames = 1024;
    internal const int Bitrate = 128_000, MaxPacket = 2048;

    internal static bool IsSupportedRate(int sampleRate) => sampleRate is Rate or LegacyRate;

    // MPEG-4 AudioSpecificConfig (2 bytes): objectType=2 (AAC-LC) | freqIndex (3=48kHz, 4=44.1kHz) | channels=2.
    internal static (byte First, byte Second) AudioSpecificConfig(int sampleRate) => sampleRate switch
    {
        Rate => (0x11, 0x90),
        LegacyRate => (0x12, 0x10),
        _ => throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Unsupported AAC-LC sample rate.")
    };
}
