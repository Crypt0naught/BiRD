using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

public sealed record HostResourceBridgeRequest(
    string Op,
    NestResourceItem[]? Resources = null,
    string? UserToken = null,
    string? PrinterName = null,
    string? TargetIpv4 = null,
    ushort TargetPort = 0,
    Guid ResourceId = default,
    string? DisplayName = null,
    string? LocalPath = null,
    string? AccessMode = null,
    string[]? SharedWith = null,
    string? SourceShareName = null);

public sealed record HostResourceBridgeResponse(
    bool Ok,
    string? Error = null,
    string? HostId = null,
    string? HostName = null,
    string? NestRelay = null,
    string? WireGuardIpv4 = null,
    bool WireGuardActive = false,
    Dictionary<string, string>? PeerUsers = null,
    string[]? ShareableUsers = null,
    NestResourceDescriptor[]? Resources = null,
    long TunnelGeneration = 0,
    string? InstalledPrinterName = null,
    string? EffectiveShareName = null,
    string[]? ManagedShareNames = null);

public sealed class HostResourceBridgeContext
{
    private readonly NamedPipeServerStream? pipe;
    internal HostResourceBridgeContext(NamedPipeServerStream? pipe) => this.pipe = pipe;
    public void RunAsClient(Action action)
    {
        if (pipe is not null) pipe.RunAsClient(() => action());
        else action();
    }
}

// Local-only named pipe bridge hosted by the BiRD Host service so interactive
// (including non-admin) workstation users can list and publish workstation
// resources via the host's Nest enrollment without ever exposing HostKey.
public static class HostResourceBridge
{
    public const string PipeName = "BiRD.HostResources";
    private const int MaxMessageBytes = 128 * 1024;

