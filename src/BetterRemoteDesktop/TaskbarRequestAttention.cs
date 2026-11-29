using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

// Multiple pending tabs can share one taskbar button. Ending one request must
// not stop the alert for another tab that is still awaiting a response.
internal sealed class TaskbarRequestAttention(Action<nint, bool> flash)
{
    internal static readonly TaskbarRequestAttention Shared = new(Flash);
    private readonly Dictionary<object, nint> windows = [];

    internal void Set(object requester, nint window)
    {
        windows.TryGetValue(requester, out nint previous);
        if (previous == window) return;
        windows.Remove(requester);
        if (previous != 0 && !windows.ContainsValue(previous)) flash(previous, false);
        if (window == 0) return;
        bool alreadyFlashing = windows.ContainsValue(window);
        windows.Add(requester, window);
        if (!alreadyFlashing) flash(window, true);
    }

    private static void Flash(nint window, bool active)
    {
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = window,
            Flags = active ? 6u : 0u, Count = active ? uint.MaxValue : 0u };
        _ = FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public nint Window; public uint Flags, Count, Timeout; }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
