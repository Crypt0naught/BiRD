using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record JobRequest(Guid LeaseId, Guid Id = default, string? Task = null);
internal sealed record JobDefinition(string Name, string Executable, string[] Arguments, string WorkingDirectory, int TimeoutSeconds = 300);

internal sealed class JobRunner(CloudEndpoint nest, JobDefinition[] definitions) : IAsyncDisposable
{
    private const int MaxOutput = 64 * 1024;
    private const int MaxJobs = 64;
    private readonly object gate = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly Dictionary<Guid, Job> jobs = new();
    private Job? active;

    private sealed class Job(JobRequest request, NestReservation lease, string? seedKey)
    {
        internal readonly JobRequest Request = request;
        internal readonly NestReservation Lease = lease;
        internal readonly string? SeedKey = seedKey;
        internal readonly CancellationTokenSource Cancel = new();
        internal readonly StringBuilder Stdout = new();
        internal readonly StringBuilder Stderr = new();
        internal bool Truncated;
        internal string State = "running";
        internal int? ExitCode;
        internal string? Error;
        internal Task? Worker;
        internal object Snapshot() => new { Request.Id, Request.Task, State, ExitCode, Error, Truncated,
            stdout = Stdout.ToString(), stderr = Stderr.ToString() };
    }

    internal static JobRunner Open(string directory, string file)
    {
        var endpoints = CloudTransport.ReadHostEndpoints(directory);
        if (endpoints is not [var nest]) throw new ArgumentException("Install one Nest host enrollment in the job runner state.");
        nest.Validate();
        using var input = File.OpenRead(file);
        if (input.Length is <= 0 or > 64 * 1024) throw new ArgumentException("Invalid job task file size.");
        var definitions = JsonSerializer.Deserialize<JobDefinition[]>(input, Wire.Json);
        if (definitions is not { Length: >= 1 and <= 64 } || definitions.Any(d => d is null ||
            d.Name is not { Length: >= 1 and <= 80 } || d.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            d.Executable is null || !Path.IsPathFullyQualified(d.Executable) || !File.Exists(d.Executable) ||
            !string.Equals(Path.GetExtension(d.Executable), ".exe", StringComparison.OrdinalIgnoreCase) ||
            d.WorkingDirectory is null || !Path.IsPathFullyQualified(d.WorkingDirectory) || !Directory.Exists(d.WorkingDirectory) ||
            d.Arguments is not { Length: <= 128 } || d.Arguments.Any(arg => arg is null || arg.Contains('\0')) ||
            d.TimeoutSeconds is < 1 or > 3600) || definitions.Select(d => d.Name).Distinct(StringComparer.Ordinal).Count() != definitions.Length)
            throw new ArgumentException("Configure unique task names, fixed arguments, absolute executable/workspace paths and a 1–3600 second timeout.");
        return new JobRunner(nest, definitions);
    }

    internal static bool IsJobOperation(string operation) => operation is "job-tasks" or "job-start" or "job-status" or "job-cancel";

