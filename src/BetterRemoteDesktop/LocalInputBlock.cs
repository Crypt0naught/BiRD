using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal interface ILocalInputBlock : IDisposable
{
    bool Interrupted { get; }
    int MouseEventsBlocked => 0;
    object? MouseDiagnostics => null;
    void RecordInjection(int attempted, int sent) { }
    T Invoke<T>(Func<T> input, Point? pointer = null);
}

// Windows accepts injected input only from the thread that owns BlockInput.
internal sealed class LocalInputBlock : ILocalInputBlock
{
    private const uint DesktopSwitch = 0x0020;
    private const uint QuitMessage = 0x0012;
    private readonly TaskCompletionSource<ControlNotice> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread thread;
    private int interrupted;
    private uint threadId;
    private bool blocking;
    private bool pointerClipped;
    private ClipBounds previousClip;
    private Point pointerTarget;
    private int blockedMouseEvents;
    private int allowedDown, allowedUp, allowedMove;
    private int rejectedPhysical, rejectedWrongTag, rejectedLow32Match;
    private uint lastRejectedFlags, lastRejectedMessage;
    private int injectionCalls, attemptedInputs, sentInputs;
    private bool lastInjectionOnOwner;
    public void RecordInjection(int attempted, int sent) {
        injectionCalls++; attemptedInputs += attempted; sentInputs += sent;
        lastInjectionOnOwner = GetCurrentThreadId() == threadId;
    }
    public int MouseEventsBlocked => Volatile.Read(ref blockedMouseEvents);
    public object MouseDiagnostics => ready.Task.Result.Invoke(() => (object)new {
        blocked = MouseEventsBlocked, allowedDown, allowedUp, allowedMove,
        rejectedPhysical, rejectedWrongTag, rejectedLow32Match, lastRejectedFlags, lastRejectedMessage,
        injectionCalls, attemptedInputs, sentInputs, lastInjectionOnOwner,
        leftDown = (GetAsyncKeyState(1) & 0x8000) != 0,
        rightDown = (GetAsyncKeyState(2) & 0x8000) != 0, pointerPinned = pointerClipped });
    internal static bool IsControllerMouse(uint flags, nuint extra) => (flags & 1) != 0 && extra == Desktop.InjectionTag;

