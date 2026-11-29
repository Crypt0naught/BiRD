using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal sealed class AudioThreadScheduling : IDisposable
{
    private IntPtr handle;
    private readonly Action<string>? report;
    private AudioThreadScheduling(IntPtr handle, Action<string>? report) { this.handle = handle; this.report = report; }

    internal static AudioThreadScheduling Enter(Action<string>? report)
    {
        uint task = 0;
        IntPtr handle = AvSetMmThreadCharacteristics("Audio", ref task);
        if (handle == IntPtr.Zero) report?.Invoke("Audio multimedia scheduling unavailable; using capture thread priority.");
        return new(handle, report);
    }

    public void Dispose()
    {
        if (handle == IntPtr.Zero) return;
        if (!AvRevertMmThreadCharacteristics(handle)) report?.Invoke("Audio multimedia scheduling cleanup failed; capture worker is exiting.");
        handle = IntPtr.Zero;
    }

    [DllImport("avrt.dll", EntryPoint = "AvSetMmThreadCharacteristicsW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr AvSetMmThreadCharacteristics(string task, ref uint taskIndex);

    [DllImport("avrt.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
