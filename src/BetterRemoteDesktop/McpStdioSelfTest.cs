using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

// Disposable native ConPTY and redirected child processes only. No Nest session,
// Host, clipboard, interactive desktop input or Codex configuration is used.
internal static class McpStdioSelfTest
{
    internal static async Task Run(string output)
    {
        Directory.CreateDirectory(output);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string unicodeId = string.Concat(Enumerable.Repeat("漢λ😀", 1000));
        string initialize = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = unicodeId, method = "initialize", @params = new { } },
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var (executable, arguments) = Child();
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false) };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new IOException("Could not start stdio fixture.");
        var stdout = child.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderr = child.StandardError.ReadToEndAsync(deadline.Token);
        await child.StandardInput.WriteLineAsync(initialize);
        await child.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
        child.StandardInput.Close();
        try { await child.WaitForExitAsync(deadline.Token); }
        finally { if (!child.HasExited) child.Kill(true); }
        string pipeOutput = await stdout, pipeError = await stderr;
        string[] lines = pipeOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (child.ExitCode != 0 || lines.Length != 2 || pipeOutput.Contains('\x1b') || pipeError.Length != 0)
            throw new InvalidOperationException("Redirected MCP did not preserve clean JSON lines.");
        using (var first = JsonDocument.Parse(lines[0]))
            if (first.RootElement.GetProperty("id").GetString() != unicodeId || !first.RootElement.GetProperty("result").TryGetProperty("serverInfo", out _))
                throw new InvalidOperationException("Redirected MCP corrupted raw Unicode.");
        using (var second = JsonDocument.Parse(lines[1]))
            if (second.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength() < 10)
                throw new InvalidOperationException("Large redirected MCP tool response was truncated.");
        Console.WriteLine("PASS native redirected MCP preserves raw Unicode and large unwrapped JSON lines without ANSI or stderr noise");

        string[] terminalArguments = arguments[..^1].Concat(new[] { "mcp-native-tty-fixture" }).ToArray();
        var terminal = await ConPty(executable, terminalArguments, "", deadline.Token);
        File.WriteAllText(Path.Combine(output, "native-stdio-result.json"), JsonSerializer.Serialize(new
        {
            pipe = new { child.ExitCode, lines = lines.Length, characters = pipeOutput.Length, unicodePreserved = true, ansi = false },
            terminal
        }, Wire.Json));
        if (terminal.TimedOut || terminal.ExitCode != 2 || !terminal.Output.Contains("redirected", StringComparison.OrdinalIgnoreCase) ||
            terminal.Output.Contains("\"jsonrpc\"", StringComparison.Ordinal) || terminal.Output.Contains("serverInfo", StringComparison.Ordinal))
            throw new InvalidOperationException("MCP must refuse a native terminal before emitting protocol data.");
        Console.WriteLine("PASS native Windows ConPTY is refused with an actionable diagnostic and no MCP protocol output");
    }

    private static (string Executable, string[] Arguments) Child() => SelfTest.GetSelfCommand(["mcp"]);

    private sealed record TerminalResult(uint ExitCode, bool TimedOut, string Output);

    internal static int InTerminal()
    {
        // A redirected test runner can otherwise pass its own NUL/pipe handles
        // into CreateProcess. Bind only this disposable child's standard handles
        // to its real pseudo-console, without mocking Console.Is*Redirected.
        using var input = CreateFile("CONIN$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        using var output = CreateFile("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (input.IsInvalid || output.IsInvalid || !SetStdHandle(-10, input.DangerousGetHandle()) ||
            !SetStdHandle(-11, output.DangerousGetHandle()) || !SetStdHandle(-12, output.DangerousGetHandle())) throw new Win32Exception();
        return Program.Main(["mcp"]);
    }

    private static async Task<TerminalResult> ConPty(string executable, string[] arguments, string input, CancellationToken ct)
    {
        if (!CreatePipe(out var inputRead, out var inputWrite, IntPtr.Zero, 0) ||
            !CreatePipe(out var outputRead, out var outputWrite, IntPtr.Zero, 0)) throw new Win32Exception();
        IntPtr console = IntPtr.Zero, attributes = IntPtr.Zero;
        ProcessInformation process = default;
        using var outputStream = new FileStream(new SafeFileHandle(outputRead, ownsHandle: true), FileAccess.Read);
        using var inputStream = new FileStream(new SafeFileHandle(inputWrite, ownsHandle: true), FileAccess.Write);
        var captured = Task.Run(async () =>
        {
            using var memory = new MemoryStream();
            var buffer = new byte[4096]; int read;
            while ((read = await outputStream.ReadAsync(buffer, ct)) != 0)
            {
                if (memory.Length + read > 256 * 1024) throw new IOException("Fixture terminal output exceeded its bound.");
                memory.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(memory.ToArray());
        }, ct);
        try
        {
            int result = CreatePseudoConsole(new Coord(40, 12), inputRead, outputWrite, 0, out console);
            if (result < 0) Marshal.ThrowExceptionForHR(result);
            nuint size = 0;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(checked((int)size));
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size) ||
                !UpdateProcThreadAttribute(attributes, 0, (nuint)0x00020016, console, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
            var startup = new StartupInfoEx { Startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>() }, Attributes = attributes };
            string command = Quote(executable) + " " + string.Join(" ", arguments.Select(Quote));
            if (!CreateProcess(executable, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero, false, 0x00080000, IntPtr.Zero, null, ref startup, out process))
                throw new Win32Exception();
            CloseHandle(inputRead); inputRead = IntPtr.Zero;
            CloseHandle(outputWrite); outputWrite = IntPtr.Zero;
            await inputStream.WriteAsync(Encoding.UTF8.GetBytes(input), ct);
            await inputStream.FlushAsync(ct);
            bool timedOut = await Task.Run(() => WaitForSingleObject(process.Process, 3000) == 0x102, ct);
            if (timedOut) { _ = TerminateProcess(process.Process, 99); _ = WaitForSingleObject(process.Process, 3000); }
            if (!GetExitCodeProcess(process.Process, out uint exitCode)) throw new Win32Exception();
            ClosePseudoConsole(console); console = IntPtr.Zero;
            string text = await captured.WaitAsync(TimeSpan.FromSeconds(3), ct);
            return new(exitCode, timedOut, text);
        }
        finally
        {
            if (process.Process != IntPtr.Zero)
            {
                if (WaitForSingleObject(process.Process, 0) == 0x102) { _ = TerminateProcess(process.Process, 99); _ = WaitForSingleObject(process.Process, 3000); }
                CloseHandle(process.Process); CloseHandle(process.Thread);
            }
            if (console != IntPtr.Zero) ClosePseudoConsole(console);
            if (attributes != IntPtr.Zero) { DeleteProcThreadAttributeList(attributes); Marshal.FreeHGlobal(attributes); }
            if (inputRead != IntPtr.Zero) CloseHandle(inputRead);
            if (outputWrite != IntPtr.Zero) CloseHandle(outputWrite);
        }
    }

    private static string Quote(string text) => '"' + text.Replace("\"", "\\\"", StringComparison.Ordinal) + '"';
    [StructLayout(LayoutKind.Sequential)] private readonly struct Coord(short x, short y) { public readonly short X = x, Y = y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct StartupInfo
    {
        public int Size; public string? Reserved, Desktop, Title; public uint X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
        public ushort Show, ReservedSize; public IntPtr ReservedData, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct StartupInfoEx { public StartupInfo Startup; public IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CreatePipe(out IntPtr read, out IntPtr write, IntPtr security, int size);
    [DllImport("kernel32.dll")] private static extern int CreatePseudoConsole(Coord size, IntPtr input, IntPtr output, uint flags, out IntPtr console);
    [DllImport("kernel32.dll")] private static extern void ClosePseudoConsole(IntPtr console);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity, bool inherit,
        uint flags, IntPtr environment, string? directory, ref StartupInfoEx startup, out ProcessInformation process);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetStdHandle(int type, IntPtr handle);
}
