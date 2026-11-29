using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed record NestBackupSettings(bool Enabled = false, string Folder = "", int Hour = 2, int Minute = 0, int Keep = 14,
    bool HasPassphrase = false, DateTimeOffset? NextRun = null, DateTimeOffset? LastAttempt = null,
    DateTimeOffset? LastSuccess = null, string? LastFile = null, string? LastError = null, bool Running = false, string? TimeZone = null);
internal sealed record NestBackupSettingsCommand(string Op, bool Enabled = false, string? Folder = null, int Hour = 2, int Minute = 0, int Keep = 14, string? Passphrase = null);

internal sealed class NestBackupSchedule : IDisposable
{
    private sealed record Saved(NestBackupSettings Settings, string? Phrase, Guid Instance);
    private readonly string path;
    private readonly Func<string, CancellationToken, Task<byte[]>> export;
    private readonly Func<DateTimeOffset> clock;
    private readonly TimeZoneInfo zone;
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private Saved saved;
    private Task running = Task.CompletedTask, loop = Task.CompletedTask;
    private bool started;

    internal NestBackupSchedule(string state, Func<string, CancellationToken, Task<byte[]>> export,
        Func<DateTimeOffset>? clock = null, TimeZoneInfo? zone = null)
    {
        path = Path.Combine(Path.GetFullPath(state), "backup-settings.bin"); this.export = export;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow); this.zone = zone ?? TimeZoneInfo.Local;
        try { saved = PrivateNestFile.Read<Saved>(path, 16384) ?? new(new(), null, Guid.NewGuid()); }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException)
        { saved = new(new(LastError: "Backup settings could not be read. Reconfigure them in Nest."), null, Guid.NewGuid()); }
    }

    internal NestBackupSettings Status()
    {
        lock (gate) return saved.Settings with { HasPassphrase = saved.Phrase is not null, Running = !running.IsCompleted, TimeZone = zone.Id };
    }

    internal NestBackupSettings Save(NestBackupSettingsCommand c)
    {
        lock (gate)
        {
            if (!running.IsCompleted) throw new InvalidOperationException("Wait for the current backup before changing settings.");
            if (c.Hour is < 0 or > 23 || c.Minute is < 0 or > 59 || c.Keep is < 1 or > 365) throw new ArgumentException("Choose a valid local time and retain 1–365 backups.");
            string folder = string.IsNullOrWhiteSpace(c.Folder) ? "" : ValidateFolder(c.Folder);
            string? phrase = string.IsNullOrEmpty(c.Passphrase) ? saved.Phrase : c.Passphrase;
            if (phrase is not null && phrase.Length is < 12 or > 128) throw new ArgumentException("Use a backup passphrase of 12–128 characters.");
            if (c.Enabled && (folder.Length == 0 || phrase is null)) throw new ArgumentException("Choose a local folder and encryption passphrase before enabling backups.");
            var settings = saved.Settings with { Enabled = c.Enabled, Folder = folder, Hour = c.Hour, Minute = c.Minute, Keep = c.Keep,
                NextRun = c.Enabled ? NextRun(clock(), c.Hour, c.Minute, zone) : null, LastError = null };
            var next = new Saved(settings, phrase, saved.Instance);
            PrivateNestFile.Write(path, next, 16384); saved = next;
            return Status();
        }
    }

    internal Task RunNow()
    {
        lock (gate)
        {
            if (!running.IsCompleted) throw new InvalidOperationException("A Nest backup is already running.");
            if (saved.Phrase is null || saved.Settings.Folder.Length == 0) throw new ArgumentException("Set the backup folder and encryption passphrase first.");
            var capture = saved;
            running = Task.Run(() => WriteBackup(capture, stop.Token));
            return running;
        }
    }

    internal async Task Tick()
    {
        Task? due = null;
        lock (gate)
            if (saved.Settings.Enabled && saved.Settings.NextRun <= clock() && running.IsCompleted)
                due = RunNow();
        if (due is not null) await due;
    }

    internal void Start()
    {
        lock (gate)
        {
            if (started) return; started = true;
            loop = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
                try { do { await Tick(); } while (await timer.WaitForNextTickAsync(stop.Token)); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            });
        }
    }

    private async Task WriteBackup(Saved capture, CancellationToken ct)
    {
        string? staged = null;
        try
        {
            var at = clock();
            Update(capture.Settings with { LastAttempt = at, LastError = null });
            string folder = ValidateFolder(capture.Settings.Folder);
            bool existed = Directory.Exists(folder);
            Directory.CreateDirectory(folder);
            if (!existed && new DriveInfo(Path.GetPathRoot(folder)!).DriveType == DriveType.Fixed)
            {
                try { Identity.ProtectDirectory(folder, machine: true); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException) { }
            }
            byte[] bytes = await export(capture.Phrase!, ct);
            // Re-validate reparse points after the slow export window to prevent junction TOCTOU.
            folder = ValidateFolder(capture.Settings.Folder);
            string prefix = "BiRD-Nest-" + capture.Instance.ToString("N") + "-";
            string final = Path.Combine(folder, prefix + at.UtcDateTime.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".birdbackup");
            staged = final + ".partial";
            await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { await output.WriteAsync(bytes, ct); output.Flush(true); }
            ct.ThrowIfCancellationRequested(); File.Move(staged, final); staged = null;
            // Rotate only this installation's generated files, and only after a
            // successful atomic save. Never delete another Nest's or manual backups.
            var completed = capture.Settings with { LastAttempt = at, LastSuccess = clock(), LastFile = final, LastError = null,
                NextRun = capture.Settings.Enabled ? NextRun(clock(), capture.Settings.Hour, capture.Settings.Minute, zone) : null };
            try
            {
                foreach (var old in Directory.EnumerateFiles(folder, prefix + "*.birdbackup").Select(f => new FileInfo(f))
                    .Where(f => f.FullName != final && !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal).Skip(capture.Settings.Keep - 1)) old.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { completed = completed with { LastError = "Backup saved, but older backups could not be removed. Check the destination folder." }; }
            Update(completed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException or OperationCanceledException)
        {
            Update(capture.Settings with { LastAttempt = clock(), LastError = ex is OperationCanceledException ? "Backup interrupted; the next start will retry." : "Backup failed: " + ex.Message,
                NextRun = capture.Settings.Enabled ? clock().AddMinutes(15) : null });
        }
        finally { if (staged is not null) try { File.Delete(staged); } catch (IOException) { } }
    }

    private void Update(NestBackupSettings settings)
    {
        lock (gate)
        {
            saved = saved with { Settings = settings };
            try { PrivateNestFile.Write(path, saved, 16384); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            { saved = saved with { Settings = settings with { LastError = "Could not persist backup status. Check Nest state storage." } }; }
        }
    }

    internal static string ValidateFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal)) throw new ArgumentException("Select an absolute local folder; network shares are not supported yet.");
        string full = Path.GetFullPath(folder);
        if (new DriveInfo(Path.GetPathRoot(full)!).DriveType is not (DriveType.Fixed or DriveType.Removable)) throw new ArgumentException("Select a local fixed or removable drive.");
        for (var directory = new DirectoryInfo(full); directory is not null; directory = directory.Parent)
            if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new ArgumentException("Choose a folder without symbolic links or junctions.");
        return full;
    }

    internal static DateTimeOffset NextRun(DateTimeOffset now, int hour, int minute, TimeZoneInfo zone)
    {
        DateTime local = TimeZoneInfo.ConvertTime(now, zone).Date.AddHours(hour).AddMinutes(minute);
        for (int day = 0; day < 3; day++)
        {
            var candidate = DateTime.SpecifyKind(local.AddDays(day), DateTimeKind.Unspecified);
            while (zone.IsInvalidTime(candidate)) candidate = candidate.AddMinutes(1);
            var utc = zone.IsAmbiguousTime(candidate) ? new DateTimeOffset(candidate, zone.GetAmbiguousTimeOffsets(candidate).Max()).ToUniversalTime()
                : new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(candidate, zone));
            if (utc > now) return utc;
        }
        throw new InvalidOperationException("Could not calculate the next local backup time.");
    }

    internal async Task Handle(HttpContext context, bool runNow)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            if (runNow) { _ = RunNow(); context.Response.StatusCode = 202; }
            else
            {
                var command = await context.Request.ReadFromJsonAsync<NestBackupSettingsCommand>(Wire.Json, context.RequestAborted);
                if (command?.Op == "save") Save(command);
                else if (command?.Op != "status") throw new ArgumentException("Unknown backup settings operation.");
            }
            await context.Response.WriteAsJsonAsync(Status(), Wire.Json, context.RequestAborted);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        {
            context.Response.StatusCode = ex is InvalidOperationException ? 409 : 400;
            await context.Response.WriteAsJsonAsync(new NestReply(Error: ex.Message), Wire.Json, context.RequestAborted);
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        Task pending; lock (gate) pending = Task.WhenAll(loop, running);
        try { pending.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        stop.Dispose();
    }
}
