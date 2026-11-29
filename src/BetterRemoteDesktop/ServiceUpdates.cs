using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed class ServiceUpdates(CancellationToken stop) : IDisposable
{
    private static string Root => Path.Combine(WindowsHostService.Root, "Updates");
    private long nextCheck = Environment.TickCount64 + 60_000;
    private Task<BrdUpdate.Staged?>? check;
    private BrdUpdate.Staged? staged;
    private Process? applying;
    private bool manual;
    private static string ProgressPath => Path.Combine(Root, "progress.json");
    internal static void MarkRequested() => Report(new("Checking"));

    internal static BrdUpdateProgress? ReadProgress()
    {
        try
        {
            if (!File.Exists(ProgressPath) || new FileInfo(ProgressPath).Length > 16384) return null;
            var value = JsonSerializer.Deserialize<BrdUpdateProgress>(File.ReadAllText(ProgressPath), Wire.Json);
            return value is { Stage: "Installing", Sequence: > 0 } && value.Sequence <= BrdUpdate.Sequence
                ? value with { Stage = "Complete" } : value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void Report(BrdUpdateProgress value)
    {
        try
        {
            Directory.CreateDirectory(Root);
            string pending = ProgressPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(pending, JsonSerializer.Serialize(value, Wire.Json));
            File.Move(pending, ProgressPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { WindowsHostService.Log("Could not report update progress: " + ex.Message); }
    }

    internal bool Tick(ConsoleWorker.WorkerProcess? worker, ConsoleWorker.UpdateEvents? events)
    {
        if (!BrdUpdate.Enabled) return false;
        if (events?.Manual.WaitOne(0) == true)
        {
            events.Manual.Reset();
            manual = true;
            nextCheck = 0;
            if (check is null && staged is null) Report(new("Checking"));
        }
        if (applying is not null)
        {
            if (!applying.HasExited) return true;
            int exitCode = applying.ExitCode;
            string? detail = ReadLastUpdaterError();
            WindowsHostService.Log($"BiRD updater exited before restarting the service ({exitCode}){(detail is not null ? ": " + detail : ".")}");
            applying.Dispose();
            applying = null;
            manual = false;
            Report(new("Failed", Error: detail ?? $"The update exited ({exitCode}) before restarting the service. Check the host service log."));
            events?.Request.Reset();
            events?.Ready.Reset();
        }
        if (check is { IsCompleted: true })
        {
            try { staged = check.GetAwaiter().GetResult(); }
            catch (Exception ex) when (Expected(ex))
            {
                // A rejected update must not terminate the installed host.
                staged = null;
                WindowsHostService.Log("BiRD service update check: " + ex.Message);
                Report(new("Failed", Error: ex.Message));
            }
            finally { check = null; }
            if (staged is null) manual = false;
        }
        if (staged is null)
        {
            if (check is null && Environment.TickCount64 >= nextCheck)
            {
                bool isManual = manual;
                nextCheck = Environment.TickCount64 + (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
                check = Task.Run(() => Prepare(isManual));
            }
            return false;
        }
        if (worker is { HasExited: false } && !manual)
        {
            events!.Request.Set();
            if (!events.Ready.WaitOne(0)) return false;
        }

        try
        {
            RequirePrivateDirectory(new DirectoryInfo(Root));
            var verified = BrdUpdate.Reopen(Root, Path.GetFileName(staged.Directory), BrdUpdate.Service);
            string payloadDir = Path.Combine(verified.Directory, "Payload");
            string updaterExe = Path.Combine(payloadDir, "Host", "brd.exe");
            Report(new("Installing", verified.Release.Length, verified.Release.Length, verified.Release.Sequence));
            applying = BrdUpdate.Start(updaterExe, "service-apply-update", "--stage", payloadDir,
                "--sequence", verified.Release.Sequence.ToString(CultureInfo.InvariantCulture),
                "--supervisor", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            WindowsHostService.Log($"Applying signed BiRD service release {verified.Release.Sequence} via native updater.");
            return true;
        }
        catch (Exception ex) when (Expected(ex))
        {
            WindowsHostService.Log("Could not start BiRD service update: " + ex.Message);
            Report(new("Failed", Error: "Could not start the verified host update."));
            events?.Request.Reset();
            events?.Ready.Reset();
            BrdUpdate.RemoveStage(Root, staged.Directory);
            return false;
        }
        finally { staged = null; manual = false; }
    }

    private static string? ReadLastUpdaterError()
    {
        try
        {
            string path = Path.Combine(Root, "last-update-error.txt");
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return null;
            string text = File.ReadAllText(path).Trim();
            return text.Length > 0 ? text : null;
        }
        catch { return null; }
    }

    private async Task<BrdUpdate.Staged?> Prepare(bool isManual)
    {
        string? lastError = null;
        try
        {
            EnsureAndRequirePrivateDirectory(new DirectoryInfo(WindowsHostService.Root));
            EnsureAndRequirePrivateDirectory(Directory.CreateDirectory(Root));
            if (Directory.Exists(Root))
                foreach (var stage in new DirectoryInfo(Root).EnumerateDirectories("Stage-*"))
                    if (stage.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)) BrdUpdate.RemoveStage(Root, stage.FullName);
            string failedFile = Path.Combine(Root, "failed.txt");
            if (isManual && File.Exists(failedFile))
            {
                try { File.Delete(failedFile); } catch { }
            }
            long failed = !isManual && File.Exists(failedFile) && long.TryParse(File.ReadAllText(failedFile), out long value) ? value : 0;
            var endpoints = CloudTransport.ReadHostEndpoints(WindowsHostService.StateDirectory);
            if (endpoints.Length == 0)
                lastError = "This host is not enrolled in a Nest server.";
            foreach (var enrollment in endpoints)
            {
                BrdUpdate.Staged? package = null;
                try
                {
                    package = await BrdUpdate.Download(enrollment.Url, BrdUpdate.Service, Root, failed, stop, enrollment, Report);
                    if (package is null) continue;
                    using (var archive = ZipFile.OpenRead(package.Package))
                        if (archive.Entries.Count > 2048 || archive.Entries.Sum(entry => entry.Length) > 512L * 1024 * 1024)
                            throw new InvalidDataException("The service package exceeds the extraction limit.");
                    ZipFile.ExtractToDirectory(package.Package, Path.Combine(package.Directory, "Payload"));
                    if (!File.Exists(Path.Combine(package.Directory, "Payload", "Host", "brd.exe")))
                        throw new InvalidDataException("The signed package does not contain the native host updater.");
                    WindowsHostService.Log($"Staged signed BiRD service release {package.Release.Sequence}. Waiting for idle.");
                    Report(new("Ready", package.Release.Length, package.Release.Length, package.Release.Sequence));
                    return package;
                }
                catch (Exception ex) when (Expected(ex))
                {
                    if (package is not null) BrdUpdate.RemoveStage(Root, package.Directory);
                    lastError = ex.Message;
                    if (!stop.IsCancellationRequested) WindowsHostService.Log("BiRD service update check: " + ex.Message);
                }
            }
        }
        catch (Exception ex) when (Expected(ex))
        {
            lastError = ex.Message;
            if (!stop.IsCancellationRequested) WindowsHostService.Log("BiRD service update check: " + ex.Message);
        }
        if (lastError is not null)
            Report(new("Failed", Error: lastError));
        else if (isManual)
            Report(new("Current", Sequence: BrdUpdate.Sequence));
        return null;
    }

    public void Dispose() => applying?.Dispose();

    internal static void EnsureAndRequirePrivateDirectory(DirectoryInfo directory)
    {
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException($"The service update directory '{directory.FullName}' is a link.");
        try
        {
            RequirePrivateDirectory(directory);
            return;
        }
        catch (UnauthorizedAccessException)
        {
            // Self-heal stray non-SYSTEM/non-Administrators ACEs or user-SID ownership (e.g. from older manual fixes)
            // after confirming the directory itself is not a reparse point.
            var hardened = new DirectorySecurity();
            hardened.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            hardened.SetOwner(admins);
            hardened.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            hardened.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(hardened);
            WindowsHostService.Log($"Repaired private ACL on '{directory.FullName}'.");
            RequirePrivateDirectory(directory);
        }
    }

    private static void RequirePrivateDirectory(DirectoryInfo directory)
    {
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("The service update directory is a link.");
        var acl = directory.GetAccessControl();
        static bool Trusted(IdentityReference? identity) => identity is SecurityIdentifier sid &&
            (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        var owner = acl.GetOwner(typeof(SecurityIdentifier));
        if (!Trusted(owner))
            throw new UnauthorizedAccessException($"The service update directory '{directory.FullName}' has untrusted owner '{owner}'.");
        var offending = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .FirstOrDefault(rule => rule.AccessControlType == AccessControlType.Allow && !Trusted(rule.IdentityReference));
        if (offending is not null)
            throw new UnauthorizedAccessException($"The service update directory '{directory.FullName}' allows untrusted identity '{offending.IdentityReference}'.");
    }

    private static bool Expected(Exception ex) => ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException or InvalidOperationException or
        Win32Exception or JsonException or CryptographicException or FormatException or OperationCanceledException or ArgumentException;
}
