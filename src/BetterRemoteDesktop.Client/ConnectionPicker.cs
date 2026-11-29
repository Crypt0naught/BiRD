using System.Text.Json;
using System.Net.Sockets;
using System.Security.Authentication;

namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker : Form
{
    private readonly ConnectionLibrary library;
    private readonly ConnectionList list = new();
    private readonly Button import = new() { Text = "Import connection…", AutoSize = true };
    private readonly Button paste = new() { Text = "Paste JSON…", AutoSize = true };
    private readonly Button export = new() { Text = "Export JSON…", AutoSize = true, Enabled = false };
    private readonly Button rename = new() { Text = "Rename…", AutoSize = true, Enabled = false };
    private readonly Button remove = new() { Text = "Remove", AutoSize = true, Enabled = false };
    private readonly Button connect = new() { Text = "Connect", AutoSize = true, Enabled = false };
    private readonly Button files = new() { Text = "Files…", AutoSize = true, Enabled = false };
    private readonly Button routing = new() { Text = "Routing…", AutoSize = true, Enabled = false };
    private readonly Button details = new() { Text = "Details ▾", AutoSize = true, Enabled = false };
    private readonly Label connectionDetails = new() { Dock = DockStyle.Fill, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft, AccessibleName = "Selected connection details" };
    private readonly Panel detailsPanel = new() { Dock = DockStyle.Fill, Height = 78, Visible = false, Padding = new Padding(10, 5, 10, 5) };
    private bool detailsExpanded;

    private readonly Label status = new() { Text = "No open viewer", Dock = DockStyle.Fill, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label serviceStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleRight };
    private readonly Label decoders = new() { Text = "Checking video decoders…", Dock = DockStyle.Fill, AutoEllipsis = true };
    private readonly HostSettings server;
    private readonly FullScreenWindow fullScreenWindow;
    private readonly Panel workspaceArea = new() { Dock = DockStyle.Fill };
    private readonly TabControl workspace = new() { TabStop = false, Multiline = false };
    private readonly TabPage connections = new("Connections") { BackColor = AppAppearance.Background };
    private readonly TabPage hosting = new("Server") { BackColor = AppAppearance.Background };
    private readonly ToolStripMenuItem showServerTab = new("Show Server tab");
    private readonly TableLayoutPanel footer = new() { Dock = DockStyle.Bottom, Height = 30, ColumnCount = 2, RowCount = 1,
        Padding = new Padding(12, 0, 12, 0), ForeColor = AppAppearance.Muted };
    private readonly bool serverTabAllowed = ServerAccess.IsAdministrator;
    private readonly Dictionary<Guid, TabPage> sessions = [];
    private readonly Action exitViewer;
    private bool closing;
    private bool checking;
    private bool removing;

    private readonly CancellationTokenSource lifetime = new();
    private readonly System.Windows.Forms.Timer presence = new() { Interval = 10000 };
    private SavedConnection? Selected => list.SelectedRows.Count == 1 ? list.SelectedRows[0].Tag as SavedConnection : null;

    internal ConnectionPicker(ConnectionLibrary library, bool openServer = false, bool preview = false)
    {
        this.library = library;
        fullScreenWindow = new FullScreenWindow(this);
        nest = new NestLibrary(library.NestDirectory);
        server = new HostSettings { Dock = DockStyle.Fill };
        Text = AppBrand.ProductName;
        ClientSize = new Size(720, 500);
        MinimumSize = new Size(405, 350);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);
        BackColor = AppAppearance.Background;
        ForeColor = AppAppearance.Text;

        var heading = new Label { Text = "Saved connections", Dock = DockStyle.Fill,
            Font = new Font(Font.FontFamily, 13, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft };
        var account = new Label { Text = "Current Windows account", AutoSize = true, Anchor = AnchorStyles.Right,
            Font = new Font(Font.FontFamily, 9), ForeColor = AppAppearance.Muted };
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(heading, 0, 0);
        header.Controls.Add(account, 1, 0);
        routing.Click += async (_, _) =>
        {
            if (Selected is not { } profile) return;
            using var dialog = new CloudSettingsDialog(profile.Endpoint.Cloud, profile.Endpoint.Route, managed: profile.Managed);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                var updated = profile.Endpoint with { Cloud = dialog.Endpoints, Route = dialog.Route };
                await SaveProfile(profile with { Endpoint = updated });
            }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        AppAppearance.StyleButton(connect, primary: true);
        foreach (var button in new[] { import, paste, export, seedImport, rename, remove, routing, files, details }) AppAppearance.StyleButton(button);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Padding = new Padding(0, 6, 0, 0) };
        actions.Controls.AddRange([connect, seedImport, rename, remove, routing, details]);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16, 9, 16, 10), ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        decoders.ForeColor = AppAppearance.Muted;
        decoders.Font = new Font(Font.FontFamily, 9);
        layout.Controls.Add(header, 0, 0);
        var listFrame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(1), BackColor = AppAppearance.Border };
        AppAppearance.RoundCorners(listFrame, 10);
        listFrame.Controls.Add(list);
        layout.Controls.Add(listFrame, 0, 1);
        detailsPanel.BackColor = AppAppearance.Surface;
        connectionDetails.ForeColor = AppAppearance.Muted;
        detailsPanel.Controls.Add(connectionDetails);
        layout.Controls.Add(detailsPanel, 0, 2);
        layout.Controls.Add(actions, 0, 3);
        layout.Controls.Add(decoders, 0, 4);
        connections.Controls.Add(layout);
        hosting.Controls.Add(server);
        workspace.TabPages.Add(connections);
        workspace.SelectedTab = connections;
        SetServerTabVisible(openServer || !library.ServerTabHidden);
        var tabOptions = new ContextMenuStrip();
        if (serverTabAllowed)
        {
            AppAppearance.StyleStrip(tabOptions);
            tabOptions.Items.Add(showServerTab);
            workspaceToolbar.ContextMenuStrip = tabOptions;
        }
        showServerTab.Click += (_, _) =>
        {
            bool visible = !showServerTab.Checked;
            SetServerTabVisible(visible);
            try { library.SetServerTabHidden(!visible); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { status.Text = "Could not save the Server tab preference."; }
        };

        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 64));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36));
        footer.Controls.Add(status, 0, 0);
        footer.Controls.Add(serviceStatus, 1, 0);
        workspaceArea.Controls.Add(workspace);
        workspaceArea.Resize += (_, _) => LayoutWorkspace();
        AddAdminWorkspace();
        Controls.Add(footer);
        AddNestMenu();
        exitFullScreen.Click += (_, _) => { fullScreenWindow.Set(!fullScreenWindow.Active); UpdateWorkspaceChrome(); };
        workspaceToolbar.Items.Add(exitFullScreen);
        AppAppearance.StyleStrip(workspaceToolbar);
        Controls.Add(workspaceToolbar);
        workspace.SelectedIndexChanged += (_, _) => WorkspaceSelectionChanged();
        workspace.SelectedTab = connections;
        if (openServer) ShowWindowsServiceSettings();
        WorkspaceSelectionChanged();
        RefreshServiceStatus();

        list.SelectionChanged += (_, _) => UpdateButtons();
        list.KeyDown += async (_, e) =>
        {
            if (e.KeyData != Keys.Delete || !remove.Enabled) return;
            e.SuppressKeyPress = true;
            await RemoveProfile();
        };
        list.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0 && e.ColumnIndex != ConnectionList.SettingsColumn && e.ColumnIndex != ConnectionList.ViewersColumn) OpenSession(); };
        list.CellContentClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex == ConnectionList.ViewersColumn && list.Rows[e.RowIndex].Tag is SavedConnection host)
            {
                ViewerPresenceUi.Show(this, list.Presence.GetValueOrDefault(host.Id), () => list.Presence.GetValueOrDefault(host.Id));
                return;
            }
            if (e.RowIndex < 0 || e.ColumnIndex != ConnectionList.SettingsColumn) return;
            var row = list.Rows[e.RowIndex];
            list.ClearSelection();
            row.Selected = true;
            routing.PerformClick();
        };
        import.Click += async (_, _) => await ImportProfile();
        paste.Click += async (_, _) => await PasteProfile();
        export.Click += (_, _) => ExportProfile();
        rename.Click += async (_, _) => await RenameProfile();
        details.Click += (_, _) => { detailsExpanded = !detailsExpanded; UpdateButtons(); };
        remove.Click += async (_, _) => await RemoveProfile();
        connect.Click += (_, _) => OpenSession();
        files.Click += (_, _) => { if (Selected is { } profile) new FileWindow(profile.Endpoint, profile.Name).Show(this); };
        Shown += async (_, _) =>
        {
            if (preview) return;
            var check = VideoCodecSupport.Decoders;
            RefreshList();
            presence.Start();
            nestTimer.Start();
            _ = RefreshNest();
            var support = await check;
            if (!IsDisposed) decoders.Text = $"Video decoders: {support}";
        };
        presence.Tick += async (_, _) => { RefreshServiceStatus(); await RefreshPresence(); };
        VisibleChanged += (_, _) => { if (Visible) RefreshServiceStatus(); };
        exitViewer = preview ? Close : AppTray.Attach(this, ViewerInstall.InstalledPath);
        FormClosing += async (_, e) =>
        {
            if (e.Cancel || (sessions.Count == 0 && !server.IsRunning)) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            Enabled = false;
            await Task.WhenAll(sessions.Values.ToArray().Select(page => CloseSession((Viewer)page.Controls[0])));
            await server.StopAsync();
            Close();
        };
        FormClosed += (_, _) =>
        {
            import.Dispose(); paste.Dispose(); export.Dispose(); files.Dispose();
            tabOptions.Dispose();
            accountMenu.Dispose();
            if (!workspace.TabPages.Contains(hosting)) hosting.Dispose();
            presence.Dispose();
            nestTimer.Dispose();
            lifetime.Cancel();
            nest.Close();
            lifetime.Dispose();
        };
    }

    private void RefreshServiceStatus() => serviceStatus.Text = ServerAccess.ServiceStatus switch
    {
        BrdServiceState.NotInstalled => "Service not installed",
        BrdServiceState.Unavailable => "Service status unavailable",
        var state => $"Service {state.ToString().ToLowerInvariant()}"
    };

    internal void ShowWindowsServiceSettings()
    {
        if (!serverTabAllowed) return;
        SetServerTabVisible(true);
        workspace.SelectedTab = hosting;
        server.ScrollToWindowsService();
    }

    private void SetServerTabVisible(bool visible)
    {
        visible &= serverTabAllowed;
        showServerTab.Checked = visible;
        if (visible && !workspace.TabPages.Contains(hosting)) workspace.TabPages.Insert(1, hosting);
        else if (!visible && workspace.TabPages.Contains(hosting))
        {
            if (workspace.SelectedTab == hosting) workspace.SelectedTab = sessions.Values.LastOrDefault() ?? connections;
            workspace.TabPages.Remove(hosting);
        }
        if (workspaceToolbar.Parent is not null) UpdateWorkspaceChrome();
    }

    private Viewer? ActiveViewer => adminChatShowing ? null : workspace.SelectedTab?.Controls.OfType<Viewer>().FirstOrDefault();

    private void WorkspaceSelectionChanged()
    {
        if (changingWorkspacePage) return;
        changingWorkspacePage = true;
        try
        {
            var viewer = ActiveViewer;
            if (viewer != selectedViewer)
            {
                selectedViewer?.SetWorkspaceFullScreen(false);
                selectedViewer = viewer;
                if (fullScreenWindow.Active) viewer?.SetWorkspaceFullScreen(true);
            }
        }
        finally { changingWorkspacePage = false; }
        AcceptButton = workspace.SelectedTab == connections ? connect : null;
        UpdateWorkspaceChrome();
        RefreshServiceStatus();
    }

    private void UpdateWorkspaceChrome()
    {
        if (changingWorkspacePage) return;
        var viewer = ActiveViewer;
        if (viewer is not null) fullScreenWindow.Set(viewer.IsFullScreen);
        footer.Visible = viewer is null && !adminChatShowing && !fullScreenWindow.Active;
        UpdateWorkspaceToolbar(viewer);
        UpdateWindowTitle();
        LayoutWorkspace();
    }

    private void LayoutWorkspace()
    {
        // Clip the native header and borders without moving the active session to another parent.
        var page = workspace.DisplayRectangle;
        var chrome = workspace.ClientSize - page.Size;
        workspace.SetBounds(-page.Left, -page.Top, workspaceArea.ClientSize.Width + chrome.Width, workspaceArea.ClientSize.Height + chrome.Height);
    }

    private void RefreshList(Guid? selected = null)
    {
        try
        {
            var (profiles, skipped) = library.Read();
            profiles.AddRange(nest.Profiles.Select(p => new SavedConnection(p.Id, p.Name, p.Endpoint)
                { NestVersion = p.Version, Managed = p.Managed }));
            profiles = profiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            list.Rows.Clear();
            list.Presence.Clear();
            foreach (var profile in profiles)
            {
                var row = list.Rows[list.Rows.Add(profile.Name, "Checking…", "—", "—", "—")];
                row.Tag = profile;
                row.Cells[0].ToolTipText = profile.Name;
                row.Cells[1].ToolTipText = "Checking access to this computer…";
                row.Cells[ConnectionList.SettingsColumn].ToolTipText = $"Settings for {profile.Name}";
                if (sessions.TryGetValue(profile.Id, out var page)) page.Text = page.ToolTipText = profile.Name;
            }
            int index = profiles.FindIndex(p => p.Id == selected);
            if (profiles.Count > 0)
            {
                var row = list.Rows[Math.Max(0, index)];
                list.CurrentCell = row.Cells[0];
                list.ClearSelection();
                row.Selected = true;
            }
            status.Text = skipped != 0 ? $"Could not load {skipped} saved connection(s)." :
                profiles.Count == 0 ? "Add a Bird Seed to get started." : "No open viewer";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status.Text = "Could not load saved connections.";
        }
        list.FitColumns();
        UpdateButtons();
        _ = RefreshPresence();
    }

    private async Task RefreshPresence()
    {
        if (checking || IsDisposed) return;
        if (!Visible || WindowState == FormWindowState.Minimized || workspace.SelectedTab != connections) return;
        checking = true;
        try
        {
            var stop = lifetime.Token;
            using var probes = new SemaphoreSlim(4);
            await Task.WhenAll(list.Rows.Cast<DataGridViewRow>().ToArray().Select(async row =>
            {
                await probes.WaitAsync(stop);
                try
                {
                    if (stop.IsCancellationRequested) return;
                    var profile = (SavedConnection)row.Tag!;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    deadline.CancelAfter(TimeSpan.FromSeconds(12));
                    string state, detail;
                    ViewerPresence? snapshot = null;
                    double? ping = null;
                    string? stage = null;
                    try
                    {
                        await using var remote = await Remote.Open(profile.Endpoint, deadline.Token, progress => stage = progress);
                        stage = "Waiting for the computer’s status…";
                        long started = System.Diagnostics.Stopwatch.GetTimestamp();
                        var report = await remote.Call(new Request("status"), deadline.Token);
                        snapshot = ViewerPresence.Read(report);
                        if (report.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String && version.GetString() is { Length: > 0 } reported)
                            list.HostVersions[profile.Id] = reported;
                        ping = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        state = remote.UsesRelay ? "Online via cloud" : "Online via Direct";
                        detail = remote.UsesRelay ? "The computer answered through the cloud relay." : "The computer answered directly.";
                    }
                    catch (Exception ex) when (ex is AuthenticationException or InvalidOperationException or IOException or SocketException
                        or OperationCanceledException or ArgumentException or JsonException or UnauthorizedAccessException)
                    {
                        var issue = ConnectionIssue.Describe(ex);
                        state = issue.Title;
                        detail = ex is OperationCanceledException && stage is not null
                            ? $"{issue.Detail} Last step: {stage.TrimEnd('…')}."
                            : issue.Detail;
                    }
                    if (!stop.IsCancellationRequested && row.DataGridView == list)
                    {
                        if (!Equals(row.Cells[1].Value, state))
                            row.Cells[1].Value = state;
                        list.Presence[profile.Id] = snapshot;
                        row.Cells[0].ToolTipText = profile.Name + " · " + (snapshot?.Description ?? "Control status unavailable") +
                            "\nLast reported host version/build: " + (list.HostVersions.GetValueOrDefault(profile.Id) ?? "Not reported");
                        row.Cells[ConnectionList.ControllerColumn].Value = snapshot is null ? "Unavailable" : snapshot.Controller?.Name ?? "No controller";
                        row.Cells[ConnectionList.PingColumn].Value = ping is { } ms ? $"{ms:F0} ms" : "—";
                        row.Cells[ConnectionList.PingColumn].ToolTipText = "Authenticated host request round-trip time";
                        row.Cells[ConnectionList.ViewersColumn].Value = snapshot?.Count.ToString() ?? "—";
                        row.Cells[ConnectionList.ViewersColumn].ToolTipText = "Show connected users";
                        row.Cells[1].ToolTipText = detail;
                        list.InvalidateRow(row.Index);
                        list.FitColumns();
                        if (row.Selected && detailsExpanded) UpdateButtons();
                    }
                }
                finally { probes.Release(); }
            }));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { checking = false; }
    }

    private async Task ImportProfile()
    {
        using var file = new OpenFileDialog { Filter = "BiRD connection (*.json)|*.json" };
        if (file.ShowDialog(this) != DialogResult.OK) return;
        await ImportProfile(() => Program.LoadConnection(file.FileName), "Could not import that connection file.");
    }

    private async Task PasteProfile()
    {
        string json;
        try { json = Clipboard.GetText(TextDataFormat.UnicodeText); }
        catch (System.Runtime.InteropServices.ExternalException)
        { status.Text = "The clipboard is busy. Try pasting again."; return; }
        if (string.IsNullOrWhiteSpace(json)) { status.Text = "Copy a BiRD connection JSON first."; return; }
        await ImportProfile(() => Program.ParseConnection(json), "The clipboard does not contain valid BiRD connection JSON.");
    }

    private async Task ImportProfile(Func<Connection> read, string failure)
    {
        try
        {
            var connection = read();
            var name = Microsoft.VisualBasic.Interaction.InputBox("Name this connection", Text, connection.Host);
            if (string.IsNullOrWhiteSpace(name)) return;
            if (nest.Login is null)
            {
                var entry = library.Import(connection, name);
                RefreshList(entry.Id);
                return;
            }
            var profile = new NestProfile(Guid.NewGuid(), name.Trim(), connection);
            if (!NestProtocol.ValidProfile(profile)) throw new ArgumentException("This pairing cannot be saved to Nest.");
            await nest.Queue(new NestCommand("add", Profile: profile), lifetime.Token);
            RefreshList(profile.Id);
            await RefreshNest();
        }
        catch (Exception ex) when (NestLibrary.IsStorageError(ex) || ex is ArgumentException or InvalidOperationException or OperationCanceledException)
        {
            if (!IsDisposed) status.Text = ex is InvalidOperationException ? ex.Message : failure;
        }
    }

    private void ExportProfile()
    {
        if (Selected is not { } profile || NestProtocol.IsBirdSeedConnection(profile.Endpoint)) return;
        using var file = new SaveFileDialog
        {
            Title = "Export private connection JSON", FileName = "connection.json", DefaultExt = "json",
            Filter = "BiRD connection (*.json)|*.json", OverwritePrompt = false
        };
        if (file.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            Identity.ExportSavedConnection(profile.Endpoint, file.FileName);
            status.Text = "Connection JSON exported.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { status.Text = "Could not export the connection. Choose a new file in a writable folder."; }
    }

    private async Task RenameProfile()
    {
        if (Selected is not { } profile) return;
        string name = Microsoft.VisualBasic.Interaction.InputBox("Name this connection", "Rename connection", profile.Name).Trim();
        if (name.Length == 0 || name == profile.Name) return;
        if (name.Length > 80 || name.Any(char.IsControl))
        { status.Text = "Enter a connection name between 1 and 80 characters."; return; }
        try
        {
            await SaveProfile(profile with { Name = name });
            if (!IsDisposed) status.Text = "Connection renamed.";
        }
        catch (Exception ex) when (NestLibrary.IsStorageError(ex) || NestLibrary.IsNetworkError(ex) ||
            ex is ArgumentException or InvalidOperationException)
        {
            if (!IsDisposed) status.Text = ex is NestRequestException or InvalidOperationException ? ex.Message : "Could not rename the connection.";
        }
    }

    private async Task SaveProfile(SavedConnection profile)
    {
        if (profile.NestVersion is { } version)
            await nest.Update(new NestProfile(profile.Id, profile.Name, profile.Endpoint, version, profile.Managed), lifetime.Token);
        else library.Update(profile);
        if (IsDisposed || closing) return;
        RefreshList(profile.Id);
        if (profile.NestVersion is not null) await RefreshNest();
    }

    private async Task RemoveProfile()
    {
        if (closing || removing || Selected is not { } profile) return;
        var viewer = sessions.GetValueOrDefault(profile.Id)?.Controls.OfType<Viewer>().FirstOrDefault();
        string scope = profile.NestVersion is null ? "this PC" : "your Nest account and synced viewers";
        string action = viewer is null ? "Remove" : "Close the viewer and remove";
        string confirmation = $"{action} “{profile.Name}” from {scope}?";
        if (profile.Managed) confirmation += "\n\nA Nest administrator will need to grant access again.";
        if (MessageBox.Show(this, confirmation, "Remove saved connection",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        removing = true;
        UpdateButtons();
        try
        {
            if (profile.NestVersion is null) library.Remove(profile.Id);
            else await nest.Queue(new NestCommand("remove", Id: profile.Id), lifetime.Token);
            if (IsDisposed || closing) return;
            if (viewer is { IsDisposed: false }) await CloseSession(viewer);
            if (IsDisposed || closing) return;
            RefreshList();
            if (profile.NestVersion is not null) await RefreshNest();
            if (!IsDisposed && !closing) status.Text = $"Removed “{profile.Name}”.";
        }
        catch (Exception ex) when (NestLibrary.IsStorageError(ex) || ex is InvalidOperationException or OperationCanceledException)
        {
            if (!IsDisposed && !closing)
            {
                const string message = "Could not remove the saved connection.";
                status.Text = message;
                MessageBox.Show(this, $"{message}\n{ex.Message}", "Remove saved connection",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        finally { removing = false; if (!IsDisposed && !closing) UpdateButtons(); }
    }

    private void OpenSession()
    {
        if (closing || removing || Selected is not { } profile) return;
        OpenSession(profile);
    }

    private void OpenSession(SavedConnection profile)
    {
        if (closing || removing) return;
        desktopRequest++;
        var page = FindSession(profile);
        if (page is null)
        {
            page = new TabPage(profile.Name) { ToolTipText = profile.Name };
            var viewer = new Viewer(nest.WithConnectionActivity(profile.Endpoint, profile.Id), profile.Name, tabbed: true, controlProofProvider: nest.ProveControlAccount,
                openCollaboration: thread => { using var dialog = new NestAgentDirectory(nest, targetThread: thread); dialog.ShowDialog(this); })
                { TopLevel = false, FormBorderStyle = FormBorderStyle.None, Dock = DockStyle.Fill,
                    WorkspaceInputAllowed = () => adminWorkspace.DesktopInputAllowed };
            viewer.WorkspaceChromeChanged += (_, _) => { if (viewer == ActiveViewer) UpdateWorkspaceChrome(); };
            viewer.TextChanged += (_, _) => { if (viewer == ActiveViewer) UpdateWindowTitle(); };
            var sessionPage = page;
            viewer.ControlRequestReceived += (_, _) =>
            {
                if (!closing && !IsDisposed && !sessionPage.IsDisposed && workspace.TabPages.Contains(sessionPage))
                    FocusSession(sessionPage);
            };
            sessionPage.Controls.Add(viewer);
            sessions.Add(profile.Id, sessionPage);
            workspace.TabPages.Add(sessionPage);
            viewer.FormClosed += (_, _) =>
            {
                bool selected = workspace.SelectedTab == sessionPage;
                sessions.Remove(profile.Id);
                if (toolbarViewer == viewer)
                {
                    viewer.PlaceSessionTools(null);
                    toolbarViewer = null;
                }
                if (selected) workspace.SelectedTab = closing ? connections : sessions.Values.LastOrDefault() ?? connections;
                sessionPage.Controls.Remove(viewer);
                workspace.TabPages.Remove(sessionPage);
                sessionPage.Dispose();
                if (!closing)
                {
                    UpdateWorkspaceChrome();
                    status.Text = sessions.Count == 0 ? "No open viewer" : $"Open sessions: {sessions.Count}";
                    UpdateButtons();
                }
            };
            FocusSession(sessionPage);
            viewer.Show();
        }
        else FocusSession(page);

        status.Text = $"Viewer open for {profile.Name}";
        UpdateButtons();
    }

    private TabPage? FindSession(SavedConnection profile) => sessions.GetValueOrDefault(profile.Id) ??
        sessions.Values.FirstOrDefault(page => !page.IsDisposed &&
            page.Controls.OfType<Viewer>().Any(viewer => viewer.ShowsMachine(profile.Endpoint)));

    private void FocusSession(TabPage page)
    {
        SetAdminChatVisible(false);
        workspace.SelectedTab = page;
    }

    private static Task CloseSession(Viewer viewer)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.FormClosed += (_, _) => closed.TrySetResult();
        viewer.Close();
        return closed.Task;
    }

    private void UpdateButtons()
    {
        var profile = Selected;
        bool open = profile is not null && FindSession(profile) is not null;
        remove.Enabled = profile is not null && !removing && !closing;
        connect.Enabled = profile is not null && !removing && !closing;
        files.Enabled = profile is not null;
        routing.Enabled = profile is not null;
        export.Enabled = profile is not null && !NestProtocol.IsBirdSeedConnection(profile.Endpoint);
        rename.Enabled = profile is not null;
        details.Enabled = profile is not null;
        detailsPanel.Visible = detailsExpanded && profile is not null;
        details.Text = detailsExpanded ? "Details ▴" : "Details ▾";
        if (profile is not null && detailsExpanded)
        {
            var endpoint = profile.Endpoint;
            var host = endpoint.Host.Contains(':') && !endpoint.Host.StartsWith('[') ? $"[{endpoint.Host}]" : endpoint.Host;
            string route = ConnectionIssue.RouteName(endpoint);
            string address = endpoint.Route == "cloud" ? route : $"{host}:{endpoint.Port}  ·  {route}";
            var cell = list.SelectedRows[0].Cells[1];
            connectionDetails.Text = $"{address}\n{cell.Value}: {cell.ToolTipText}";
        }
        connect.Text = open ? "Show session" : "Connect";
    }
}
