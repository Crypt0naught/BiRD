using Microsoft.Win32.SafeHandles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace BetterRemoteDesktop;

// Audio defaults belong to the signed-in user. The service's installed tray binary can apply them in that user's process.
public sealed class ServiceAudioRoute : IDisposable
{
    private const string Prefix = "BRD-Audio-";
    private sealed record Report(WindowsAudio.PlaybackEndpoint? Endpoint, string? Error = null);
    private readonly NamedPipeServerStream pipe;
    private readonly ConsoleWorker.WorkerProcess worker;
    internal WindowsAudio.PlaybackEndpoint Endpoint { get; }

    private ServiceAudioRoute(NamedPipeServerStream pipe, ConsoleWorker.WorkerProcess worker, WindowsAudio.PlaybackEndpoint endpoint)
    { this.pipe = pipe; this.worker = worker; Endpoint = endpoint; }

    internal static async Task<ServiceAudioRoute?> Open(CancellationToken ct)
    {
        using var token = ConsoleWorker.ConsoleUser(ConsoleWorker.ActiveSession);
        if (token is null) return null;
        using var identity = new WindowsIdentity(token.DangerousGetHandle());
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        string name = Prefix + Guid.NewGuid().ToString("N");
        var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, security);
        ConsoleWorker.WorkerProcess? worker = null;
        bool adopted = false;
        try
        {
            worker = ConsoleWorker.StartUserApplication(token, $"--service-audio {Environment.ProcessId} {name}");
            if (worker is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            await pipe.WaitForConnectionAsync(timeout.Token);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != worker.Id)
                throw new InvalidOperationException("The audio helper did not own its private pipe.");
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
            var reply = await Wire.Read<Report>(pipe, 4096, timeout.Token);
            if (reply.Error is { } error) throw new InvalidOperationException(error);
            if (reply.Endpoint is not { } endpoint) return null;
            adopted = true;
            return new ServiceAudioRoute(pipe, worker, endpoint);
        }
        finally
        {
            if (!adopted) { pipe.Dispose(); worker?.Dispose(); }
        }
    }

    public static int Run(int expectedServer, string name)
    {
        if (expectedServer <= 0 || !name.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[Prefix.Length..], "N", out _)) return 1;
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
        try
        {
            pipe.Connect(5000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != expectedServer || pipe.ReadByte() != 1) return 1;
            AudioPlaybackLease? lease;
            try { lease = AudioPlaybackLease.Acquire(null); }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
            {
                Wire.Write(pipe, new Report(null, ex.Message), CancellationToken.None).GetAwaiter().GetResult();
                return 1;
            }
            using (lease)
            {
                Wire.Write(pipe, new Report(lease?.Endpoint), CancellationToken.None).GetAwaiter().GetResult();
                if (lease is not null) pipe.ReadByte(); // Closing the pipe also releases the audio lease when the host exits unexpectedly.
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException) { return 1; }
    }

    public void Dispose()
    {
        pipe.Dispose();
        try { worker.WaitForExit(2500); }
        finally { worker.Dispose(); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