    internal static void TestHookReady()
    {
        // Install and remove a pass-through hook on its own desktop thread.
        // This preflight never blocks input or changes cursor clipping.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Thread(() =>
        {
            try
            {
                using var desktop = ConsoleDesktop.BindNormalInputDesktop();
                HookProc pass = (code, message, data) => CallNextHookEx(0, code, message, data);
                nint hook = SetWindowsHookEx(14, pass, GetModuleHandle(null), 0);
                if (hook == 0) throw new Win32Exception();
                try { done.SetResult(); }
                finally { _ = UnhookWindowsHookEx(hook); GC.KeepAlive(pass); }
            }
            catch (Exception ex) { done.TrySetException(ex); }
        }) { IsBackground = true };
        probe.SetApartmentState(ApartmentState.STA);
        probe.Start(); probe.Join(); done.Task.GetAwaiter().GetResult();
        Console.WriteLine("PASS native mouse hook preflight; no input blocked or cursor clipping changed");
    }

    private LocalInputBlock()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "BiRD local input block" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    internal static LocalInputBlock? TryStart(Action<string>? log)
    {
        if (!ConsoleDesktop.IsNormalInputDesktop()) return null;
        var block = new LocalInputBlock();
        try
        {
            _ = block.ready.Task.GetAwaiter().GetResult();
            return block;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            block.Dispose();
            log?.Invoke("Could not pause local input: " + ex.Message);
            return null;
        }
    }

    public bool Interrupted => Volatile.Read(ref interrupted) != 0 || !ConsoleDesktop.IsNormalInputDesktop();

    public T Invoke<T>(Func<T> input, Point? pointer = null) => ready.Task.Result.Invoke(() =>
    {
        if (Interrupted)
        {
            Interrupt();
            throw new InvalidOperationException("The host desktop changed. Request control again.");
        }
        // Move the one-pixel clip to the controller's exact requested position
        // before injecting. Physical movement never gets an unrestricted gap.
        if (pointer is { } target) PinPointer(target);
        return input();
    });

    private void Run()
    {
        try
        {
            threadId = GetCurrentThreadId();
            using var desktop = ConsoleDesktop.BindNormalInputDesktop();
            using var notice = new ControlNotice("Local input paused · Ctrl+Alt+Del to take back control", top: true);
            _ = notice.Handle;
            EventProc switched = (_, _, _, _, _, _, _) => Interrupt();
            var hook = SetWinEventHook(DesktopSwitch, DesktopSwitch, IntPtr.Zero, switched, 0, 0, 0);
            if (hook == IntPtr.Zero) throw new Win32Exception();
            HookProc mouse = (code, message, data) =>
            {
                if (code >= 0 && blocking && Volatile.Read(ref interrupted) == 0)
                {
                    var input = Marshal.PtrToStructure<MouseHook>(data);
                    if (!IsControllerMouse(input.Flags, input.Extra))
                    {
                        Interlocked.Increment(ref blockedMouseEvents);
                        lastRejectedFlags = input.Flags; lastRejectedMessage = (uint)message;
                        if ((input.Flags & 1) == 0) rejectedPhysical++;
                        else if ((uint)input.Extra == (uint)Desktop.InjectionTag) rejectedLow32Match++;
                        else rejectedWrongTag++;
                        return 1;
                    }
                    switch (message) {
                        case 0x201: case 0x204: case 0x207: allowedDown++; break;
                        case 0x202: case 0x205: case 0x208: allowedUp++; break;
                        case 0x200: allowedMove++; break;
                    }
                }
                return CallNextHookEx(IntPtr.Zero, code, message, data);
            };
            IntPtr mouseHook = IntPtr.Zero;
            try
            {
                if (!ConsoleDesktop.IsNormalInputDesktop())
                    throw new InvalidOperationException("Windows switched desktops before local input could be paused.");
                mouseHook = SetWindowsHookEx(14, mouse, GetModuleHandle(null), 0);
                if (mouseHook == IntPtr.Zero) throw new Win32Exception();
                if (!BlockInput(true)) throw new Win32Exception();
                blocking = true;
                if (!GetClipCursor(out previousClip) || !GetCursorPos(out var pointer)) throw new Win32Exception();
                PinPointer(pointer);
                using var pin = new System.Windows.Forms.Timer { Interval = 16 };
                pin.Tick += (_, _) =>
                {
                    if (!blocking || Volatile.Read(ref interrupted) != 0) return;
                    try
                    {
                        if (!GetClipCursor(out var actual) || actual.Left != pointerTarget.X || actual.Top != pointerTarget.Y ||
                            actual.Right != pointerTarget.X + 1 || actual.Bottom != pointerTarget.Y + 1) PinPointer(pointerTarget);
                    }
                    catch (ExternalException) { Interrupt(); Application.ExitThread(); }
                };
                pin.Start();
                notice.ShowAtScreenCorner(null);
                notice.BeginInvoke(() => ready.TrySetResult(notice));
                Application.Run();
            }
            finally
            {
                RestorePointer();
                if (blocking) _ = BlockInput(false);
                if (mouseHook != IntPtr.Zero) _ = UnhookWindowsHookEx(mouseHook);
                _ = UnhookWinEvent(hook);
                GC.KeepAlive(switched);
                GC.KeepAlive(mouse);
            }
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            ready.TrySetException(ex);
        }
        finally
        {
            Volatile.Write(ref interrupted, 1);
            ready.TrySetException(new InvalidOperationException("The local input thread stopped."));
        }
    }

    private void Interrupt()
    {
        Volatile.Write(ref interrupted, 1);
        RestorePointer();
        if (blocking && BlockInput(false)) blocking = false;
    }

    private void PinPointer(Point pointer)
    {
        var bounds = new ClipBounds { Left = pointer.X, Top = pointer.Y, Right = checked(pointer.X + 1), Bottom = checked(pointer.Y + 1) };
        if (!ClipCursor(ref bounds)) throw new Win32Exception();
        pointerTarget = pointer;
        pointerClipped = true;
    }

    private void RestorePointer()
    {
        if (!pointerClipped) return;
        if (!ClipCursor(ref previousClip)) _ = UnclipCursor(IntPtr.Zero);
        pointerClipped = false;
    }

    public void Dispose()
    {
        if (ready.Task.IsCompletedSuccessfully && thread.IsAlive && !PostThreadMessage(threadId, QuitMessage, 0, 0))
        {
            try { ready.Task.Result.BeginInvoke(Application.ExitThread); }
            catch (InvalidOperationException) { /* The owner thread is already exiting. */ }
        }
        thread.Join();
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventProc(IntPtr hook, uint id, IntPtr window, int obj, int child, uint thread, uint time);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool BlockInput(bool block);

    [StructLayout(LayoutKind.Sequential)]
    private struct ClipBounds { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHook { public Point Position; public uint Data, Flags, Time; public nuint Extra; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint HookProc(int code, nuint message, nint data);
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int kind, HookProc callback, nint module, uint thread);
    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nuint message, nint data);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? module);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClipCursor(out ClipBounds bounds);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClipCursor(ref ClipBounds bounds);
    [DllImport("user32.dll", EntryPoint = "ClipCursor", SetLastError = true)]
    private static extern bool UnclipCursor(IntPtr bounds);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, EventProc callback, uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint threadId, uint message, nuint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
