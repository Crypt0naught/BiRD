using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

// Hardware-accelerated Direct3D 11 Flip-Model SwapChain presenter for the Windows Viewer.
// Uploads decoded NV12 directly to a GPU texture, runs BT.709 -> RGB conversion and scaling on
// ID3D11VideoProcessor directly into the DXGI_SWAP_EFFECT_FLIP_DISCARD backbuffer, and flips
// directly to DWM (Present(0, 0)) — bypassing CPU NV12->BGRA, Bitmap.LockBits, and GDI+ DrawImage.
internal sealed unsafe class D3D11VideoPresenter : IDisposable
{
    private const uint Bgra32 = 87, Nv12 = 103;
    private const uint DxgiUsageRenderTargetOutput = 0x20;
    private const uint DxgiSwapEffectFlipDiscard = 4;
    private const uint DxgiScalingStretch = 0;
    private static readonly Guid VideoDeviceId = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
    private static readonly Guid VideoContextId = new("61f21c45-3c0e-4a74-9cea-67100d9ad5e4");
    private static readonly Guid DxgiDeviceId = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid DxgiFactory2Id = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
    private static readonly Guid Texture2DId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private ComRef device, context, videoDevice, videoContext, swapChain;
    private ComRef vpEnum, videoProcessor, nv12Tex, nv12Upload0, nv12Upload1, vpInputView, backBuffer, vpOutputView;
    private int swapW, swapH, frameW, frameH, uploadIndex;
    private bool hasFrame;
    private bool disposed;

    private D3D11VideoPresenter() { }

    internal static string? LastCreateError { get; private set; }
    internal string? LastPresentError { get; private set; }

    internal static D3D11VideoPresenter? TryCreate(nint hwnd, int width, int height)
    {
        if (hwnd == 0) return null;
        var presenter = new D3D11VideoPresenter();
        try
        {
            presenter.Initialize(hwnd, Math.Max(2, width), Math.Max(2, height));
            LastCreateError = null;
            return presenter;
        }
        catch (Exception ex)
        {
            LastCreateError = $"{ex.GetType().Name}: {ex.Message} (0x{ex.HResult:X8})";
            presenter.Dispose();
            return null;
        }
    }

