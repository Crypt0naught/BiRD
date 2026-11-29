using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

// Thin wrapper around Media Foundation transforms. The
// numeric vtable slots follow mftransform.h, mfobjects.h and strmif.h.
internal sealed unsafe partial class MediaFoundationVideoCodec : IDisposable
{
    private static readonly Guid Encoder = new("6ca50344-051a-4ded-9779-a43305165e35");
    private static readonly Guid Decoder = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");
    private static readonly Guid Transform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid CodecApi = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid Buffer2D = new("7dc9d5f9-9ed9-44ec-9bbf-0600bb589fbb");
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid PixelAspect = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid Interlace = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid VideoPrimaries = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    private static readonly Guid YuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    private static readonly Guid TransferFunction = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    private static readonly Guid VideoNominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    private static readonly Guid AverageBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    private static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid MeanBitrate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    private static readonly Guid QualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    private static readonly Guid Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid H264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid Hevc = new("43564548-0000-0010-8000-00aa00389b71");
    private static readonly Guid H265 = new("35363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid VideoEncoder = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    private static readonly Guid VideoDecoder = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");
    private static readonly Guid SequenceHeader = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    private static readonly Guid Nv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    private const int NeedInput = unchecked((int)0xc00d6d72);
    private const int StreamChange = unchecked((int)0xc00d6d61);
    private const int NoMoreTypes = unchecked((int)0xc00d36b9);
    internal const int FramesPerSecond = 15;
    internal const int MaxPacket = 1024 * 1024;
    private readonly int frameRate;
    private int targetBitrate;
    private readonly long duration;

    private readonly bool encode;
    private readonly bool hevc, hardware;
    private readonly int width, height;
    private readonly byte[]? decodedPixels;
    private nint transform, mtaCookie;
    private ComRef reusableInputSample, reusableInputBuffer;
    private int reusableInputCapacity;
    private bool started;
    internal bool UseSoftwareOnFailure { private get; init; }
    internal int DeferredOutputFrames { get; private set; }
    internal int EncoderFormatChanges { get; private set; }
    private string? hardwareDevice;
    internal VideoBackend Backend => new(hardwareDevice ?? (hardware ? "Media Foundation hardware codec" : "Windows Media Foundation"), hardware);

