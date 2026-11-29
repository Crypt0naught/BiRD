using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

// A normal owned Windows window, using the full Viewer and the shared Bird's Eye
// workspace. Its authority comes from Nest's authenticated loopback adapter.
internal sealed partial class NestViewerWindow : Form
{
    internal BirdsEyeWorkspace Workspace { get; }
    private readonly WorkspaceFeedTabs feeds;
    private readonly TabControl desktops = new() { Dock = DockStyle.Fill };
    private readonly ToolStrip toolbar = new() { Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden,
        ImageScalingSize = new(38, 38) };
    private readonly ToolStripButton back = new("Back to desktop"), disconnect = new("Close connection"), machines = new("Bird's Eye") { Checked = true };
    private readonly Label empty = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
        Text = "Select a machine to view its desktop or open its Codex badge." };
    private readonly Dictionary<string, (Viewer Viewer, TabPage Page, Guid Grant)> sessions = new();
    private readonly HashSet<Guid> chatGrants = [];
    private readonly Dictionary<string, string> routeOverrides = new();
    private readonly Func<NestCommand, CancellationToken, Task<NestReply>> send;
    private readonly CancellationTokenSource stop = new();
    private Viewer? toolbarViewer;
    private Task opening = Task.CompletedTask;
    private Task? cleanup;
    private bool closing, allowClose, updatingTools;
    private Viewer? ActiveViewer => Workspace.ChatShowing ? null : desktops.SelectedTab?.Controls.OfType<Viewer>().FirstOrDefault();

    internal NestViewerWindow(Func<CancellationToken, Task<NestAdminMachine[]>> read,
        Func<NestCommand, CancellationToken, Task<NestReply>> send)
    {
        this.send = send;
        Text = "Bird's Eye · Nest Viewer"; Icon = AppBrand.WindowIcon;
        Font = new("Segoe UI", 10); AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new(1350, 780); MinimumSize = new(900, 550);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable; ControlBox = MaximizeBox = MinimizeBox = true;
        var desktopArea = new Panel { Dock = DockStyle.Fill };
        desktopArea.Controls.Add(desktops); desktopArea.Controls.Add(empty);
        Workspace = new BirdsEyeWorkspace(desktopArea, read, host =>
        {
            if (closing || !opening.IsCompleted) return Task.CompletedTask;
            return opening = OpenDesktop(host);
        }, (host, ct) => AdminAgentPanel.Open(host.Id, host.Name, async (command, token) =>
        {
            var reply = await send(command, token);
            if (command.Op == "admin-panel-open" && reply.Profiles is [var profile]) chatGrants.Add(profile.Id);
            return reply;
        }, async token =>
            (await read(token)).FirstOrDefault(m => m.Id == host.Id)?.Controller, ct), host => ConfigureRouting(host), async host =>
        {
            if (closing || !opening.IsCompleted) return;
            opening = OpenDesktop(host); await opening;
            if (!closing && sessions.TryGetValue(host.Id, out var session)) HostUpdateDialog.Show(this, session.Viewer);
        }, RestartHost);
        Workspace.DesktopSelected = () => ActiveViewer is not null;
        feeds = new WorkspaceFeedTabs(desktops, async ct =>
            (await send(new("message-feed"), ct)).Collaboration?.MessageFeed ?? [],
            async ct => (await send(new("activity-feed"), ct)).RecentCodexTriggers ?? [],
            sendReply: (original, recipient, requestId, text, ct) => NestHumanReplyClient.Send(send, original, recipient, requestId, text, ct),
            lookupReply: (requestId, ct) => NestHumanReplyClient.Lookup(send, requestId, ct),
            replyIdentity: () => NestCollaboration.LocalHumanOwner);
        Workspace.Machines.BirdBoxRequested += (_, _) => { Workspace.ShowChat(false); feeds.Open(WorkspaceFeedTabs.BirdBox); };
        Workspace.Machines.CodexActivityRequested += (_, _) => { Workspace.ShowChat(false); feeds.Open(WorkspaceFeedTabs.CodexActivity); };
        feeds.Changed += (_, _) => UpdateTools();
        desktops.DrawMode = TabDrawMode.OwnerDrawFixed; desktops.Padding = new Point(18, 5);
        desktops.DrawItem += (_, e) =>
        {
            var page = desktops.TabPages[e.Index]; bool feed = feeds.Pages.Contains(page);
            using var fill = new SolidBrush(e.Index == desktops.SelectedIndex ? AppAppearance.Selection : AppAppearance.Surface);
            e.Graphics.FillRectangle(fill, e.Bounds);
            var label = e.Bounds; if (feed) label.Width -= 20;
            TextRenderer.DrawText(e.Graphics, page.Text, Font, label, AppAppearance.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            if (feed) TextRenderer.DrawText(e.Graphics, "×", Font, new Rectangle(e.Bounds.Right - 21, e.Bounds.Top, 20, e.Bounds.Height), AppAppearance.Text, TextFormatFlags.VerticalCenter);
        };
        desktops.MouseDown += (_, e) =>
        {
            foreach (var page in feeds.Pages)
            {
                var bounds = desktops.GetTabRect(desktops.TabPages.IndexOf(page));
                if (bounds.Contains(e.Location) && (e.Button == MouseButtons.Middle || e.Button == MouseButtons.Left && e.X >= bounds.Right - 23)) { feeds.Close(page); break; }
            }
        };
        Workspace.ChatVisibilityChanged += (_, _) => UpdateTools();
        Workspace.SidebarVisibilityChanged += (_, _) => machines.Checked = !Workspace.Split.Panel1Collapsed;
        desktops.SelectedIndexChanged += (_, _) => UpdateTools();
        AppAppearance.StyleStrip(toolbar);
        toolbar.Items.AddRange([machines, back, disconnect]);
        machines.Click += (_, _) => Workspace.ShowMachines(Workspace.Split.Panel1Collapsed);
        back.Click += (_, _) => Workspace.ShowChat(false);
        disconnect.Click += async (_, _) =>
        {
            if (Workspace.ChatShowing) Workspace.CloseChat();
            else if (ActiveViewer is { } viewer) await CloseViewer(viewer);
            else if (desktops.SelectedTab is { } page) feeds.Close(page);
        };
        Controls.Add(Workspace); Controls.Add(toolbar);
        FormClosing += async (_, e) =>
        {
            if (allowClose) return;
            e.Cancel = true; await CloseWorkspace(); allowClose = true; Close();
        };
        FormClosed += (_, _) => stop.Dispose();
        UpdateTools();
    }

    internal async Task OpenDesktop(NestAdminMachine host)
    {
        if (sessions.TryGetValue(host.Id, out var existing))
        { Workspace.ShowChat(false); desktops.SelectedTab = existing.Page; return; }
        Guid grant = default;
        try
        {
            var reply = await send(new("admin-view-open", HostId: host.Id), stop.Token);
            if (reply.Profiles is not [var profile] || !NestProtocol.ValidProfile(profile)) throw new IOException("Nest returned no valid desktop connection.");
            grant = profile.Id;
            if (closing) return;
            var endpoint = routeOverrides.TryGetValue(host.Id, out var route) ? profile.Endpoint with { Route = route } : profile.Endpoint;
            var viewer = new Viewer(endpoint, host.Name, tabbed: true, controlProofProvider: async (challenge, ct) =>
            {
                if (!challenge.Enrollments.Any(e => e.HostId == host.Id && NestProtocol.AccountUri(e.Url) == NestProtocol.AccountUri(profile.Endpoint.Cloud[0].Url)))
                    throw new IOException("The desktop challenge belongs to another machine or Nest.");
                return (await send(new("admin-view-proof", Id: profile.Id, HostId: host.Id, Challenge: challenge.Nonce), ct)).ControlProof;
            }) { TopLevel = false, FormBorderStyle = FormBorderStyle.None, Dock = DockStyle.Fill,
                WorkspaceInputAllowed = () => !closing && Workspace.DesktopInputAllowed };
            var page = new TabPage(host.Name); page.Controls.Add(viewer);
            sessions.Add(host.Id, (viewer, page, grant)); grant = default;
            viewer.WorkspaceChromeChanged += (_, _) => UpdateTools();
            viewer.TextChanged += (_, _) => UpdateTitle();
            viewer.FormClosed += async (_, _) =>
            {
                if (toolbarViewer == viewer) { viewer.PlaceSessionTools(null); toolbarViewer = null; }
                sessions.Remove(host.Id); page.Controls.Remove(viewer); desktops.TabPages.Remove(page); page.Dispose();
                if (!closing) UpdateTools();
                if (!closing) await Revoke(profile.Id);
            };
            desktops.TabPages.Add(page); desktops.SelectedTab = page;
            Workspace.ShowChat(false); viewer.Show(); UpdateTools();
        }
        finally { if (grant != default) await Revoke(grant); }
    }

    internal async Task ConfigureRouting(NestAdminMachine host, Func<NestProfile, string?>? choose = null)
    {
        Guid grant = default;
        try
        {
            var reply = await send(new("admin-view-open", HostId: host.Id), stop.Token);
            // Record any issued temporary grant before validating its payload.
            if (reply.Profiles is [var issued]) grant = issued.Id;
            if (reply.Profiles is not [var profile] || !NestProtocol.ValidProfile(profile)) throw new IOException("Nest returned no valid desktop connection.");
            if (closing) return;
            if (routeOverrides.TryGetValue(host.Id, out var route)) profile = profile with { Endpoint = profile.Endpoint with { Route = route } };
            var changed = choose is null ? ConnectionRoutingDialog.Edit(this, profile.Name, profile.Endpoint.Host, profile.Endpoint.Port, profile.Endpoint.Route, profile.Endpoint.Cloud.Length > 0) : choose(profile);
            if (changed is not null && !closing) routeOverrides[host.Id] = changed;
        }
        finally { if (grant != default) await Revoke(grant); }
    }

    internal async Task RestartHost(NestAdminMachine host)
    {
        if (closing || IsDisposed) return;
        if (MessageBox.Show(this,
                $"Restart the BiRD Host service on {host.Name}?\n\nConnected viewers will briefly disconnect and reconnect automatically.",
                "Restart Host", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        Guid grant = default;
        try
        {
            var reply = await send(new("admin-view-open", HostId: host.Id), stop.Token);
            if (reply.Profiles is [var issued]) grant = issued.Id;
            if (reply.Profiles is not [var profile] || !NestProtocol.ValidProfile(profile))
                throw new IOException("Nest returned no valid desktop connection.");
            if (closing) return;
            var endpoint = routeOverrides.TryGetValue(host.Id, out var route) ? profile.Endpoint with { Route = route } : profile.Endpoint;
            await Viewer.RestartHost(endpoint, async (challenge, ct) =>
            {
                if (!challenge.Enrollments.Any(e => e.HostId == host.Id && NestProtocol.AccountUri(e.Url) == NestProtocol.AccountUri(profile.Endpoint.Cloud[0].Url)))
                    throw new IOException("The desktop challenge belongs to another machine or Nest.");
                return (await send(new("admin-view-proof", Id: profile.Id, HostId: host.Id, Challenge: challenge.Nonce), ct)).ControlProof;
            }, stop.Token);
        }
        catch (Exception ex) when (!IsDisposed && !closing && HostUpdateDialog.Expected(ex))
        {
            MessageBox.Show(this, $"Could not restart the BiRD Host on {host.Name}.\n\n{ex.Message}",
                "Restart Host", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { if (grant != default) await Revoke(grant); }
    }

    private void UpdateTools()
    {
        if (updatingTools || IsDisposed || closing) return;
        updatingTools = true;
        try
        {
            var viewer = ActiveViewer;
            if (toolbarViewer != viewer) { toolbarViewer?.PlaceSessionTools(null); toolbarViewer = viewer; }
            // Fullscreen is confined to the child Viewer: never alter this window's
            // border, bounds, title bar or Close button, nor the owner Nest window.
            viewer?.PlaceSessionTools(viewer.IsFullScreen ? null : toolbar);
            back.Enabled = Workspace.ChatShowing && sessions.Count != 0;
            disconnect.Text = feeds.Pages.Contains(desktops.SelectedTab) ? "Close tab" : "Close connection";
            disconnect.Enabled = viewer is not null || Workspace.ChatShowing || feeds.Pages.Contains(desktops.SelectedTab);
            empty.Visible = desktops.TabCount == 0;
            if (empty.Visible) empty.BringToFront();
            UpdateTitle();
        }
        finally { updatingTools = false; }
    }

    private void UpdateTitle() => Text = Workspace.ChatShowing ? Workspace.ChatArea.Text + " · Nest Viewer"
        : ActiveViewer is { } viewer ? viewer.Text + " · Nest" : feeds.Pages.Contains(desktops.SelectedTab) ? desktops.SelectedTab!.Text + " · Nest Viewer" : "Bird's Eye · Nest Viewer";

    internal Task CloseWorkspace() => cleanup ??= CloseAll();
    private async Task CloseAll()
    {
        closing = true; stop.Cancel(); feeds.Dispose();
        toolbarViewer?.PlaceSessionTools(null); toolbarViewer = null;
        var connections = sessions.Values.ToArray();
        var disconnected = Task.WhenAll(connections.Select(s => CloseViewer(s.Viewer)));
        await Workspace.CloseConnections();
        try { await opening; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException) { }
        await disconnected;
        await Task.WhenAll(connections.Select(s => s.Grant).Concat(chatGrants).Distinct().Select(Revoke));
        chatGrants.Clear();
    }

    private static Task CloseViewer(Viewer viewer)
    {
        if (viewer.IsDisposed) return Task.CompletedTask;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.FormClosed += (_, _) => closed.TrySetResult(); viewer.Close(); return closed.Task;
    }

    private async Task Revoke(Guid id)
    {
        try { await send(new("admin-view-close", Id: id), CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        { /* Grants also expire and never survive a Nest restart. */ }
    }
}
