using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

internal static class ConsoleWorker
{
    internal const string EventPrefix = @"Global\BRD-Console-";

    internal static async Task Run(IPAddress listen, int supervisor, string signal)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var current = Process.GetCurrentProcess();
        if (!identity.IsSystem || current.SessionId == 0 || current.SessionId != ActiveSession ||
            !signal.StartsWith(EventPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("The console worker must be started by the installed BRD service.");
        using var parent = Process.GetProcessById(supervisor);
        if (parent.SessionId != 0) throw new InvalidOperationException("The service must run in Session 0.");
        using var shutdown = EventWaitHandle.OpenExisting(signal);
        using var stop = new CancellationTokenSource();
        using var registration = new WorkerStop(shutdown, parent, stop);
        using var desktop = new ConsoleDesktop(WindowsHostService.Log);
        using var sas = EventWaitHandle.TryOpenExisting(signal + "-sas", out var requestSas) ? requestSas : null;
        using var restart = EventWaitHandle.TryOpenExisting(signal + "-restart", out var requestRestart) ? requestRestart : null;
        using var updates = BrdUpdate.Enabled ? new UpdateEvents(signal, create: false) : null;
        int restartQueued = 0;
        await using var diagnostics = new HostConnectionDiagnostics(WindowsHostService.StateDirectory);
        var host = new Host(WindowsHostService.StateDirectory, listen, false, true, false, false, desktop,
            secureAttention: sas is null ? null : () => sas.Set(),
            requestUpdate: updates is null ? null : () => { ServiceUpdates.MarkRequested(); updates.Manual.Set(); },
            lockLocalInput: () => ServerAccess.ServiceLocalInputLockEnabled,
            allowLocalInputPause: () => ServerAccess.ServiceLocalInputPauseAllowed,
            requestRestart: restart is null ? null : () =>
            {
                if (Interlocked.Exchange(ref restartQueued, 1) != 0) return;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(150);
                    try { restart.Set(); }
                    catch (ObjectDisposedException) { }
                });
            })
            { ConnectionDiagnostics = diagnostics };
        var draining = updates is null ? Task.CompletedTask : WatchDrain(updates);
        try { await host.Run(stop.Token); }
        finally { stop.Cancel(); await draining; }

