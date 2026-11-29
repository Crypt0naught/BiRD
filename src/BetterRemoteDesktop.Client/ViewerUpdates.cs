using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop.Client;

internal sealed class ViewerUpdates : IDisposable
{
    private static string Root => Path.Combine(Path.GetDirectoryName(ViewerInstall.InstalledPath)!, "Updates");
    private readonly CancellationTokenSource stop = new();
    private readonly Task<BrdUpdate.Staged?> work;
    private readonly Func<string> relay;
    private readonly string source = Environment.ProcessPath ?? throw new InvalidOperationException("The viewer path is unavailable.");
    private BrdUpdate.Staged? manual;
    private bool restartLaunched;

    internal async Task<bool> PrepareNow(Action<BrdUpdateProgress> progress, CancellationToken ct)
    {
        stop.Cancel();
        progress(new("Checking"));
        manual ??= await work.WaitAsync(ct) ?? await BrdUpdate.Download(relay(), BrdUpdate.Viewer, Root, 0, ct, progress: progress);
        return manual is not null;
    }

    internal void StartManualRestart()
    {
        if (restartLaunched || manual is not { } staged) throw new InvalidOperationException("No verified viewer update is ready.");
        LaunchApply(staged, restart: true);
        restartLaunched = true;
    }

    internal static ViewerUpdates? Start(Func<string> relay) => BrdUpdate.Enabled &&
        string.Equals(Environment.ProcessPath, ViewerInstall.InstalledPath, StringComparison.OrdinalIgnoreCase) ? new ViewerUpdates(relay) : null;

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Only bundled viewers can replace their running executable.")]
    internal static ViewerUpdates? ForManual(Func<string> relay) => string.IsNullOrEmpty(typeof(ViewerUpdates).Assembly.Location)
        ? new(relay, automatic: false) : null;

    private ViewerUpdates(Func<string> relay, bool automatic = true)
    {
        this.relay = relay;
        work = automatic ? Task.Run(Check) : Task.FromResult<BrdUpdate.Staged?>(null);
    }

    private async Task<BrdUpdate.Staged?> Check()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stop.Token);
            while (true)
            {
                try
                {
                    if (Directory.Exists(Root))
                        foreach (var stage in new DirectoryInfo(Root).EnumerateDirectories("Stage-*"))
                            if (stage.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)) BrdUpdate.RemoveStage(Root, stage.FullName);
                    var update = await BrdUpdate.Download(relay(), BrdUpdate.Viewer, Root, 0, stop.Token);
                    if (update is not null) return update;
                }
                catch (Exception ex) when (Expected(ex)) { Trace.WriteLine("BiRD update check: " + ex.Message); }
                await Task.Delay(TimeSpan.FromMinutes(30), stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
    }

    public void Dispose()
    {
        stop.Cancel();
        try
        {
            if (!restartLaunched && (manual ?? work.GetAwaiter().GetResult()) is { } staged) LaunchApply(staged, restart: false);
        }
        catch (Exception ex) when (Expected(ex)) { Trace.WriteLine("BiRD update launch: " + ex.Message); }
        finally { stop.Dispose(); }
    }

    private void LaunchApply(BrdUpdate.Staged staged, bool restart)
    {
        string helper = Path.Combine(staged.Directory, "apply-viewer.exe");
        ViewerInstall.CopyViewer(source, helper);
        try
        {
            using var current = Process.GetCurrentProcess();
            using var launched = BrdUpdate.Start(helper, "--apply-viewer-update", Path.GetFileName(staged.Directory),
                current.Id.ToString(), current.StartTime.ToUniversalTime().Ticks.ToString(), source, restart.ToString());
        }
        catch
        {
            try { File.Delete(helper); }
            catch (Exception ex) when (Expected(ex)) { Trace.WriteLine("BiRD update helper cleanup: " + ex.Message); }
            throw;
        }
    }

    internal static int Apply(string stage, int parentId, long parentStart, string? target = null, bool restart = false)
    {
        try
        {
            var staged = BrdUpdate.Reopen(Root, stage, BrdUpdate.Viewer);
            string installed = target ?? ViewerInstall.InstalledPath;
            if (!Path.IsPathFullyQualified(installed) || !installed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFullPath(installed), installed, StringComparison.OrdinalIgnoreCase)) return 1;
            string helper = Path.Combine(staged.Directory, "apply-viewer.exe");
            if (!string.Equals(Environment.ProcessPath, helper, StringComparison.OrdinalIgnoreCase) || parentId <= 0) return 1;
            Process? parent = null;
            try { parent = Process.GetProcessById(parentId); }
            catch (ArgumentException) { /* The viewer has already exited. */ }
            using (parent)
            {
                if (parent is not null && parent.StartTime.ToUniversalTime().Ticks == parentStart && !parent.WaitForExit(60_000)) return 1;
            }

            if (!InstallVerified(staged, installed, helper)) return 1;
            if (string.Equals(installed, ViewerInstall.InstalledPath, StringComparison.OrdinalIgnoreCase))
            {
                try { ViewerInstall.RepairShortcuts(installed); }
                catch (Exception ex) when (Expected(ex) || ex is System.Runtime.InteropServices.COMException)
                { Trace.WriteLine("BiRD shortcut repair: " + ex.Message); }
                ViewerTrayCleanup.Run();
            }
            if (restart) { using var launched = BrdUpdate.Start(installed); }
            return 0;
        }
        catch (Exception ex) when (Expected(ex)) { Trace.WriteLine("BiRD update install: " + ex.Message); return 1; }
    }

    private static bool InstallVerified(BrdUpdate.Staged staged, string installed, string helper)
    {
        using var updateLock = ViewerInstall.LockInstall(installed);
        using (var current = File.OpenRead(installed))
        using (var copy = File.OpenRead(helper))
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(current), SHA256.HashData(copy))) return false;

        BrdUpdate.VerifyPackage(staged.Package, staged.Release);
        // ReplaceFile requires its source and destination on the same volume.
        string replacement = Path.Combine(Path.GetDirectoryName(installed)!, $".bird-viewer-{Guid.NewGuid():N}.exe");
        string backup = installed + ".previous";
        try
        {
            File.Copy(staged.Package, replacement);
            BrdUpdate.VerifyPackage(replacement, staged.Release);
            using var probe = BrdUpdate.Start(replacement, "--update-probe", staged.Release.Sequence.ToString());
            if (!probe.WaitForExit(15_000)) { probe.Kill(); probe.WaitForExit(5000); return false; }
            if (probe.ExitCode != 0) return false;
            BrdUpdate.VerifyPackage(replacement, staged.Release);
            try { File.Replace(replacement, installed, backup, ignoreMetadataErrors: true); }
            catch (IOException)
            {
                if (!File.Exists(installed) && File.Exists(backup)) File.Move(backup, installed);
                throw;
            }
            return true;
        }
        finally
        {
            try { File.Delete(replacement); }
            catch (Exception ex) when (Expected(ex)) { Trace.WriteLine("BiRD update candidate cleanup: " + ex.Message); }
        }
    }

    internal static bool Expected(Exception ex) => ex is IOException or HttpRequestException or UnauthorizedAccessException or
        InvalidOperationException or Win32Exception or JsonException or CryptographicException or FormatException or OperationCanceledException or ArgumentException;
}
