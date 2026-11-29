using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop.Endpoint;

internal static class NativeService
{
    internal const string Name = "BetterRemoteDesktopEndpoint";
    public static void Run(Func<CancellationToken, Task> run)
    {
        MainCallback main = (_, _) =>
        {
            using var stop = new CancellationTokenSource();
            IntPtr handle = IntPtr.Zero;
            void Report(uint state, uint error = 0)
            {
                var status = new Status { Type = 0x10, State = state, Accepts = state == 4 ? 5u : 0u, Error = error, WaitHint = state == 3 ? 15000u : 0 };
                SetServiceStatus(handle, ref status);
            }
            ControlCallback control = (code, _, _, _) => { if (code is 1 or 5) { Report(3); stop.Cancel(); } return 0; };
            handle = RegisterServiceCtrlHandlerEx(Name, control, IntPtr.Zero);
            if (handle == IntPtr.Zero) return;
            uint error = 0;
            try { Report(4); run(stop.Token).GetAwaiter().GetResult(); }
            catch { error = 1; }
            finally { Report(1, error); GC.KeepAlive(control); }
        };
        Entry[] table = [new() { Name = Name, Main = Marshal.GetFunctionPointerForDelegate(main) }, default];
        if (!StartServiceCtrlDispatcher(table)) throw new Win32Exception();
        GC.KeepAlive(main);
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void MainCallback(uint argc, IntPtr argv);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint ControlCallback(uint code, uint type, IntPtr data, IntPtr context);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct Entry { [MarshalAs(UnmanagedType.LPWStr)] public string? Name; public IntPtr Main; }
    [StructLayout(LayoutKind.Sequential)] private struct Status { public uint Type, State, Accepts, Error, ServiceError, Checkpoint, WaitHint; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool StartServiceCtrlDispatcher([In] Entry[] table);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, ControlCallback callback, IntPtr context);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetServiceStatus(IntPtr handle, ref Status value);
}
