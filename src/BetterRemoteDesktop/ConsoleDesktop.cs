using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BetterRemoteDesktop;

// A different Windows session requires a different service worker, not a capture retry.
internal sealed class ConsoleSessionChangedException() : IOException("The console session changed.");

// Only this windowless thread attaches to the console's active desktop.
internal sealed class ConsoleDesktop : IDisposable
{
    private const uint ReadObjects = 0x0001, CreateWindow = 0x0002, HookControl = 0x0008, JournalPlayback = 0x0020, WriteObjects = 0x0080, SwitchDesktop = 0x0100;
    private const uint ViewAccess = ReadObjects | WriteObjects | SwitchDesktop;
    private readonly BlockingCollection<Action> work = new();
    private readonly Thread thread;
    private readonly uint session;
    private readonly Action<string>? log;
    private IntPtr attached;
    private string? name;
    private string? lastFailure;
    [ThreadStatic] private static ConsoleDesktop? current;

    internal ConsoleDesktop(Action<string>? log = null)
    {
        this.log = log;
        using var process = Process.GetCurrentProcess();
        session = (uint)process.SessionId;
        thread = new Thread(() =>
        {
            foreach (var action in work.GetConsumingEnumerable()) action();
        }) { IsBackground = true, Name = "BRD console desktop" };
        thread.Start();
    }

    internal T Invoke<T>(Func<T> action)
    {
        if (Thread.CurrentThread == thread) return action();
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Add(() =>
        {
            try { result.SetResult(action()); }
            catch (Exception ex) { result.SetException(ex); }
        });
        return result.Task.GetAwaiter().GetResult();
    }

    internal string Attach()
    {
        IntPtr desktop = IntPtr.Zero;
        try
        {
            // SendInput checks journal playback access on the thread's desktop handle.
            desktop = Open(ViewAccess | JournalPlayback, allowViewOnly: true);
            string active = ReadName(desktop);
            lastFailure = null;
            if (active == name) return active;
            if (!SetThreadDesktop(desktop))
                throw new InvalidOperationException("Could not attach to the console desktop.", new Win32Exception());
            if (attached != IntPtr.Zero) CloseDesktop(attached);
            attached = desktop;
            desktop = IntPtr.Zero;
            name = active;
            current = this;
            return active;
        }
        catch (InvalidOperationException ex)
        {
            name = null;
            string failure = ex.InnerException is { } cause ? $"{ex.Message} {cause.Message}" : ex.Message;
            if (failure != lastFailure) log?.Invoke(failure);
            lastFailure = failure;
            throw;
        }
        finally { if (desktop != IntPtr.Zero) CloseDesktop(desktop); }
    }

    internal static void VerifyInputDesktop()
    {
        if (current is not { } worker) return;
        var desktop = worker.Open(ReadObjects);
        try
        {
            if (ReadName(desktop) != worker.name)
                throw new InvalidOperationException("Windows switched desktops before input could be sent.");
        }
        finally { CloseDesktop(desktop); }
    }

    internal static bool IsNormalInputDesktop()
    {
        var desktop = OpenInputDesktop(0, false, ReadObjects);
        if (desktop == IntPtr.Zero) return false;
        try { return ReadName(desktop).Equals("Default", StringComparison.OrdinalIgnoreCase); }
        catch (InvalidOperationException) { return false; }
        finally { CloseDesktop(desktop); }
    }

    // Read-only checks do not need to attach to the desktop thread. In particular,
    // WASAPI draining must not wait behind capture/conversion work on that thread.
    internal void RequireNormalInputDesktop()
    {
        var desktop = Open(ReadObjects);
        try
        {
            if (!ReadName(desktop).Equals("Default", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Remote audio requires the signed-in Windows desktop.");
            if (ConsoleWorker.ActiveSession != session) throw new ConsoleSessionChangedException();
        }
        finally { CloseDesktop(desktop); }
    }

    internal static IDisposable BindNormalInputDesktop()
    {
        var original = GetThreadDesktop(GetCurrentThreadId());
        var desktop = OpenInputDesktop(0, false, ViewAccess | JournalPlayback | CreateWindow | HookControl);
        if (desktop == IntPtr.Zero) throw new Win32Exception();
        try
        {
            if (!ReadName(desktop).Equals("Default", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Local input can only be paused on the signed-in Windows desktop.");
            if (!SetThreadDesktop(desktop)) throw new Win32Exception();
            var binding = new DesktopBinding(original, desktop);
            desktop = IntPtr.Zero;
            return binding;
        }
        finally { if (desktop != IntPtr.Zero) CloseDesktop(desktop); }
    }

    private sealed class DesktopBinding(IntPtr original, IntPtr desktop) : IDisposable
    {
        public void Dispose()
        {
            _ = SetThreadDesktop(original);
            _ = CloseDesktop(desktop);
        }
    }

    private IntPtr Open(uint access, bool allowViewOnly = false)
    {
        if (ConsoleWorker.ActiveSession != session) throw new ConsoleSessionChangedException();
        // Publishing clipboard data uses a temporary owner window. Keep capture and
        // input available on desktops that deny this optional access right.
        var desktop = OpenInputDesktop(0, false, access | (allowViewOnly ? CreateWindow : 0));
        if (desktop == IntPtr.Zero && allowViewOnly && Marshal.GetLastWin32Error() == 5)
            desktop = OpenInputDesktop(0, false, access);
        if (desktop == IntPtr.Zero && allowViewOnly && Marshal.GetLastWin32Error() == 5)
            desktop = OpenInputDesktop(0, false, ViewAccess | CreateWindow);
        if (desktop == IntPtr.Zero && allowViewOnly && Marshal.GetLastWin32Error() == 5)
            desktop = OpenInputDesktop(0, false, ViewAccess);
        if (desktop == IntPtr.Zero) throw new InvalidOperationException("The console desktop is unavailable.", new Win32Exception());
        return desktop;
    }

    private static string ReadName(IntPtr desktop)
    {
        var buffer = new StringBuilder(256);
        if (!GetUserObjectInformation(desktop, 2, buffer, buffer.Capacity * sizeof(char), out _))
            throw new InvalidOperationException("Could not identify the console desktop.", new Win32Exception());
        return buffer.ToString();
    }

    public void Dispose()
    {
        work.CompleteAdding();
        thread.Join();
        if (attached != IntPtr.Zero) CloseDesktop(attached);
        work.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int length, out int required);
}