    internal MediaFoundationVideoCodec(int width, int height, bool encode, int bitrate = 900_000, bool hevc = false,
        int frameRate = FramesPerSecond, bool hardware = false, nint d3d11Device = 0)
    {
        this.width = width;
        this.height = height;
        this.encode = encode;
        this.hevc = hevc;
        this.hardware = hardware;
        this.frameRate = frameRate;
        targetBitrate = bitrate;
        duration = 10_000_000 / frameRate;
        if (!encode) decodedPixels = new byte[width * height * 3 / 2];
        Check(CoIncrementMTAUsage(out mtaCookie));
        try
        {
            using var apartment = new Apartment();
            Check(MFStartup(0x00020070, 0));
            started = true;
            if (hevc || (hardware && encode)) transform = OpenRegisteredTransform(encode, hevc, hardware && encode);
            else
            {
                var clsid = encode ? Encoder : Decoder;
                var iid = Transform;
                Check(CoCreateInstance(&clsid, 0, 1, &iid, out transform));
            }
            if (hardware)
            {
                if (encode) ConfigureHardwareEncoder(d3d11Device);
                else ConfigureHardwareDecoder(d3d11Device);
            }
            if (encode)
            {
                if (!hardware)
                {
                    SetCodecProperty(LowLatency, 11, -1);
                    SetCodecProperty(QualityVsSpeed, 19, 20);
                }
                using var compressed = CreateType(hevc ? Hevc : H264);
                SetUInt32(compressed, AverageBitrate, bitrate);
                // AVC High (100) enables CABAC + 8x8 DCT for noticeably crisper text at the
                // same bitrate while keeping 0 B-frames for low latency; fall back to Baseline (66)
                // only if a transform rejects High profile.
                SetUInt32(compressed, Profile, hevc ? 1 : 100);
                try { SetType(compressed, output: true); }
                catch (Exception ex) when (!hevc && VideoCodecSupport.IsCodecFailure(ex))
                {
                    SetUInt32(compressed, Profile, 66);
                    SetType(compressed, output: true);
                }
                using var raw = CreateType(Nv12);
                SetType(raw, output: false);
            }
            else
            {
                nint attributes;
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(transform, 8))(transform, &attributes) >= 0 && attributes != 0)
                {
                    using var decoderAttributes = new ComRef(attributes);
                    SetUInt32(decoderAttributes, LowLatency, 1);
                }
                SetOptionalCodecProperty(LowLatency, 11, -1); // VT_BOOL = VARIANT_TRUE
                SetOptionalCodecProperty(LowLatency, 19, 1);  // VT_UI4 fallback
                using var compressed = CreateType(hevc ? Hevc : H264);
                if (hevc) SetUInt32(compressed, Profile, 1);
                SetType(compressed, output: false);
                SelectDecoderOutput();
            }
            Message(0x10000000); // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING
            Message(0x10000003); // MFT_MESSAGE_NOTIFY_START_OF_STREAM
        }
        catch { Dispose(); throw; }
    }

    private nint OpenRegisteredTransform(bool encode, bool hevc, bool hardware)
    {
        const uint synchronous = 0x01, hardwareMft = 0x04, transcodeOnly = 0x20, sortAndFilter = 0x40;
        uint flags = (hardware ? hardwareMft : synchronous) | sortAndFilter | (encode ? transcodeOnly : 0);
        var compressed = new RegisteredType { Major = Video, Subtype = hevc ? Hevc : H264 };
        nint* matches;
        uint count;
        Check(MFTEnumEx(encode ? VideoEncoder : VideoDecoder, flags, encode ? null : &compressed,
            encode ? &compressed : null, out matches, out count));
        if (hevc && encode && count == 0)
        {
            Marshal.FreeCoTaskMem((nint)matches);
            compressed.Subtype = H265;
            Check(MFTEnumEx(VideoEncoder, flags, null, &compressed, out matches, out count));
        }
        try
        {
            for (uint i = 0; i < count; i++)
            {
                var iid = Transform;
                nint activation = matches[i], instance;
                int result = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(activation, 33))
                    (activation, &iid, &instance); // ActivateObject
                if (result >= 0 && instance != 0)
                {
                    if (hardware) hardwareDevice = EncoderName(activation);
                    return instance;
                }
            }
        }
        finally
        {
            for (uint i = 0; i < count; i++) Marshal.Release(matches[i]);
            Marshal.FreeCoTaskMem((nint)matches);
        }
        throw new InvalidOperationException($"No compatible {(hevc ? "HEVC" : "H.264")} {(encode ? "encoder" : "decoder")} is available.");
    }

    internal void SetBitrate(int bitsPerSecond)
    {
        try
        {
            using var apartment = new Apartment();
            SetCodecProperty(MeanBitrate, 19, bitsPerSecond);
            if (hardware && usingPeakVbr)
                SetOptionalCodecProperty(MaxBitrate, 19, PeakBitrateFor(bitsPerSecond));
            targetBitrate = bitsPerSecond;
        }
        catch (Exception ex) when (UseSoftwareOnFailure && VideoCodecSupport.IsCodecFailure(ex))
        { throw UseSoftware(ex); }
    }

    internal bool TryRequestKeyFrame()
    {
        if (!encode) return false;
        try
        {
            using var apartment = new Apartment();
            // VT_UI4: applies to the next ProcessInput and resets automatically.
            SetCodecProperty(ForceKeyFrame, 19, 1);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { return false; }
    }

    internal byte[]? ConvertFrame(byte[] data, long sequence, ReadOnlySpan<Rectangle> dirtyRects = default)
    {
        try
        {
            var result = ConvertFrameCore(data, sequence, dirtyRects);
            if (UseSoftwareOnFailure && result is null && (encode || !hevc || sequence != 1))
                throw new InvalidDataException("The hardware codec buffered a low-latency frame.");
            return result;
        }
        catch (Exception ex) when (UseSoftwareOnFailure && VideoCodecSupport.IsCodecFailure(ex))
        { throw UseSoftware(ex); }
    }

    private IOException UseSoftware(Exception cause)
    {
        VideoCodecSupport.DisableHardware(encode, hevc);
        return new VideoCodecFallbackException($"Hardware video {(encode ? "encoding" : "decoding")} failed. {cause.Message} Reconnecting with the software codec.", cause);
    }

    internal bool AcceptsGpuSurface => encode && hardware && deviceManager.Value != 0;
    internal bool CanDecodeToGpuSurface => !encode && hardware && deviceManager.Value != 0;

    internal bool DecodeToGpuSurface(byte[] data, long sequence, Action<nint, uint, Rectangle> onSurface)
    {
        if (!CanDecodeToGpuSurface)
            throw new InvalidOperationException("Decoder is not configured for direct D3D11 surface output.");
        try
        {
            bool produced = DecodeToGpuSurfaceCore(data, sequence, onSurface);
            if (UseSoftwareOnFailure && !produced && (!hevc || sequence != 1))
                throw new InvalidDataException("The hardware codec buffered a low-latency frame.");
            return produced;
        }
        catch (Exception ex) when (UseSoftwareOnFailure && VideoCodecSupport.IsCodecFailure(ex))
        { throw UseSoftware(ex); }
    }

    private bool DecodeToGpuSurfaceCore(byte[] data, long sequence, Action<nint, uint, Rectangle> onSurface)
    {
        if (!hevc) data = H264RandomAccess.StripFillerNals(data);
        using var apartment = new Apartment();
        ComRef ownedSample = default;
        ComRef ownedBuffer = default;
        nint samplePtr, bufferPtr;
        if (!TryReuseInputSample(data.Length, out samplePtr, out bufferPtr))
        {
            ownedSample = CreateSample(data.Length);
            ownedBuffer = ContiguousBuffer(ownedSample);
            samplePtr = ownedSample;
            bufferPtr = ownedBuffer;
        }
        try
        {
            var destination = Lock(bufferPtr, out _);
            try { data.CopyTo(new Span<byte>((void*)destination, data.Length)); }
            finally { Unlock(bufferPtr); }
            Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(bufferPtr, 6))(bufferPtr, data.Length));
            return ProcessSampleToGpuSurface(samplePtr, sequence, onSurface);
        }
        finally
        {
            ownedBuffer.Dispose();
            ownedSample.Dispose();
        }
    }

    private bool ProcessSampleToGpuSurface(nint input, long sequence, Action<nint, uint, Rectangle> onSurface)
    {
        using var apartment = new Apartment();
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(input, 36))(input, sequence * duration));
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(input, 38))(input, duration));
        Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)Slot(transform, 24))(transform, 0, input, 0));

        long outputWait = 0;
        int formatChanges = 0;
        while (true)
        {
            OutputInfo info;
            Check(((delegate* unmanaged[Stdcall]<nint, int, OutputInfo*, int>)Slot(transform, 7))(transform, 0, &info));
            using var supplied = (info.Flags & 0x100) == 0 ? CreateSample(info.Size, info.Alignment) : default;
            var output = new OutputData { Sample = supplied };
            int status;
            int result = ((delegate* unmanaged[Stdcall]<nint, int, int, OutputData*, int*, int>)Slot(transform, 25))
                (transform, 0, 1, &output, &status);
            using var events = new ComRef(output.Events);
            using var provided = new ComRef(output.Sample == (nint)supplied ? 0 : output.Sample);
            if (result == NeedInput && !hevc)
            {
                if (outputWait == 0) { outputWait = System.Diagnostics.Stopwatch.GetTimestamp(); DeferredOutputFrames++; }
                if (System.Diagnostics.Stopwatch.GetElapsedTime(outputWait).TotalMilliseconds < 100)
                { Thread.Sleep(1); continue; }
            }
            if (result == NeedInput) return false;
            if (result == StreamChange)
            {
                if (++formatChanges > 4) throw new InvalidDataException("The video codec repeatedly changed its output format.");
                SelectDecoderOutput();
                continue;
            }
            Check(result);
            if (output.Sample == 0) throw new InvalidDataException("Media Foundation returned no output sample.");
            using var outputBuffer = ContiguousBuffer(output.Sample);
            using var dxgiBuf = Query(outputBuffer, DxgiBuffer);
            if (dxgiBuf.Value == 0) throw new InvalidDataException("The decoder did not return a GPU surface.");
            Guid texIid = Texture2DId;
            nint texPtr;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(dxgiBuf, 3))(dxgiBuf, &texIid, &texPtr)); // GetResource
            using var tex = new ComRef(texPtr);
            uint subresource;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(dxgiBuf, 4))(dxgiBuf, &subresource)); // GetSubresourceIndex
            onSurface(tex, subresource, new Rectangle(cropX, cropY, width, height));
            return true;
        }
    }

    internal byte[]? ConvertGpuTexture(nint d3d11Texture, long sequence, ReadOnlySpan<Rectangle> dirtyRects = default)
    {
        if (!AcceptsGpuSurface || d3d11Texture == 0)
            throw new InvalidOperationException("Encoder is not configured for direct D3D11 surface input.");
        try
        {
            using var input = CreateDxgiSample(d3d11Texture);
            AttachDirtyRects(input, sequence, dirtyRects);
            var result = ConvertSampleCore(input, sequence);
            if (UseSoftwareOnFailure && result is null)
                throw new InvalidDataException("The hardware codec buffered a low-latency frame.");
            return result;
        }
        catch (Exception ex) when (UseSoftwareOnFailure && VideoCodecSupport.IsCodecFailure(ex))
        { throw UseSoftware(ex); }
    }

    private byte[]? ConvertFrameCore(byte[] data, long sequence, ReadOnlySpan<Rectangle> dirtyRects = default)
    {
        if (!encode && !hevc) data = H264RandomAccess.StripFillerNals(data);
        using var apartment = new Apartment();
        ComRef ownedSample = default;
        ComRef ownedBuffer = default;
        nint samplePtr, bufferPtr;
        if (TryReuseInputSample(data.Length, out samplePtr, out bufferPtr))
        {
            // Reusing our pre-allocated IMFSample/IMFMediaBuffer avoids 3+ MB VirtualAlloc/free churn per frame.
        }
        else
        {
            ownedSample = CreateSample(data.Length);
            ownedBuffer = ContiguousBuffer(ownedSample);
            samplePtr = ownedSample;
            bufferPtr = ownedBuffer;
        }
        try
        {
            var destination = Lock(bufferPtr, out _);
            try { data.CopyTo(new Span<byte>((void*)destination, data.Length)); }
            finally { Unlock(bufferPtr); }
            Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(bufferPtr, 6))(bufferPtr, data.Length)); // SetCurrentLength
            AttachDirtyRects(samplePtr, sequence, dirtyRects);
            return ConvertSampleCore(samplePtr, sequence);
        }
        finally
        {
            ownedBuffer.Dispose();
            ownedSample.Dispose();
        }
    }

    private bool TryReuseInputSample(int requiredBytes, out nint samplePtr, out nint bufferPtr)
    {
        samplePtr = 0;
        bufferPtr = 0;
        if (requiredBytes <= 0) return false;
        if (reusableInputSample.Value != 0)
        {
            // Verify the MFT does not still hold a reference to our pooled sample/buffer before overwriting it.
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(reusableInputSample, 1))(reusableInputSample); // AddRef
            uint sampleRefs = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(reusableInputSample, 2))(reusableInputSample); // Release
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(reusableInputBuffer, 1))(reusableInputBuffer); // AddRef
            uint bufferRefs = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(reusableInputBuffer, 2))(reusableInputBuffer); // Release
            if (sampleRefs != 1 || bufferRefs != 2) return false; // 1 for reusableInputBuffer + 1 held by reusableInputSample
            if (reusableInputCapacity >= requiredBytes)
            {
                samplePtr = reusableInputSample;
                bufferPtr = reusableInputBuffer;
                return true;
            }
            reusableInputBuffer.Dispose(); reusableInputBuffer = default;
            reusableInputSample.Dispose(); reusableInputSample = default;
            reusableInputCapacity = 0;
        }
        var sample = CreateSample(requiredBytes);
        try
        {
            var buffer = ContiguousBuffer(sample);
            reusableInputSample = sample;
            reusableInputBuffer = buffer;
            reusableInputCapacity = requiredBytes;
            samplePtr = reusableInputSample;
            bufferPtr = reusableInputBuffer;
            return true;
        }
        catch { sample.Dispose(); throw; }
    }

    private byte[]? ConvertSampleCore(nint input, long sequence)
    {
        long frameStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        using var apartment = new Apartment();
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(input, 36))(input, sequence * duration)); // SetSampleTime
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(input, 38))(input, duration)); // SetSampleDuration
        if (encoderEvents.Value != 0)
        {
            WaitForEncoderEvent(needInput: true, starting: sequence == 1, frameStarted);
            inputRequests--;
        }
        Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)Slot(transform, 24))(transform, 0, input, 0)); // ProcessInput
        if (encoderEvents.Value != 0) WaitForEncoderEvent(needInput: false, starting: sequence == 1, frameStarted);

        long outputWait = 0;
        int formatChanges = 0;
        while (true)
        {
            OutputInfo info;
            Check(((delegate* unmanaged[Stdcall]<nint, int, OutputInfo*, int>)Slot(transform, 7))(transform, 0, &info));
            using var supplied = (info.Flags & 0x100) == 0 ? CreateSample(info.Size, info.Alignment) : default;
            var output = new OutputData { Sample = supplied };
            int status;
            int result = ((delegate* unmanaged[Stdcall]<nint, int, int, OutputData*, int*, int>)Slot(transform, 25))
                (transform, 0, 1, &output, &status);
            using var events = new ComRef(output.Events);
            using var provided = new ComRef(output.Sample == (nint)supplied ? 0 : output.Sample);
            if (result == NeedInput && !encode && !hevc)
            {
                // The Windows low-latency AVC decoder can transiently report
                // NEED_MORE_INPUT before its worker publishes this same frame.
                // Retry output only: never replay input, skip a reference frame,
                // or acknowledge a picture we have not decoded. Keep malformed
                // or genuinely buffered input bounded by the normal failure path.
                if (outputWait == 0) { outputWait = System.Diagnostics.Stopwatch.GetTimestamp(); DeferredOutputFrames++; }
                if (System.Diagnostics.Stopwatch.GetElapsedTime(outputWait).TotalMilliseconds < 100)
                { Thread.Sleep(1); continue; }
            }
            if (result == NeedInput && encoderEvents.Value == 0) return null;
            if (result == StreamChange)
            {
                // Intel's AVC MFT publishes its finalized output type with the
                // first access unit. This is negotiation, not a driver failure.
                // Retry output for the input already accepted; never submit it twice.
                if (++formatChanges > 4) throw new InvalidDataException("The video codec repeatedly changed its output format.");
                if (encode)
                {
                    SelectEncoderOutput();
                    EncoderFormatChanges++;
                    // An asynchronous MFT issues a fresh output credit after
                    // renegotiation. Reusing the consumed event is E_UNEXPECTED.
                    if (encoderEvents.Value != 0) WaitForEncoderEvent(needInput: false, starting: sequence == 1, frameStarted);
                }
                else SelectDecoderOutput();
                continue;
            }
            Check(result);
            if (output.Sample == 0) throw new InvalidDataException("Media Foundation returned no output sample.");
            using var outputBuffer = ContiguousBuffer(output.Sample);
            var pixels = ReadOutput(outputBuffer);
            if (encode && !hevc) return H264RandomAccess.StripFillerNals(pixels);
            return hevc && encode && sequence == 1 ? AddHevcHeaders(pixels) : pixels;
        }
    }

    private byte[] AddHevcHeaders(byte[] packet)
    {
        const int allParameterSets = 7;
        if (!HasAnnexBStart(packet))
            throw new InvalidDataException("The HEVC encoder did not provide an Annex B access unit.");
        int parameters = HevcParameterSets(packet);
        if (parameters == allParameterSets) return packet;
        nint type;
        Check(((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)Slot(transform, 18))(transform, 0, &type)); // GetOutputCurrentType
        using var outputType = new ComRef(type);
        Guid key = SequenceHeader;
        int size;
        int result = ((delegate* unmanaged[Stdcall]<nint, Guid*, int*, int>)Slot(type, 14))(type, &key, &size);
        if (result < 0 || size <= 0 || size > MaxPacket - packet.Length)
            throw new InvalidDataException("The HEVC encoder did not provide stream parameters.");
        byte[] combined = new byte[size + packet.Length];
        fixed (byte* destination = combined)
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, int, nint, int>)Slot(type, 15))
                (type, &key, destination, size, 0)); // GetBlob
        var headers = combined.AsSpan(0, size);
        if (!HasAnnexBStart(headers) || (HevcParameterSets(headers) | parameters) != allParameterSets)
            throw new InvalidDataException("The HEVC encoder did not provide Annex B stream parameters.");
        packet.CopyTo(combined, size);
        return combined;
    }

    internal static bool HasAnnexBStart(ReadOnlySpan<byte> data) =>
        data.StartsWith("\0\0\u0001"u8) || data.StartsWith("\0\0\0\u0001"u8);

    private static int HevcParameterSets(ReadOnlySpan<byte> data)
    {
        int found = 0;
        for (int i = 2; i < data.Length - 1; i++)
        {
            if (data[i] != 1 || data[i - 1] != 0 || data[i - 2] != 0) continue;
            int type = (data[i + 1] >> 1) & 63;
            if (type is >= 32 and <= 34) found |= 1 << (type - 32);
        }
        return found;
    }

    private byte[] ReadOutput(nint buffer)
    {
        if (hardware && !encode)
        {
            using var surface = Query(buffer, DxgiBuffer);
            if (surface.Value == 0) throw new InvalidDataException("The decoder did not return a GPU surface.");
        }
        if (decodedPixels is not null && Query(buffer, Buffer2D) is { Value: not 0 } planar)
        {
            using (planar)
            {
                var contiguous = paddedPixels ?? decodedPixels;
                fixed (byte* target = contiguous)
                    Check(((delegate* unmanaged[Stdcall]<nint, byte*, int, int>)Slot(planar, 8))
                        (planar, target, contiguous.Length)); // ContiguousCopyTo
                if (paddedPixels is not null) CopyVisiblePixels(paddedPixels, decodedPixels);
                return decodedPixels;
            }
        }
        var source = Lock(buffer, out int length);
        try
        {
            if (decodedPixels is null ? length is <= 0 or > MaxPacket : length != (paddedPixels ?? decodedPixels).Length)
                throw new InvalidDataException($"Unexpected Media Foundation output size ({length} bytes).");
            var output = new ReadOnlySpan<byte>((void*)source, length);
            if (decodedPixels is null) return output.ToArray();
            if (paddedPixels is not null) CopyVisiblePixels(output, decodedPixels);
            else output.CopyTo(decodedPixels);
            return decodedPixels;
        }
        finally { Unlock(buffer); }
    }

    private void SelectDecoderOutput()
    {
        for (int index = 0; ; index++)
        {
            nint ptr;
            int result = ((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)Slot(transform, 14))
                (transform, 0, index, &ptr); // GetOutputAvailableType
            if (result == NoMoreTypes) throw new InvalidOperationException("The video decoder has no NV12 output.");
            Check(result);
            using var candidate = new ComRef(ptr);
            Guid subtype, key = Subtype;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(candidate, 10))(candidate, &key, &subtype));
            if (subtype != Nv12) continue;
            ulong dimensions;
            key = FrameSize;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)Slot(candidate, 8))(candidate, &key, &dimensions));
            if (dimensions == Pair(width, height)) paddedPixels = null;
            // Software MFTs also expose macroblock-padded NV12 surfaces for
            // native 1080 pictures. Accept padding only when the decoder's
            // explicit visible aperture exactly matches the stream header.
            else ConfigurePaddedOutput(candidate, dimensions);
            SetType(candidate, output: true);
            return;
        }
    }

    private void SelectEncoderOutput()
    {
        for (int index = 0; index < 32; index++)
        {
            nint pointer;
            int result = ((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)Slot(transform, 14))
                (transform, 0, index, &pointer);
            if (result == NoMoreTypes) break;
            Check(result);
            using var candidate = new ComRef(pointer);
            Guid subtype, key = Subtype;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(candidate, 10))(candidate, &key, &subtype));
            if (hevc ? subtype != Hevc && subtype != H265 : subtype != H264) continue;
            // Preserve the driver-provided headers/profile and the dimensions,
            // cadence and bitrate selected for this shared stream.
            SetUInt32(candidate, AverageBitrate, targetBitrate);
            SetType(candidate, output: true);
            return;
        }
        throw new InvalidDataException("The encoder did not offer the requested compressed output format.");
    }

    private static ComRef CreateType(Guid subtype)
    {
        Check(MFCreateMediaType(out var pointer));
        var type = new ComRef(pointer);
        try
        {
            SetGuid(type, MajorType, Video);
            SetGuid(type, Subtype, subtype);
            return type;
        }
        catch { type.Dispose(); throw; }
    }

    private void SetType(nint type, bool output)
    {
        if (encode || !output)
        {
            SetUInt64(type, FrameSize, Pair(width, height));
            SetUInt64(type, FrameRate, Pair(frameRate, 1));
            SetUInt64(type, PixelAspect, Pair(1, 1));
            SetUInt32(type, Interlace, 2); // Progressive.
        }
        if (encode)
        {
            // Explicitly signal BT.709 studio range (16-235) so encoders embed matching VUI metadata
            // and Android / TV / Windows decoders never fall back to a mismatched BT.601 matrix.
            SetUInt32(type, VideoPrimaries, 2);    // MFVideoPrimaries_BT709
            SetUInt32(type, YuvMatrix, 1);         // MFVideoTransferMatrix_BT709
            SetUInt32(type, TransferFunction, 5);  // MFVideoTransFunc_709
            SetUInt32(type, VideoNominalRange, 2); // MFNominalRange_16_235
        }
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)Slot(transform, output ? 16 : 15))
            (transform, 0, type, 0);
        if (hr < 0 && encode)
        {
            // Some OEM MFTs reject extended color attributes on SetInputType/SetOutputType; retry without them.
            DeleteAttribute(type, VideoPrimaries);
            DeleteAttribute(type, YuvMatrix);
            DeleteAttribute(type, TransferFunction);
            DeleteAttribute(type, VideoNominalRange);
            Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)Slot(transform, output ? 16 : 15))
                (transform, 0, type, 0));
            return;
        }
        Check(hr);
    }

    private static void DeleteAttribute(nint attributes, Guid key) =>
        ((delegate* unmanaged[Stdcall]<nint, Guid*, int>)Slot(attributes, 19))(attributes, &key); // DeleteItem

    private void SetCodecProperty(Guid property, ushort type, int value)
    {
        using var api = Query(transform, CodecApi);
        if (api.Value == 0) throw new InvalidOperationException("Video codec configuration is unavailable.");
        var variant = new Variant { Type = type, Value = value };
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Variant*, int>)Slot(api, 9))(api, &property, &variant));
    }

    private static ComRef CreateSample(int capacity, int alignment = 0)
    {
        if (capacity <= 0) throw new InvalidDataException("Invalid Media Foundation sample capacity.");
        Check(MFCreateSample(out var pointer));
        var sample = new ComRef(pointer);
        try
        {
            Check(MFCreateAlignedMemoryBuffer(capacity, Math.Max(0, alignment - 1), out var bufferPointer));
            using var buffer = new ComRef(bufferPointer);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(sample, 42))(sample, buffer)); // AddBuffer
            return sample;
        }
        catch { sample.Dispose(); throw; }
    }

    private static ComRef ContiguousBuffer(nint sample)
    {
        nint buffer;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(sample, 41))(sample, &buffer));
        return new(buffer);
    }
    private static nint Lock(nint buffer, out int length)
    {
        nint address;
        int currentLength;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int*, int*, int>)Slot(buffer, 3))(buffer, &address, null, &currentLength));
        length = currentLength;
        return address;
    }
    private static void Unlock(nint buffer) => Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(buffer, 4))(buffer));
    private void Message(int message) => Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int>)Slot(transform, 23))(transform, message, 0));
    private static ulong Pair(int high, int low) => ((ulong)(uint)high << 32) | (uint)low;
    private static void SetGuid(nint attrs, Guid key, Guid value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(attrs, 24))(attrs, &key, &value));
    private static void SetUInt32(nint attrs, Guid key, int value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int, int>)Slot(attrs, 21))(attrs, &key, value));
    private static void SetUInt64(nint attrs, Guid key, ulong value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)Slot(attrs, 22))(attrs, &key, value));
    private static ComRef Query(nint obj, Guid iid) =>
        Marshal.QueryInterface(obj, in iid, out var ptr) >= 0 ? new(ptr) : default;
    private static nint Slot(nint obj, int index) => (*(nint**)obj)[index];
    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr, -1);

    public void Dispose()
    {
        if (mtaCookie == 0) return;
        using (var apartment = new Apartment())
        {
            ShutdownHardwareEncoder();
            reusableInputBuffer.Dispose(); reusableInputBuffer = default;
            reusableInputSample.Dispose(); reusableInputSample = default;
            reusableInputCapacity = 0;
            if (transform != 0) { Marshal.Release(transform); transform = 0; }
            deviceManager.Dispose();
            deviceManager = default;
            if (started) { MFShutdown(); started = false; }
        }
        CoDecrementMTAUsage(mtaCookie);
        mtaCookie = 0;
    }

    private readonly record struct ComRef(nint Value) : IDisposable
    {
        public void Dispose() { if (Value != 0) Marshal.Release(Value); }
        public static implicit operator nint(ComRef reference) => reference.Value;
    }

    private readonly struct Apartment : IDisposable
    {
        private readonly bool initialized;
        public Apartment()
        {
            int result = CoInitializeEx(0, 0);
            if (result != unchecked((int)0x80010106)) Check(result); // Existing WinForms STA is also valid.
            initialized = result >= 0;
        }
        public void Dispose() { if (initialized) CoUninitialize(); }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct OutputInfo { public int Flags, Size, Alignment; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RegisteredType { public Guid Major, Subtype; }
    [StructLayout(LayoutKind.Sequential)]
    private struct OutputData { public int StreamId; public nint Sample; public int Status; public nint Events; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public int Value; }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, int flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoIncrementMTAUsage(out nint cookie);
    [DllImport("ole32.dll")] private static extern int CoDecrementMTAUsage(nint cookie);
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(Guid* clsid, nint outer, int context, Guid* iid, out nint obj);
    [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFTEnumEx(Guid category, uint flags, RegisteredType* input,
        RegisteredType* output, out nint* matches, out uint count);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out nint type);
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out nint sample);
    [DllImport("mfplat.dll")] private static extern int MFCreateAlignedMemoryBuffer(int length, int alignment, out nint buffer);
}
