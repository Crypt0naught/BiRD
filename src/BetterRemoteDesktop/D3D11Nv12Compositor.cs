using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

// Shared Direct3D 11 GPU-resident NV12 compositor and scaler for Nest GPU Media Hub
// (single-stream TranscodeTier and multi-view MosaicSession).
// Runs NVDEC/Upload -> ID3D11VideoProcessor (NV12 -> NV12, BT.709 limited) -> GPU canvas ->
// VRAM CopyResource snapshot -> NVENC ConvertGpuTexture with zero CPU pixel scaling or readback.
internal sealed unsafe class D3D11Nv12Compositor : IDisposable
{
    private const uint Nv12 = 103; // DXGI_FORMAT_NV12
    private const uint D3D11DriverTypeHardware = 1;
    private const uint D3D11CreateDeviceVideoSupport = 0x800;
    private const uint D3D11SdkVersion = 7;

    private static readonly Guid VideoDeviceId = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
    private static readonly Guid VideoContextId = new("61f21c45-3c0e-4a74-9cea-67100d9ad5e4");
    private static readonly Guid MultithreadId = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
    private static readonly Guid DxgiDeviceId = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    private readonly object gpuGate = new();
    private ComRef device, context, videoDevice, videoContext;
    private ComRef vpEnum, videoProcessor, canvasTexture, encodeTexture, canvasOutView;
    private ComRef blackTexture, blackInputView;
    private ComRef uploadStaging, uploadDefault, readbackStaging;
    private int uploadW, uploadH;
    private bool disposed;

    internal int Width { get; }
    internal int Height { get; }
    internal nint Device => device;
    internal nint EncodeTexture => encodeTexture;
    internal string AdapterName { get; }

    private D3D11Nv12Compositor(int width, int height, string adapterName)
    {
        Width = width;
        Height = height;
        AdapterName = adapterName;
    }

    internal static D3D11Nv12Compositor? TryCreate(int canvasWidth, int canvasHeight)
    {
        int w = Math.Max(16, canvasWidth & ~1);
        int h = Math.Max(16, canvasHeight & ~1);
        D3D11Nv12Compositor? comp = null;
        try
        {
            Check(D3D11CreateDevice(0, D3D11DriverTypeHardware, 0, D3D11CreateDeviceVideoSupport,
                0, 0, D3D11SdkVersion, out nint devPtr, 0, out nint ctxPtr));
            using var devGuard = new ComRef(devPtr);
            using var ctxGuard = new ComRef(ctxPtr);

            using (var mt = Query(devPtr, MultithreadId))
            {
                if (mt.Value == 0) return null;
                ((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(mt, 5))(mt, 1); // SetMultithreadProtected(TRUE)
            }

            string adapterName = ReadAdapterName(devPtr) ?? "Direct3D 11 GPU";
            comp = new D3D11Nv12Compositor(w, h, adapterName);
            comp.device = new ComRef(devGuard.Detach());
            comp.context = new ComRef(ctxGuard.Detach());

            comp.videoDevice = Query(comp.device, VideoDeviceId);
            comp.videoContext = Query(comp.context, VideoContextId);
            if (comp.videoDevice.Value == 0 || comp.videoContext.Value == 0)
            {
                comp.Dispose();
                return null;
            }

            comp.canvasTexture = CreateNv12RenderTexture(comp.device, w, h);
            comp.encodeTexture = CreateNv12RenderTexture(comp.device, w, h);

            var contentDesc = new VideoProcessorContentDesc
            {
                InputFrameFormat = 0, // PROGRESSIVE
                InputFrameRateNum = 60, InputFrameRateDen = 1,
                InputWidth = (uint)w, InputHeight = (uint)h,
                OutputFrameRateNum = 60, OutputFrameRateDen = 1,
                OutputWidth = (uint)w, OutputHeight = (uint)h,
                Usage = 0 // PLAYBACK_NORMAL
            };
            nint enumPtr, vpPtr, outViewPtr;
            Check(((delegate* unmanaged[Stdcall]<nint, VideoProcessorContentDesc*, nint*, int>)Slot(comp.videoDevice, 10))
                (comp.videoDevice, &contentDesc, &enumPtr));
            comp.vpEnum = new ComRef(enumPtr);

            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, nint*, int>)Slot(comp.videoDevice, 4))
                (comp.videoDevice, comp.vpEnum, 0, &vpPtr));
            comp.videoProcessor = new ComRef(vpPtr);