    private void Initialize(nint hwnd, int width, int height)
    {
        const uint hardwareDriver = 1, flags = 0x820, sdkVersion = 7; // BGRA_SUPPORT | VIDEO_SUPPORT
        Check(D3D11CreateDevice(0, hardwareDriver, 0, flags, 0, 0, sdkVersion, out nint devPtr, 0, out nint ctxPtr));
        device = new ComRef(devPtr);
        context = new ComRef(ctxPtr);
        videoDevice = Query(device, VideoDeviceId);
        videoContext = Query(context, VideoContextId);

        using var dxgiDevice = Query(device, DxgiDeviceId);
        nint adapterPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgiDevice, 7))(dxgiDevice, &adapterPtr)); // GetAdapter
        using var adapter = new ComRef(adapterPtr);

        Guid factoryIid = DxgiFactory2Id;
        nint factoryPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(adapter, 6))(adapter, &factoryIid, &factoryPtr)); // GetParent
        using var factory = new ComRef(factoryPtr);

        // Suppress DXGI Alt+Enter interception on the child PictureBox HWND.
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)Slot(factory, 8))(factory, hwnd, 1); // DXGI_MWA_NO_WINDOW_CHANGES

        var desc = new SwapChainDesc1
        {
            Width = (uint)width,
            Height = (uint)height,
            Format = Bgra32,
            Stereo = 0,
            SampleCount = 1,
            SampleQuality = 0,
            BufferUsage = DxgiUsageRenderTargetOutput,
            BufferCount = 2,
            Scaling = DxgiScalingStretch,
            SwapEffect = DxgiSwapEffectFlipDiscard,
            AlphaMode = 0, // DXGI_ALPHA_MODE_UNSPECIFIED
            Flags = 0
        };
        nint scPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, SwapChainDesc1*, nint, nint, nint*, int>)Slot(factory, 15))
            (factory, device, hwnd, &desc, 0, 0, &scPtr)); // CreateSwapChainForHwnd
        swapChain = new ComRef(scPtr);
        swapW = width;
        swapH = height;
    }

    internal bool PresentNv12(byte[] nv12, int width, int height, Size clientSize, Rectangle srcRect, Rectangle dstRect)
    {
        if (disposed || width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0) return false;
        if (nv12.Length < width * height * 3 / 2) return false;
        int cw = Math.Max(2, clientSize.Width), ch = Math.Max(2, clientSize.Height);
        string step = "EnsurePipeline";
        try
        {
            EnsurePipeline(width, height, cw, ch);
            step = "UploadNv12";
            uploadIndex ^= 1;
            nint uploadTex = uploadIndex == 0 ? nv12Upload0 : nv12Upload1;
            MappedSubresource mapped;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedSubresource*, int>)Slot(context, 14))
                (context, uploadTex, 0, 2, 0, &mapped)); // Map(D3D11_MAP_WRITE) on ping-pong staging texture
            try
            {
                fixed (byte* src = nv12)
                {
                    byte* dst = (byte*)mapped.Data;
                    int pitch = (int)mapped.RowPitch;
                    if (pitch == width)
                    {
                        Buffer.MemoryCopy(src, dst, (long)width * height * 3 / 2, (long)width * height * 3 / 2);
                    }
                    else
                    {
                        for (int y = 0; y < height; y++)
                            Buffer.MemoryCopy(src + (nint)y * width, dst + (nint)y * pitch, pitch, width);
                        byte* srcUv = src + (nint)width * height;
                        byte* dstUv = dst + (nint)pitch * height;
                        for (int y = 0; y < height / 2; y++)
                            Buffer.MemoryCopy(srcUv + (nint)y * width, dstUv + (nint)y * pitch, pitch, width);
                    }
                }
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(context, 15))(context, uploadTex, 0); // Unmap
            }
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context, 47))(context, nv12Tex, uploadTex); // CopyResource
            hasFrame = true;
            step = "RenderToSwapChain";
            // FLIP_DISCARD + Present(0, 0) (without ALLOW_TEARING) is tear-free and DWM VSync-composed
            // while never stalling the WinForms STA UI thread or fighting BiRD's AudioPlayout clock.
            RenderToSwapChain(cw, ch, srcRect, dstRect, syncInterval: 0);
            return true;
        }
        catch (Exception ex)
        {
            LastPresentError = $"[{step}] {ex.GetType().Name}: {ex.Message} (0x{ex.HResult:X8})";
            return false;
        }
    }

    internal bool Redraw(Size clientSize, Rectangle srcRect, Rectangle dstRect)
    {
        if (disposed || !hasFrame || frameW <= 0 || frameH <= 0) return false;
        int cw = Math.Max(2, clientSize.Width), ch = Math.Max(2, clientSize.Height);
        try
        {
            EnsurePipeline(frameW, frameH, cw, ch);
            RenderToSwapChain(cw, ch, srcRect, dstRect, syncInterval: 0);
            return true;
        }
        catch (Exception ex)
        {
            LastPresentError = $"{ex.GetType().Name}: {ex.Message} (0x{ex.HResult:X8})";
            return false;
        }
    }

    private void EnsurePipeline(int srcW, int srcH, int dstW, int dstH)
    {
        bool resizedSwap = dstW != swapW || dstH != swapH;
        if (resizedSwap)
        {
            // D3D11 requires every reference to swapchain buffers and their views to be released before ResizeBuffers.
            vpOutputView.Dispose(); vpOutputView = default;
            backBuffer.Dispose(); backBuffer = default;
            Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, uint, int>)Slot(swapChain, 13))
                (swapChain, 0, (uint)dstW, (uint)dstH, 0, 0)); // ResizeBuffers
            swapW = dstW;
            swapH = dstH;
        }
        if (!resizedSwap && srcW == frameW && srcH == frameH &&
            videoProcessor.Value != 0 && vpInputView.Value != 0 && vpOutputView.Value != 0 &&
            nv12Tex.Value != 0 && nv12Upload0.Value != 0 && nv12Upload1.Value != 0)
            return;

        vpOutputView.Dispose(); vpOutputView = default;
        backBuffer.Dispose(); backBuffer = default;
        vpInputView.Dispose(); vpInputView = default;
        videoProcessor.Dispose(); videoProcessor = default;
        vpEnum.Dispose(); vpEnum = default;
        if (srcW != frameW || srcH != frameH || nv12Tex.Value == 0 || nv12Upload0.Value == 0 || nv12Upload1.Value == 0)
        {
            frameW = 0;
            frameH = 0;
            hasFrame = false;
            nv12Tex.Dispose(); nv12Tex = default;
            nv12Upload0.Dispose(); nv12Upload0 = default;
            nv12Upload1.Dispose(); nv12Upload1 = default;
            var texDesc = new TextureDesc
            {
                Width = srcW, Height = srcH, MipLevels = 1, ArraySize = 1,
                Format = Nv12, SampleCount = 1, Usage = 0, BindFlags = 0 // DEFAULT NV12 for VideoProcessorInputView
            };
            nint texPtr;
            Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
                (device, &texDesc, 0, &texPtr));
            nv12Tex = new ComRef(texPtr);

            var upDesc = new TextureDesc
            {
                Width = srcW, Height = srcH, MipLevels = 1, ArraySize = 1,
                Format = Nv12, SampleCount = 1, Usage = 3, CpuAccess = 0x10000 // STAGING + CPU_ACCESS_WRITE
            };
            nint upPtr0, upPtr1;
            Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
                (device, &upDesc, 0, &upPtr0));
            nv12Upload0 = new ComRef(upPtr0);
            Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)Slot(device, 5))
                (device, &upDesc, 0, &upPtr1));
            nv12Upload1 = new ComRef(upPtr1);
            frameW = srcW;
            frameH = srcH;
        }

        var contentDesc = new VideoProcessorContentDesc
        {
            InputFrameFormat = 0, // PROGRESSIVE
            InputFrameRateNum = 60, InputFrameRateDen = 1,
            InputWidth = (uint)srcW, InputHeight = (uint)srcH,
            OutputFrameRateNum = 60, OutputFrameRateDen = 1,
            OutputWidth = (uint)dstW, OutputHeight = (uint)dstH,
            Usage = 0 // D3D11_VIDEO_USAGE_PLAYBACK_NORMAL
        };
        nint enumPtr, vpPtr, inViewPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, VideoProcessorContentDesc*, nint*, int>)Slot(videoDevice, 10))
            (videoDevice, &contentDesc, &enumPtr));
        vpEnum = new ComRef(enumPtr);
        Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, nint*, int>)Slot(videoDevice, 4))
            (videoDevice, vpEnum, 0, &vpPtr));
        videoProcessor = new ComRef(vpPtr);

        var inViewDesc = new VideoProcessorInputViewDesc { FourCC = 0, ViewDimension = 1, MipSlice = 0, ArraySlice = 0 };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorInputViewDesc*, nint*, int>)Slot(videoDevice, 8))
            (videoDevice, nv12Tex, vpEnum, &inViewDesc, &inViewPtr));
        vpInputView = new ComRef(inViewPtr);

        // Cache swapchain backbuffer 0 and its VideoProcessorOutputView across FLIP_DISCARD Present() calls.
        Guid texIid = Texture2DId;
        nint backBufPtr, outViewPtr;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)Slot(swapChain, 9))(swapChain, 0, &texIid, &backBufPtr)); // GetBuffer
        backBuffer = new ComRef(backBufPtr);
        var outViewDesc = new VideoProcessorOutputViewDesc { ViewDimension = 1, MipSlice = 0 };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, VideoProcessorOutputViewDesc*, nint*, int>)Slot(videoDevice, 9))
            (videoDevice, backBuffer, vpEnum, &outViewDesc, &outViewPtr));
        vpOutputView = new ComRef(outViewPtr);

        // Configure BT.709 limited NV12 input -> Full-range RGB output, progressive, auto-processing off.
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, void>)Slot(videoContext, 27))(videoContext, videoProcessor, 0, 0); // FrameFormat = PROGRESSIVE
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, void>)Slot(videoContext, 37))(videoContext, videoProcessor, 0, 0); // AutoProcessing = FALSE
        uint inCs = (1u << 4) | (1u << 2); // Studio/limited-range BT.709 YCbCr input
        uint outCs = 2u << 4;              // Full-range RGB output
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint*, void>)Slot(videoContext, 28))(videoContext, videoProcessor, 0, &inCs);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint*, void>)Slot(videoContext, 15))(videoContext, videoProcessor, &outCs);
        var bg = new VideoColor { R = 0.08f, G = 0.08f, B = 0.09f, A = 1.0f };
        ((delegate* unmanaged[Stdcall]<nint, nint, int, VideoColor*, void>)Slot(videoContext, 14))(videoContext, videoProcessor, 0, &bg);
    }

    private void RenderToSwapChain(int cw, int ch, Rectangle srcRect, Rectangle dstRect, uint syncInterval)
    {
        var sRect = new WinRect
        {
            Left = Math.Clamp(srcRect.Left, 0, frameW - 1),
            Top = Math.Clamp(srcRect.Top, 0, frameH - 1),
            Right = Math.Clamp(srcRect.Right, 1, frameW),
            Bottom = Math.Clamp(srcRect.Bottom, 1, frameH)
        };
        var dRect = new WinRect
        {
            Left = Math.Clamp(dstRect.Left, 0, cw - 1),
            Top = Math.Clamp(dstRect.Top, 0, ch - 1),
            Right = Math.Clamp(dstRect.Right, 1, cw),
            Bottom = Math.Clamp(dstRect.Bottom, 1, ch)
        };
        var fullTarget = new WinRect { Left = 0, Top = 0, Right = cw, Bottom = ch };
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, WinRect*, void>)Slot(videoContext, 30))(videoContext, videoProcessor, 0, 1, &sRect);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, WinRect*, void>)Slot(videoContext, 31))(videoContext, videoProcessor, 0, 1, &dRect);
        ((delegate* unmanaged[Stdcall]<nint, nint, int, WinRect*, void>)Slot(videoContext, 13))(videoContext, videoProcessor, 1, &fullTarget);

        var stream = new VideoProcessorStream { Enable = 1, InputSurface = vpInputView };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, VideoProcessorStream*, int>)Slot(videoContext, 53))
            (videoContext, videoProcessor, vpOutputView, 0, 1, &stream)); // VideoProcessorBlt
        Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Slot(swapChain, 8))(swapChain, syncInterval, 0)); // Present
    }

    internal static object RunSelfTest()
    {
        using var form = new Form { Width = 640, Height = 360, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-2000, -2000) };
        using var child = new PictureBox { Dock = DockStyle.Fill };
        form.Controls.Add(child);
        form.CreateControl();
        child.CreateControl();
        using var presenter = TryCreate(child.Handle, 640, 360)
            ?? throw new InvalidOperationException($"D3D11VideoPresenter failed to initialize on live GPU: {LastCreateError}");
        int w = 1920, h = 1080;
        byte[] nv12 = new byte[w * h * 3 / 2];
        // Fill BT.709 green frame (Y=173, U=42, V=26)
        Array.Fill(nv12, (byte)173, 0, w * h);
        for (int i = w * h; i < nv12.Length; i += 2) { nv12[i] = 42; nv12[i + 1] = 26; }
        var src = new Rectangle(0, 0, w, h);
        var dst = new Rectangle(0, 0, 640, 360);
        if (!presenter.PresentNv12(nv12, w, h, new Size(640, 360), src, dst))
            throw new InvalidOperationException($"Initial D3D11 PresentNv12 failed: {presenter.LastPresentError}");
        long t0 = Stopwatch.GetTimestamp();
        for (int i = 0; i < 10; i++)
        {
            if (!presenter.PresentNv12(nv12, w, h, new Size(640, 360), src, dst))
                throw new InvalidOperationException($"D3D11 PresentNv12 failed on frame {i}.");
        }
        double presentMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds / 10.0;
        if (!presenter.Redraw(new Size(800, 450), src, new Rectangle(0, 0, 800, 450)))
            throw new InvalidOperationException("D3D11 resize Redraw failed.");
        if (!presenter.PresentNv12(nv12, w, h, new Size(800, 450), src, new Rectangle(0, 0, 800, 450)))
            throw new InvalidOperationException($"Post-resize D3D11 PresentNv12 failed: {presenter.LastPresentError}");
        return new { passed = true, avgVsyncPresentMs = Math.Round(presentMs, 2), frameSize = $"{w}x{h}", resizedTo = "800x450" };
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        vpOutputView.Dispose();
        backBuffer.Dispose();
        vpInputView.Dispose();
        nv12Upload0.Dispose();
        nv12Upload1.Dispose();
        nv12Tex.Dispose();
        videoProcessor.Dispose();
        vpEnum.Dispose();
        swapChain.Dispose();
        videoContext.Dispose();
        videoDevice.Dispose();
        context.Dispose();
        device.Dispose();
    }

    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];
    private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
    private static ComRef Query(nint instance, Guid id)
    {
        nint target;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(instance, 0))(instance, &id, &target));
        return new ComRef(target);
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        nint featureLevels, uint featureLevelCount, uint sdkVersion, out nint device, nint featureLevel, out nint context);

    private struct ComRef(nint value) : IDisposable
    {
        internal nint Value = value;
        public static implicit operator nint(ComRef reference) => reference.Value;
        public void Dispose() { if (Value != 0) { Marshal.Release(Value); Value = 0; } }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SwapChainDesc1
    {
        internal uint Width, Height, Format;
        internal int Stereo;
        internal uint SampleCount, SampleQuality;
        internal uint BufferUsage, BufferCount, Scaling, SwapEffect, AlphaMode, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDesc
    {
        internal int Width, Height, MipLevels, ArraySize;
        internal uint Format;
        internal int SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorContentDesc
    {
        internal uint InputFrameFormat, InputFrameRateNum, InputFrameRateDen, InputWidth, InputHeight;
        internal uint OutputFrameRateNum, OutputFrameRateDen, OutputWidth, OutputHeight, Usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorInputViewDesc { internal uint FourCC, ViewDimension, MipSlice, ArraySlice; }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorOutputViewDesc { internal uint ViewDimension, MipSlice, FirstArraySlice, ArraySize; }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProcessorStream
    {
        internal int Enable;
        internal uint OutputIndex, InputFrameOrField, PastFrames, FutureFrames;
        internal nint PastSurfaces, InputSurface, FutureSurfaces, PastSurfacesRight, InputSurfaceRight, FutureSurfacesRight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoColor { internal float R, G, B, A; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MappedSubresource { internal nint Data; internal uint RowPitch, DepthPitch; }
}
