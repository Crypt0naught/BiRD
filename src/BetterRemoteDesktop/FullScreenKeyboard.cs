using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal sealed class FullScreenKeyboard(Func<IntPtr> captureWindow, Action<string> send) : IDisposable
{
    private const int KeyboardLowLevel = 13, Injected = 0x10;
    private readonly HashSet<Keys> modifiers = [];
    private Hook? callback;
    private IntPtr handle;
    private bool usedModifier;
    internal bool Active => handle != IntPtr.Zero;

    internal bool Enable()
    {
        if (handle != IntPtr.Zero) return true;
        callback ??= Receive;
        handle = SetWindowsHookEx(KeyboardLowLevel, callback, GetModuleHandle(null), 0);
        return handle != IntPtr.Zero;
    }

    private IntPtr Receive(int code, IntPtr message, IntPtr data)
    {
        try
        {
            if (code >= 0 && (Marshal.ReadInt32(data, 8) & Injected) == 0)
            {
                IntPtr window = captureWindow();
                if (window != IntPtr.Zero && window == GetForegroundWindow())
                {
                    var key = (Keys)Marshal.ReadInt32(data);
                    if (Process(key, message.ToInt32())) return new IntPtr(1);
                }
                else Clear();
            }
        }
        catch (Exception) { Clear(); }
        return CallNextHookEx(handle, code, message, data);
    }

    private bool Process(Keys key, int message)
    {
        bool down = message is 0x100 or 0x104;
        if (!down && message is not (0x101 or 0x105)) return false;
        if (key is Keys.LControlKey or Keys.RControlKey or Keys.ControlKey or Keys.LShiftKey or Keys.RShiftKey or Keys.ShiftKey or
            Keys.LMenu or Keys.RMenu or Keys.Menu or Keys.LWin or Keys.RWin)
        {
            if (down)
            {
                if (modifiers.Count == 0) usedModifier = false;
                modifiers.Add(key);
            }
            else if (modifiers.Remove(key) && !usedModifier && key is Keys.LWin or Keys.RWin or Keys.LMenu or Keys.RMenu or Keys.Menu)
                send(key.ToString());
            return true;
        }
        bool control = Held(Keys.LControlKey, Keys.RControlKey, Keys.ControlKey);
        bool shift = Held(Keys.LShiftKey, Keys.RShiftKey, Keys.ShiftKey);
        bool alt = Held(Keys.LMenu, Keys.RMenu, Keys.Menu);
        bool win = Held(Keys.LWin, Keys.RWin, Keys.None);
        if (control && alt && key == Keys.Delete)
        {
            usedModifier = true;
            return false;
        }
        if (down)
        {
            usedModifier = modifiers.Count > 0;
            send((control ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") + (win ? "Win+" : "") + key);
        }
        return true;
    }

    private bool Held(Keys left, Keys right, Keys generic) =>
        modifiers.Contains(left) || modifiers.Contains(right) || modifiers.Contains(generic) ||
        GetAsyncKeyState((int)left) < 0 || GetAsyncKeyState((int)right) < 0;

    internal void Clear() { modifiers.Clear(); usedModifier = false; }

    public void Dispose()
    {
        if (handle != IntPtr.Zero) UnhookWindowsHookEx(handle);
        handle = IntPtr.Zero;
        Clear();
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr Hook(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern IntPtr SetWindowsHookEx(int kind, Hook callback, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr handle, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
