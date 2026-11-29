namespace BetterRemoteDesktop.Client;

internal static class ClientProgram
{
    [STAThread]
    private static void Main(string[] args)
    {
#if INCLUDE_SELF_TESTS
        if (args is ["--human-reply-selftest"])
        {
            try { NestLibrary.TestHumanReplyErrors().GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            return;
        }
        if (args is ["--compact-connections-selftest", var compactOutput])
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, failure) => { Console.Error.WriteLine(failure.Exception); Environment.Exit(1); };
            try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); Application.EnableVisualStyles(); ConnectionListSelfTest.Run(compactOutput); }
            catch (Exception failure) { Console.Error.WriteLine(failure); Environment.ExitCode = 1; }
            return;
        }
#endif
        if (args is ["--update-probe", var sequence]) { Environment.ExitCode = BrdUpdate.Probe(sequence) ? 0 : 1; return; }
        if (args is ["--prune-tray-history"]) { ViewerTrayCleanup.Run(); return; }
#if INCLUDE_SELF_TESTS
        if (args is ["--viewer-upgrade-selftest"])
        {
            try { ViewerUpgradeSelfTest.Run(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            return;
        }
#endif
        if (args is ["--repair-bundle-viewer"])
        {
            if (Environment.ProcessPath is not { } path || !ViewerTrayCleanup.IsBundleViewer(path)) { Environment.ExitCode = 1; return; }
            try
            {
                ViewerInstall.RepairShortcuts(ViewerInstall.ReconcileBundle(path));
                ViewerTrayCleanup.Run();
            }
            catch (Exception ex) when (ViewerUpdates.Expected(ex) || ex is System.Runtime.InteropServices.COMException)
            { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
            return;
        }
#if INCLUDE_SELF_TESTS
        if (args is ["--tray-cleanup-selftest"])
        {
            try { ViewerTrayCleanupSelfTest.Run(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            return;
        }
        if (args is ["--viewer-metadata-selftest", var metadataOutput])
        { Environment.ExitCode = Program.Main(["viewermetadataselftest", "--out", metadataOutput]); return; }
        if (args is ["--session-http-test", var sessionRelay, var sessionFixture])
        {
            try { NestLibrary.TestSessionHttp(sessionRelay, sessionFixture).GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            return;
        }
        if (args is ["--collaboration-http-test", var relay, var alice, var bob, var sender, var recipient, var fixture])
        {
            try { NestCollaborationClientTest.Run(relay, alice, bob, Guid.Parse(sender), Guid.Parse(recipient), fixture).GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            return;
        }
#endif
        if (args.Length is 4 or 6 && args[0] == "--apply-viewer-update")
        {
            Environment.ExitCode = int.TryParse(args[2], out int parentId) && long.TryParse(args[3], out long parentStart)
                ? ViewerUpdates.Apply(args[1], parentId, parentStart, args.Length == 6 ? args[4] : null,
                    args.Length == 6 && bool.TryParse(args[5], out bool restart) && restart) : 1;
            if (Environment.ExitCode != 0 && args.Length == 6 && args[5] == bool.TrueString)
                MessageBox.Show("BiRD could not apply the update. Your previous viewer is preserved. Reopen it and try again.",
                    "BiRD update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (args is ["--service-audio", var process, var pipe])
        {
            Environment.ExitCode = int.TryParse(process, out int parent) ? ServiceAudioRoute.Run(parent, pipe) : 1;
            return;
        }
        if (args is ["--service-sharing-on"] or ["--service-sharing-off"] or ["--service-sharing-toggle"])
        {
            Environment.ExitCode = Program.Main(args);
            return;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.SetCompatibleTextRenderingDefault(false);
        // Pre-load FileVersionInfo from the single-file bundle before any background update can swap the exe on disk.
        _ = typeof(System.Diagnostics.FileVersionInfo);
        AppAppearance.EnableClientTheme();
        Application.EnableVisualStyles();
        try
        {
            if (Environment.ProcessPath is { } executable && DownloadBootstrap.Read(executable) is { } bootstrap)
            {
                if (args is ["--verify-download-launcher"])
                { Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(bootstrap, Wire.Json)); return; }
                using var downloader = new PackageDownloadWindow(bootstrap); Application.Run(downloader); return;
            }
            if (args is ["--verify-download-launcher"]) { Environment.ExitCode = 1; return; }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { MessageBox.Show("Could not read the Nest download configuration. " + ex.Message, "BiRD download"); return; }
#if INCLUDE_SELF_TESTS
        if (args is ["--admin-routing-selftest"]) { ConnectionPicker.TestAdminRouting().GetAwaiter().GetResult(); return; }
        if (args is ["--single-connection-selftest"]) { ConnectionPicker.TestSingleConnection(); return; }
        if (args is ["--workspace-feed-selftest", var feedOutput]) { ConnectionPicker.TestWorkspaceFeeds(feedOutput); return; }
        if (args is ["--route-tab-selftest", var routeOutput]) { ConnectionPicker.TestRouteTab(routeOutput); return; }
        if (args is ["--presence-preview", var output]) { ConnectionPicker.RenderPresencePreview(output); return; }
        if (args is ["--admin-preview", var adminOutput]) { ConnectionPicker.RenderAdminPreview(adminOutput); return; }
        if (args is ["--toolbar-preview", var toolbarOutput]) { ConnectionPicker.RenderToolbarPreview(toolbarOutput); return; }
        if (args is ["--about-preview", var aboutOutput]) { ConnectionPicker.RenderAboutPreview(aboutOutput); return; }
        if (args is ["--nest-agents-preview", var agentsOutput]) { NestAgentDirectory.RenderPreview(agentsOutput); return; }
#endif
        if (args is ["--install"])
        {
            Environment.ExitCode = ViewerInstall.Run();
            return;
        }
        if (args is ["--install", "--nest-origin", var origin])
        {
            Environment.ExitCode = ViewerInstall.Run(nestOrigin: origin);
            return;
        }
        if (args is ["--service-tray"])
        {
            using var tray = new ServiceTray();
            Application.Run(tray);
            return;
        }
        if (args.Length >= 1 && args[0] == "--resources-panel")
        {
            Environment.ExitCode = Program.Main(args);
            return;
        }
        bool openServer = args is ["--server-admin"] && ServerAccess.IsAdministrator;
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset,
            TrayIconLease.UserSessionName(openServer ? "ActivateAdmin" : "ActivateViewer"), out bool first);
        if (!first)
        {
            activate.Set();
            return;
        }
        if (ViewerTrayCleanup.IsInstalledViewer(Environment.ProcessPath)) ViewerTrayCleanup.Run();
        using var form = CreateWindow(openServer);
        using var activationTimer = new System.Windows.Forms.Timer { Interval = 200 };
        activationTimer.Tick += (_, _) =>
        {
            if (!activate.WaitOne(0)) return;
            AppTray.ShowWindow(form);
            if (openServer) form.ShowWindowsServiceSettings();
        };
        activationTimer.Start();
        using var updates = ViewerUpdates.Start(() => form.UpdateRelay) ?? ViewerUpdates.ForManual(() => form.UpdateRelay);
        form.ManualUpdates = updates;
        Application.Run(form);
    }

    private static ConnectionPicker CreateWindow(bool openServer) =>
        new(
            new ConnectionLibrary(Path.Combine(Identity.DefaultDirectory, "ClientConnections")),
            openServer: openServer);
}
