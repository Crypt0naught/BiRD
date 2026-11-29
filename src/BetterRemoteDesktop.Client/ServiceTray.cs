using System.Diagnostics;

namespace BetterRemoteDesktop.Client;

internal sealed class ServiceTray : ApplicationContext
{
    private readonly ContextMenuStrip menu = new();
    private readonly Control uiInvoker = new();
    private readonly NotifyIcon tray;
    private readonly TrayIconLease lease;
    private readonly TrayActivityDisplay activity;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer clickTimer = new() { Interval = Math.Clamp(SystemInformation.DoubleClickTime, 250, 600) };
    private long lastDoubleClickTicks;
    private readonly uint session;

    internal ServiceTray()
    {
        using var process = Process.GetCurrentProcess();
        session = (uint)process.SessionId;
        _ = uiInvoker.Handle;
        tray = new NotifyIcon { Icon = AppBrand.TrayIcon, Text = AppBrand.Name + " service", ContextMenuStrip = menu };
        lease = new TrayIconLease(tray);
        activity = new TrayActivityDisplay(tray);
        WorkstationResourceRuntime.Shared.EnsureStarted(SessionBinaryElection.RoleServiceTray);
        SessionBinaryElection.RegisterShowResourcesHandler(() =>
        {
            if (!uiInvoker.IsDisposed && uiInvoker.IsHandleCreated)
                uiInvoker.BeginInvoke(ResourcesForm.ShowSingleton);
        });
        menu.Items.Add("Open BetterRemoteDesktop", null, (_, _) => OpenApp());
        menu.Items.Add("Resources…", null, (_, _) => ResourcesForm.ShowOrDelegateToLeader(SessionBinaryElection.RoleServiceTray));
        AppTray.AddPresentationCommands(menu);
        AppBrand.AddOpenAdminCommand(menu);
        AppTray.AddServiceFileSharingCommand(menu);
        AppBrand.AddShortcutCommand(menu);
        clickTimer.Tick += (_, _) => { clickTimer.Stop(); ResourcesForm.ShowOrDelegateToLeader(SessionBinaryElection.RoleServiceTray); };
        tray.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (Environment.TickCount64 - lastDoubleClickTicks < clickTimer.Interval + 150) return;
            clickTimer.Stop();
            clickTimer.Start();
        };
        tray.MouseDoubleClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            lastDoubleClickTicks = Environment.TickCount64;
            clickTimer.Stop();
            OpenApp();
        };
        RefreshTray(ServerAccess.ServiceStatus);
        timer.Tick += (_, _) =>
        {
            var state = ServerAccess.ServiceStatus;
            if (!ServerAccess.IsActiveConsoleSession(session) || state is not (BrdServiceState.Starting or BrdServiceState.Running))
            {
                lease.Update(false);
                ExitThread();
            }
            else RefreshTray(state);
        };
        timer.Start();
    }

    private void RefreshTray(BrdServiceState state)
    {
        bool isLeader = SessionBinaryElection.RefreshLeadership(SessionBinaryElection.RoleServiceTray);
        lease.Update(state == BrdServiceState.Running && (isLeader || !TrayIconLease.HasWindow()));
        // Whichever BiRD binary is newest owns the tray icon and shared resource listeners.
        activity.Update(TrayActivityDisplay.ReadServiceActivity(), lease.IsVisible);
    }

    private static void OpenApp()
    {
        try
        {
            string target = File.Exists(ViewerInstall.InstalledPath) ? ViewerInstall.InstalledPath : Environment.ProcessPath!;
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex) { MessageBox.Show(ex.Message, AppBrand.Name); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            WorkstationResourceRuntime.Shared.ReleaseListeners();
            SessionBinaryElection.Relinquish();
            clickTimer.Dispose(); timer.Dispose(); lease.Dispose(); activity.Dispose(); tray.Dispose(); menu.Dispose(); uiInvoker.Dispose();
        }
        base.Dispose(disposing);
    }
}