        async Task WatchDrain(UpdateEvents events)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token))
                {
                    if (host.DrainForUpdate(events.Request.WaitOne(0))) events.Ready.Set();
                    else events.Ready.Reset();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    internal sealed class UpdateEvents : IDisposable
    {
        internal EventWaitHandle Request { get; }
        internal EventWaitHandle Ready { get; }
        internal EventWaitHandle Manual { get; }

        internal UpdateEvents(string name, bool create)
        {
            Request = Open(name + "-update");
            try
            {
                Ready = Open(name + "-idle");
                try { Manual = Open(name + "-update-now"); }
                catch { Ready.Dispose(); throw; }
            }
            catch { Request.Dispose(); throw; }

            EventWaitHandle Open(string eventName) => create ? new EventWaitHandle(false, EventResetMode.ManualReset, eventName)
                : EventWaitHandle.OpenExisting(eventName);
        }

        public void Dispose() { Request.Dispose(); Ready.Dispose(); Manual.Dispose(); }
    }

    private sealed class WorkerStop : IDisposable
    {
        private readonly Process parent;
        private readonly CancellationTokenSource stop;
        private readonly RegisteredWaitHandle registration;

        internal WorkerStop(EventWaitHandle shutdown, Process parent, CancellationTokenSource stop)
        {
            this.parent = parent;
            this.stop = stop;
            parent.Exited += ParentExited;
            parent.EnableRaisingEvents = true;
            registration = ThreadPool.RegisterWaitForSingleObject(shutdown, (_, _) => Cancel(), null, Timeout.Infinite, true);
        }

        private void ParentExited(object? sender, EventArgs e) => Cancel();
        private void Cancel()
        {
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            parent.Exited -= ParentExited;
            registration.Unregister(null);
        }
    }

    internal static uint ActiveSession => WTSGetActiveConsoleSessionId();

    internal static HashSet<uint> ActiveUserSessions()
    {
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buffer, out int count))
            throw new Win32Exception();
        try
        {
            var sessions = new HashSet<uint>();
            int size = Marshal.SizeOf<SessionInfo>();
            for (int index = 0; index < count; index++)
            {
                var session = Marshal.PtrToStructure<SessionInfo>(IntPtr.Add(buffer, index * size));
                if (session.Id != 0 && session.State == SessionState.Active)
                    sessions.Add(session.Id);
            }
            return sessions;
        }
        finally { WTSFreeMemory(buffer); }
    }

    internal static WorkerProcess Start(uint session, IPAddress listen, string signal)
    {
        const uint tokenQueryAndDuplicate = 0x000A, maximumAllowed = 0x02000000, noWindow = 0x08000000;
        if (!OpenProcessToken(GetCurrentProcess(), tokenQueryAndDuplicate, out var source)) throw new Win32Exception();
        using (source)
        {
            if (!DuplicateTokenEx(source, maximumAllowed, IntPtr.Zero, 2, 1, out var token)) throw new Win32Exception();
            using (token)
            {
                if (!SetTokenInformation(token, 12, ref session, sizeof(uint))) throw new Win32Exception();
                var start = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\Winlogon" };
                string path = WindowsHostService.Executable;
                var command = new StringBuilder($"\"{path}\" service-worker --listen {listen} --supervisor {Environment.ProcessId} --signal {signal}");
                if (!CreateProcessAsUser(token, path, command, IntPtr.Zero, IntPtr.Zero, false, noWindow, IntPtr.Zero,
                    Path.GetDirectoryName(path)!, ref start, out var created)) throw new Win32Exception();
                CloseHandle(created.Thread);
                return new WorkerProcess(new SafeWaitHandle(created.Process, ownsHandle: true));
            }
        }
    }

    internal static WorkerProcess? StartTray(uint session, bool hostOnly = false)
    {
        using var token = ConsoleUser(session);
        if (token is null) return null;
        if (!hostOnly) return StartUserApplication(token, "--service-tray");
        string script = Path.Combine(WindowsHostService.HostOnlyTrayDirectory, "Show-BRDHostOnlyTray.ps1");
        if (!File.Exists(script)) return null;
        string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return StartUserApplication(token, powershell,
            $"-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -STA -File \"{script}\" -Supervisor {Environment.ProcessId}", noWindow: true);
    }

    internal static SafeAccessTokenHandle? ConsoleUser(uint session)
    {
        if (WTSQueryUserToken(session, out var token)) return token;
        int error = Marshal.GetLastWin32Error();
        token?.Dispose();
        if (error == 1008) return null; // The console is still at sign-in.
        throw new Win32Exception(error);
    }

    internal static WorkerProcess? StartUserApplication(SafeAccessTokenHandle token, string arguments) =>
        StartUserApplication(token, WindowsHostService.TrayExecutable, arguments);

    private static WorkerProcess? StartUserApplication(SafeAccessTokenHandle token, string path, string arguments, bool noWindow = false)
    {
        if (!File.Exists(path)) return null;
        if (!CreateEnvironmentBlock(out var environment, token, false)) throw new Win32Exception();
        try
        {
            var start = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\Default" };
            var command = new StringBuilder($"\"{path}\" {arguments}");
            const uint unicodeEnvironment = 0x00000400, createNoWindow = 0x08000000;
            uint flags = unicodeEnvironment | (noWindow ? createNoWindow : 0);
            if (!CreateProcessAsUser(token, path, command, IntPtr.Zero, IntPtr.Zero, false, flags,
                environment, Path.GetDirectoryName(path)!, ref start, out var created)) throw new Win32Exception();
            CloseHandle(created.Thread);
            return new WorkerProcess(new SafeWaitHandle(created.Process, ownsHandle: true), (uint)created.Id);
        }
        finally { DestroyEnvironmentBlock(environment); }
    }

    internal sealed class WorkerProcess(SafeWaitHandle handle, uint id = 0) : IDisposable
    {
        internal uint Id => id;
        internal bool HasExited => WaitForExit(0);
        internal uint ExitCode => GetExitCodeProcess(handle, out uint code) ? code : throw new Win32Exception();

        internal bool WaitForExit(uint milliseconds) => WaitForSingleObject(handle, milliseconds) switch
        {
            0 => true,
            0x102 => false,
            _ => throw new Win32Exception()
        };

        internal void Kill()
        {
            if (!TerminateProcess(handle, 1) && !HasExited) throw new Win32Exception();
        }

        public void Dispose() => handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public uint X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public ushort Show, ReservedSize;
        public IntPtr Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int Id, ThreadId;
    }

    private enum SessionState { Active }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo
    {
        public uint Id;
        public IntPtr StationName;
        public SessionState State;
    }

    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr buffer);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);
    [DllImport("userenv.dll")] private static extern bool DestroyEnvironmentBlock(IntPtr environment);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(SafeWaitHandle process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(SafeWaitHandle process, out uint exitCode);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle source, uint access, IntPtr attributes, int level, int type, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int type, ref uint value, int size);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string application, StringBuilder command,
        IntPtr processAttributes, IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory,
        ref StartupInfo start, out ProcessInformation process);
}