    public static PipeSecurity CreateLocalInteractivePipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        // Explicitly deny network access so the pipe can never be opened over SMB.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        using var current = WindowsIdentity.GetCurrent();
        if (current.User is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                current.User,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }
        return security;
    }

    public static Task RunServerAsync(
        Func<HostResourceBridgeRequest, CancellationToken, Task<HostResourceBridgeResponse>> handler,
        CancellationToken stop,
        string pipeName = PipeName,
        Action<string>? log = null) =>
        RunServerAsync((req, _, ct) => handler(req, ct), stop, pipeName, log);

    public static async Task RunServerAsync(
        Func<HostResourceBridgeRequest, HostResourceBridgeContext, CancellationToken, Task<HostResourceBridgeResponse>> handler,
        CancellationToken stop,
        string pipeName = PipeName,
        Action<string>? log = null)
    {
        int activeInstances = 0;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            bool counted = false;
            try
            {
                bool requireFirst = Volatile.Read(ref activeInstances) == 0;
                var options = PipeOptions.Asynchronous | (requireFirst ? PipeOptions.FirstPipeInstance : PipeOptions.None);
                server = NamedPipeServerStreamAcl.Create(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    options,
                    inBufferSize: 16384,
                    outBufferSize: 16384,
                    CreateLocalInteractivePipeSecurity());
                Interlocked.Increment(ref activeInstances);
                counted = true;
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(async () =>
                {
                    try { await HandleClientAsync(connected, handler, stop).ConfigureAwait(false); }
                    finally { Interlocked.Decrement(ref activeInstances); }
                }, CancellationToken.None);
                counted = false;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                server?.Dispose();
                if (counted) Interlocked.Decrement(ref activeInstances);
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                if (counted) Interlocked.Decrement(ref activeInstances);
                log?.Invoke($"Host resource bridge accept error ({ex.GetType().Name}: {ex.Message}).");
                try { await Task.Delay(500, stop).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private static async Task HandleClientAsync(
        NamedPipeServerStream pipe,
        Func<HostResourceBridgeRequest, HostResourceBridgeContext, CancellationToken, Task<HostResourceBridgeResponse>> handler,
        CancellationToken stop)
    {
        await using (pipe)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            HostResourceBridgeResponse response;
            try
            {
                byte[] requestBytes = await ReadFramedAsync(pipe, timeout.Token).ConfigureAwait(false);
                var request = JsonSerializer.Deserialize<HostResourceBridgeRequest>(requestBytes, Wire.Json);
                if (request is null || string.IsNullOrWhiteSpace(request.Op))
                    response = new HostResourceBridgeResponse(false, "Invalid resource bridge request.");
                else
                    response = await handler(request, new HostResourceBridgeContext(pipe), timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                response = new HostResourceBridgeResponse(false, ex.Message);
            }
            try
            {
                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(response, Wire.Json);
                await WriteFramedAsync(pipe, payload, timeout.Token).ConfigureAwait(false);
            }
            catch { }
        }
    }

    public static async Task<HostResourceBridgeResponse> CallAsync(
        HostResourceBridgeRequest request,
        CancellationToken ct,
        string pipeName = PipeName,
        int connectTimeoutMs = 3000)
    {
        var impersonation = request.Op is "smb-upsert" or "smb-remove"
            ? TokenImpersonationLevel.Impersonation
            : TokenImpersonationLevel.Identification;
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, impersonation);
        await client.ConnectAsync(connectTimeoutMs, ct).ConfigureAwait(false);
        VerifyTrustedPipeServer(client);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request, Wire.Json);
        await WriteFramedAsync(client, payload, ct).ConfigureAwait(false);
        byte[] replyBytes = await ReadFramedAsync(client, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<HostResourceBridgeResponse>(replyBytes, Wire.Json)
            ?? new HostResourceBridgeResponse(false, "Empty reply from BiRD Host service.");
    }

    internal static void VerifyTrustedPipeServer(NamedPipeClientStream client)
    {
        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint serverPid) || serverPid == 0)
            throw new UnauthorizedAccessException("Could not verify named pipe server process identity.");
        if (serverPid == (uint)Environment.ProcessId)
            return;

        using var proc = OpenProcess(ProcessQueryLimitedInformation, false, serverPid);
        if (proc.IsInvalid)
            throw new UnauthorizedAccessException("Could not open named pipe server process to verify identity.");
        if (!OpenProcessToken(proc, TokenQuery, out var serverToken))
            throw new UnauthorizedAccessException("Could not open named pipe server token.");
        using (serverToken)
        using (var serverIdentity = new WindowsIdentity(serverToken.DangerousGetHandle()))
        {
            SecurityIdentifier? serverSid = serverIdentity.User;
            if (serverSid is null)
                throw new UnauthorizedAccessException("Named pipe server has no user SID.");
            if (serverSid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                serverSid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
                return;

            using var currentIdentity = WindowsIdentity.GetCurrent();
            if (currentIdentity.User is not null && serverSid.Equals(currentIdentity.User))
            {
                if (GetProcessIntegrityRid(serverToken) >= GetCurrentProcessIntegrityRid())
                    return;
            }
            throw new UnauthorizedAccessException($"Untrusted named pipe server SID '{serverSid.Value}'.");
        }
    }

    private static uint GetCurrentProcessIntegrityRid()
    {
        using var currentProc = new SafeProcessHandle(GetCurrentProcess(), ownsHandle: false);
        if (!OpenProcessToken(currentProc, TokenQuery, out var currentToken))
            return 0x2000;
        using (currentToken)
            return GetProcessIntegrityRid(currentToken);
    }

    private static uint GetProcessIntegrityRid(SafeAccessTokenHandle token)
    {
        const int TokenIntegrityLevel = 25;
        _ = GetTokenInformation(token, TokenIntegrityLevel, 0, 0, out int needed);
        if (needed <= 0) return 0;
        nint buf = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetTokenInformation(token, TokenIntegrityLevel, buf, needed, out _))
                return 0;
            nint sidPtr = Marshal.ReadIntPtr(buf);
            if (sidPtr == 0) return 0;
            byte subAuthCount = Marshal.ReadByte(sidPtr, 1);
            if (subAuthCount == 0) return 0;
            return (uint)Marshal.ReadInt32(sidPtr, 8 + (subAuthCount - 1) * 4);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle tokenHandle, int tokenInformationClass,
        nint tokenInformation, int tokenInformationLength, out int returnLength);

    private static async Task WriteFramedAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        if (payload.Length > MaxMessageBytes) throw new InvalidDataException("Message exceeds bridge frame limit.");
        byte[] header = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadFramedAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxMessageBytes) throw new InvalidDataException("Invalid bridge frame length.");
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return body;
    }
}
