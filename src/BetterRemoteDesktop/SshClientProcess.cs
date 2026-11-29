using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

internal sealed partial class SshWorkerProcess
{
    private int clientStopRequested;
    internal void RequestStop()
    {
        if (Interlocked.Exchange(ref clientStopRequested, 1) == 0) Job.Dispose();
    }
    // Preserve an interactive caller's console handles, or use private pipes for
    // scripted commands. The OpenSSH process cannot execute before verification
    // and job attachment. Only the three explicitly selected handles are inherited.
    internal static SshWorkerProcess StartClient(ProcessStartInfo start)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string signature = SshProcessJob.Signature(identity.AccessToken);
        var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        AnonymousPipeServerStream? output = null, error = null;
        SafeFileHandle? consoleInput = null, consoleOutput = null;
        Process? process = null; SshProcessJob? job = null;
        IntPtr list = IntPtr.Zero, handles = IntPtr.Zero, environment = IntPtr.Zero;
        bool initialized = false; ProcessInfo created = default;
        try
        {
            output = new(PipeDirection.In, HandleInheritability.Inheritable);
            error = new(PipeDirection.In, HandleInheritability.Inheritable);
            if (!start.RedirectStandardInput) consoleInput = DuplicateConsole(-10);
            if (!start.RedirectStandardOutput) consoleOutput = DuplicateConsole(-11);
            IntPtr stdin = consoleInput?.DangerousGetHandle() ?? input.ClientSafePipeHandle.DangerousGetHandle();
            IntPtr stdout = consoleOutput?.DangerousGetHandle() ?? output.ClientSafePipeHandle.DangerousGetHandle();
            IntPtr stderr = error.ClientSafePipeHandle.DangerousGetHandle();
            IntPtr size = IntPtr.Zero; InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            list = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(list, 2, 0, ref size)) throw new Win32Exception();
            initialized = true; handles = Marshal.AllocHGlobal(4 * IntPtr.Size);
            Marshal.WriteIntPtr(handles, stdin); Marshal.WriteIntPtr(handles, IntPtr.Size, stdout); Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, stderr);
            if (!UpdateProcThreadAttribute(list, 0, (IntPtr)0x20002, handles, (IntPtr)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
            job = new SshProcessJob();
            Marshal.WriteIntPtr(handles, 3 * IntPtr.Size, job.Handle);
            if (!UpdateProcThreadAttribute(list, 0, (IntPtr)0x2000d, handles + 3 * IntPtr.Size, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
            var startup = new StartupInfoEx { Info = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100,
                Input = stdin, Output = stdout, Error = stderr }, Attributes = list };
            environment = Marshal.StringToHGlobalUni(EnvironmentFor(identity.AccessToken));
            var command = new StringBuilder(string.Join(" ", new[] { start.FileName }.Concat(start.ArgumentList).Select(QuoteArgument)));
            uint flags = 0x400 | 0x80000 | 4 | (start.CreateNoWindow ? 0x08000000u : 0);
            if (!CreateProcessW(start.FileName, command, IntPtr.Zero, IntPtr.Zero, true, flags,
                environment, Environment.CurrentDirectory, ref startup, out created)) throw new Win32Exception();
            process = Process.GetProcessById(created.Id); _ = process.SafeHandle;
            job.Verify(process, start.FileName, identity.AccessToken);
            input.DisposeLocalCopyOfClientHandle(); output.DisposeLocalCopyOfClientHandle(); error.DisposeLocalCopyOfClientHandle();
            if (ResumeThread(created.Thread) != 1) throw new Win32Exception();
            return new(process, new StreamWriter(input, new UTF8Encoding(false)) { AutoFlush = true },
                new StreamReader(output, Encoding.UTF8), new StreamReader(error, Encoding.UTF8), job,
                false, identity.User!.Value, signature);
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
            consoleInput?.Dispose(); consoleOutput?.Dispose();
            if (initialized) DeleteProcThreadAttributeList(list);
            if (list != IntPtr.Zero) Marshal.FreeHGlobal(list);
            if (handles != IntPtr.Zero) Marshal.FreeHGlobal(handles);
            if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
        }
    }

    private static string QuoteArgument(string value)
    {
        var quoted = new StringBuilder("\""); int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            quoted.Append('\\', c == '"' ? slashes * 2 + 1 : slashes); quoted.Append(c); slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }
    private static SafeFileHandle DuplicateConsole(int kind)
    {
        IntPtr handle = GetStdHandle(kind), self = GetCurrentProcess();
        if (handle == IntPtr.Zero || handle == (IntPtr)(-1) ||
            !DuplicateHandle(self, handle, self, out var copy, 0, true, 2)) throw new Win32Exception();
        return new SafeFileHandle(copy, true);
    }
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetStdHandle(int kind);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess, out IntPtr target, uint access, bool inherit, uint options);
}
