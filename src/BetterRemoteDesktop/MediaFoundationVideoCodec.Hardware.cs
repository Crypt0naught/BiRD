using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal sealed unsafe partial class MediaFoundationVideoCodec
{
    private static readonly Guid AsyncUnlock = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    private static readonly Guid EventGenerator = new("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
    private static readonly Guid Shutdown = new("97ec2ea4-0e42-4937-97ac-9d6d328824e1");
    private static readonly Guid RateControl = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid MaxBitrate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    private static readonly Guid BPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    private static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid CabacEnable = new("ee6cad62-d305-4248-a50e-e1b255f7caf8");
    private static readonly Guid DirtyRectsExtension = new("9ba70225-b342-4e97-9126-0b566ab7ea7e");
    private static readonly Guid D3D11Aware = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
    private static readonly Guid Multithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
    private static readonly Guid DxgiBuffer = new("e7174cfa-1c9e-48b1-8866-626226bfc258");
    private static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid FriendlyName = new("314ffbae-5b41-4c95-9c19-4e7d586face3");
    private static readonly Guid DisplayAperture = new("d7388766-18fe-48c6-a177-ee894867c8c4");
    private static readonly Guid GeometricAperture = new("66758743-7e5f-400d-980a-aa8596c85696");
    private const int NoEventsAvailable = unchecked((int)0xc00d3e80);
    private const int PeakConstrainedVbrMode = 1;
    private const int CbrMode = 0;
    private ComRef encoderEvents, deviceManager;
    private int inputRequests;
    private bool usingPeakVbr;
    private byte[]? paddedPixels;
    private int paddedWidth, paddedHeight, cropX, cropY;

    private static readonly Guid Texture2DId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    internal static int PeakBitrateFor(int meanBitrate) =>
        (int)Math.Clamp((long)meanBitrate * 3 / 2, Math.Max(meanBitrate, 100_000), 15_000_000L);

    private void ConfigureHardwareEncoder(nint d3d11Device)
    {
        using var attributes = GetTransformAttributes();
        SetUInt32(attributes, AsyncUnlock, 1);
        encoderEvents = Query(transform, EventGenerator);
        if (encoderEvents.Value == 0) throw new InvalidOperationException("The hardware encoder has no event generator.");
        if (d3d11Device != 0) TryAttachEncoderD3D11Device(attributes, d3d11Device);
        SetOptionalCodecProperty(LowLatency, 11, -1);
        // Prefer Peak-Constrained VBR (1.5x peak headroom) so text scrolls and on-demand keyframes
        // stay crisp without crushing QP while static/unchanged areas emit near-zero skip bits.
        if (TrySetOptionalCodecProperty(RateControl, 19, PeakConstrainedVbrMode))
        {
            usingPeakVbr = true;
            SetOptionalCodecProperty(MaxBitrate, 19, PeakBitrateFor(targetBitrate));
        }
        else
        {
            usingPeakVbr = false;
            SetOptionalCodecProperty(RateControl, 19, CbrMode);
        }
        SetOptionalCodecProperty(BPictureCount, 19, 0);
        if (!hevc) SetOptionalCodecProperty(CabacEnable, 11, -1); // CABAC entropy coding (~10-15% better efficiency)
        // Very long GOP eliminates periodic forced I-frames that visibly blur dense text every few seconds;
        // BiRD runs over lossless TCP/WebSocket and triggers exact on-demand IDRs on join/catch-up/resize.
        SetOptionalCodecProperty(GopSize, 19, Math.Clamp(frameRate * 600, 9_000, 36_000));
        // Favor crisp desktop text at <=30 FPS while keeping 60 FPS GPU latency low.
        SetOptionalCodecProperty(QualityVsSpeed, 19, frameRate >= 60 ? 25 : 40);
    }

    private void TryAttachEncoderD3D11Device(nint attributes, nint d3d11Device)
    {
        try
        {
            int aware = 0;
            Guid key = D3D11Aware;
            if (((delegate* unmanaged[Stdcall]<nint, Guid*, int*, int>)Slot(attributes, 7))(attributes, &key, &aware) < 0 || aware == 0)
                return;
            using var multithread = Query(d3d11Device, Multithread);
            if (multithread.Value == 0) return;
            ((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(multithread, 5))(multithread, 1); // SetMultithreadProtected
            if (MFCreateDXGIDeviceManager(out uint resetToken, out nint manager) < 0 || manager == 0) return;
            var ownedManager = new ComRef(manager);
            if (((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)Slot(ownedManager, 7))(ownedManager, d3d11Device, resetToken) < 0 ||
                ((delegate* unmanaged[Stdcall]<nint, int, nint, int>)Slot(transform, 23))(transform, 2, ownedManager) < 0)
            {
                ownedManager.Dispose();
                return;
            }
            deviceManager = ownedManager;
        }
        catch { deviceManager.Dispose(); deviceManager = default; }
    }

    private ComRef CreateDxgiSample(nint d3d11Texture)
    {
        using var apartment = new Apartment();
        Check(MFCreateSample(out nint samplePtr));
        var sample = new ComRef(samplePtr);
        try
        {
            Guid iid = Texture2DId;
            Check(MFCreateDXGISurfaceBuffer(&iid, d3d11Texture, 0, false, out nint bufferPtr));
            using var buffer = new ComRef(bufferPtr);
            // Intel Quick Sync and some D3D11 MFTs require CurrentLength to be populated on DXGI buffers.
            int length = width * height * 3 / 2;
            using (var buffer2D = Query(buffer, Buffer2D))
            {
                if (buffer2D.Value != 0 &&
                    ((delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(buffer2D, 7))(buffer2D, &length) < 0) // GetContiguousLength
                    length = width * height * 3 / 2;
            }
            Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(buffer, 6))(buffer, length)); // SetCurrentLength
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(sample, 42))(sample, buffer)); // AddBuffer
            return sample;
        }
        catch { sample.Dispose(); throw; }
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateDXGISurfaceBuffer(Guid* riid, nint punkSurface, uint uSubresourceIndex,
        [MarshalAs(UnmanagedType.Bool)] bool fBottomUpWhenLinear, out nint ppBuffer);

    private bool TrySetOptionalCodecProperty(Guid key, ushort type, int value)
    {
        try { SetCodecProperty(key, type, value); return true; }
        catch (Exception ex) when (VideoCodecSupport.IsCodecFailure(ex)) { return false; }
    }

    private void SetOptionalCodecProperty(Guid key, ushort type, int value) =>
        _ = TrySetOptionalCodecProperty(key, type, value);

    private void AttachDirtyRects(nint sample, long sequence, ReadOnlySpan<Rectangle> dirtyRects)
    {
        if (!encode || sample == 0) return;
        DeleteAttribute(sample, DirtyRectsExtension);
        if (dirtyRects.IsEmpty || dirtyRects.Length > 64) return;
        // DIRTYRECT_INFO: DWORD FrameNumber, DWORD NumDirtyRects, RECT DirtyRects[count]
        int count = 0;
        Span<int> blob = stackalloc int[2 + dirtyRects.Length * 4];
        for (int i = 0; i < dirtyRects.Length; i++)
        {
            var r = dirtyRects[i];
            int left = Math.Clamp(r.Left, 0, width);
            int top = Math.Clamp(r.Top, 0, height);
            int right = Math.Clamp(r.Right, left, width);
            int bottom = Math.Clamp(r.Bottom, top, height);
            if (right <= left || bottom <= top) continue;
            int offset = 2 + count * 4;
            blob[offset] = left;
            blob[offset + 1] = top;
            blob[offset + 2] = right;
            blob[offset + 3] = bottom;
            count++;
        }
        if (count == 0) return;
        blob[0] = unchecked((int)sequence);
        blob[1] = count;
        Guid key = DirtyRectsExtension;
        int bytes = (2 + count * 4) * sizeof(int);
        fixed (int* ptr = blob)
            _ = ((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, int, int>)Slot(sample, 26))
                (sample, &key, (byte*)ptr, bytes); // IMFAttributes::SetBlob
    }

    private void WaitForEncoderEvent(bool needInput, bool starting, long frameStarted)
    {
        const int needInputEvent = 601, haveOutputEvent = 602;
        // All input/output/renegotiation waits share one frame deadline.
        // Driver warmup is not steady-state encode throughput. Keep it bounded,
        // but do not permanently abandon a GPU because its first frame is slow.
        long waitStarted = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(frameStarted) < TimeSpan.FromMilliseconds(starting ? 1000 : 250))
        {
            if (needInput && inputRequests > 0) return;
            nint pointer;
            int result = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)Slot(encoderEvents, 3))
                (encoderEvents, 1, &pointer); // GetEvent with MF_EVENT_FLAG_NO_WAIT.
            if (result == NoEventsAvailable)
            {
                // Yield briefly for sub-2.5 ms discrete GPU encodes (NVENC) without spinning a full CPU core
                // during 6-7 ms integrated GPU encodes (Intel Quick Sync).
                if (Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds < 2.5) Thread.Yield();
                else Thread.Sleep(1);
                continue;
            }
            Check(result);
            using var item = new ComRef(pointer);
            int status, kind;
            Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(item, 35))(item, &status)); // GetStatus
            Check(status);
            Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(item, 33))(item, &kind)); // GetType
            if (kind == needInputEvent) inputRequests++;
            if (kind == haveOutputEvent)
            {
                if (!needInput) return;
                throw new InvalidDataException("The hardware encoder returned an extra frame.");
            }
        }
        throw new InvalidOperationException("The hardware encoder did not process a frame in low-latency mode.");
    }

    private void ConfigureHardwareDecoder(nint d3d11Device = 0)
    {
        using var attributes = GetTransformAttributes();
        int aware;
        Guid key = D3D11Aware;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int*, int>)Slot(attributes, 7))(attributes, &key, &aware));
        if (aware == 0) throw new InvalidOperationException("The video decoder does not support Direct3D 11.");

        ComRef ownedDevice = default;
        nint targetDevice = d3d11Device;
        if (targetDevice == 0)
        {
            const uint hardwareDriver = 1, videoSupport = 0x800, sdkVersion = 7;
            Check(D3D11CreateDevice(0, hardwareDriver, 0, videoSupport, 0, 0, sdkVersion, out nint pointer, 0, 0));
            ownedDevice = new ComRef(pointer);
            targetDevice = pointer;
        }
        using (ownedDevice)
        {
            hardwareDevice = AdapterName(targetDevice) ?? "Direct3D 11 video decoder";
            using var multithread = Query(targetDevice, Multithread);
            if (multithread.Value == 0) throw new InvalidOperationException("The video device does not support thread protection.");
            ((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(multithread, 5))(multithread, 1); // SetMultithreadProtected
            Check(MFCreateDXGIDeviceManager(out uint resetToken, out nint manager));
            deviceManager = new ComRef(manager);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)Slot(manager, 7))(manager, targetDevice, resetToken)); // ResetDevice
            Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int>)Slot(transform, 23))(transform, 2, manager)); // MFT_MESSAGE_SET_D3D_MANAGER
        }
    }

    private ComRef GetTransformAttributes()
    {
        nint attributes;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(transform, 8))(transform, &attributes));
        return new ComRef(attributes);
    }

    private static string? EncoderName(nint activation)
    {
        Guid key = FriendlyName;
        nint pointer = 0;
        int length;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int*, int>)Slot(activation, 13))
            (activation, &key, &pointer, &length); // IMFAttributes.GetAllocatedString
        try
        {
            return hr >= 0 && pointer != 0 && length is > 0 and <= 128 &&
                Marshal.PtrToStringUni(pointer, length) is { } name && !name.Any(char.IsControl) ? name : null;
        }
        finally { if (pointer != 0) Marshal.FreeCoTaskMem(pointer); }
    }

    private static string? AdapterName(nint device)
    {
        using var dxgi = Query(device, DxgiDevice);
        if (dxgi.Value == 0) return null;
        nint pointer;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgi, 7))(dxgi, &pointer) < 0 || pointer == 0) return null;
        using var adapter = new ComRef(pointer);
        AdapterDescription description;
        if (((delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)Slot(adapter, 8))(adapter, &description) < 0) return null;
        var name = new string(description.Name, 0, 128).TrimEnd('\0');
        return name.Length > 0 && !name.Any(char.IsControl) ? name : null;
    }

    private void ConfigurePaddedOutput(nint type, ulong dimensions)
    {
        int codedWidth = (int)(dimensions >> 32), codedHeight = (int)dimensions;
        VideoArea aperture;
        if (codedWidth < width || codedWidth > width + 63 || codedHeight < height || codedHeight > height + 63 ||
            ((codedWidth | codedHeight) & 1) != 0 ||
            (!ReadVideoArea(type, DisplayAperture, &aperture) && !ReadVideoArea(type, GeometricAperture, &aperture)) ||
            aperture.Width != width || aperture.Height != height || aperture.XFraction != 0 || aperture.YFraction != 0 ||
            aperture.X < 0 || aperture.Y < 0 || ((aperture.X | aperture.Y) & 1) != 0 ||
            aperture.X + width > codedWidth || aperture.Y + height > codedHeight)
            throw new InvalidDataException($"Decoder surface {codedWidth}×{codedHeight} does not match the {width}×{height} stream.");
        paddedWidth = codedWidth;
        paddedHeight = codedHeight;
        cropX = aperture.X;
        cropY = aperture.Y;
        int size = paddedWidth * paddedHeight * 3 / 2;
        if (paddedPixels?.Length != size) paddedPixels = new byte[size];
    }

    private static bool ReadVideoArea(nint type, Guid key, VideoArea* aperture)
    {
        int size;
        return ((delegate* unmanaged[Stdcall]<nint, Guid*, VideoArea*, int, int*, int>)Slot(type, 15))
            (type, &key, aperture, sizeof(VideoArea), &size) >= 0 && size == sizeof(VideoArea);
    }

    private void CopyVisiblePixels(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        for (int y = 0; y < height; y++)
            source.Slice((cropY + y) * paddedWidth + cropX, width).CopyTo(destination.Slice(y * width, width));
        int sourceChroma = paddedWidth * paddedHeight, destinationChroma = width * height;
        for (int y = 0; y < height / 2; y++)
            source.Slice(sourceChroma + (cropY / 2 + y) * paddedWidth + cropX, width)
                .CopyTo(destination.Slice(destinationChroma + y * width, width));
    }

    private void ShutdownHardwareEncoder()
    {
        if (hardware && transform != 0)
        {
            using var shutdown = Query(transform, Shutdown);
            if (shutdown.Value != 0)
                ((delegate* unmanaged[Stdcall]<nint, int>)Slot(shutdown, 3))(shutdown);
        }
        if (encoderEvents.Value != 0)
        {
            encoderEvents.Dispose();
            encoderEvents = default;
        }
    }

    [DllImport("d3d11.dll", ExactSpelling = true)] private static extern int D3D11CreateDevice(nint adapter, uint driver,
        nint software, uint flags, nint featureLevels, uint featureLevelCount, uint sdkVersion,
        out nint device, nint featureLevel, nint context);
    [DllImport("mfplat.dll")] private static extern int MFCreateDXGIDeviceManager(out uint resetToken, out nint manager);
    [StructLayout(LayoutKind.Sequential)]
    private struct VideoArea { public ushort XFraction; public short X; public ushort YFraction; public short Y; public int Width, Height; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDescription
    {
        public fixed char Name[128];
        public uint Vendor, Device, Subsystem, Revision;
        public nuint DedicatedVideo, DedicatedSystem, SharedSystem;
        public long Luid;
    }
}
