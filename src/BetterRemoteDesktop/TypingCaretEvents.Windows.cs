using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BetterRemoteDesktop;

internal sealed partial class TypingCaretEvents
{
    private sealed class WindowsPlatform(bool consoleWorker) : IPlatform
    {
        private readonly uint session = (uint)Process.GetCurrentProcess().SessionId;
        private readonly nint startupDesktop = GetThreadDesktop(GetCurrentThreadId());
        private HookSet? hooks;
        private nint desktop;
        private EventProc? callback;
        private GCHandle callbackRoot;
        public bool AttachNormalDesktop()
        {
            if (!SessionAllowed(session, WTSGetActiveConsoleSessionId(), consoleWorker)) return false;
            nint input = OpenInputDesktop(0, false, 1);
            if (input == 0) return false;
            try
            {
                var name = new StringBuilder(256);
                if (!GetUserObjectInformation(input, 2, name, 512, out _) || !name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase)) return false;
                if (desktop != 0) return true;
                if (!SetThreadDesktop(input)) return false;
                desktop = input;input = 0;return true;
            }
            finally { if (input != 0) CloseDesktop(input); }
        }
        public IDisposable Subscribe(Action<uint, int, bool> notification)
        {
            callback = (_, id, window, obj, _, _, _) =>
            {
                nint foreground = GetForegroundWindow();
                bool related = window != 0 && (window == foreground || GetAncestor(window, 2) == foreground);
                notification(id, obj, related);
            };
            callbackRoot = GCHandle.Alloc(callback);
            try
            {
                // OUTOFCONTEXT (0): no injection, no window, no input lease.
                hooks = new HookSet((first, last) => SetWinEventHook(first, last, 0, callback, 0, 0, 0),
                    hook => { _ = UnhookWinEvent(hook); });
                return new Registration(this);
            }
            catch { Clear();throw; }
        }
        private sealed class Registration(WindowsPlatform owner) : IDisposable
        {
            public void Dispose() => owner.Clear();
        }
        private void Clear()
        {
            hooks?.Dispose();hooks = null;
            if (callbackRoot.IsAllocated) callbackRoot.Free();
            callback = null;
        }
        public void Pump(WaitHandle wake, int milliseconds)
        {
            if (MsgWaitForMultipleObjectsEx(1, [wake.SafeWaitHandle.DangerousGetHandle()], (uint)milliseconds, 0x04FF, 0x0004) == uint.MaxValue)
                throw new System.ComponentModel.Win32Exception();
            // Bound each drain so a noisy provider cannot starve scope checks.
            for (int count = 0; count < 256 && PeekMessage(out var message, 0, 0, 0, 1); count++)
            { TranslateMessage(ref message);DispatchMessage(ref message); }
        }
        public void Dispose()
        {
            Clear();
            // Return to the startup desktop before closing our retained handle.
            // No windows or hooks were created on this message-pump thread.
            if (desktop != 0) { SetThreadDesktop(startupDesktop);CloseDesktop(desktop);desktop = 0; }
        }
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void EventProc(nint hook, uint id, nint window, int obj, int child, uint thread, uint time);
        [StructLayout(LayoutKind.Sequential)] private struct Message
        { internal nint Window;internal uint Id;internal nuint WParam;internal nint LParam;internal uint Time;internal int X, Y;internal uint Private; }
        [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWinEventHook(uint first, uint last, nint module, EventProc callback, uint process, uint thread, uint flags);
        [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
        [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
        [DllImport("user32.dll", SetLastError = true)] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(nint desktop);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder value, int length, out int required);
        [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
        [DllImport("user32.dll", SetLastError = true)] private static extern uint MsgWaitForMultipleObjectsEx(uint count, nint[] handles, uint milliseconds, uint mask, uint flags);
        [DllImport("user32.dll")] private static extern bool PeekMessage(out Message message, nint window, uint first, uint last, uint remove);
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
        [DllImport("user32.dll")] private static extern nint DispatchMessage(ref Message message);
    }
}
