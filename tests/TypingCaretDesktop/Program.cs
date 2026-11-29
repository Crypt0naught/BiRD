using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;

internal static class Program
{
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--child") return Child(args[1]);
        string desktopName = "BiRD-Caret-Test-" + Guid.NewGuid().ToString("N");
        nint desktop = CreateDesktop(desktopName, 0, 0, 0, 0x01FF, 0);
        if (desktop == 0) throw new InvalidOperationException("Cannot create the disposable non-input test desktop.");
        string report = Path.Combine(Path.GetTempPath(), "brd-caret-context-" + Guid.NewGuid().ToString("N") + ".json");
        nint process = 0;
        try
        {
            // A hidden child starts on our private, never-selected desktop.
            // No SwitchDesktop, UIA, text, input, capture or service is used.
            string dotnet = Environment.ProcessPath!, assembly = Assembly.GetExecutingAssembly().Location;
            foreach (string value in new[] { dotnet, assembly, report }) if (value.Contains('"')) throw new InvalidOperationException("Unexpected test path.");
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = desktopName };
            bool frameworkHost = Path.GetFileNameWithoutExtension(dotnet).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
            var command = new StringBuilder(frameworkHost ? $"\"{dotnet}\" \"{assembly}\" --child \"{report}\"" : $"\"{dotnet}\" --child \"{report}\"");
            if (!CreateProcess(dotnet, command, 0, 0, false, 0x08000000, 0, null, ref startup, out var child)) throw new InvalidOperationException("Cannot start the hidden desktop-context test.");
            process = child.Process;CloseHandle(child.Thread);
            if (WaitForSingleObject(process, 12000) != 0)
            {
                using var owned = Process.GetProcessById((int)child.Id);owned.Kill(entireProcessTree: true);owned.WaitForExit(3000);
                throw new InvalidOperationException("Owned desktop-context test timed out.");
            }
            if (!GetExitCodeProcess(process, out uint exit) || exit != 0 || !File.Exists(report)) throw new InvalidOperationException("Desktop-context child failed.");
            using var result = JsonDocument.Parse(File.ReadAllText(report));
            foreach (string key in new[] { "poolOnStartupDesktop", "automationOnDefault", "dedicatedThread", "sameThreadReused" })
                if (!result.RootElement.GetProperty(key).GetBoolean()) throw new InvalidOperationException("Desktop-context check failed: " + key);
            Console.WriteLine("PASS pool thread retains the private process startup desktop");
            Console.WriteLine("PASS production UIA dispatcher attaches Default before running its callback");
            Console.WriteLine("PASS UIA callback runs on a dedicated thread, not the request pool thread");
            Console.WriteLine("PASS successive UIA callbacks reuse one dedicated desktop thread");
            Console.WriteLine("Caret desktop checks passed: 4. No user text, UIA provider query, input or video.");return 0;
        }
        finally { if (process != 0) CloseHandle(process);CloseDesktop(desktop);if (File.Exists(report)) File.Delete(report); }
    }
    static int Child(string report)
    {
        var type = typeof(Remote).Assembly.GetType("BetterRemoteDesktop.TypingCaretReader", true)!;
        var dispatch = type.GetMethod("OnAutomationDesktop", BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(typeof((string Desktop, int Thread)));
        string startup = Name();
        var pool = Task.Run(() =>
        {
            string name = Name();int caller = Environment.CurrentManagedThreadId;
            (string Desktop, int Thread) Read() => (Name(), Environment.CurrentManagedThreadId);
            var first = ((string Desktop, int Thread))dispatch.Invoke(null, [new Func<(string, int)>(Read)])!;
            var second = ((string Desktop, int Thread))dispatch.Invoke(null, [new Func<(string, int)>(Read)])!;
            return new { poolOnStartupDesktop = name == startup && !name.Equals("Default", StringComparison.OrdinalIgnoreCase), automationOnDefault = first.Desktop.Equals("Default", StringComparison.OrdinalIgnoreCase) && second.Desktop == first.Desktop, dedicatedThread = first.Thread != caller, sameThreadReused = first.Thread == second.Thread };
        }).GetAwaiter().GetResult();
        File.WriteAllText(report, JsonSerializer.Serialize(pool));return 0;
    }
    static string Name()
    {
        var value = new StringBuilder(256);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, value, 512, out _)) throw new InvalidOperationException("Cannot inspect own test-thread desktop.");
        return value.ToString();
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct StartupInfo { internal int Size;internal string? Reserved, Desktop, Title;internal int X,Y,XSize,YSize,XChars,YChars,Fill,Flags;internal short Show,ReservedBytes;internal nint Reserved2,In,Out,Error; }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { internal nint Process,Thread;internal uint Id,ThreadId; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CreateDesktop(string name,nint device,nint mode,uint flags,uint access,nint security);
    [DllImport("user32.dll")] static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(nint value,int index,StringBuilder text,int length,out int required);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateProcess(string application,StringBuilder command,nint processSecurity,nint threadSecurity,bool inherit,uint flags,nint environment,string? directory,ref StartupInfo startup,out ProcessInfo process);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint value,uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint process,out uint exit);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint value);
}
