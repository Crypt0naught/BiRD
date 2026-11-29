using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal static class CaptureRecoverySelfTest
{
    internal static void Run()
    {
        long now = 0;
        int opens = 0;
        var first = new Backend();
        var second = new Backend();
        using (var capture = new VideoCapture(true, 320, fastCapture: true, captureClock: () => now,
            captureFactory: () => ++opens <= 2 ? null : opens == 3 ? first : second))
        {
            var format = capture.Format;
            Check(opens == 1, "initial DXGI failure leaves capture available");
            for (int i = 0; i < 100; i++) capture.Grab(i + 1, heartbeat: true);
            Check(opens == 1, "ordinary frame polling does not busy-retry unavailable DXGI");
            now = Stopwatch.Frequency;
            capture.Grab(101, heartbeat: true);
            Check(opens == 2, "failed initialization retries at its first bounded deadline");
            now = 2 * Stopwatch.Frequency;
            capture.Grab(102, heartbeat: true);
            Check(opens == 2, "a second failure increases the retry delay");
            now = 3 * Stopwatch.Frequency;
            Check(capture.Grab(103, heartbeat: true) is { Length: > 0 } && capture.LastTiming.Backend == "DXGI",
                "the pixel source recovers without replacing the video capture");
            Check(capture.Format == format, "recovery preserves shared format, source coordinates and dimensions");
            first.Fail = true;
            capture.Grab(104, heartbeat: true);
            Check(first.Disposals == 1 && capture.FastCaptureFailure == unchecked((int)0x887A0026),
                "a lost duplication object is disposed and its numeric failure retained");
            Check(!capture.MoveRegion(new Rectangle(10, 10, format.SourceWidth, format.SourceHeight)),
                "a temporary fallback cannot re-enable full-display DXGI for a moved crop");
            now = 4 * Stopwatch.Frequency;
            capture.Grab(105, heartbeat: true);
            Check(capture.LastTiming.Backend == "DXGI" && opens == 4,
                "desktop-loss recovery resumes the fast source on its next deadline");
        }
        Check(first.Disposals == 1 && second.Disposals == 1, "each recovered backend is disposed exactly once");
        opens = 0;
        using (var crop = new VideoCapture(true, 320, fastCapture: true, region: new Rectangle(0, 0, 640, 480),
            captureFactory: () => { opens++; return new Backend(); }, captureClock: () => now))
        {
            crop.Grab(1, heartbeat: true);
            Check(opens == 0, "focused crops retain their existing capture path");
        }
        // Regression test: DXGI DuplicateOutput succeeds on a monitor-off/DPMS-standby output,
        // but AcquireNextFrame always times out. Capture must keep serving live fallback frames
        // instead of freezing on frame 1, throttle DXGI probes to 1 Hz, and seamlessly promote to
        // DXGI the moment a real present arrives.
        long dormantClock = 0;
        var dormant = new DirectNv12Backend { Timeout = true };
        using (var capture = new VideoCapture(true, 320, fastCapture: true,
            captureFactory: () => dormant, captureClock: () => dormantClock))
        {
            var f1 = capture.Grab(1, heartbeat: false);
            Check(f1 is { Length: > 0 } && capture.LastTiming.Backend == "synthetic" && !capture.DxgiHasFrame && dormant.SubmitAttempts == 1,
                "dormant DXGI falls back to live capture on frame 1");
            // Subsequent frames within 1s must NOT freeze on frame 1 and must NOT busy-probe DXGI.
            var f2 = capture.Grab(2, heartbeat: false);
            var f3 = capture.Grab(3, heartbeat: false);
            Check(f2 is { Length: > 0 } && f3 is { Length: > 0 } && capture.LastTiming.Backend == "synthetic" && dormant.SubmitAttempts == 1,
                "dormant DXGI continues delivering live changed frames without freezing or busy-probing");
            // After 1s, DXGI is probed once; once the monitor wakes up, DXGI takes over seamlessly.
            dormantClock += Stopwatch.Frequency;
            dormant.Timeout = false;
            var f4 = capture.Grab(4, heartbeat: false);
            Check(f4 is { Length: > 0 } && capture.LastTiming.Backend == "DXGI" && capture.DxgiHasFrame && dormant.SubmitAttempts == 2,
                "waking DXGI output promotes seamlessly back to fast capture");
            // Once DXGI has delivered a frame, a WaitTimeout on a static desktop stays on DXGI (no fallback).
            dormant.Timeout = true;
            var idle = capture.Grab(5, heartbeat: false);
            Check(idle is null && capture.LastTiming.Backend == "DXGI" && capture.DxgiHasFrame,
                "active DXGI treats WaitTimeout on a static desktop as unchanged without GDI fallback");
            // If DXGI stalls mid-session (monitor turned off while connected), MarkDxgiDormant resumes live fallback.
            capture.MarkDxgiDormant();
            var f6 = capture.Grab(6, heartbeat: false);
            Check(f6 is { Length: > 0 } && capture.LastTiming.Backend == "synthetic" && !capture.DxgiHasFrame,
                "mid-session DXGI dormancy resumes live fallback until DXGI presents again");
        }
        // Verify zero-copy GPU upload fallback when DXGI is dormant: GDI/synthetic frames upload directly
        // to the GPU surface without losing zero-copy encoding, skip redundant uploads when identical,
        // and promote seamlessly back to DXGI when presents resume.
        long gpuClock = 0;
        var gpuDormant = new GpuUploadBackend { Timeout = true };
        using (var capture = new VideoCapture(true, 320, fastCapture: true,
            captureFactory: () => gpuDormant, captureClock: () => gpuClock))
        {
            Check(capture.GrabGpuSurface(1, heartbeat: false, allowGdiFallback: true) &&
                capture.HasGpuPrevious && !capture.DxgiHasFrame && gpuDormant.Uploads == 1 && gpuDormant.CaptureAttempts == 1,
                "dormant DXGI uploads fallback frame directly to GPU NV12 surface");
            // Same synthetic frame (sequence=1) must detect no pixel change and skip redundant GPU upload!
            Check(!capture.GrabGpuSurface(1, heartbeat: false, allowGdiFallback: false) &&
                !capture.GrabGpuSurface(1, heartbeat: false, allowGdiFallback: true) &&
                gpuDormant.Uploads == 1 && gpuDormant.CaptureAttempts == 1,
                "static fallback frame skips redundant GPU upload and does not busy-probe DXGI");
            // Changed frame (sequence=2) uploads cleanly to GPU surface and reports changed state.
            Check(capture.GrabGpuSurface(2, heartbeat: false, allowGdiFallback: true) &&
                capture.LastGrabChanged && gpuDormant.Uploads == 2,
                "changed fallback frame uploads directly to GPU surface for fast hardware encode");
            // Unchanged heartbeat returns GPU surface without setting LastGrabChanged or emitting dirty rects.
            Check(capture.GrabGpuSurface(2, heartbeat: true, allowGdiFallback: true) &&
                !capture.LastGrabChanged && capture.LastDirtyRects.IsEmpty && gpuDormant.Uploads == 2,
                "unchanged fallback heartbeat reuses GPU surface with empty dirty rects");
            // Waking DXGI after 1s promotes straight back to DXGI without losing GPU surface continuity.
            gpuClock += Stopwatch.Frequency;
            gpuDormant.Timeout = false;
            Check(capture.GrabGpuSurface(3, heartbeat: false, allowGdiFallback: true) &&
                capture.DxgiHasFrame && capture.LastGrabChanged && capture.LastTiming.Backend == "DXGI" && gpuDormant.CaptureAttempts == 2,
                "waking GPU output promotes seamlessly back to zero-copy DXGI");
        }
        Console.WriteLine("Capture recovery checks passed: 21; synthetic pixels and controlled failure clock.");
    }

    private sealed class GpuUploadBackend : IDesktopCaptureBackend
    {
        internal bool Timeout;
        internal int CaptureAttempts;
        internal int Uploads;
        public nint GpuDevice => 1;
        public nint GpuNv12Texture => 1;
        public bool CopyFrame(Bitmap destination, bool haveImage) => false;
        public bool CaptureToGpuNv12(bool haveImage)
        {
            CaptureAttempts++;
            return !Timeout;
        }
        public bool UploadBgraToGpuNv12(nint bgraData, int rowPitch)
        {
            Uploads++;
            return bgraData != 0 && rowPitch > 0;
        }
        public void Dispose() { }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private sealed class DirectNv12Backend : IDesktopCaptureBackend
    {
        internal bool Timeout;
        internal int SubmitAttempts;
        public bool SupportsDirectNv12 => true;
        public bool CopyFrame(Bitmap destination, bool haveImage) => false;
        public bool SubmitNv12(bool haveImage)
        {
            SubmitAttempts++;
            return !Timeout;
        }
        public void ReadbackNv12(byte[] nv12Destination, bool haveImage, out bool changed)
        {
            nv12Destination.AsSpan().Fill(128);
            changed = true;
        }
        public void Dispose() { }
    }

    private sealed class Backend : IDesktopCaptureBackend
    {
        internal bool Fail;
        internal int Disposals;
        public bool CopyFrame(Bitmap destination, bool haveImage)
        {
            if (Fail) throw new COMException("Test desktop switch", unchecked((int)0x887A0026));
            using var graphics = Graphics.FromImage(destination);
            graphics.Clear(Color.CornflowerBlue);
            return true;
        }
        public void Dispose() => Disposals++;
    }
}