            var outViewDesc = new VideoProcessorOutputViewDesc { ViewDimension = 1, MipSlice = 0 };
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorOutputViewDesc*, nint*, int>)Slot(comp.videoDevice, 9))
                (comp.videoDevice, comp.canvasTexture, comp.vpEnum, &outViewDesc, &outViewPtr));
            comp.canvasOutView = new ComRef(outViewPtr);

            // Configure progressive BT.709 limited NV12 -> BT.709 limited NV12 with auto-processing disabled.
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, void>)Slot(comp.videoContext, 27))(comp.videoContext, comp.videoProcessor, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, void>)Slot(comp.videoContext, 37))(comp.videoContext, comp.videoProcessor, 0, 0);
            uint bt709Limited = (1u << 4) | (1u << 2); // Nominal_Range=16..235, YCbCr_Matrix=BT.709
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint*, void>)Slot(comp.videoContext, 28))(comp.videoContext, comp.videoProcessor, 0, &bt709Limited);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint*, void>)Slot(comp.videoContext, 15))(comp.videoContext, comp.videoProcessor, &bt709Limited);

            // Initialize a 16x16 broadcast-black (Y=16, UV=128) NV12 texture for fast GPU ClearCanvas/ClearRect.
            comp.CreateBlackTexture();
            comp.ClearCanvas();
            comp.SnapshotForEncode();
            return comp;
        }
        catch
        {
            comp?.Dispose();
            return null;
        }
    }

    internal void ClearCanvas() => ClearRect(new Rectangle(0, 0, Width, Height));

    internal void ClearRect(Rectangle rect)
    {
        lock (gpuGate)
        {
            if (disposed) return;
            ClearRectLocked(rect);
        }
    }

    internal void BlitGpuNv12(nint srcTexture, uint arraySlice, Rectangle srcCrop, Rectangle dstRect, Rectangle? clearCellRect = null)
    {
        if (srcTexture == 0) return;
        lock (gpuGate)
        {
            if (disposed) return;
            BlitGpuNv12Locked(srcTexture, arraySlice, srcCrop, dstRect, clearCellRect);
        }
    }

    internal void UploadCpuNv12AndBlit(ReadOnlySpan<byte> nv12, int srcW, int srcH, Rectangle dstRect, Rectangle? clearCellRect = null)
    {
        if (srcW <= 0 || srcH <= 0 || nv12.Length < srcW * srcH * 3 / 2) return;
        lock (gpuGate)
        {
            if (disposed) return;
            EnsureUploadTexturesLocked(srcW, srcH);
            MappedTexture mapped;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedTexture*, int>)Slot(context, 14))
                (context, uploadStaging, 0, 2, 0, &mapped)); // D3D11_MAP_WRITE
            try
            {
                fixed (byte* src = nv12)
                {
                    byte* dst = (byte*)mapped.Data;
                    int pitch = (int)mapped.RowPitch;
                    if (pitch == srcW)
                    {
                        Buffer.MemoryCopy(src, dst, (long)srcW * srcH * 3 / 2, (long)srcW * srcH * 3 / 2);
                    }
                    else
                    {
                        for (int y = 0; y < srcH; y++)
                            Buffer.MemoryCopy(src + (nint)y * srcW, dst + (nint)y * pitch, pitch, srcW);
                        byte* srcUv = src + (nint)srcW * srcH;
                        byte* dstUv = dst + (nint)pitch * srcH;
                        for (int y = 0; y < srcH / 2; y++)
                            Buffer.MemoryCopy(srcUv + (nint)y * srcW, dstUv + (nint)y * pitch, pitch, srcW);
                    }
                }
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(context, 15))(context, uploadStaging, 0);
            }
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context, 47))(context, uploadDefault, uploadStaging);
            BlitGpuNv12Locked(uploadDefault, 0, new Rectangle(0, 0, srcW, srcH), dstRect, clearCellRect);
        }
    }

    // Copies the composed GPU canvas into an isolated encode snapshot texture and flushes GPU commands
    // so NVENC reads a tear-free surface without holding gpuGate during hardware encoding.
    internal void SnapshotForEncode()
    {
        lock (gpuGate)
        {
            if (disposed) return;
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context, 47))(context, encodeTexture, canvasTexture);
            ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context, 111))(context); // Flush
        }
    }

    internal void ReadbackEncodeTextureForTest(Span<byte> dstNv12)
    {
        if (dstNv12.Length < Width * Height * 3 / 2)
            throw new ArgumentException("Destination buffer is too small.", nameof(dstNv12));
        lock (gpuGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (readbackStaging.Value == 0)
            {
                var stgDesc = new TextureDesc
                {
                    Width = Width, Height = Height, MipLevels = 1, ArraySize = 1,
                    Format = Nv12, SampleCount = 1, Usage = 3, CpuAccess = 0x20000 // STAGING + READ
                };
                nint ptr;
                Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
                    (device, &stgDesc, 0, &ptr));
                readbackStaging = new ComRef(ptr);
            }
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context, 47))(context, readbackStaging, encodeTexture);
            MappedTexture mapped;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedTexture*, int>)Slot(context, 14))
                (context, readbackStaging, 0, 1, 0, &mapped)); // D3D11_MAP_READ
            try
            {
                byte* src = (byte*)mapped.Data;
                int pitch = (int)mapped.RowPitch;
                for (int y = 0; y < Height; y++)
                    new ReadOnlySpan<byte>(src + (nint)y * pitch, Width).CopyTo(dstNv12.Slice(y * Width, Width));
                byte* srcUv = src + (nint)Height * pitch;
                int dstUvBase = Width * Height;
                for (int y = 0; y < Height / 2; y++)
                    new ReadOnlySpan<byte>(srcUv + (nint)y * pitch, Width).CopyTo(dstNv12.Slice(dstUvBase + y * Width, Width));
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(context, 15))(context, readbackStaging, 0);
            }
        }
    }

    private void CreateBlackTexture()
    {
        const int bw = 16, bh = 16;
        byte[] black = new byte[bw * bh * 3 / 2];
        black.AsSpan(0, bw * bh).Fill(16);
        black.AsSpan(bw * bh).Fill(128);

        var stgDesc = new TextureDesc
        {
            Width = bw, Height = bh, MipLevels = 1, ArraySize = 1,
            Format = Nv12, SampleCount = 1, Usage = 3, CpuAccess = 0x10000 // STAGING + WRITE
        };
        nint stgPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
            (device, &stgDesc, 0, &stgPtr));
        using var stg = new ComRef(stgPtr);

        MappedTexture mapped;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedTexture*, int>)Slot(context, 14))
            (context, stg, 0, 2, 0, &mapped));
        try
        {
            byte* dst = (byte*)mapped.Data;
            int pitch = (int)mapped.RowPitch;
            for (int y = 0; y < bh; y++)
                new Span<byte>(dst + (nint)y * pitch, bw).Fill(16);
            byte* dstUv = dst + (nint)bh * pitch;
            for (int y = 0; y < bh / 2; y++)
                new Span<byte>(dstUv + (nint)y * pitch, bw).Fill(128);
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(context, 15))(context, stg, 0);
        }

        var defDesc = new TextureDesc
        {
            Width = bw, Height = bh, MipLevels = 1, ArraySize = 1,
            Format = Nv12, SampleCount = 1, Usage = 0, BindFlags = 0
        };
        nint defPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
            (device, &defDesc, 0, &defPtr));
        blackTexture = new ComRef(defPtr);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context, 47))(context, blackTexture, stg);

        var inViewDesc = new VideoProcessorInputViewDesc { FourCC = 0, ViewDimension = 1, MipSlice = 0, ArraySlice = 0 };
        nint viewPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorInputViewDesc*, nint*, int>)Slot(videoDevice, 8))
            (videoDevice, blackTexture, vpEnum, &inViewDesc, &viewPtr));
        blackInputView = new ComRef(viewPtr);
    }

    private void ClearRectLocked(Rectangle rect)
    {
        var dst = ClampEvenRect(rect, Width, Height);
        if (dst.Right <= dst.Left || dst.Bottom <= dst.Top) return;
        var src = new WinRect { Left = 0, Top = 0, Right = 16, Bottom = 16 };
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, WinRect*, void>)Slot(videoContext, 30))(videoContext, videoProcessor, 0, 1, &src);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, WinRect*, void>)Slot(videoContext, 31))(videoContext, videoProcessor, 0, 1, &dst);
        ((delegate* unmanaged[Stdcall]<nint, nint, int, WinRect*, void>)Slot(videoContext, 13))(videoContext, videoProcessor, 1, &dst);
        var stream = new VideoProcessorStream { Enable = 1, InputSurface = blackInputView };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, VideoProcessorStream*, int>)Slot(videoContext, 53))
            (videoContext, videoProcessor, canvasOutView, 0, 1, &stream));
    }

    private void BlitGpuNv12Locked(nint srcTexture, uint arraySlice, Rectangle srcCrop, Rectangle dstRect, Rectangle? clearCellRect)
    {
        if (clearCellRect is { } cell && cell != dstRect)
            ClearRectLocked(cell);

        var dst = ClampEvenRect(dstRect, Width, Height);
        if (dst.Right <= dst.Left || dst.Bottom <= dst.Top) return;

        var src = new WinRect
        {
            Left = Math.Max(0, srcCrop.Left & ~1),
            Top = Math.Max(0, srcCrop.Top & ~1),
            Right = Math.Max(2, (srcCrop.Right) & ~1),
            Bottom = Math.Max(2, (srcCrop.Bottom) & ~1)
        };
        if (src.Right <= src.Left || src.Bottom <= src.Top) return;

        var inViewDesc = new VideoProcessorInputViewDesc { FourCC = 0, ViewDimension = 1, MipSlice = 0, ArraySlice = arraySlice };
        nint inViewPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorInputViewDesc*, nint*, int>)Slot(videoDevice, 8))
            (videoDevice, srcTexture, vpEnum, &inViewDesc, &inViewPtr));
        using var inView = new ComRef(inViewPtr);

        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, WinRect*, void>)Slot(videoContext, 30))(videoContext, videoProcessor, 0, 1, &src);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, WinRect*, void>)Slot(videoContext, 31))(videoContext, videoProcessor, 0, 1, &dst);
        ((delegate* unmanaged[Stdcall]<nint, nint, int, WinRect*, void>)Slot(videoContext, 13))(videoContext, videoProcessor, 1, &dst);

        var stream = new VideoProcessorStream { Enable = 1, InputSurface = inView };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, VideoProcessorStream*, int>)Slot(videoContext, 53))
            (videoContext, videoProcessor, canvasOutView, 0, 1, &stream));
    }

    private void EnsureUploadTexturesLocked(int w, int h)
    {
        if (uploadW == w && uploadH == h && uploadStaging.Value != 0 && uploadDefault.Value != 0)
            return;
        uploadStaging.Dispose(); uploadStaging = default;
        uploadDefault.Dispose(); uploadDefault = default;

        var stgDesc = new TextureDesc
        {
            Width = w, Height = h, MipLevels = 1, ArraySize = 1,
            Format = Nv12, SampleCount = 1, Usage = 3, CpuAccess = 0x10000 // STAGING + WRITE
        };
        nint stgPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
            (device, &stgDesc, 0, &stgPtr));
        uploadStaging = new ComRef(stgPtr);

        var defDesc = new TextureDesc
        {
            Width = w, Height = h, MipLevels = 1, ArraySize = 1,
            Format = Nv12, SampleCount = 1, Usage = 0, BindFlags = 0
        };
        nint defPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
            (device, &defDesc, 0, &defPtr));
        uploadDefault = new ComRef(defPtr);

        uploadW = w;
        uploadH = h;
    }

    private static ComRef CreateNv12RenderTexture(nint dev, int w, int h)
    {
        var desc = new TextureDesc
        {
            Width = w, Height = h, MipLevels = 1, ArraySize = 1,
            Format = Nv12, SampleCount = 1, Usage = 0, BindFlags = 0x28 // RENDER_TARGET | SHADER_RESOURCE
        };
        nint ptr;
        int hr = ((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(dev, 5))(dev, &desc, 0, &ptr);
        if (hr < 0)
        {
            desc.BindFlags = 0x20; // RENDER_TARGET only
            Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(dev, 5))(dev, &desc, 0, &ptr));
        }
        return new ComRef(ptr);
    }

    private static WinRect ClampEvenRect(Rectangle rect, int maxW, int maxH)
    {
        int x = Math.Clamp(rect.X & ~1, 0, maxW & ~1);
        int y = Math.Clamp(rect.Y & ~1, 0, maxH & ~1);
        int w = Math.Clamp(rect.Width & ~1, 0, (maxW & ~1) - x);
        int h = Math.Clamp(rect.Height & ~1, 0, (maxH & ~1) - y);
        return new WinRect { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    private static string? ReadAdapterName(nint dev)
    {
        using var dxgi = Query(dev, DxgiDeviceId);
        if (dxgi.Value == 0) return null;
        nint adapterPtr;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgi, 7))(dxgi, &adapterPtr) < 0 || adapterPtr == 0)
            return null;
        using var adapter = new ComRef(adapterPtr);
        AdapterDescription desc;
        if (((delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)Slot(adapter, 8))(adapter, &desc) < 0)
            return null;
        var name = new string(desc.Name, 0, 128).TrimEnd('\0');
        return name.Length > 0 && !name.Any(char.IsControl) ? name : null;
    }

    public void Dispose()
    {
        lock (gpuGate)
        {
            if (disposed) return;
            disposed = true;
            readbackStaging.Dispose(); readbackStaging = default;
            uploadDefault.Dispose(); uploadDefault = default;
            uploadStaging.Dispose(); uploadStaging = default;
            blackInputView.Dispose(); blackInputView = default;
            blackTexture.Dispose(); blackTexture = default;
            canvasOutView.Dispose(); canvasOutView = default;
            videoProcessor.Dispose(); videoProcessor = default;
            vpEnum.Dispose(); vpEnum = default;
            encodeTexture.Dispose(); encodeTexture = default;
            canvasTexture.Dispose(); canvasTexture = default;
            videoContext.Dispose(); videoContext = default;
            videoDevice.Dispose(); videoDevice = default;
            context.Dispose(); context = default;
            device.Dispose(); device = default;
        }
    }

    private static nint Slot(nint obj, int index) => (*((nint**)obj))[index];

    private static ComRef Query(nint obj, Guid iid)
    {
        nint result;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(obj, 0))(obj, &iid, &result);
        return hr >= 0 && result != 0 ? new ComRef(result) : default;
    }

    private static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    private struct ComRef(nint value) : IDisposable
    {
        internal nint Value = value;
        public static implicit operator nint(ComRef reference) => reference.Value;
        internal nint Detach() { nint v = Value; Value = 0; return v; }
        public void Dispose() { if (Value != 0) { Marshal.Release(Value); Value = 0; } }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDesc
    {
        internal int Width, Height, MipLevels, ArraySize;
        internal uint Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MappedTexture { internal nint Data; internal uint RowPitch, DepthPitch; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorContentDesc
    {
        internal uint InputFrameFormat, InputFrameRateNum, InputFrameRateDen, InputWidth, InputHeight;
        internal uint OutputFrameRateNum, OutputFrameRateDen, OutputWidth, OutputHeight, Usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorInputViewDesc { internal uint FourCC, ViewDimension, MipSlice, ArraySlice; }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorOutputViewDesc { internal uint ViewDimension, MipSlice; }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorStream
    {
        internal int Enable;
        internal uint OutputIndex, InputFrameOrField, PastFrames, FutureFrames;
        internal nint PastSurfaces, InputSurface, FutureSurfaces;
        internal nint PastSurfacesRight, InputSurfaceRight, FutureSurfacesRight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDescription
    {
        internal fixed char Name[128];
        internal uint VendorId, DeviceId, SubSystemId, Revision;
        internal nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        internal long Luid;
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        nint featureLevels, uint levelCount, uint sdkVersion, out nint device, nint selectedLevel, out nint context);
}
