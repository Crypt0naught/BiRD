using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

// Host-owned opt-in embedded SSH provider. Never deserialize Configuration from a wire Request.
internal sealed class EmbeddedSsh : IAsyncDisposable
{
    internal const string Operation = "embedded-ssh-open";
    internal static readonly string[] RequiredWorkerFiles = ["worker.py", "windows_native.py", "asyncssh-2.24.1-py3-none-any.whl"];

    internal sealed record Enrollment(Guid Agent, string Nest, string Account, string Host,
        string Sid, string PublicKey, string[] Operations, string Root, long Expires, string Generation);
    internal sealed record Configuration(string Python, string Worker, string PythonSha256,
        Dictionary<string, string> WorkerSha256, string HostKeyPath, string Host, string Sid,
        string Address, int Port, Enrollment[] Grants);
    internal sealed record Endpoint(int Version, string Address, int Port, string Username, string HostKey);

    private readonly Configuration config;
    private readonly SshWorkerProcess worker;
    private readonly SshWorkerRpc rpc;
    private readonly CancellationTokenSource monitorStop = new();
    private readonly Task stderrDrain;
    private readonly Task sessionMonitor;
    private string hostKey = "";
    private volatile bool failed, disposed;

    internal int CapabilityVersion => !rpc.IsUnavailable && !failed && !disposed && worker.IsAlive ? 1 : 0;

    private EmbeddedSsh(Configuration config, SshWorkerProcess worker)
    {
        this.config = config;
        this.worker = worker;
        rpc = new SshWorkerRpc(worker.Input, worker.Output, worker.CheckSession, Fail,
            () => !failed && !disposed && worker.IsAlive, TimeSpan.FromSeconds(10));
        stderrDrain = DrainErrors();
        sessionMonitor = MonitorSession();
    }

    internal static async Task<EmbeddedSsh> Start(Configuration configuration, CancellationToken ct)
    {
        ValidateConfiguration(configuration);
        if (!IPAddress.TryParse(configuration.Address, out var address) || address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any) || configuration.Port is < 49152 or > 65535)
            throw new ArgumentException("SSH requires an explicit bind address and high port (49152-65535).");
        foreach (var grant in configuration.Grants)
            if (grant.Host != configuration.Host || grant.Sid != configuration.Sid ||
                !Uri.TryCreate(grant.Nest, UriKind.Absolute, out _) || string.IsNullOrWhiteSpace(grant.Account))
                throw new ArgumentException("Invalid receiver enrollment.");

