using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

public readonly record struct VideoCodecSupport(bool H264, bool Hevc)
{
    internal const string HevcId = "h265";
    private static readonly Lazy<Task<VideoCodecSupport>> EncoderProbe = new(() => Task.Run(CheckEncoders));
    private static readonly Lazy<Task<VideoCodecSupport>> DecoderProbe = new(() => Task.Run(CheckDecoders));
    private static int failedHardware;
    private bool HardwareH264 { get; init; }
    private bool HardwareHevc { get; init; }
    internal Size HardwareMinimum { get; private init; }

    internal static Task<VideoCodecSupport> Encoders => EncoderProbe.Value;
    public static Task<VideoCodecSupport> Decoders => DecoderProbe.Value;

    public override string ToString() => (H264, Hevc) switch
    {
        (true, true) => "H.264, H.265",
        (true, false) => "H.264",
        (false, true) => "H.265",
        _ => "none available"
    };

    internal string[] Names => (H264, Hevc) switch
    {
        (true, true) => ["h264", HevcId],
        (true, false) => ["h264"],
        (false, true) => [HevcId],
        _ => []
    };

    internal string[] HardwareNames => (this with { H264 = HardwareH264, Hevc = HardwareHevc }).Names;

    private static int HardwareBit(bool encode, bool hevc) => 1 << ((encode ? 2 : 0) + (hevc ? 1 : 0));

    internal static void DisableHardware(bool encode, bool hevc) => Interlocked.Or(ref failedHardware, HardwareBit(encode, hevc));

    internal MediaFoundationVideoCodec Open(int width, int height, bool encode, bool hevc, int frameRate,
        int bitrate = 900_000, bool allowCodecFailover = true, bool allowSoftwareEncoding = false, nint d3d11Device = 0)
    {
        // Hardware encoding is a requirement for a real desktop stream. A failed
        // probe, rejected profile, or earlier runtime failure must not silently
        // move its work onto the CPU. The shared stream owns bounded recovery.
        if (encode && !allowSoftwareEncoding)
            return new MediaFoundationVideoCodec(width, height, true, bitrate, hevc, frameRate, hardware: true, d3d11Device: d3d11Device);
        if ((hevc ? HardwareHevc : HardwareH264) && (Volatile.Read(ref failedHardware) & HardwareBit(encode, hevc)) == 0)
        {
            try
            {
                return new MediaFoundationVideoCodec(width, height, encode, bitrate, hevc, frameRate, hardware: true, d3d11Device: d3d11Device)
                    { UseSoftwareOnFailure = allowCodecFailover };
            }
            catch (Exception ex) when (IsCodecFailure(ex)) { /* The driver may reject this stream's dimensions or cadence. */ }
        }
        return new MediaFoundationVideoCodec(width, height, encode, bitrate, hevc, frameRate);
    }

    private static VideoCodecSupport CheckEncoders()
    {
        bool avc = Probe(() => Encode(false, true)), hevc = Probe(() => Encode(true, true));
        return new(avc, hevc) { HardwareH264 = avc, HardwareHevc = hevc,
            HardwareMinimum = avc ? HardwareVideoProfiles.MeasureMinimum() : Size.Empty };
    }
    private static VideoCodecSupport CheckDecoders() => Check(Decode);

    private static VideoCodecSupport Check(Func<bool, bool, bool> probe)
    {
        bool hardwareH264 = Probe(() => probe(false, true)), hardwareHevc = Probe(() => probe(true, true));
        return new VideoCodecSupport(hardwareH264 || Probe(() => probe(false, false)),
            hardwareHevc || Probe(() => probe(true, false))) { HardwareH264 = hardwareH264, HardwareHevc = hardwareHevc };
    }

    private static bool Encode(bool hevc, bool hardware)
    {
        int width = hardware && !hevc ? 1280 : 960, height = hardware && !hevc ? 720 : 528;
        int cadence = hardware ? VideoFormat.RelayFrameRate : MediaFoundationVideoCodec.FramesPerSecond;
        int bitrate = hardware && !hevc ? 5_000_000 : VideoRate.InitialBitrate;
        using var encoder = new MediaFoundationVideoCodec(width, height, encode: true, bitrate, hevc, cadence, hardware);
        using var decoder = hardware && !hevc ? new MediaFoundationVideoCodec(width, height, encode: false, frameRate: cadence) : null;
        var pixels = new byte[width * height * 3 / 2];
        pixels.AsSpan(0, width * height).Fill(82);
        pixels.AsSpan(width * height).Fill(128);
        for (int sequence = 1; sequence <= 3; sequence++)
        {
            pixels.AsSpan((sequence - 1) * width, width).Fill((byte)(80 + sequence * 30));
            var packet = encoder.ConvertFrame(pixels, sequence);
            if (packet is null || (hardware && !MediaFoundationVideoCodec.HasAnnexBStart(packet))) return false;
            // An encoder producing bytes is insufficient: some drivers emit H.264
            // which buffers in a standard decoder despite requesting low latency.
            if (decoder is not null && decoder.ConvertFrame(packet, sequence) is not { Length: > 0 }) return false;
            if (sequence == 2) encoder.SetBitrate(220_000);
        }
        return true;
    }

    private static bool Decode(bool hevc, bool hardware)
    {
        const int width = 96, height = 64;
        // Pre-encoded 96x64 test pictures keep the decoder probe independent of the encoder.
        const string avcFrame = "AAAAAWdCwAraGJsBEAAAAwAQAAADAejxImoAAAABaM4PyAAAAAFliIQ6EYoAAhgxwABA9jgACHlJycnJydddddddddddddddddde";
        const string hevcKeyframe = "AAAAAUABDAH//wFAAAADALAAAAMAAAMAAyoCQAAAAAFCAQEBQAAAAwCwAAADAAADAAOgMIEFypO3LmAgIAAADIAAALuBAAAAAUQBwHGAmyAAAAABKAGvBDAix3jftvtn3jniHgpzTZnD4oAAAAMAABTw";
        const string hevcSecond = "AAAAAQIB0JeECGDI2v69Vb8/pth+Xm3V5uQAAAMACGg=";
        const string hevcThird = "AAAAAQIB0ReECGDI2v69Vb8/pth+Xm3V5uQAAAMACGg=";
        using var decoder = new MediaFoundationVideoCodec(width, height, encode: false, hevc: hevc, hardware: hardware);
        var first = decoder.ConvertFrame(Convert.FromBase64String(hevc ? hevcKeyframe : avcFrame), 1);
        if (!hevc) return first is not null && first[width * height / 2] is >= 72 and <= 92;
        // Some HEVC decoders hold the initial picture until the next access unit.
        var second = decoder.ConvertFrame(Convert.FromBase64String(hevcSecond), 2);
        if (second is null || second[width * height / 2] is < 76 or > 96) return false;
        var third = decoder.ConvertFrame(Convert.FromBase64String(hevcThird), 3);
        return third is not null && third[width * height / 2] is >= 80 and <= 100;
    }

    private static bool Probe(Func<bool> test)
    {
        try { return test(); }
        catch (Exception ex) when (IsCodecFailure(ex)) { return false; }
    }

    internal static bool IsCodecFailure(Exception ex) => ex is ExternalException or InvalidOperationException or
        ArgumentException or InvalidDataException or DllNotFoundException or EntryPointNotFoundException or
        InvalidCastException or UnauthorizedAccessException or NotSupportedException;
}
