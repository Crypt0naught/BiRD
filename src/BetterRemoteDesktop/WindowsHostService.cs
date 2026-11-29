using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace BetterRemoteDesktop;

internal sealed class WindowsHostService(IPAddress listen)
{
    internal const string ServiceName = "BetterRemoteDesktop";
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BetterRemoteDesktop Service");
    internal static string StateDirectory => Path.Combine(Root, "State");
    internal static string Executable => Path.Combine(Root, "Host", "brd.exe");
    internal static string TrayExecutable => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "BetterRemoteDesktop Tray", "brd-client.exe");
    internal static string HostOnlyTrayDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "BetterRemoteDesktop Host Tray");
    private readonly object statusGate = new();
    private IntPtr statusHandle;
    private ServiceStatus status;

    internal static void RequireInstalledBinary()
    {
        if (!string.Equals(Environment.ProcessPath, Executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run this command from the installed service host in Program Files.");
    }

    internal static void RequireAdministrator()
    {
        if (!ServerAccess.IsAdministrator)
            throw new InvalidOperationException("Run this command from an elevated PowerShell window.");
    }

    internal void Run()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        if (!identity.IsSystem || process.SessionId != 0)
            throw new InvalidOperationException("Start BRD through Windows Services after installation.");
        ServiceMain main = Main;
        ServiceEntry[] table = [new() { Name = ServiceName, Main = Marshal.GetFunctionPointerForDelegate(main) }, default];
        if (!StartServiceCtrlDispatcher(table)) throw new Win32Exception();
        GC.KeepAlive(main);
    }

    private void Main(uint argc, IntPtr argv)
    {
        using var stop = new CancellationTokenSource();
        uint Control(uint code, uint eventType, IntPtr data, IntPtr context)
        {
            if (code is 1 or 5)
            {
                Report(3, wait: 8000);
                try { stop.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            return 0;
        }
        ServiceControl handler = Control;
        statusHandle = RegisterServiceCtrlHandlerEx(ServiceName, handler, IntPtr.Zero);
        if (statusHandle == IntPtr.Zero) { Log("Could not register the service control handler: " + new Win32Exception().Message); return; }
        Report(2, wait: 5000);
        uint failure = 0;
        try
        {
            if (!File.Exists(Path.Combine(StateDirectory, "host.json")) || !File.Exists(Path.Combine(StateDirectory, "host.pfx")))
                throw new InvalidOperationException("The installed service identity is missing.");
            Report(4);
            Supervise(stop.Token);
        }
        catch (Exception ex) { failure = 1; Log("Service: " + ex.Message); }
        finally
        {
            Report(1, failure);
            GC.KeepAlive(handler);
        }
    }

    private void Supervise(CancellationToken stop)
    {
        ConsoleWorker.WorkerProcess? worker = null;
        ConsoleWorker.WorkerProcess? tray = null;
        long nextTrayAttempt = 0;
        var hostOnlyTrays = new Dictionary<uint, ConsoleWorker.WorkerProcess>();
        long nextHostOnlyTrayRefresh = 0;
        EventWaitHandle? signal = null;
        EventWaitHandle? sas = null;
        EventWaitHandle? restart = null;
        ConsoleWorker.UpdateEvents? updateEvents = null;
        using var updates = new ServiceUpdates(stop);
        uint current = uint.MaxValue, traySession = uint.MaxValue;
        bool hostOnly = HostDeployment.Enabled(StateDirectory);
        using var enrollmentStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        PublishTrayStatus();
        Task enrollment = hostOnly ? HostDeployment.Enroll(StateDirectory, enrollmentStop.Token) : Task.CompletedTask;
        bool enrollmentPublished = false;
        void CloseWorker()
        {
            try
            {
                if (worker is null || worker.HasExited) return;
                signal!.Set();
                if (worker.WaitForExit(5000)) return;
                worker.Kill();
                worker.WaitForExit(1000);
            }
            finally
            {
                worker?.Dispose();
                signal?.Dispose();
                sas?.Dispose();
                restart?.Dispose();
                updateEvents?.Dispose();
                worker = null;
                signal = null;
                sas = null;
                restart = null;
                updateEvents = null;
            }
        }
        void PublishTrayStatus()
        {
            try { ServerAccess.PublishHostTrayStatus(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                System.Security.SecurityException or ArgumentException or System.Text.Json.JsonException)
            { Log("Could not publish the Host Only tray status (" + ex.GetType().Name + ")."); }
        }
        void UpdateTray(uint session)
        {
            if (session != traySession || tray?.HasExited == true)
            {
                tray?.Dispose();
                tray = null;
                if (session != traySession) nextTrayAttempt = 0;
                traySession = session;
            }
            if (tray is not null || session is 0 or uint.MaxValue || Environment.TickCount64 < nextTrayAttempt) return;
            nextTrayAttempt = Environment.TickCount64 + 5000;
            tray = StartTray(session, hostOnly: false);
        }
        ConsoleWorker.WorkerProcess? StartTray(uint session, bool hostOnly)
        {
            try { return ConsoleWorker.StartTray(session, hostOnly); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
            { Log($"Could not start the service tray in session {session}: {ex.Message}"); return null; }
        }
        void UpdateHostOnlyTrays(uint console)
        {
            if (Environment.TickCount64 < nextHostOnlyTrayRefresh) return;
            nextHostOnlyTrayRefresh = Environment.TickCount64 + 5000;
            HashSet<uint> sessions;
            try { sessions = ConsoleWorker.ActiveUserSessions(); }
            catch (Win32Exception ex)
            {
                Log("Could not enumerate active sessions for the Host Only tray: " + ex.Message);
                sessions = [.. hostOnlyTrays.Keys];
            }
            if (console is not (0 or uint.MaxValue)) sessions.Add(console);
            foreach (var (session, process) in hostOnlyTrays.ToArray())
            {
                try
                {
                    if (!process.HasExited)
                    {
                        if (sessions.Contains(session)) continue;
                        process.Kill();
                    }
                }
                catch (Win32Exception ex)
                {
                    Log($"Could not stop the Host Only tray in session {session}: {ex.Message}");
                    continue;
                }
                process.Dispose();
                hostOnlyTrays.Remove(session);
            }
            foreach (uint session in sessions)
                if (!hostOnlyTrays.ContainsKey(session) && StartTray(session, hostOnly: true) is { } process)
                    hostOnlyTrays.Add(session, process);
        }
        try
        {
            while (!stop.IsCancellationRequested)
            {
                uint session = ConsoleWorker.ActiveSession;
                if (hostOnly) UpdateHostOnlyTrays(session);
                if (!enrollment.IsCompleted) { stop.WaitHandle.WaitOne(500); continue; }
                enrollment.GetAwaiter().GetResult();
                if (hostOnly && !enrollmentPublished)
                {
                    PublishTrayStatus();
                    enrollmentPublished = true;
                }
                if (updates.Tick(worker, updateEvents)) { stop.WaitHandle.WaitOne(1000); continue; }
                if (worker?.HasExited == true)
                {
                    if (worker.ExitCode != 0) Log($"Console worker exited with code {worker.ExitCode} in session {current}.");
                    CloseWorker();
                }
                else if (session != current) CloseWorker();
                current = session;
                if (worker is null && session is not (0 or uint.MaxValue))
                {
                    try
                    {
                        string name = ConsoleWorker.EventPrefix + Guid.NewGuid().ToString("N");
                        signal = new EventWaitHandle(false, EventResetMode.ManualReset, name);
                        sas = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-sas");
                        restart = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-restart");
                        if (BrdUpdate.Enabled) updateEvents = new ConsoleWorker.UpdateEvents(name, create: true);
                        worker = ConsoleWorker.Start(session, listen, name);
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
                    { Log("Could not start the console worker: " + ex.Message); CloseWorker(); }
                }
                if (worker is { HasExited: false } && restart?.WaitOne(0) == true)
                {
                    Log($"Restarting console worker in session {current} by remote request.");
                    CloseWorker();
                    continue;
                }
                if (worker is { HasExited: false } && sas?.WaitOne(0) == true &&
                    ConsoleWorker.ActiveSession == session && SecureAttention.PolicyAllowsService)
                {
                    // This service owns the active console worker. Keep SendSAS in
                    // its Session 0 service context; impersonating the worker's
                    // duplicated SYSTEM token can silently suppress the SAS.
                    try { SecureAttention.SendFromService(); }
                    catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
                    { Log("Could not send secure attention: " + ex.Message); }
                }
                if (!hostOnly) UpdateTray(session);
                stop.WaitHandle.WaitOne(1000);
            }
        }
        finally
        {
            enrollmentStop.Cancel();
            try { CloseWorker(); }
            finally
            {
                tray?.Dispose();
                foreach (var process in hostOnlyTrays.Values) process.Dispose();
                enrollment.GetAwaiter().GetResult();
            }
        }
    }

    private void Report(uint state, uint error = 0, uint wait = 0)
    {
        lock (statusGate)
        {
            if (status.State == 3 && state != 1) return;
            status = new ServiceStatus { Type = 0x10, State = state, Accepts = state == 4 ? 5u : 0u,
                Win32ExitCode = error, WaitHint = wait, Checkpoint = wait == 0 ? 0u : 1u };
            SetServiceStatus(statusHandle, ref status);
        }
    }

    internal static void Log(string message)
    {
        try
        {
            string path = Path.Combine(StateDirectory, "service.log");
            if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024) File.WriteAllText(path, "");
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void ServiceMain(uint argc, IntPtr argv);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint ServiceControl(uint code, uint eventType, IntPtr data, IntPtr context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceEntry
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? Name;
        public IntPtr Main;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, State, Accepts, Win32ExitCode, ServiceExitCode, Checkpoint, WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcher([In] ServiceEntry[] table);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, ServiceControl callback, IntPtr context);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus value);
}