        Verify(configuration.Python, configuration.PythonSha256);
        string root = Path.GetDirectoryName(Path.GetFullPath(configuration.Worker))!;
        foreach (string name in RequiredWorkerFiles)
            Verify(Path.Combine(root, name), configuration.WorkerSha256[name]);
        if (!string.Equals(Path.GetFileName(configuration.Worker), "worker.py", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Unexpected worker entry point.");

        ct.ThrowIfCancellationRequested();
        var process = SshWorkerProcess.StartWorker(configuration);
        var instance = new EmbeddedSsh(configuration, process);
        try
        {
            var response = await instance.Exchange(new
            {
                host = configuration.Host,
                sid = configuration.Sid,
                address = configuration.Address,
                port = configuration.Port,
                hostKeyPath = configuration.HostKeyPath,
                grants = configuration.Grants.Select(g => new
                {
                    agent = g.Agent.ToString(),
                    account = Account(g.Nest, g.Account),
                    host = g.Host,
                    sid = g.Sid,
                    public_key = g.PublicKey,
                    operations = g.Operations,
                    root = g.Root,
                    expires = g.Expires,
                    generation = g.Generation
                })
            }, ct).ConfigureAwait(false);
            if (response.GetProperty("sid").GetString() != configuration.Sid)
                throw new UnauthorizedAccessException("Worker token mismatch.");
            instance.hostKey = response.GetProperty("hostKey").GetString()
                ?? throw new InvalidDataException("Missing host key.");
            process.CheckSession();
            return instance;
        }
        catch
        {
            await instance.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static void ValidateConfiguration(Configuration config)
    {
        static bool Text(string? value) => !string.IsNullOrWhiteSpace(value);
        static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
        static bool Absolute(string? value) => Text(value) && Path.IsPathFullyQualified(value!);

        if (config is null || !Absolute(config.Python) || !Absolute(config.Worker) || !Absolute(config.HostKeyPath) ||
            !Digest(config.PythonSha256) || !Text(config.Host) || !Text(config.Sid) || !Text(config.Address) ||
            config.WorkerSha256 is null || config.Grants is null || config.Grants.Length > 128)
            throw new InvalidDataException("Incomplete SSH configuration.");
        foreach (string name in RequiredWorkerFiles)
            if (!config.WorkerSha256.TryGetValue(name, out var digest) || !Digest(digest))
                throw new InvalidDataException("Invalid SSH worker digest.");
        foreach (var grant in config.Grants)
            if (grant is null || grant.Agent == Guid.Empty || !Text(grant.Nest) || !Text(grant.Account) ||
                !Text(grant.Host) || !Text(grant.Sid) || !Text(grant.PublicKey) || !Absolute(grant.Root) ||
                !Text(grant.Generation) || grant.Expires <= 0 || grant.Operations is null ||
                grant.Operations.Length is < 1 or > 2 || grant.Operations.Any(op => op is not ("shell" or "sftp")) ||
                grant.Operations.Distinct().Count() != grant.Operations.Length)
                throw new InvalidDataException("Incomplete SSH enrollment.");
    }

    private static string Account(string nest, string name) => new Uri(nest).AbsoluteUri + "\n" + name;

    internal async Task<Endpoint> Open(Guid agent, string[] operations, ControlAccount account, string host, CancellationToken ct)
    {
        if (host != config.Host || agent == Guid.Empty || operations.Length is < 1 or > 2)
            throw new UnauthorizedAccessException("SSH enrollment mismatch.");
        var response = await Exchange(new
        {
            op = "issue",
            agent = agent.ToString(),
            account = Account(account.Nest.AbsoluteUri, account.Name),
            operations
        }, ct).ConfigureAwait(false);
        return new Endpoint(1, config.Address, config.Port, response.GetProperty("ticket").GetString()!, hostKey);
    }

    internal Task Cancel(string ticket, CancellationToken ct) => Exchange(new { op = "cancel", ticket }, ct);
    internal Task Revoke(Guid agent, CancellationToken ct) => Exchange(new { op = "revoke", agent = agent.ToString() }, ct);
    internal void Abort() => Fail();

    private Task<JsonElement> Exchange(object request, CancellationToken ct)
    {
        string line = JsonSerializer.Serialize(request, Wire.Json);
        return rpc.ExchangeAsync(line, ct);
    }

    private async Task DrainErrors()
    {
        var buffer = new char[4096];
        int count = 0, read;
        try
        {
            while ((read = await worker.Error.ReadAsync(buffer).ConfigureAwait(false)) != 0)
                if ((count += read) > 1024 * 1024) { Fail(); return; }
        }
        catch (IOException) { Fail(); }
        catch (ObjectDisposedException) { }
    }

    private async Task MonitorSession()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            while (await timer.WaitForNextTickAsync(monitorStop.Token).ConfigureAwait(false))
                worker.CheckSession();
        }
        catch (OperationCanceledException) when (monitorStop.IsCancellationRequested) { }
        catch { Fail(); }
    }

    private void Fail()
    {
        failed = true;
        rpc.Invalidate();
        worker.RequestStop();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = failed = true;
        rpc.Invalidate();
        monitorStop.Cancel();
        worker.RequestStop();
        try { await rpc.WaitForPendingIoAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        try { await Task.WhenAll(stderrDrain, sessionMonitor).ConfigureAwait(false); } catch { }
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.Process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch { }
        try { worker.Dispose(); } catch { }
        monitorStop.Dispose();
    }

    internal static void RejectReparseAncestors(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("SSH paths must be absolute.");
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        string? current = !string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse point rejected on path.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }

            string? parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
    }

    internal static string ComputeSha256(string path)
    {
        RejectReparseAncestors(path);
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static void Verify(string path, string digest)
    {
        if (!string.Equals(ComputeSha256(path), digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SSH tool hash mismatch.");
    }
}

public sealed record SshOpenRequest(Guid Agent, string[] Operations);

internal sealed class SshProcessJob : IDisposable
{
    private readonly SafeFileHandle job;
    internal IntPtr Handle => job.DangerousGetHandle();

    internal SshProcessJob()
    {
        job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) { job.Dispose(); throw new Win32Exception(); }
        try
        {
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>())) throw new Win32Exception();
        }
        catch { job.Dispose(); throw; }
    }

    internal void Verify(Process process, string image, SafeAccessTokenHandle expected)
    {
        var path = new StringBuilder(32768);
        int length = path.Capacity;
        if (!QueryFullProcessImageNameW(process.SafeHandle, 0, path, ref length)) throw new Win32Exception();
        if (!string.Equals(Path.GetFullPath(path.ToString()), Path.GetFullPath(image), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Worker image mismatch.");
        if (!OpenProcessToken(process.SafeHandle, 8, out var token)) throw new Win32Exception();
        using (token)
        using (var parent = new WindowsIdentity(expected.DangerousGetHandle()))
        using (var child = new WindowsIdentity(token.DangerousGetHandle()))
            if (!Equals(child.User, parent.User) || Signature(token) != Signature(parent.AccessToken))
                throw new UnauthorizedAccessException("Worker primary token mismatch.");
        if (!IsProcessInJob(process.SafeHandle, job, out bool contained) || !contained)
            throw new UnauthorizedAccessException("SSH child job binding mismatch.");
    }

    internal static string Signature(SafeAccessTokenHandle token)
    {
        IntPtr buffer = Marshal.AllocHGlobal(256);
        try
        {
            int Read(int type)
            {
                int size = type is 8 or 12 or 20 ? sizeof(int) : 256;
                if (!GetTokenInformation(token, type, buffer, size, out _)) throw new Win32Exception();
                return Marshal.ReadInt32(buffer);
            }
            int type = Read(8), session = Read(12), elevated = Read(20);
            Read(10);
            long logon = Marshal.ReadInt64(buffer, 8);
            Read(25);
            IntPtr sid = Marshal.ReadIntPtr(buffer);
            int integrity = Marshal.ReadInt32(sid, 8 + 4 * (Marshal.ReadByte(sid, 1) - 1));
            if (type != 1 || elevated != 0 || integrity > 8192) throw new UnauthorizedAccessException("Ordinary primary token required.");
            return $"{type}:{session}:{logon}:{integrity}";
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose() => job.Dispose();

    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
    { internal long ProcessTime, JobTime; internal uint Flags; internal UIntPtr MinWorkingSet, MaxWorkingSet; internal uint ActiveProcesses; internal UIntPtr Affinity; internal uint Priority, Scheduling; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits
    { internal BasicLimits Basic; internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; internal UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits info, int length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool result);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type, IntPtr buffer, int size, out int needed);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
}