    internal async Task<Reply> Handle(Request request, string? seedKey, CancellationToken ct)
    {
        if (request.Op == "status") return new Reply(true, Data: new { hostname = Environment.MachineName,
            machine = nest.HostId, capabilities = new[] { "job-tasks", "job-start", "job-status", "job-cancel" } });
        if (!IsJobOperation(request.Op) || request.Job is not { LeaseId: var id } details || id == Guid.Empty)
            return new Reply(false, "This host accepts job requests with a Nest reservation.");
        NestReservation? lease;
        try { lease = await Verify(id, seedKey, ct); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
        { return new Reply(false, "Could not verify the reservation with Nest."); }
        if (lease is null) return new Reply(false, "The reservation is no longer active for this machine.");
        if (request.Op == "job-tasks") return new Reply(true, Data: definitions.Select(d => d.Name).ToArray());
        if (details.Id == Guid.Empty) return new Reply(false, "A job ID is required.");

        lock (gate)
        {
            if (shutdown.IsCancellationRequested || lease.Expires <= DateTimeOffset.UtcNow)
                return new Reply(false, "The job runner or reservation has ended.");
            foreach (var expired in jobs.Values.Where(j => j != active && j.Lease.Expires <= DateTimeOffset.UtcNow).ToArray())
            {
                jobs.Remove(expired.Request.Id);
                expired.Cancel.Dispose();
            }
            if (jobs.TryGetValue(details.Id, out var existing))
            {
                if (existing.Lease.Id != lease.Id) return new Reply(false, "Job ID is unavailable.");
                if (request.Op == "job-start" && details.Task != existing.Request.Task)
                    return new Reply(false, "That job ID belongs to another task.");
                if (request.Op == "job-cancel" && existing == active) existing.Cancel.Cancel();
                return new Reply(true, Data: existing.Snapshot());
            }
            if (request.Op != "job-start") return new Reply(false, "Job not found for this reservation.");
            if (active is not null) return new Reply(false, "This runner already has an active job.");
            if (jobs.Count >= MaxJobs) return new Reply(false, "The job history limit has been reached for active reservations.");
            if (definitions.FirstOrDefault(d => d.Name == details.Task) is not { } definition)
                return new Reply(false, "This task has not been configured on the job runner.");
            var job = new Job(details, lease, seedKey);
            jobs.Add(details.Id, job);
            active = job;
            job.Worker = Task.Run(() => Run(job, definition));
            return new Reply(true, Data: job.Snapshot());
        }
    }

    private async Task<NestReservation?> Verify(Guid id, string? seedKey, CancellationToken ct)
    {
        try
        {
            var response = await NestCli.Send(nest.Url, new NestCommand("reservation-check", Id: id, HostId: nest.HostId, Code: seedKey), nest.Key, ct);
            return response.Reservation is { } lease && lease.Id == id && lease.HostId == nest.HostId && lease.Expires > DateTimeOffset.UtcNow
                ? lease : null;
        }
        catch (NestRequestFailed ex) when (ex.Status == HttpStatusCode.Forbidden) { return null; }
    }

    private async Task Run(Job job, JobDefinition definition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(definition.TimeoutSeconds));
        using var revoked = new CancellationTokenSource();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, job.Cancel.Token, deadline.Token, revoked.Token);
        Task watch = WatchReservation();
        var start = new ProcessStartInfo(definition.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, WorkingDirectory = definition.WorkingDirectory
        };
        foreach (var argument in definition.Arguments) start.ArgumentList.Add(argument);
        string state = "failed";
        string? error = null;
        int? exitCode = null;
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the configured task.");
            process.StandardInput.Close();
            var stdout = Drain(process.StandardOutput, job.Stdout, job, stop.Token);
            var stderr = Drain(process.StandardError, job.Stderr, job, stop.Token);
            try
            {
                await process.WaitForExitAsync(stop.Token);
                await Task.WhenAll(stdout, stderr);
                exitCode = process.ExitCode;
                state = exitCode == 0 ? "succeeded" : "failed";
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    finally { await process.WaitForExitAsync(); }
                }
                try { await Task.WhenAll(stdout, stderr); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { state = revoked.IsCancellationRequested ? "reservation-ended" : deadline.IsCancellationRequested ? "timed-out" : "canceled"; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        { error = "The configured task could not be run or its output could not be collected."; }
        finally
        {
            await stop.CancelAsync();
            await watch;
            lock (gate)
            {
                job.State = state;
                job.Error = error;
                job.ExitCode = exitCode;
                active = null;
            }
        }

        async Task WatchReservation()
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var remaining = job.Lease.Expires - DateTimeOffset.UtcNow;
                    if (remaining <= TimeSpan.Zero) { revoked.Cancel(); return; }
                    await Task.Delay(remaining < TimeSpan.FromSeconds(3) ? remaining : TimeSpan.FromSeconds(3), stop.Token);
                    using var check = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    remaining = job.Lease.Expires - DateTimeOffset.UtcNow;
                    if (remaining <= TimeSpan.Zero) { revoked.Cancel(); return; }
                    check.CancelAfter(remaining);
                    if (await Verify(job.Lease.Id, job.SeedKey, check.Token) is null ||
                        (job.SeedKey is { } key && !await Host.SeedAccepted(nest, key, check.Token, tolerateUnavailable: true)))
                    { revoked.Cancel(); return; }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                // A temporary Nest outage does not extend the original lease or interrupt a job already running.
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException) { }
            }
        }
    }

    private async Task Drain(StreamReader reader, StringBuilder output, Job job, CancellationToken ct)
    {
        var buffer = new char[2048];
        while (await reader.ReadAsync(buffer.AsMemory(), ct) is var read && read != 0)
        {
            lock (gate)
            {
                int append = Math.Min(read, MaxOutput - output.Length);
                output.Append(buffer, 0, append);
                job.Truncated |= append != read;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync();
        Task? worker;
        lock (gate) worker = active?.Worker;
        if (worker is not null) await worker;
        foreach (var job in jobs.Values) job.Cancel.Dispose();
        shutdown.Dispose();
    }
}
