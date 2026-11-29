using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace BetterRemoteDesktop;

internal sealed partial class CrsSupportServer
{
    // --- Strict HTTP/1.1 Helpers ---
    internal readonly record struct HttpHeadResult(
        bool Ok,
        string? Method = null,
        string? RawTarget = null,
        Dictionary<string, string>? Headers = null,
        byte[]? Leftover = null,
        int ErrorStatus = 0,
        string? Error = null);

    internal static Task<HttpHeadResult> ReadHttpRequestHeadAsync(Stream stream, CancellationToken ct) =>
        ReadHttpRequestHeadAsync(stream, [], ct);

    internal static async Task<HttpHeadResult> ReadHttpRequestHeadAsync(Stream stream, byte[] initialBuffered, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        int headerEnd = -1;
        if (initialBuffered.Length > 0)
        {
            int copy = Math.Min(initialBuffered.Length, MaxHeaderBytes);
            ms.Write(initialBuffered, 0, copy);
            headerEnd = FindHeaderTerminator(ms.GetBuffer(), (int)ms.Length, 0);
        }
        byte[] buf = new byte[4096];
        while (headerEnd < 0 && ms.Length < MaxHeaderBytes)
        {
            int prevLen = (int)ms.Length;
            int r = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, MaxHeaderBytes - prevLen)), ct).ConfigureAwait(false);
            if (r <= 0) return new HttpHeadResult(false);
            ms.Write(buf, 0, r);
            headerEnd = FindHeaderTerminator(ms.GetBuffer(), (int)ms.Length, Math.Max(0, prevLen - 3));
        }
        if (headerEnd < 0) return new HttpHeadResult(false, ErrorStatus: 431, Error: "HTTP header too large.");

        byte[] all = ms.ToArray();
        for (int i = 0; i < headerEnd; i++)
        {
            if (all[i] == 0)
                return new HttpHeadResult(false, ErrorStatus: 400, Error: "Null byte in HTTP header.");
        }
        string headText = Encoding.ASCII.GetString(all, 0, headerEnd);
        int bodyStart = headerEnd + 4;
        byte[] leftover = bodyStart < all.Length ? all[bodyStart..] : [];

        string[] lines = headText.Split("\r\n");
        if (lines.Length == 0) return new HttpHeadResult(false, ErrorStatus: 400, Error: "Empty HTTP request.");
        foreach (string line in lines)
        {
            if (line.IndexOf('\r') >= 0 || line.IndexOf('\n') >= 0)
                return new HttpHeadResult(false, ErrorStatus: 400, Error: "Bare CR/LF in HTTP header.");
        }

        string[] reqLine = lines[0].Split(' ');
        if (reqLine.Length != 3 ||
            !IsAsciiToken(reqLine[0]) ||
            !reqLine[1].StartsWith('/') ||
            reqLine[1].Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            !(reqLine[2] is "HTTP/1.1" or "HTTP/1.0"))
        {
            return new HttpHeadResult(false, ErrorStatus: 400, Error: "Invalid HTTP request line.");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) return new HttpHeadResult(false, ErrorStatus: 400, Error: "Malformed HTTP header line.");
            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();
            if (!IsAsciiToken(name) || value.Any(c => c < 0x20 && c != '\t'))
                return new HttpHeadResult(false, ErrorStatus: 400, Error: "Invalid HTTP header name or value.");
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (headers.ContainsKey(name))
                    return new HttpHeadResult(false, ErrorStatus: 400, Error: "Duplicate Content-Length header.");
                if (!long.TryParse(value, out long parsedCl) || parsedCl < 0)
                    return new HttpHeadResult(false, ErrorStatus: 400, Error: "Invalid Content-Length header.");
            }
            headers[name] = value;
        }
        return new HttpHeadResult(true, reqLine[0].ToUpperInvariant(), reqLine[1], headers, leftover);
    }

    internal static int FindHeaderTerminator(byte[] data, int len, int startIndex)
    {
        for (int i = startIndex; i <= len - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static bool IsAsciiToken(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char c in s)
        {
            if (c <= 0x20 || c >= 0x7F || c is '(' or ')' or '<' or '>' or '@' or ',' or ';' or ':' or '\\' or '"' or '/' or '[' or ']' or '?' or '=' or '{' or '}')
                return false;
        }
        return true;
    }

    private static async Task<(byte[] Body, byte[] Trailing)> ReadBoundedBodyAsync(
        Stream stream,
        Dictionary<string, string> headers,
        byte[] leftover,
        int maxBytes,
        CancellationToken ct)
    {
        if (!headers.TryGetValue("Content-Length", out var clStr))
            return ([], leftover);
        if (!long.TryParse(clStr, out long lenLong) || lenLong < 0)
            throw new InvalidDataException("Invalid Content-Length.");
        if (lenLong == 0) return ([], leftover);
        if (lenLong > maxBytes)
            throw new InvalidDataException($"Request body exceeds {maxBytes} byte limit.");
        int len = (int)lenLong;
        byte[] body = new byte[len];
        int copied = Math.Min(leftover.Length, len);
        if (copied > 0) Buffer.BlockCopy(leftover, 0, body, 0, copied);
        byte[] trailing = leftover.Length > len ? leftover[len..] : [];
        while (copied < len)
        {
            using var chunkTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            chunkTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            int r = await stream.ReadAsync(body.AsMemory(copied, len - copied), chunkTimeout.Token).ConfigureAwait(false);
            if (r <= 0) throw new EndOfStreamException("Truncated JSON request body.");
            copied += r;
        }
        return (body, trailing);
    }

    internal static async Task WriteJsonAsync(Stream stream, int code, object payload, CancellationToken ct, bool keepAlive = false)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, Wire.Json);
        string reason = code switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            409 => "Conflict",
            411 => "Length Required",
            413 => "Payload Too Large",
            431 => "Request Header Fields Too Large",
            502 => "Bad Gateway",
            503 => "Service Unavailable",
            _ => "Internal Server Error"
        };
        string head = $"HTTP/1.1 {code} {reason}\r\n" +
                      "Content-Type: application/json; charset=utf-8\r\n" +
                      "Cache-Control: no-store\r\n" +
                      "X-Content-Type-Options: nosniff\r\n" +
                      "X-Frame-Options: DENY\r\n" +
                      "Referrer-Policy: no-referrer\r\n" +
                      "Permissions-Policy: accelerometer=(), autoplay=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()\r\n" +
                      "Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'\r\n" +
                      $"Content-Length: {body.Length}\r\n" +
                      (keepAlive ? "Connection: keep-alive\r\n\r\n" : "Connection: close\r\n\r\n");
        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        byte[] combined = new byte[headBytes.Length + body.Length];
        Buffer.BlockCopy(headBytes, 0, combined, 0, headBytes.Length);
        Buffer.BlockCopy(body, 0, combined, headBytes.Length, body.Length);
        using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        await stream.WriteAsync(combined, writeTimeout.Token).ConfigureAwait(false);
        await stream.FlushAsync(writeTimeout.Token).ConfigureAwait(false);
    }

    private static void SplitTarget(string rawTarget, out string path, out string query)
    {
        int q = rawTarget.IndexOf('?');
        if (q >= 0) { path = rawTarget[..q]; query = rawTarget[(q + 1)..]; }
        else { path = rawTarget; query = ""; }
    }

    private static string? ParseQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = Uri.UnescapeDataString(part[..eq].Replace('+', ' '));
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
        }
        return null;
    }

    // --- Native Win32 P/Invoke ---
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint VOLUME_NAME_DOS = 0x0;
    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out ulong lpIdleTime, out ulong lpKernelTime, out ulong lpUserTime);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint FirmwareTableProviderSignature, uint FirmwareTableID, IntPtr pFirmwareTableBuffer, uint BufferSize);

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SC_ENUM_PROCESS_INFO = 0;
    private const uint SC_STATUS_PROCESS_INFO = 0;
    private const uint SERVICE_WIN32 = 0x00000030;
    private const uint SERVICE_STATE_ALL = 0x00000003;
    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_STOPPED = 1;
    private const uint SERVICE_RUNNING = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUS_PROCESS
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QUERY_SERVICE_CONFIG
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumServicesStatusExW(
        IntPtr hSCManager, uint InfoLevel, uint dwServiceType, uint dwServiceState,
        IntPtr lpServices, uint cbBufSize, out uint pcbBytesNeeded, out uint lpServicesReturned,
        ref uint lpResumeHandle, string? pszGroupName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryServiceConfigW(IntPtr hService, IntPtr lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", EntryPoint = "QueryServiceStatusEx", SetLastError = true)]
    private static extern bool QueryServiceStatusExNative(IntPtr hService, uint InfoLevel, IntPtr lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    private const uint EvtQueryChannelPath = 0x1;
    private const uint EvtQueryReverseDirection = 0x200;
    private const uint EvtRenderEventXml = 1;

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr EvtQuery(IntPtr session, string path, string query, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtNext(IntPtr resultSet, uint eventArraySize, [Out] IntPtr[] eventArray, uint timeout, uint flags, out uint returned);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtRender(IntPtr context, IntPtr fragment, uint flags, uint bufferSize, IntPtr buffer, out uint bufferUsed, out uint propertyCount);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtClose(IntPtr handle);
}
