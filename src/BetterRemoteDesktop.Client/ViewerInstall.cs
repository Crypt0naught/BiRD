using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BetterRemoteDesktop.Client;

internal static class ViewerInstall
{
    internal static string InstalledPath
    {
        get
        {
            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localData)) throw new InvalidOperationException("The Windows user profile is unavailable.");
            return Path.Combine(localData, "Programs", "BiRD", "brd-client.exe");
        }
    }

    internal static FileStream LockInstall(string installed) => File.Open(Path.Combine(Path.GetDirectoryName(installed)!, "install.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty assembly location verifies that the viewer is bundled.")]
    internal static int Run(IWin32Window? owner = null, string? nestOrigin = null) =>
        RunAsync(owner, nestOrigin).GetAwaiter().GetResult();

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty assembly location verifies that the viewer is bundled.")]
    internal static async Task<int> RunAsync(IWin32Window? owner = null, string? nestOrigin = null, CancellationToken ct = default)
    {
        try
        {
            if (!string.IsNullOrEmpty(typeof(ViewerInstall).Assembly.Location))
                throw new InvalidOperationException("Run the standalone Windows viewer download to install BiRD.");
            string source = Environment.ProcessPath ?? throw new InvalidOperationException("The viewer executable path is unavailable.");
            string installed = InstalledPath;
            var deployment = NestRelayEntry.ReadDeployment(Path.GetDirectoryName(source)!);
            if (nestOrigin is not null)
            {
                new DownloadBootstrap(nestOrigin, "viewer").Validate();
                var origin = new Uri(nestOrigin);
                var relayAddress = new UriBuilder(origin) { Scheme = origin.Scheme == "https" ? "wss" : "ws",
                    Port = origin.IsDefaultPort ? -1 : origin.Port, Path = "/relay" };
                deployment = NestRelayEntry.FromAddress(origin.Host, relayAddress.Uri.AbsoluteUri);
            }
            string? savedRelay = null;
            try { savedRelay = NestSavedAccount.ReadCurrent(Path.Combine(Identity.DefaultDirectory, "ClientConnections") + ".nest")?.Relay; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException) { }
            string relay = deployment?.Url ?? savedRelay ?? NestProtocol.DefaultRelay;
            string? updateWarning = null;
            try
            {
                await NestUpdateTrust.Bootstrap(relay, ct).ConfigureAwait(false);
                if (NestUpdateTrust.Read(relay) is null) updateWarning = "Sign in to an updated Nest to enable verified updates.";
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or System.Security.Cryptography.CryptographicException or OperationCanceledException)
            { updateWarning = "Update trust could not be set up. Sign in to Nest to retry. " + ex.Message; }
            string version = await Task.Run(() =>
            {
                if (!source.Equals(installed, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
                    using var updateLock = LockInstall(installed);
                    CopyViewer(source, installed);
                    if (deployment is not null)
                        SaveDeployment(Path.GetDirectoryName(installed)!, deployment);
                }
                RepairShortcuts(installed);
                ViewerTrayCleanup.Run();
                return System.Diagnostics.FileVersionInfo.GetVersionInfo(installed).FileVersion ?? "update";
            }, ct).ConfigureAwait(false);
            bool viewerOpen = EventWaitHandle.TryOpenExisting(TrayIconLease.UserSessionName("ActivateViewer"), out var viewerActivation);
            viewerActivation?.Dispose();
            string message = $"BiRD Viewer {version} installed. " +
                (viewerOpen ? "Exit the running Viewer from its tray menu, then open BiRD from the desktop to load this version."
                    : "Open BiRD from the desktop or Start menu.") +
                (updateWarning is null ? "\n\nVerified Nest updates are enabled." : "\n\n" + updateWarning);
            ShowMessage(owner, message, MessageBoxIcon.Information);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or COMException or ArgumentException or
            HttpRequestException or System.Security.Cryptography.CryptographicException or OperationCanceledException)
        {
            ShowMessage(owner, "Could not install the viewer. Close any installed BiRD viewer windows before retrying.\n\n" + ex.Message,
                MessageBoxIcon.Warning);
            return 1;
        }
    }

    private static void ShowMessage(IWin32Window? owner, string message, MessageBoxIcon icon)
    {
        if (owner is Control control)
        {
            if (control.IsDisposed || control.Disposing) return;
            if (control.InvokeRequired)
            {
                try { control.BeginInvoke(() => { if (!control.IsDisposed) MessageBox.Show(control, message, AppBrand.Name, MessageBoxButtons.OK, icon); }); }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                return;
            }
        }
        MessageBox.Show(owner, message, AppBrand.Name, MessageBoxButtons.OK, icon);
    }

    internal static void RepairShortcuts(string installed)
    {
        AppBrand.CreateDesktopShortcut(installed);
        AppBrand.CreateStartMenuShortcut(installed);
    }

    // Bundle upgrades run this as the original Windows user after elevation.
    // Refresh an existing per-user target too, so its taskbar pin remains valid.
    internal static string ReconcileBundle(string bundled) => ReconcileExistingBundle(bundled, InstalledPath);

    internal static string ReconcileExistingBundle(string bundled, string installed)
    {
        if (!File.Exists(installed)) return bundled;
        var source = System.Diagnostics.FileVersionInfo.GetVersionInfo(bundled);
        var target = System.Diagnostics.FileVersionInfo.GetVersionInfo(installed);
        var sourceVersion = new Version(source.FileMajorPart, source.FileMinorPart, source.FileBuildPart, source.FilePrivatePart);
        var targetVersion = new Version(target.FileMajorPart, target.FileMinorPart, target.FileBuildPart, target.FilePrivatePart);
        // An older bundle must not replace a newer standalone Viewer.
        if (sourceVersion < targetVersion) return installed;
        using var updateLock = LockInstall(installed);
        CopyViewer(bundled, installed);
        var deployment = NestRelayEntry.ReadDeployment(Path.GetDirectoryName(bundled)!);
        if (deployment is not null && NestRelayEntry.ReadDeployment(Path.GetDirectoryName(installed)!) is null)
            SaveDeployment(Path.GetDirectoryName(installed)!, deployment);
        return installed;
    }

    internal static void CopyViewer(string source, string installed)
    {
        string staged = installed + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            File.Copy(source, staged);
            if (File.Exists(installed))
            {
                string backup = installed + ".previous";
                try { File.Replace(staged, installed, backup, ignoreMetadataErrors: true); }
                catch (IOException)
                {
                    if (!File.Exists(installed) && File.Exists(backup)) File.Move(backup, installed);
                    throw;
                }
            }
            else File.Move(staged, installed);
        }
        finally { File.Delete(staged); }
    }

    private static void SaveDeployment(string directory, NestRelayEntry relay)
    {
        string path = Path.Combine(directory, NestDeploymentSettings.ClientFileName);
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            File.WriteAllBytes(staged, JsonSerializer.SerializeToUtf8Bytes(new NestDeploymentSettings(relay.Name, relay.Url), Wire.Json));
            File.Move(staged, path, overwrite: true);
        }
        finally { File.Delete(staged); }
    }
}
