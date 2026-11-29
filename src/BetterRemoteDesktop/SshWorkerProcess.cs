using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

// Native launch shared by ordinary-user development, installed SYSTEM console
// workers, and the OpenSSH client subprocess. No credentials, privileges,
// token session IDs, or ACLs are modified.
internal sealed partial class SshWorkerProcess : IDisposable
{
    internal Process Process { get; }
    internal StreamWriter Input { get; }
    internal StreamReader Output { get; }
    internal StreamReader Error { get; }
    internal SshProcessJob Job { get; }
    private readonly bool service;
    private readonly string sid, tokenSignature;
    private int disposed;

    private SshWorkerProcess(Process process, StreamWriter input, StreamReader output, StreamReader error,
        SshProcessJob job, bool service, string sid, string tokenSignature)
    {
        Process = process;
        Input = input;
        Output = output;
        Error = error;
        Job = job;
        this.service = service;
        this.sid = sid;
        this.tokenSignature = tokenSignature;
    }

    internal bool IsAlive
    {
        get
        {
            if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref clientStopRequested) != 0) return false;
            try { return !Process.HasExited; }
            catch (InvalidOperationException) { return false; }
        }
    }

    internal void CheckSession()
    {
        if (!service) return;
        using var caller = WindowsIdentity.GetCurrent();
        if (!caller.IsSystem) throw new UnauthorizedAccessException("SSH service identity changed.");
        using var selected = SelectIdentity(caller, sid);
        if (SshProcessJob.Signature(selected.AccessToken) != tokenSignature)
            throw new UnauthorizedAccessException("SSH Windows logon changed.");
    }

    internal static SshWorkerProcess StartWorker(EmbeddedSsh.Configuration config)
    {
        if (config.Python.Contains('"') || config.Worker.Contains('"'))
            throw new ArgumentException("Invalid SSH executable path.");
        using var caller = WindowsIdentity.GetCurrent();
        bool service = caller.IsSystem;
        using var selected = SelectIdentity(caller, config.Sid);
        string signature = SshProcessJob.Signature(selected.AccessToken);

        var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        AnonymousPipeServerStream? output = null, error = null;
        Process? process = null;
        SshProcessJob? job = null;
        IntPtr list = IntPtr.Zero, handles = IntPtr.Zero, environment = IntPtr.Zero;
        bool initialized = false;
        ProcessInfo created = default;
        try
        {
            output = new(PipeDirection.In, HandleInheritability.Inheritable);
            error = new(PipeDirection.In, HandleInheritability.Inheritable);
            IntPtr stdin = input.ClientSafePipeHandle.DangerousGetHandle();
            IntPtr stdout = output.ClientSafePipeHandle.DangerousGetHandle();
            IntPtr stderr = error.ClientSafePipeHandle.DangerousGetHandle();

            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            list = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(list, 2, 0, ref size)) throw new Win32Exception();
            initialized = true;

            handles = Marshal.AllocHGlobal(4 * IntPtr.Size);
            Marshal.WriteIntPtr(handles, 0, stdin);
            Marshal.WriteIntPtr(handles, IntPtr.Size, stdout);
            Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, stderr);
            if (!UpdateProcThreadAttribute(list, 0, (IntPtr)0x20002, handles, (IntPtr)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();

            job = new SshProcessJob();
            Marshal.WriteIntPtr(handles, 3 * IntPtr.Size, job.Handle);
            if (!UpdateProcThreadAttribute(list, 0, (IntPtr)0x2000d, handles + 3 * IntPtr.Size, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();

            var startup = new StartupInfoEx
            {
                Info = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(),
                    Desktop = @"winsta0\default",
                    Flags = 0x100,
                    Input = stdin,
                    Output = stdout,
                    Error = stderr
                },
                Attributes = list
            };
            environment = Marshal.StringToHGlobalUni(EnvironmentFor(selected.AccessToken));
            var command = new StringBuilder($"\"{config.Python}\" -I -B \"{config.Worker}\"");
            string workingDirectory = Path.GetDirectoryName(Path.GetFullPath(config.Worker))!;
            const uint flags = 0x08000000 | 0x400 | 0x80000 | 4; // CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT | CREATE_SUSPENDED
            bool ok = service
                ? CreateProcessAsUserW(selected.AccessToken, config.Python, command, IntPtr.Zero, IntPtr.Zero, true, flags, environment, workingDirectory, ref startup, out created)
                : CreateProcessW(config.Python, command, IntPtr.Zero, IntPtr.Zero, true, flags, environment, workingDirectory, ref startup, out created);
            if (!ok) throw new Win32Exception();

            process = Process.GetProcessById(created.Id);
            _ = process.SafeHandle;
            job.Verify(process, config.Python, selected.AccessToken);
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            if (ResumeThread(created.Thread) != 1) throw new Win32Exception();

            return new SshWorkerProcess(
                process,
                new StreamWriter(input, new UTF8Encoding(false)) { AutoFlush = true },
                new StreamReader(output, Encoding.UTF8),
                new StreamReader(error, Encoding.UTF8),
                job,
                service,
                config.Sid,
                signature);
        }
        catch (Exception cause)
        {
            CleanupFailedStart(cause, job, created, process, input, output, error);
            throw;
        }
        finally
        {
            if (created.Thread != IntPtr.Zero) CloseHandle(created.Thread);
            if (created.Process != IntPtr.Zero) CloseHandle(created.Process);
            if (initialized) DeleteProcThreadAttributeList(list);
            if (list != IntPtr.Zero) Marshal.FreeHGlobal(list);
            if (handles != IntPtr.Zero) Marshal.FreeHGlobal(handles);
            if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
        }
    }

    private static void CleanupFailedStart(Exception cause, SshProcessJob? job, ProcessInfo created,
        Process? process, IDisposable input, IDisposable? output, IDisposable? error)
    {
        var failures = new List<Exception> { cause };
        void Attempt(Action cleanup) { try { cleanup(); } catch (Exception ex) { failures.Add(ex); } }
        Attempt(() => job?.Dispose());
        Attempt(() =>
        {
            if (created.Process == IntPtr.Zero) return;
            TerminateProcess(created.Process, 1);
            if (WaitForSingleObject(created.Process, 5000) != 0)
                throw new IOException("SSH launch failed and child termination could not be confirmed.");
        });
        Attempt(() => process?.Dispose());
        Attempt(input.Dispose);
        Attempt(() => output?.Dispose());
        Attempt(() => error?.Dispose());
        if (failures.Count > 1) throw new AggregateException("SSH launch and cleanup failed.", failures);
    }

    internal static WindowsIdentity SelectIdentity(WindowsIdentity caller, string sid)
    {
        WindowsIdentity selected;
        if (caller.IsSystem)
        {
            using var current = Process.GetCurrentProcess();
            uint session = WTSGetActiveConsoleSessionId();
            if (session is 0 or uint.MaxValue || current.SessionId != session)
                throw new UnauthorizedAccessException("SSH service launch requires the active console worker session.");
            if (!WTSQueryUserToken(session, out var token)) throw new Win32Exception();
            using (token)
            {
                if (!GetTokenInformation(token, 18, out int elevation, sizeof(int), out _)) throw new Win32Exception();
                if (elevation == 2)
                {
                    if (!GetLinkedToken(token, 19, out var linked, IntPtr.Size, out _)) throw new Win32Exception();
                    using var filtered = new SafeAccessTokenHandle(linked);
                    selected = new WindowsIdentity(filtered.DangerousGetHandle());
                }
                else selected = new WindowsIdentity(token.DangerousGetHandle());
            }
        }
        else selected = new WindowsIdentity(caller.AccessToken.DangerousGetHandle());
        try
        {
            if (selected.User?.Value != sid || selected.User.Value is "S-1-5-18" or "S-1-5-19" or "S-1-5-20" ||
                new WindowsPrincipal(selected).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("SSH requires the configured ordinary Windows user.");
            _ = SshProcessJob.Signature(selected.AccessToken);
            return selected;
        }
        catch { selected.Dispose(); throw; }
    }

    internal static string EnvironmentFor(SafeAccessTokenHandle token)
    {
        if (!CreateEnvironmentBlock(out var block, token, false)) throw new Win32Exception();
        try
        {
            var allowed = new HashSet<string>(
                ["SystemRoot", "WINDIR", "TEMP", "TMP", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "USERNAME", "USERDOMAIN", "ProgramData"],
                StringComparer.OrdinalIgnoreCase);
            var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (IntPtr cursor = block; Marshal.ReadInt16(cursor) != 0;)
            {
                string entry = Marshal.PtrToStringUni(cursor)!;
                cursor += (entry.Length + 1) * 2;
                int split = entry.IndexOf('=');
                if (split > 0 && allowed.Contains(entry[..split])) values[entry[..split]] = entry[(split + 1)..];
            }
            values["PATH"] = Environment.SystemDirectory;
            return string.Join('\0', values.Select(x => x.Key + "=" + x.Value)) + "\0\0";
        }
        finally { DestroyEnvironmentBlock(block); }
    }

    internal static void AttemptAll(params Action[] steps)
    {
        List<Exception>? failures = null;
        foreach (var step in steps)
        {
            try { step(); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        if (failures is { Count: 1 }) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is { Count: > 1 }) throw new AggregateException("SSH cleanup failed.", failures);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        AttemptAll(RequestStop, Input.Dispose, Output.Dispose, Error.Dispose, Process.Dispose);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct StartupInfo
    {
        internal int Size; internal string? Reserved, Desktop, Title;
        internal int X, Y, Width, Height, XChars, YChars, Fill, Flags;
        internal short Show, ReservedBytes; internal IntPtr ReservedPointer, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct StartupInfoEx { internal StartupInfo Info; internal IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { internal IntPtr Process, Thread; internal int Id, ThreadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr process, IntPtr thread, bool inherit, uint flags, IntPtr environment, string cwd, ref StartupInfoEx startup, out ProcessInfo info);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string app, StringBuilder cmd, IntPtr process, IntPtr thread, bool inherit, uint flags, IntPtr environment, string cwd, ref StartupInfoEx startup, out ProcessInfo info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint exit);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type, out int value, int size, out int needed);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)] private static extern bool GetLinkedToken(SafeAccessTokenHandle token, int type, out IntPtr value, int size, out int needed);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool CreateEnvironmentBlock(out IntPtr block, SafeAccessTokenHandle token, bool inherit);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool DestroyEnvironmentBlock(IntPtr block);
}
