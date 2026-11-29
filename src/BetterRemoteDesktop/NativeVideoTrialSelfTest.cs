namespace BetterRemoteDesktop;

internal static class NativeVideoTrialSelfTest
{
    internal static void Run()
    {
        int passed = 0;
        void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); passed++; Console.WriteLine("PASS " + message); }
        bool Accepts(VideoFormat format) { try { format.Validate(); return true; } catch (InvalidDataException) { return false; } }
        Check(Accepts(new(1920, 1080, 1920, 1080, 0, 0)), "native 1080 retains all rows without scaling or padding");
        Check(Accepts(new(848, 480, 1920, 1080, 0, 0)), "existing aligned scaled pictures remain valid");
        Check(!Accepts(new(848, 478, 1920, 1080, 0, 0)), "non-native unaligned scaled pictures remain rejected");
        Check(!Accepts(new(1919, 1080, 1919, 1080, 0, 0)), "odd native sizes remain rejected by NV12 bounds");
        Check(!Accepts(new(1920, 1090, 1920, 1090, 0, 0)), "oversized native pictures remain rejected");
        var now = DateTimeOffset.UtcNow;
        Check(!new NativeVideoTrial(now).Active(now) && new NativeVideoTrial(now.AddMinutes(60)).Active(now), "administrator override expires independently of ordinary policy");
        Check(!new NativeVideoTrial(now.AddHours(3)).Active(now), "a malformed long-lived trial is ignored");
        var registry = new ViewerRegistry();
        var android = new ControlLease.Session { DisplayName = "test · Perch", VideoProfile = new Request(VideoStream.Operation) };
        registry.Add(android, "test"); registry.Attach(android.ViewerLink, "test");
        Check(registry.SupportsNativeVideo, "existing Android readers can join native pictures");
        var windows = new ControlLease.Session { VideoProfile = new Request(VideoStream.Operation) };
        registry.Add(windows, "test"); registry.Attach(windows.ViewerLink, "test");
        Check(!registry.SupportsNativeVideo, "an older Windows reader holds every viewer on the compatible shared profile");
        windows.VideoProfile = windows.VideoProfile with { VideoNativeSize = true };
        Check(registry.SupportsNativeVideo, "updated Windows readers explicitly enable native dimensions");
        registry.Detach(windows); registry.Detach(android);
        Check(!registry.SupportsNativeVideo, "an empty viewer set does not activate a native stream");
        var capacity = new HostVideoCapacity(now, 1, [new(1920, 1080, 10_000_000, 45, 25, true)]);
        bool Native(HostVideoCapacity? measured = null, bool compatible = true, bool hardware = true,
            bool failed = false, bool focused = false, Size? size = null) =>
            NativeVideoPolicy.CanUse(size ?? new(1920, 1080), measured ?? capacity, compatible, hardware, failed, focused);
        Check(Native(), "qualified 1080 hardware uses native dimensions without a trial file");
        Check(!NativeVideoPolicy.CanUse(new(1920, 1080), capacity, true, true, false, false, runtimeLimited: true),
            "measured runtime overload overrides a successful native hardware benchmark");
        Check(!NativeVideoPolicy.CanUse(new(1920, 1080), capacity, true, true, false, false, explicitTrial: true, runtimeLimited: true),
            "an explicit native trial cannot override live capture or viewer fallback");
        Check(!Native(compatible: false), "legacy viewer restores compatible dimensions for the single shared stream");
        Check(!Native(hardware: false) && !Native(failed: true), "hardware absence or runtime failure retains ordinary fallback");
        Check(!Native(focused: true), "focused text and picture zoom retain region capture");
        Check(!Native(size: new(2560, 1080)) && !Native(size: new(1919, 1080)), "oversized or odd desktop retains aspect-preserving fallback");
        Check(!Native(new(now, 1, [new(1280, 720, 4_500_000, 45, 25, true)])), "720p qualification cannot authorize native 1080p");
        Check(!Native(new(now, 1, [new(1920, 1080, 10_000_000, 45, 25, false)])), "software-only benchmark cannot authorize hardware native mode");
        Check(!Native(new(now, 1, [new(1920, 1080, 10_000_000, 20, 40, true)])), "a failing benchmark cannot authorize native mode");
        Check(!Native(new(now, 1, [new(1920, 1080, 900_000, 45, 25, true)])),
            "a legacy sub-1 Mbps qualification retains compatible video instead of exceeding its measured budget");
        Check(Native(new(now, 1, [new(1920, 1080, 1_000_000, 45, 25, true)])),
            "a native hardware qualification at the shared minimum remains eligible");
        Check(!NativeVideoPolicy.CanUse(new(1920, 1080), null, true, true, false, false), "unmeasured hardware retains compatibility until qualified");
        Check(NativeVideoPolicy.CanUse(new(1920, 1080), null, true, true, false, false, explicitTrial: true), "explicit administrator trial remains available for diagnostics");
        Console.WriteLine($"Native video trial checks passed: {passed}.");
    }
}
