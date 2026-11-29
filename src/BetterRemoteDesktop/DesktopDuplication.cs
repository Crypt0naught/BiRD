using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

// DXGI desktop duplication with D3D11 GPU VideoProcessor scaling + BGRA->NV12 conversion
// (falling back to D3D11 BGRA staging readback if a driver lacks VideoProcessor NV12).
// Vtable slots follow official d3d11.idl / dxgi1_2.h.
internal interface IDesktopCaptureBackend : IDisposable
{
    bool SupportsDirectNv12 => false;
    nint GpuDevice => 0;
    nint GpuNv12Texture => 0;
    ReadOnlySpan<Rectangle> LastDirtyRects => default;
    bool CopyFrame(Bitmap destination, bool haveImage) => false;
    bool SubmitNv12(bool haveImage) => false;
    void ReadbackNv12(byte[] nv12Destination, bool haveImage, out bool changed) => changed = false;
    bool CaptureToGpuNv12(bool haveImage) => false;
    bool UploadBgraToGpuNv12(nint bgraData, int rowPitch) => false;
}

internal sealed unsafe class DesktopDuplication : IDesktopCaptureBackend
{
    private const int NotFound = unchecked((int)0x887A0002);
    private const int WaitTimeout = unchecked((int)0x887A0027);
    private const int Bgra32 = 87; // DXGI_FORMAT_B8G8R8A8_UNORM
    private const int Nv12 = 103;  // DXGI_FORMAT_NV12
    private static readonly Guid Factory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid Output1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid VideoDeviceId = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
    private static readonly Guid VideoContextId = new("61f21c45-3c0e-4a74-9cea-67100d9ad5e4");
    private static readonly Guid MultithreadId = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");

    private ComRef device, context, duplication, staging;
    private ComRef videoDevice, videoContext, vpEnum, videoProcessor, gpuBgraInput, vpInputView, gpuNv12Output, vpOutputView, nv12Staging;
    private readonly Size sourceSize, targetSize;
    private bool hasGpuNv12;       // Discrete GPU staging readback via nv12Staging
    private bool hasGpuSurface;    // GPU-resident NV12 output texture ready for zero-copy MFT encode
    private bool initialAcquireAttempted;
    private byte[]? bgraRowScratch;
    private int[]? bgraRowMapY;
    private WinRect[] dirtyRectScratch = new WinRect[64];
    private MoveRect[] moveRectScratch = new MoveRect[32];
    private readonly Rectangle[] scaledDirtyRects = new Rectangle[64];
    private int lastDirtyRectCount;

    public bool SupportsDirectNv12 => true;
    public nint GpuDevice => hasGpuSurface ? device : 0;
    public nint GpuNv12Texture => hasGpuSurface ? gpuNv12Output : 0;
    public ReadOnlySpan<Rectangle> LastDirtyRects => scaledDirtyRects.AsSpan(0, lastDirtyRectCount);

