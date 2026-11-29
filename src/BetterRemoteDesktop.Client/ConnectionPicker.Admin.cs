namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    private readonly ToolStripMenuItem birdsEye = new("Bird's Eye") { Available = false,
        ToolTipText = "Show or hide the Nest machine sidebar" };
    private NestLogin? feedAccount;
    private Action? resetFeedAccount;
    private WorkspaceFeedTabs feeds = null!;
    private BirdsEyeWorkspace adminWorkspace = null!;
    private SplitContainer adminSplit => adminWorkspace.Split;
    private Panel adminChatArea => adminWorkspace.ChatArea;
    private bool adminChatShowing => adminWorkspace?.ChatShowing == true;
    private readonly Dictionary<string, long> openingAdminHosts = new(StringComparer.Ordinal);
    private long desktopRequest;

    private void AddAdminWorkspace()
    {
        Func<CancellationToken, Task<NestMessageFeedEntry[]>>? readMessages = null;
        resetFeedAccount = () => readMessages = null;
        feeds = new WorkspaceFeedTabs(workspace, ct => (readMessages ??= nest.MessageFeedForCurrentAccount())(ct), nest.ReadActivityFeed,
            sendReply: nest.ReplyToMessage, lookupReply: nest.LookupReplyReceipt,
            replyIdentity: () => nest.Login is { MustChange: false, Role: "User" or "Admin" } human ? human.Username : "Human Nest sign-in required");
        feeds.Changed += (_, _) => UpdateWorkspaceChrome();
        adminWorkspace = new BirdsEyeWorkspace(workspaceArea,
            async ct =>
            {
                var reply = await nest.AdminRequest(new("admin-machines"), ct);
                return reply.Inventory ?? [];
            },
            host => OpenAdminDesktop(host, nest.AdminRequest, nest.Relay),
            (host, ct) => AdminAgentPanel.Open(host.Id, host.Name, nest.AdminRequest, async token =>
                (await nest.AdminRequest(new("admin-machines"), token)).Inventory?.FirstOrDefault(m => m.Id == host.Id)?.Controller, ct,
                thread => { using var dialog = new NestAgentDirectory(nest, targetThread: thread); dialog.ShowDialog(this); }), ConfigureAdminRouting,
            async host =>
            {
                await OpenAdminDesktop(host, nest.AdminRequest, nest.Relay);
                var viewer = sessions.Values.Where(page => !page.IsDisposed).SelectMany(page => page.Controls.OfType<Viewer>())
                    .FirstOrDefault(viewer => viewer.ShowsNestHost(nest.Relay, host.Id));
                if (viewer is not null && !closing && !IsDisposed) HostUpdateDialog.Show(this, viewer);
            }, RestartAdminHost);
        adminWorkspace.DesktopSelected = () => ActiveViewer is not null;
        adminWorkspace.Machines.BirdBoxRequested += (_, _) => { SetAdminChatVisible(false); feeds.Open(WorkspaceFeedTabs.BirdBox); };
        adminWorkspace.Machines.CodexActivityRequested += (_, _) => { SetAdminChatVisible(false); feeds.Open(WorkspaceFeedTabs.CodexActivity); };
        FormClosed += (_, _) => feeds.Dispose();
        adminWorkspace.SetMachineListAvailable(false);
        adminWorkspace.SidebarVisibilityChanged += (_, _) => { birdsEye.Checked = !adminSplit.Panel1Collapsed; LayoutWorkspace(); };
        adminWorkspace.ChatVisibilityChanged += (_, _) =>
        {
            bool changing = changingWorkspacePage; changingWorkspacePage = true;
            try
            {
                if (!adminChatShowing) ActiveViewer?.SetWorkspaceFullScreen(fullScreenWindow.Active);
                AcceptButton = !adminChatShowing && workspace.SelectedTab == connections ? connect : null;
            }
            finally { changingWorkspacePage = changing; }
            UpdateWorkspaceChrome();
        };
        Controls.Add(adminWorkspace);
        birdsEye.Click += (_, _) =>
        {
            if (!birdsEye.Available) return;
            adminWorkspace.ShowMachines(adminSplit.Panel1Collapsed);
            birdsEye.Checked = !adminSplit.Panel1Collapsed; LayoutWorkspace();
        };
    }

    private async Task OpenAdminDesktop(NestAdminMachine host,
        Func<NestCommand, CancellationToken, Task<NestReply>> request, string? relay)
    {
        if (closing || removing || IsDisposed) return;
        long intent = ++desktopRequest;
        var existing = sessions.Values.FirstOrDefault(page => !page.IsDisposed &&
            page.Controls.OfType<Viewer>().Any(viewer => viewer.ShowsNestHost(relay, host.Id)));
        if (existing is not null) { FocusSession(existing); return; }
        string key = relay + "\n" + host.Id;
        if (openingAdminHosts.ContainsKey(key)) { openingAdminHosts[key] = intent; return; }
        openingAdminHosts.Add(key, intent);
        try
        {
            var reply = await request(new("admin-connect", HostId: host.Id), lifetime.Token);
            if (reply.Profiles is not [var profile] || !NestProtocol.ValidProfile(profile))
                throw new IOException("Nest did not return a connection.");
            if (!IsDisposed && !closing && openingAdminHosts[key] == desktopRequest)
            {
                SetAdminChatVisible(false);
                OpenSession(new SavedConnection(profile.Id, profile.Name, profile.Endpoint)
                    { Managed = true, NestVersion = profile.Version });
            }
        }
        finally { openingAdminHosts.Remove(key); }
    }

    private Task OpenAdminCodex(NestAdminMachine host) => adminWorkspace.OpenChat(host);

    private async Task ConfigureAdminRouting(NestAdminMachine host)
    {
        bool changed = await UpdateAdminRouting(host.Id, nest.AdminRequest,
            settings => ConnectionRoutingDialog.Edit(this, settings.Name, settings.Host, settings.Port, settings.Route), lifetime.Token);
        if (changed && !IsDisposed && !closing) { RefreshList(); status.Text = "Routing changes apply when you close and reopen the desktop."; }
    }

    private async Task RestartAdminHost(NestAdminMachine host)
    {
        if (closing || removing || IsDisposed) return;
        if (MessageBox.Show(this,
                $"Restart the BiRD Host service on {host.Name}?\n\nConnected viewers will briefly disconnect and reconnect automatically.",
                "Restart Host", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        status.Text = $"Restarting BiRD Host on {host.Name}…";
        try
        {
            var reply = await nest.AdminRequest(new("admin-connect", HostId: host.Id), lifetime.Token);
            if (reply.Profiles is not [var profile] || !NestProtocol.ValidProfile(profile))
                throw new IOException("Nest did not return a connection.");
            await Viewer.RestartHost(profile.Endpoint, nest.ProveControlAccount, lifetime.Token);
            if (!IsDisposed && !closing)
                status.Text = $"Restart requested for {host.Name}. Viewers will reconnect shortly.";
        }
        catch (Exception ex) when (!IsDisposed && !closing && HostUpdateDialog.Expected(ex))
        {
            status.Text = $"Could not restart {host.Name}. {ex.Message}";
            MessageBox.Show(this, $"Could not restart the BiRD Host on {host.Name}.\n\n{ex.Message}",
                "Restart Host", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    internal static async Task<bool> UpdateAdminRouting(string hostId, Func<NestCommand, CancellationToken, Task<NestReply>> request,
        Func<NestRoutingSettings, string?> choose, CancellationToken ct)
    {
        // Metadata reads do not create grants or require personal assignment.
        var settings = (await request(new("admin-routing-read", HostId: hostId), ct)).Routing;
        if (settings is null || settings.HostId != hostId) throw new IOException("Nest did not return routing settings for this machine.");
        if (choose(settings) is not { } changed || changed == settings.Route) return false;
        await request(new("admin-routing-save", HostId: hostId, Route: changed, RouteVersion: settings.Version), ct);
        return true;
    }
    private void SetAdminChatVisible(bool visible) => adminWorkspace.ShowChat(visible);

    private void ShowAdminRole()
    {
        birdsEye.Available = nest.Login is { Role: "Admin", MustChange: false };
        adminWorkspace.SetMachineListAvailable(birdsEye.Available);
        if (feedAccount != nest.Login)
        {
            foreach (var page in feeds.Pages) feeds.Close(page);
            feedAccount = nest.Login; resetFeedAccount?.Invoke();
        }
        if (birdsEye.Available) return;
        adminWorkspace.ShowMachines(false); birdsEye.Checked = false;
        adminWorkspace.CloseChat();
    }
}
