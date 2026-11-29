using System.ComponentModel;
using System.Diagnostics;

namespace BetterRemoteDesktop;

public static class AppTray
{
    public static Action Attach(Form form, string? desktopShortcutTarget = null, Func<string>? hostActivity = null, Action? disconnectAllViewers = null)
    {
        form.Icon = AppBrand.WindowIcon;
        bool exiting = false;
        var menu = new ContextMenuStrip();
        var tray = new NotifyIcon { Icon = AppBrand.TrayIcon, Text = AppBrand.ProductName, ContextMenuStrip = menu };
        var window = TrayIconLease.RegisterWindow();
        var lease = new TrayIconLease(tray);
        var activity = new TrayActivityDisplay(tray);
        var retry = new System.Windows.Forms.Timer { Interval = 500 };
        void RefreshTray()
        {
            bool isLeader = SessionBinaryElection.RefreshLeadership(SessionBinaryElection.RoleViewer);
            lease.Update(isLeader);
            string? local = hostActivity?.Invoke();
            activity.Update(string.IsNullOrEmpty(local) ? TrayActivityDisplay.ReadServiceActivity() : local, lease.IsVisible);
        }
        retry.Tick += (_, _) => RefreshTray();
        WorkstationResourceRuntime.Shared.EnsureStarted(SessionBinaryElection.RoleViewer);
        SessionBinaryElection.RegisterShowResourcesHandler(() =>
        {
            if (!form.IsDisposed && form.IsHandleCreated)
                form.BeginInvoke(ResourcesForm.ShowSingleton);
        });
        menu.Items.Add("Show BetterRemoteDesktop", null, (_, _) => ShowWindow(form));
        menu.Items.Add("Resources…", null, (_, _) => ResourcesForm.ShowOrDelegateToLeader(SessionBinaryElection.RoleViewer));
        if (disconnectAllViewers is not null)
            menu.Items.Add("Disconnect all remote viewers", null, (_, _) => disconnectAllViewers());
        AddPresentationCommands(menu);
        AppBrand.AddOpenAdminCommand(menu);
        AddServiceFileSharingCommand(menu);
        if (desktopShortcutTarget is not null) AppBrand.AddShortcutCommand(menu, desktopShortcutTarget);
        void Exit() { exiting = true; form.Close(); }
        menu.Items.Add("Exit", null, (_, _) => Exit());
        var clickTimer = new System.Windows.Forms.Timer { Interval = Math.Clamp(SystemInformation.DoubleClickTime, 250, 600) };
        long lastDoubleClickTicks = 0;
        clickTimer.Tick += (_, _) => { clickTimer.Stop(); ResourcesForm.ShowOrDelegateToLeader(SessionBinaryElection.RoleViewer); };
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
            ShowWindow(form);
        };
        form.Shown += (_, _) => { RefreshTray(); retry.Start(); };
        form.FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) { exiting = true; return; }
            if (exiting) return;
            e.Cancel = true;
            form.Hide();
        };
        form.FormClosed += (_, _) =>
        {
            WorkstationResourceRuntime.Shared.ReleaseListeners();
            SessionBinaryElection.Relinquish();
            clickTimer.Dispose(); retry.Dispose(); activity.Dispose(); lease.Dispose(); window.Dispose(); tray.Dispose(); menu.Dispose();
        };
        return Exit;
    }

    public static void AddServiceFileSharingCommand(ContextMenuStrip menu)
    {
        var item = new ToolStripMenuItem();
        bool changing = false;
        void Refresh()
        {
            var state = ServerAccess.ServiceStatus;
            item.Available = state != BrdServiceState.NotInstalled;
            item.Enabled = !changing;
            item.Text = ServerAccess.ServiceFileSharingStatus switch
            {
                true => "Disable service file sharing",
                false => "Enable service file sharing",
                null => "Toggle service file sharing"
            };
        }

        item.Click += async (_, _) =>
        {
            if (changing) return;
            changing = true;
            item.Enabled = false;
            try
            {
                string command = ServerAccess.ServiceFileSharingStatus switch
                {
                    true => "--service-sharing-off",
                    false => "--service-sharing-on",
                    null => "--service-sharing-toggle"
                };
                using var process = Process.Start(new ProcessStartInfo(WindowsHostService.TrayExecutable, command)
                {
                    UseShellExecute = true,
                    Verb = ServerAccess.IsAdministrator ? "" : "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                }) ?? throw new InvalidOperationException("Could not start the BiRD service settings command.");
                await process.WaitForExitAsync();
                if (process.ExitCode != 0) throw new InvalidOperationException("The installed BiRD service could not change file sharing.");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            { MessageBox.Show(ex.Message, "BetterRemoteDesktop", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally
            {
                changing = false;
                if (!item.IsDisposed) Refresh();
            }
        };
        menu.Opening += (_, _) => Refresh();
        menu.Items.Add(item);
        Refresh();
    }

    public static void AddPresentationCommands(ContextMenuStrip menu)
    {
        var toggleItem = new ToolStripMenuItem("Enable Presentation…");
        var copyItem = new ToolStripMenuItem("Copy Presentation URL") { Available = false };
        var disableItem = new ToolStripMenuItem("Disable Presentation") { Available = false };
        Presentation.PresentationStatusInfo? cachedStatus = null;

        void Refresh()
        {
            bool available = Presentation.PresentationControlClient.TryGetStatus(out var status, timeoutMs: 250);
            cachedStatus = available ? status : null;
            if (!available || status is null)
            {
                toggleItem.Available = false;
                copyItem.Available = false;
                disableItem.Available = false;
                return;
            }
            toggleItem.Available = true;
            if (status.Enabled)
            {
                toggleItem.Text = status.Viewers == 1
                    ? "Presentation (1 browser viewer)…"
                    : status.Viewers > 1
                        ? $"Presentation ({status.Viewers} browser viewers)…"
                        : "Presentation active…";
                copyItem.Available = true;
                copyItem.Text = status.RequirePin ? "Copy Presentation URL & PIN" : "Copy Presentation URL";
                disableItem.Available = true;
            }
            else
            {
                toggleItem.Text = "Enable Presentation…";
                copyItem.Available = false;
                disableItem.Available = false;
            }
        }

        toggleItem.Click += (_, _) =>
        {
            if (!Presentation.PresentationControlClient.TryGetStatus(out var latest, timeoutMs: 500) || latest is null)
            {
                MessageBox.Show("The local BiRD host is not currently running.", "BiRD Presentation", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using var dialog = new Presentation.PresentationDialog(latest);
            dialog.ShowDialog();
            Refresh();
        };

        copyItem.Click += (_, _) =>
        {
            var status = cachedStatus;
            if (Presentation.PresentationControlClient.TryGetStatus(out var latest, timeoutMs: 400) && latest is not null)
                status = latest;
            if (status is not { Enabled: true, Url: { Length: > 0 } url }) return;
            string text = status.RequirePin && !string.IsNullOrEmpty(status.Pin) ? $"{url} (PIN: {status.Pin})" : url;
            try { Clipboard.SetText(text); } catch { }
        };

        disableItem.Click += (_, _) =>
        {
            try { Presentation.PresentationControlClient.Disable(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "BiRD Presentation", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { Refresh(); }
        };

        menu.Opening += (_, _) => Refresh();
        menu.Items.Add(toggleItem);
        menu.Items.Add(copyItem);
        menu.Items.Add(disableItem);
        Refresh();
    }

    public static void ShowWindow(Form form)
    {
        form.Show();
        if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
        form.Activate();
    }
}