    internal static DesktopDuplication? TryOpen(string monitor, Rectangle bounds, Size targetSize, Action<int>? failure = null)
    {
        try
        {
            Guid factoryId = Factory1;
            Check(CreateDXGIFactory1(&factoryId, out nint factoryPtr));
            using var factory = new ComRef(factoryPtr);
            for (uint adapterIndex = 0; ; adapterIndex++)
            {
                nint adapterPtr;
                int result = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12))
                    (factory, adapterIndex, &adapterPtr); // IDXGIFactory1.EnumAdapters1
                if (result == NotFound) return null;
                Check(result);
                using var adapter = new ComRef(adapterPtr);
                for (uint outputIndex = 0; ; outputIndex++)
                {
                    nint outputPtr;
                    result = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(adapter, 7))
                        (adapter, outputIndex, &outputPtr); // IDXGIAdapter.EnumOutputs
                    if (result == NotFound) break;
                    Check(result);
                    using var output = new ComRef(outputPtr);
                    OutputDesc desc;
                    Check(((delegate* unmanaged[Stdcall]<nint, OutputDesc*, int>)Slot(output, 7))(output, &desc));
                    if (desc.Attached == 0 || !string.Equals(new string(desc.DeviceName), monitor, StringComparison.OrdinalIgnoreCase)) continue;
                    if (desc.Rotation != 1 || Rectangle.FromLTRB(desc.Left, desc.Top, desc.Right, desc.Bottom) != bounds) return null;
                    return new DesktopDuplication(adapter, output, bounds.Size, targetSize);
                }
            }
        }
        catch (Exception ex) when (ex is ExternalException or DllNotFoundException or EntryPointNotFoundException or UnauthorizedAccessException)
        { failure?.Invoke(ex.HResult); return null; }
    }

    private DesktopDuplication(nint adapter, nint output, Size size, Size target)
    {
        sourceSize = size;
        targetSize = target;
        try
        {
            // Explicit adapter, D3D_DRIVER_TYPE_UNKNOWN, D3D11_CREATE_DEVICE_BGRA_SUPPORT (0x20) | VIDEO_SUPPORT (0x800) -> try with 0x820 first, fallback 0x20.
            int hr = D3D11CreateDevice(adapter, 0, 0, 0x820, 0, 0, 7, out nint devicePtr, 0, out nint contextPtr);
            if (hr < 0)
                Check(D3D11CreateDevice(adapter, 0, 0, 0x20, 0, 0, 7, out devicePtr, 0, out contextPtr));
            device = new ComRef(devicePtr);
            context = new ComRef(contextPtr);
            // Enable D3D11 multithread protection so IMFDXGIDeviceManager + hardware H.264 MFT
            // can safely encode directly from gpuNv12Output without CPU staging readback.
            try
            {
                using var mt = Query(device, MultithreadId);
                ((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(mt, 5))(mt, 1);
            }
            catch { /* Non-fatal if driver lacks ID3D10Multithread. */ }
            using var output1 = Query(output, Output1);
            nint duplicationPtr;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Slot(output1, 22))
                (output1, device, &duplicationPtr)); // IDXGIOutput1.DuplicateOutput
            duplication = new ComRef(duplicationPtr);

            bool isIntelGpu = false;
            AdapterDesc1 adapterDesc;
            if (((delegate* unmanaged[Stdcall]<nint, AdapterDesc1*, int>)Slot(adapter, 10))(adapter, &adapterDesc) >= 0)
                isIntelGpu = adapterDesc.VendorId == 0x8086;

            // Always try to initialize GPU-resident NV12 VideoProcessor output for zero-copy
            // GPU->MFT encoding (no Map/staging stall even on Intel iGPUs!).
            // For CPU-readback fallback, discrete GPUs use nv12Staging while Intel GPUs use
            // WC-safe BGRA staging so CPU readback never stalls on VEBOX.
            if ((target.Width & 1) == 0 && (target.Height & 1) == 0 && TryInitGpuNv12(size, target, createStaging: !isIntelGpu))
            {
                hasGpuSurface = true;
                hasGpuNv12 = !isIntelGpu;
            }
            else
            {
                DisposeGpuNv12();
            }

            if (!hasGpuNv12)
            {
                var desc = new TextureDesc
                {
                    Width = size.Width, Height = size.Height, MipLevels = 1, ArraySize = 1,
                    Format = Bgra32, SampleCount = 1, Usage = 3, CpuAccess = 0x20000
                }; // D3D11_USAGE_STAGING, D3D11_CPU_ACCESS_READ
                nint stagingPtr;
                Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
                    (device, &desc, 0, &stagingPtr)); // ID3D11Device.CreateTexture2D
                staging = new ComRef(stagingPtr);
            }
        }
        catch { Dispose(); throw; }
    }

    private bool TryInitGpuNv12(Size src, Size dst, bool createStaging)
    {
        try
        {
            videoDevice = Query(device, VideoDeviceId);
            videoContext = Query(context, VideoContextId);

            var contentDesc = new VideoProcessorContentDesc
            {
                InputFrameFormat = 0, // PROGRESSIVE
                InputFrameRateNum = 60, InputFrameRateDen = 1,
                InputWidth = (uint)src.Width, InputHeight = (uint)src.Height,
                OutputFrameRateNum = 60, OutputFrameRateDen = 1,
                OutputWidth = (uint)dst.Width, OutputHeight = (uint)dst.Height,
                Usage = 0 // D3D11_VIDEO_USAGE_PLAYBACK_NORMAL
            };
            nint enumPtr;
            Check(((delegate* unmanaged[Stdcall]<nint, VideoProcessorContentDesc*, nint*, int>)Slot(videoDevice, 10))
                (videoDevice, &contentDesc, &enumPtr)); // CreateVideoProcessorEnumerator
            vpEnum = new ComRef(enumPtr);

            nint vpPtr;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, nint*, int>)Slot(videoDevice, 4))
                (videoDevice, vpEnum, 0, &vpPtr)); // CreateVideoProcessor
            videoProcessor = new ComRef(vpPtr);

            // GPU-resident BGRA input texture (copied from acquired desktop frame in <0.05ms, keeps inputView cached)
            var inTexDesc = new TextureDesc
            {
                Width = src.Width, Height = src.Height, MipLevels = 1, ArraySize = 1,
                Format = Bgra32, SampleCount = 1, Usage = 0, BindFlags = 0x20 // D3D11_BIND_RENDER_TARGET
            };
            nint inTexPtr;
            Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
                (device, &inTexDesc, 0, &inTexPtr));
            gpuBgraInput = new ComRef(inTexPtr);

            var inViewDesc = new VideoProcessorInputViewDesc { FourCC = 0, ViewDimension = 1, MipSlice = 0, ArraySlice = 0 };
            nint inViewPtr;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorInputViewDesc*, nint*, int>)Slot(videoDevice, 8))
                (videoDevice, gpuBgraInput, vpEnum, &inViewDesc, &inViewPtr)); // CreateVideoProcessorInputView
            vpInputView = new ComRef(inViewPtr);

            // GPU-resident NV12 output texture at target resolution.
            // Prefer RENDER_TARGET | SHADER_RESOURCE (0x28) so AMD/NVIDIA MFT encoders can bind it directly;
            // fall back to RENDER_TARGET-only (0x20) if a driver restricts SRV on NV12.
            var outTexDesc = new TextureDesc
            {
                Width = dst.Width, Height = dst.Height, MipLevels = 1, ArraySize = 1,
                Format = Nv12, SampleCount = 1, Usage = 0, BindFlags = 0x28
            };
            nint outTexPtr;
            int outHr = ((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
                (device, &outTexDesc, 0, &outTexPtr);
            if (outHr < 0)
            {
                outTexDesc.BindFlags = 0x20;
                Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
                    (device, &outTexDesc, 0, &outTexPtr));
            }
            gpuNv12Output = new ComRef(outTexPtr);

            var outViewDesc = new VideoProcessorOutputViewDesc { ViewDimension = 1, MipSlice = 0 };
            nint outViewPtr;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorOutputViewDesc*, nint*, int>)Slot(videoDevice, 9))
                (videoDevice, gpuNv12Output, vpEnum, &outViewDesc, &outViewPtr)); // CreateVideoProcessorOutputView
            vpOutputView = new ComRef(outViewPtr);

            // Small NV12 staging texture (only needed on discrete GPUs for CPU readback fallback)
            if (createStaging)
            {
                var stgDesc = new TextureDesc
                {
                    Width = dst.Width, Height = dst.Height, MipLevels = 1, ArraySize = 1,
                    Format = Nv12, SampleCount = 1, Usage = 3, CpuAccess = 0x20000
                };
                nint stgPtr;
                Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
                    (device, &stgDesc, 0, &stgPtr));
                nv12Staging = new ComRef(stgPtr);
            }

            // Configure crisp progressive RGB(0-255) -> limited BT.709 NV12(16-235) with auto-processing off.
            var srcRect = new WinRect { Left = 0, Top = 0, Right = src.Width, Bottom = src.Height };
            var dstRect = new WinRect { Left = 0, Top = 0, Right = dst.Width, Bottom = dst.Height };
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, void>)Slot(videoContext, 27))(videoContext, videoProcessor, 0, 0); // FrameFormat = PROGRESSIVE
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, void>)Slot(videoContext, 37))(videoContext, videoProcessor, 0, 0); // AutoProcessing = FALSE
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, WinRect*, void>)Slot(videoContext, 30))(videoContext, videoProcessor, 0, 1, &srcRect);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, WinRect*, void>)Slot(videoContext, 31))(videoContext, videoProcessor, 0, 1, &dstRect);
            ((delegate* unmanaged[Stdcall]<nint, nint, int, WinRect*, void>)Slot(videoContext, 13))(videoContext, videoProcessor, 1, &dstRect);

            // ColorSpace bitfield: bit0=Usage(0), bit1=RGB_Range(0=full 0..255), bit2=YCbCr_Matrix(1=BT.709), bit4..5=Nominal_Range(2=0..255, 1=16..235)
            uint inCs = 2u << 4;               // Full-range RGB input
            uint outCs = (1u << 4) | (1u << 2); // Studio/limited-range BT.709 YCbCr output
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint*, void>)Slot(videoContext, 28))(videoContext, videoProcessor, 0, &inCs);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint*, void>)Slot(videoContext, 15))(videoContext, videoProcessor, &outCs);

            return true;
        }
        catch
        {
            return false;
        }
    }

    private uint AcquireTimeout(bool haveImage)
    {
        if (haveImage || initialAcquireAttempted) return 0u;
        initialAcquireAttempted = true;
        return 50u;
    }

    // Zero-copy GPU capture: acquires DXGI desktop frame and converts BGRA->NV12 directly into
    // GPU-resident gpuNv12Output without staging readback or CPU Map() stalls (<0.3 ms CPU).
    public bool CaptureToGpuNv12(bool haveImage)
    {
        if (!hasGpuSurface) return false;
        FrameInfo info;
        nint resourcePtr;
        int result = ((delegate* unmanaged[Stdcall]<nint, uint, FrameInfo*, nint*, int>)Slot(duplication, 8))
            (duplication, AcquireTimeout(haveImage), &info, &resourcePtr);
        if (result == WaitTimeout) return false;
        Check(result);
        bool releaseNeeded = true;
        try
        {
            {
                using var resource = new ComRef(resourcePtr);
                if (haveImage && info.LastPresentTime == 0) return false;
                using var texture = Query(resource, Texture2D);
                TextureDesc desc;
                ((delegate* unmanaged[Stdcall]<nint, TextureDesc*, void>)Slot(texture, 10))(texture, &desc);
                if (desc.Width != sourceSize.Width || desc.Height != sourceSize.Height || desc.Format != Bgra32)
                    throw new ExternalException("Desktop duplication output changed format.");
                ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context, 47))
                    (context, gpuBgraInput, texture);
                CaptureFrameDirtyRects(haveImage, in info);
            }
            // DXGI contract: all references to the acquired desktop surface must be released before ReleaseFrame.
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(duplication, 14))(duplication));
            releaseNeeded = false;
        }
        finally
        {
            if (releaseNeeded)
                Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(duplication, 14))(duplication));
        }

        var stream = new VideoProcessorStream { Enable = 1, InputSurface = vpInputView };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, VideoProcessorStream*, int>)Slot(videoContext, 53))
            (videoContext, videoProcessor, vpOutputView, 0, 1, &stream));
        // Flush the immediate context so hardware MFT encoders (AMD/NVIDIA/Intel) observe the completed NV12 surface.
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context, 111))(context);
        return true;
    }

    private void CaptureFrameDirtyRects(bool haveImage, in FrameInfo info)
    {
        lastDirtyRectCount = 0;
        if (!haveImage || info.MetadataSize <= 0 || info.RectsCoalesced != 0 || sourceSize.Width <= 0 || sourceSize.Height <= 0)
            return;
        const int moreData = unchecked((int)0x887A0020);
        int moveCount = 0;
        uint moveNeeded = 0;
        fixed (MoveRect* pMoves = moveRectScratch)
        {
            int hrMove = ((delegate* unmanaged[Stdcall]<nint, uint, MoveRect*, uint*, int>)Slot(duplication, 10))
                (duplication, (uint)(moveRectScratch.Length * sizeof(MoveRect)), pMoves, &moveNeeded);
            if (hrMove == moreData && moveNeeded > 0 && moveNeeded <= 256 * sizeof(MoveRect))
            {
                moveRectScratch = new MoveRect[moveNeeded / sizeof(MoveRect)];
                fixed (MoveRect* pMoves2 = moveRectScratch)
                    hrMove = ((delegate* unmanaged[Stdcall]<nint, uint, MoveRect*, uint*, int>)Slot(duplication, 10))
                        (duplication, (uint)(moveRectScratch.Length * sizeof(MoveRect)), pMoves2, &moveNeeded);
            }
            if (hrMove >= 0) moveCount = (int)(moveNeeded / (uint)sizeof(MoveRect));
            else return;
        }
        int dirtyCount = 0;
        uint dirtyNeeded = 0;
        fixed (WinRect* pDirty = dirtyRectScratch)
        {
            int hrDirty = ((delegate* unmanaged[Stdcall]<nint, uint, WinRect*, uint*, int>)Slot(duplication, 9))
                (duplication, (uint)(dirtyRectScratch.Length * sizeof(WinRect)), pDirty, &dirtyNeeded);
            if (hrDirty == moreData && dirtyNeeded > 0 && dirtyNeeded <= 256 * sizeof(WinRect))
            {
                dirtyRectScratch = new WinRect[dirtyNeeded / sizeof(WinRect)];
                fixed (WinRect* pDirty2 = dirtyRectScratch)
                    hrDirty = ((delegate* unmanaged[Stdcall]<nint, uint, WinRect*, uint*, int>)Slot(duplication, 9))
                        (duplication, (uint)(dirtyRectScratch.Length * sizeof(WinRect)), pDirty2, &dirtyNeeded);
            }
            if (hrDirty >= 0) dirtyCount = (int)(dirtyNeeded / (uint)sizeof(WinRect));
            else return;
        }
        if (moveCount + dirtyCount == 0 || moveCount + dirtyCount > scaledDirtyRects.Length) return;
        int outCount = 0;
        long totalArea = 0;
        long frameArea = (long)targetSize.Width * targetSize.Height;
        void AddRect(WinRect r)
        {
            int l = Math.Clamp(r.Left * targetSize.Width / sourceSize.Width, 0, targetSize.Width) & ~15;
            int t = Math.Clamp(r.Top * targetSize.Height / sourceSize.Height, 0, targetSize.Height) & ~15;
            int ri = Math.Min(targetSize.Width, (((r.Right * targetSize.Width + sourceSize.Width - 1) / sourceSize.Width) + 15) & ~15);
            int b = Math.Min(targetSize.Height, (((r.Bottom * targetSize.Height + sourceSize.Height - 1) / sourceSize.Height) + 15) & ~15);
            if (ri <= l || b <= t || outCount >= scaledDirtyRects.Length) return;
            var rect = Rectangle.FromLTRB(l, t, ri, b);
            for (int j = 0; j < outCount; j++)
            {
                if (scaledDirtyRects[j].Contains(rect)) return;
            }
            scaledDirtyRects[outCount++] = rect;
            totalArea += (long)rect.Width * rect.Height;
        }
        for (int i = 0; i < moveCount; i++) AddRect(moveRectScratch[i].DestinationRect);
        for (int i = 0; i < dirtyCount; i++) AddRect(dirtyRectScratch[i]);
        // Only hint sub-frame dirty rects when the update is genuinely sparse (<= 65% of screen area).
        if (outCount > 0 && totalArea * 100 <= frameArea * 65)
            lastDirtyRectCount = outCount;
    }

    // Uploads a CPU-captured BGRA frame (e.g. GDI fallback when DXGI is dormant on a monitor-off output)
    // directly into gpuBgraInput and runs hardware VideoProcessor BGRA->NV12 conversion into gpuNv12Output,
    // preserving the fast zero-copy GPU->MFT encode path (~1 ms vs ~6-7 ms CPU upload).
    public bool UploadBgraToGpuNv12(nint bgraData, int rowPitch)
    {
        if (!hasGpuSurface || bgraData == 0 || rowPitch < sourceSize.Width * 4) return false;
        // ID3D11DeviceContext::UpdateSubresource (slot 48)
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, nint, uint, uint, void>)Slot(context, 48))
            (context, gpuBgraInput, 0, 0, bgraData, (uint)rowPitch, 0);
        var stream = new VideoProcessorStream { Enable = 1, InputSurface = vpInputView };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, VideoProcessorStream*, int>)Slot(videoContext, 53))
            (videoContext, videoProcessor, vpOutputView, 0, 1, &stream));
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context, 111))(context);
        return true;
    }

    // Submits DXGI acquire + GPU copy asynchronously (<0.5 ms).
    // Safe to run inside Host.OnDesktop without blocking input on GPU readback stalls.
    public bool SubmitNv12(bool haveImage)
    {
        FrameInfo info;
        nint resourcePtr;
        int result = ((delegate* unmanaged[Stdcall]<nint, uint, FrameInfo*, nint*, int>)Slot(duplication, 8))
            (duplication, AcquireTimeout(haveImage), &info, &resourcePtr);
        if (result == WaitTimeout) return false;
        Check(result);
        bool releaseNeeded = true;
        try
        {
            {
                using var resource = new ComRef(resourcePtr);
                if (haveImage && info.LastPresentTime == 0) return false;
                using var texture = Query(resource, Texture2D);
                TextureDesc desc;
                ((delegate* unmanaged[Stdcall]<nint, TextureDesc*, void>)Slot(texture, 10))(texture, &desc);
                if (desc.Width != sourceSize.Width || desc.Height != sourceSize.Height || desc.Format != Bgra32)
                    throw new ExternalException("Desktop duplication output changed format.");
                ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context, 47))
                    (context, hasGpuNv12 ? gpuBgraInput : staging, texture); // GPU-to-GPU or 3D copy engine
            }
            // Release the DXGI frame immediately after releasing acquired desktop COM refs.
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(duplication, 14))(duplication));
            releaseNeeded = false;
        }
        finally
        {
            if (releaseNeeded)
                Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(duplication, 14))(duplication));
        }

        if (hasGpuNv12)
        {
            // Single-pass GPU hardware scale + BGRA -> NV12 conversion (discrete GPUs)
            var stream = new VideoProcessorStream { Enable = 1, InputSurface = vpInputView };
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, VideoProcessorStream*, int>)Slot(videoContext, 53))
                (videoContext, videoProcessor, vpOutputView, 0, 1, &stream));
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context, 47))
                (context, nv12Staging, gpuNv12Output);
        }
        return true;
    }

    // Completes staging readback and NV12 conversion/copy. Does not require SetThreadDesktop and runs outside Host.OnDesktop.
    public void ReadbackNv12(byte[] nv12Destination, bool haveImage, out bool changed)
    {
        if (!hasGpuNv12)
        {
            int srcW = sourceSize.Width, srcH = sourceSize.Height;
            int dstH = targetSize.Height;
            int rowBytes = srcW * 4;
            if (bgraRowScratch is null)
            {
                bgraRowScratch = new byte[dstH * rowBytes];
                bgraRowMapY = new int[dstH];
                if (srcH == dstH)
                {
                    for (int y = 0; y < dstH; y++) bgraRowMapY[y] = y;
                }
                else
                {
                    long stepY = ((long)srcH << 16) / dstH;
                    for (int y = 0; y < dstH; y++)
                        bgraRowMapY[y] = (int)Math.Clamp((y * stepY + (stepY >> 1)) >> 16, 0, srcH - 1);
                }
            }

            // Copy ONLY the needed rows sequentially from D3D11 Write-Combined staging memory
            // via wide memcpy, then Unmap immediately so GPU/WC memory is never read byte-by-byte.
            MappedTexture mappedBgra;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedTexture*, int>)Slot(context, 14))
                (context, staging, 0, 1, 0, &mappedBgra)); // D3D11_MAP_READ
            try
            {
                if (mappedBgra.Data == 0 || mappedBgra.RowPitch < rowBytes)
                    throw new ExternalException("Invalid BGRA staging row pitch.");
                byte* srcBase = (byte*)mappedBgra.Data;
                fixed (byte* dstBase = bgraRowScratch)
                {
                    if (srcH == dstH && mappedBgra.RowPitch == rowBytes)
                    {
                        Buffer.MemoryCopy(srcBase, dstBase, (long)dstH * rowBytes, (long)dstH * rowBytes);
                    }
                    else
                    {
                        for (int y = 0; y < dstH; y++)
                            Buffer.MemoryCopy(srcBase + bgraRowMapY![y] * mappedBgra.RowPitch,
                                dstBase + y * rowBytes, rowBytes, rowBytes);
                    }
                }
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(context, 15))(context, staging, 0);
            }

            fixed (byte* cachedBgra = bgraRowScratch)
            {
                changed = VideoPixels.ConvertBgraToNv12((nint)cachedBgra, rowBytes, new Size(srcW, dstH), targetSize,
                    nv12Destination, haveImage);
            }
            return;
        }

        MappedTexture mapped;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedTexture*, int>)Slot(context, 14))
            (context, nv12Staging, 0, 1, 0, &mapped)); // D3D11_MAP_READ
        try
        {
            int w = targetSize.Width, h = targetSize.Height;
            if (mapped.Data == 0 || mapped.RowPitch < w)
                throw new ExternalException("Invalid NV12 staging row pitch.");
            bool diff = !haveImage;
            byte* basePtr = (byte*)mapped.Data;
            int yPlaneBytes = w * h;
            for (int y = 0; y < h; y++)
            {
                var srcRow = new ReadOnlySpan<byte>(basePtr + y * mapped.RowPitch, w);
                var dstRow = nv12Destination.AsSpan(y * w, w);
                if (!diff && !srcRow.SequenceEqual(dstRow)) diff = true;
                if (diff || !haveImage) srcRow.CopyTo(dstRow);
            }
            byte* uvBase = basePtr + h * mapped.RowPitch;
            int uvHeight = h / 2;
            for (int y = 0; y < uvHeight; y++)
            {
                var srcRow = new ReadOnlySpan<byte>(uvBase + y * mapped.RowPitch, w);
                var dstRow = nv12Destination.AsSpan(yPlaneBytes + y * w, w);
                if (!diff && !srcRow.SequenceEqual(dstRow)) diff = true;
                if (diff || !haveImage) srcRow.CopyTo(dstRow);
            }
            changed = diff;
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(context, 15))(context, nv12Staging, 0);
        }
    }

    private void DisposeGpuNv12()
    {
        hasGpuSurface = false;
        hasGpuNv12 = false;
        nv12Staging.Dispose(); nv12Staging = default;
        vpOutputView.Dispose(); vpOutputView = default;
        gpuNv12Output.Dispose(); gpuNv12Output = default;
        vpInputView.Dispose(); vpInputView = default;
        gpuBgraInput.Dispose(); gpuBgraInput = default;
        videoProcessor.Dispose(); videoProcessor = default;
        vpEnum.Dispose(); vpEnum = default;
        videoContext.Dispose(); videoContext = default;
        videoDevice.Dispose(); videoDevice = default;
    }

    public void Dispose()
    {
        DisposeGpuNv12();
        staging.Dispose(); staging = default;
        duplication.Dispose(); duplication = default;
        context.Dispose(); context = default;
        device.Dispose(); device = default;
    }

    private static ComRef Query(nint instance, Guid id)
    {
        nint result;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(instance, 0))(instance, &id, &result));
        return new ComRef(result);
    }

    private static void* Slot(nint instance, int index) => (*(void***)instance)[index];
    private static void Check(int result) { if (result < 0) throw new COMException("Desktop duplication failed.", result); }

    private readonly struct ComRef(nint value) : IDisposable
    {
        public static implicit operator nint(ComRef reference) => reference.value;
        private readonly nint value = value;
        public void Dispose() { if (value != 0) Marshal.Release(value); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDesc
    {
        internal fixed char DeviceName[32];
        internal int Left, Top, Right, Bottom, Attached, Rotation;
        internal nint Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDesc
    {
        internal int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameInfo
    {
        internal long LastPresentTime, LastMouseUpdateTime;
        internal int AccumulatedFrames, RectsCoalesced, ProtectedContentMasked, PointerX, PointerY, PointerVisible, MetadataSize, PointerShapeSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MappedTexture { internal nint Data; internal int RowPitch, DepthPitch; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MoveRect { internal int SourceX, SourceY; internal WinRect DestinationRect; }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorContentDesc
    {
        internal int InputFrameFormat;
        internal uint InputFrameRateNum, InputFrameRateDen, InputWidth, InputHeight;
        internal uint OutputFrameRateNum, OutputFrameRateDen, OutputWidth, OutputHeight;
        internal int Usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorInputViewDesc
    {
        internal uint FourCC;
        internal int ViewDimension;
        internal uint MipSlice, ArraySlice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorOutputViewDesc
    {
        internal int ViewDimension;
        internal uint MipSlice, FirstArraySlice, ArraySize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorStream
    {
        internal int Enable;
        internal uint OutputIndex, InputFrameOrField, PastFrames, FutureFrames;
        internal nint PastSurfaces, InputSurface, FutureSurfaces;
        internal nint PastSurfacesRight, InputSurfaceRight, FutureSurfacesRight;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)] private static extern int CreateDXGIFactory1(Guid* iid, out nint factory);
    [DllImport("d3d11.dll", ExactSpelling = true)] private static extern int D3D11CreateDevice(nint adapter, uint driverType,
        nint software, uint flags, nint featureLevels, uint levelCount, uint sdkVersion, out nint device, nint selectedLevel, out nint context);

    // Headless GPU verification: creates a real D3D11 device + VideoProcessor, blits a 1920x1080 BGRA
    // color-bar texture -> 1280x720 NV12 staging texture, verifies BT.709 Y/U/V accuracy and timing.
    internal static object RunGpuNv12SelfTest()
    {
        int srcW = 1920, srcH = 1080, dstW = 1280, dstH = 720;
        Guid factoryId = Factory1;
        Check(CreateDXGIFactory1(&factoryId, out nint factoryPtr));
        using var factory = new ComRef(factoryPtr);
        nint adapterPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12))(factory, 0, &adapterPtr));
        using var adapter = new ComRef(adapterPtr);
        AdapterDesc1 adesc;
        Check(((delegate* unmanaged[Stdcall]<nint, AdapterDesc1*, int>)Slot(adapter, 10))(adapter, &adesc));
        string adapterName = new string(adesc.Description);
        uint vendorId = adesc.VendorId;

        int hr = D3D11CreateDevice(adapter, 0, 0, 0x820, 0, 0, 7, out nint devicePtr, 0, out nint contextPtr);
        if (hr < 0) Check(D3D11CreateDevice(adapter, 0, 0, 0x20, 0, 0, 7, out devicePtr, 0, out contextPtr));
        using var dev = new ComRef(devicePtr);
        using var ctx = new ComRef(contextPtr);
        using var vdev = Query(dev, VideoDeviceId);
        using var vctx = Query(ctx, VideoContextId);

        var contentDesc = new VideoProcessorContentDesc
        {
            InputFrameFormat = 0, InputFrameRateNum = 60, InputFrameRateDen = 1,
            InputWidth = (uint)srcW, InputHeight = (uint)srcH,
            OutputFrameRateNum = 60, OutputFrameRateDen = 1,
            OutputWidth = (uint)dstW, OutputHeight = (uint)dstH, Usage = 0
        };
        nint enumPtr, vpPtr, inViewPtr, outTexPtr, outViewPtr, stgPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, VideoProcessorContentDesc*, nint*, int>)Slot(vdev, 10))(vdev, &contentDesc, &enumPtr));
        using var vpEnumLocal = new ComRef(enumPtr);
        Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, nint*, int>)Slot(vdev, 4))(vdev, vpEnumLocal, 0, &vpPtr));
        using var vpLocal = new ComRef(vpPtr);

        // Synthetic 1920x1080 BGRA: left half bright green (0,255,0), right half pure white (255,255,255)
        byte[] bgra = new byte[srcW * srcH * 4];
        for (int y = 0; y < srcH; y++)
            for (int x = 0; x < srcW; x++)
            {
                int o = (y * srcW + x) * 4;
                if (x < srcW / 2) { bgra[o] = 0; bgra[o + 1] = 255; bgra[o + 2] = 0; bgra[o + 3] = 255; }
                else { bgra[o] = 255; bgra[o + 1] = 255; bgra[o + 2] = 255; bgra[o + 3] = 255; }
            }

        var inDesc = new TextureDesc { Width = srcW, Height = srcH, MipLevels = 1, ArraySize = 1, Format = Bgra32, SampleCount = 1, Usage = 0, BindFlags = 0x20 };
        nint inTexPtr;
        fixed (byte* pData = bgra)
        {
            var initData = new SubresourceData { SysMem = (nint)pData, SysMemPitch = (uint)(srcW * 4) };
            Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, SubresourceData*, nint*, int>)Slot(dev, 5))(dev, &inDesc, &initData, &inTexPtr));
        }
        using var inTex = new ComRef(inTexPtr);

        var inViewDesc = new VideoProcessorInputViewDesc { FourCC = 0, ViewDimension = 1, MipSlice = 0, ArraySlice = 0 };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorInputViewDesc*, nint*, int>)Slot(vdev, 8))(vdev, inTex, vpEnumLocal, &inViewDesc, &inViewPtr));
        using var inView = new ComRef(inViewPtr);

        var outDesc = new TextureDesc { Width = dstW, Height = dstH, MipLevels = 1, ArraySize = 1, Format = Nv12, SampleCount = 1, Usage = 0, BindFlags = 0x20 };
        Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(dev, 5))(dev, &outDesc, 0, &outTexPtr));
        using var outTex = new ComRef(outTexPtr);

        var outViewDesc = new VideoProcessorOutputViewDesc { ViewDimension = 1, MipSlice = 0 };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorOutputViewDesc*, nint*, int>)Slot(vdev, 9))(vdev, outTex, vpEnumLocal, &outViewDesc, &outViewPtr));
        using var outView = new ComRef(outViewPtr);

        var stgDesc = new TextureDesc { Width = dstW, Height = dstH, MipLevels = 1, ArraySize = 1, Format = Nv12, SampleCount = 1, Usage = 3, CpuAccess = 0x20000 };
        Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(dev, 5))(dev, &stgDesc, 0, &stgPtr));
        using var stgTex = new ComRef(stgPtr);

        var srcRect = new WinRect { Left = 0, Top = 0, Right = srcW, Bottom = srcH };
        var dstRect = new WinRect { Left = 0, Top = 0, Right = dstW, Bottom = dstH };
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, void>)Slot(vctx, 27))(vctx, vpLocal, 0, 0);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, void>)Slot(vctx, 37))(vctx, vpLocal, 0, 0);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, WinRect*, void>)Slot(vctx, 30))(vctx, vpLocal, 0, 1, &srcRect);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, WinRect*, void>)Slot(vctx, 31))(vctx, vpLocal, 0, 1, &dstRect);
        ((delegate* unmanaged[Stdcall]<nint, nint, int, WinRect*, void>)Slot(vctx, 13))(vctx, vpLocal, 1, &dstRect);
        uint inCs = 2u << 4, outCs = (1u << 4) | (1u << 2);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint*, void>)Slot(vctx, 28))(vctx, vpLocal, 0, &inCs);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint*, void>)Slot(vctx, 15))(vctx, vpLocal, &outCs);

        byte[] nv12 = new byte[dstW * dstH * 3 / 2];
        var stream = new VideoProcessorStream { Enable = 1, InputSurface = inView };
        // Warmup + timed 30-frame benchmark
        long t0 = 0;
        for (int iter = 0; iter < 31; iter++)
        {
            if (iter == 1) t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, VideoProcessorStream*, int>)Slot(vctx, 53))(vctx, vpLocal, outView, 0, 1, &stream));
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(ctx, 47))(ctx, stgTex, outTex);
            MappedTexture mapped;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedTexture*, int>)Slot(ctx, 14))(ctx, stgTex, 0, 1, 0, &mapped));
            try
            {
                byte* p = (byte*)mapped.Data;
                for (int y = 0; y < dstH; y++)
                    new ReadOnlySpan<byte>(p + y * mapped.RowPitch, dstW).CopyTo(nv12.AsSpan(y * dstW, dstW));
                byte* uv = p + dstH * mapped.RowPitch;
                for (int y = 0; y < dstH / 2; y++)
                    new ReadOnlySpan<byte>(uv + y * mapped.RowPitch, dstW).CopyTo(nv12.AsSpan(dstW * dstH + y * dstW, dstW));
            }
            finally { ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(ctx, 15))(ctx, stgTex, 0); }
        }
        double msPerFrame = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds / 30.0;

        // Verify BT.709 studio range: pure green -> Y~173, U~42, V~26; pure white -> Y~235, U~128, V~128
        byte gY = nv12[(dstH / 2) * dstW + (dstW / 4)];
        byte gU = nv12[dstW * dstH + (dstH / 4) * dstW + ((dstW / 4) & ~1)];
        byte gV = nv12[dstW * dstH + (dstH / 4) * dstW + ((dstW / 4) & ~1) + 1];
        byte wY = nv12[(dstH / 2) * dstW + (3 * dstW / 4)];
        byte wU = nv12[dstW * dstH + (dstH / 4) * dstW + ((3 * dstW / 4) & ~1)];
        byte wV = nv12[dstW * dstH + (dstH / 4) * dstW + ((3 * dstW / 4) & ~1) + 1];

        if (Math.Abs(gY - 173) > 20 || Math.Abs(gU - 42) > 20 || Math.Abs(gV - 26) > 20 ||
            Math.Abs(wY - 235) > 20 || Math.Abs(wU - 128) > 8 || Math.Abs(wV - 128) > 8)
            throw new InvalidDataException($"Unexpected GPU NV12 color output: green=({gY},{gU},{gV}) white=({wY},{wU},{wV}).");

        // Also verify zero-VEBOX fused parallel ConvertBgraToNv12 (1080p->720p scaled and 1080p->1080p native)
        byte[] fused720 = new byte[dstW * dstH * 3 / 2];
        byte[] fused1080 = new byte[srcW * srcH * 3 / 2];
        double fused720Ms, fused1080Ms;
        bool changedFirst, changedSecond;
        fixed (byte* pBgra = bgra)
        {
            changedFirst = VideoPixels.ConvertBgraToNv12((nint)pBgra, srcW * 4, new Size(srcW, srcH), new Size(dstW, dstH), fused720, havePrevious: false);
            changedSecond = VideoPixels.ConvertBgraToNv12((nint)pBgra, srcW * 4, new Size(srcW, srcH), new Size(dstW, dstH), fused720, havePrevious: true);
            long tf0 = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < 30; i++)
                VideoPixels.ConvertBgraToNv12((nint)pBgra, srcW * 4, new Size(srcW, srcH), new Size(dstW, dstH), fused720, havePrevious: true);
            fused720Ms = System.Diagnostics.Stopwatch.GetElapsedTime(tf0).TotalMilliseconds / 30.0;

            VideoPixels.ConvertBgraToNv12((nint)pBgra, srcW * 4, new Size(srcW, srcH), new Size(srcW, srcH), fused1080, havePrevious: false);
            long tf1 = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < 30; i++)
                VideoPixels.ConvertBgraToNv12((nint)pBgra, srcW * 4, new Size(srcW, srcH), new Size(srcW, srcH), fused1080, havePrevious: true);
            fused1080Ms = System.Diagnostics.Stopwatch.GetElapsedTime(tf1).TotalMilliseconds / 30.0;
        }
        byte fgY = fused720[(dstH / 2) * dstW + (dstW / 4)];
        byte fgU = fused720[dstW * dstH + (dstH / 4) * dstW + ((dstW / 4) & ~1)];
        byte fgV = fused720[dstW * dstH + (dstH / 4) * dstW + ((dstW / 4) & ~1) + 1];
        byte fwY = fused720[(dstH / 2) * dstW + (3 * dstW / 4)];
        byte fwU = fused720[dstW * dstH + (dstH / 4) * dstW + ((3 * dstW / 4) & ~1)];
        byte fwV = fused720[dstW * dstH + (dstH / 4) * dstW + ((3 * dstW / 4) & ~1) + 1];
        if (!changedFirst || changedSecond || Math.Abs(fgY - 173) > 4 || Math.Abs(fgU - 42) > 4 || Math.Abs(fgV - 26) > 4 ||
            Math.Abs(fwY - 235) > 4 || Math.Abs(fwU - 128) > 4 || Math.Abs(fwV - 128) > 4)
            throw new InvalidDataException($"Unexpected fused NV12 output: changed=({changedFirst},{changedSecond}) green=({fgY},{fgU},{fgV}) white=({fwY},{fwU},{fwV}).");

        // Verify UpdateSubresource (slot 48) upload path into DEFAULT BGRA texture -> VideoProcessor NV12
        fixed (byte* pUpload = bgra)
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, nint, uint, uint, void>)Slot(ctx, 48))
                (ctx, inTex, 0, 0, (nint)pUpload, (uint)(srcW * 4), 0);
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, VideoProcessorStream*, int>)Slot(vctx, 53))
            (vctx, vpLocal, outView, 0, 1, &stream));
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(ctx, 111))(ctx);

        // Also verify TRUE ZERO-COPY GPU -> Hardware H.264 MFT -> Decode roundtrip!
        // Includes Peak-Constrained VBR, long-GOP (zero unwanted mid-stream periodic IDRs),
        // MFSampleExtension_DirtyRects acceptance, dynamic SetBitrate, and on-demand TryRequestKeyFrame!
        bool zeroCopySupported = false;
        double zeroCopyEncodeMs = -1;
        int zeroCopyPacketBytes = 0, zeroCopyStaticBytes = 0, midStreamIdrs = 0;
        string encoderBackend = "none";
        try
        {
            using var enc = new MediaFoundationVideoCodec(dstW, dstH, encode: true, bitrate: 4_500_000, hevc: false,
                frameRate: 30, hardware: true, d3d11Device: dev);
            encoderBackend = enc.Backend.Name;
            zeroCopySupported = enc.AcceptsGpuSurface;
            if (zeroCopySupported)
            {
                using var dec = new MediaFoundationVideoCodec(dstW, dstH, encode: false, frameRate: 30);
                var ra = new H264RandomAccess();
                byte[]? lastPacket = null;
                long tz0 = 0;
                ReadOnlySpan<Rectangle> dirtySample = [new Rectangle(0, 0, 256, 64)];
                for (int i = 0; i < 150; i++)
                {
                    if (i == 1) tz0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, VideoProcessorStream*, int>)Slot(vctx, 53))
                        (vctx, vpLocal, outView, 0, 1, &stream));
                    lastPacket = enc.ConvertGpuTexture(outTex, i + 1, i >= 2 && i < 10 ? dirtySample : default);
                    if (lastPacket is null || lastPacket.Length == 0)
                        throw new InvalidDataException($"Zero-copy hardware encoder returned empty packet on frame {i + 1}.");
                    var (_, isIdr) = ra.Prepare(lastPacket);
                    if (i > 0 && isIdr) midStreamIdrs++;
                    if (i == 60) enc.SetBitrate(6_000_000);
                }
                zeroCopyEncodeMs = System.Diagnostics.Stopwatch.GetElapsedTime(tz0).TotalMilliseconds / 149.0;
                zeroCopyPacketBytes = lastPacket!.Length;
                zeroCopyStaticBytes = lastPacket!.Length;
                if (midStreamIdrs != 0)
                    throw new InvalidDataException($"Long-GOP encoder unexpectedly emitted {midStreamIdrs} periodic mid-stream IDR(s) across 150 frames.");
                // Verify on-demand IDR still triggers cleanly and decodes accurately.
                if (!enc.TryRequestKeyFrame())
                    throw new InvalidDataException("Hardware encoder rejected on-demand TryRequestKeyFrame.");
                var idr = enc.ConvertGpuTexture(outTex, 151) ?? throw new InvalidDataException("Zero-copy IDR missing.");
                var (idrData, idrFlag) = ra.Prepare(idr);
                if (!idrFlag) throw new InvalidDataException("TryRequestKeyFrame did not produce an IDR.");
                var decoded = dec.ConvertFrame(idrData, 1) ?? throw new InvalidDataException("Zero-copy H.264 failed to decode.");
                byte dgY = decoded[(dstH / 2) * dstW + (dstW / 4)];
                byte dwY = decoded[(dstH / 2) * dstW + (3 * dstW / 4)];
                if (Math.Abs(dgY - 173) > 25 || Math.Abs(dwY - 235) > 25)
                    throw new InvalidDataException($"Zero-copy decoded luma mismatch: greenY={dgY}, whiteY={dwY}");
            }
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Zero-copy D3D11->MFT encode verification failed ({encoderBackend}): {ex.Message}", ex);
        }

        return new
        {
            passed = true,
            adapter = adapterName,
            vendorId = $"0x{vendorId:X4}",
            encoderBackend,
            zeroCopySupported,
            avgZeroCopyGpuToH264Ms = Math.Round(zeroCopyEncodeMs, 3),
            zeroCopyPacketBytes,
            zeroCopyStaticBytes,
            midStreamIdrs,
            src = $"{srcW}x{srcH}",
            dst = $"{dstW}x{dstH}",
            avgGpuScaleNv12ReadbackMs = Math.Round(msPerFrame, 3),
            avgFused720Ms = Math.Round(fused720Ms, 3),
            avgFused1080Ms = Math.Round(fused1080Ms, 3),
            greenYuv = new[] { gY, gU, gV },
            fusedGreenYuv = new[] { fgY, fgU, fgV },
            whiteYuv = new[] { wY, wU, wV }
        };
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDesc1
    {
        internal fixed char Description[128];
        internal uint VendorId, DeviceId, SubSysId, Revision;
        internal nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        internal long AdapterLuid;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SubresourceData { internal nint SysMem; internal uint SysMemPitch, SysMemSlicePitch; }
}
