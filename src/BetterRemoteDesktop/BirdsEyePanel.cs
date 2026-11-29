namespace BetterRemoteDesktop;

public sealed class BirdsEyePanel : UserControl
{
    private readonly DataGridView machines = new() { Dock = DockStyle.Fill, ReadOnly = true, RowHeadersVisible = false,
        ColumnHeadersVisible = false, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        AllowUserToResizeColumns = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        BorderStyle = BorderStyle.None, CellBorderStyle = DataGridViewCellBorderStyle.None, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private readonly TextBox search = new() { Dock = DockStyle.Fill, PlaceholderText = "Find a machine", AccessibleName = "Find a Nest machine" };
    private readonly Label status = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 3000 };
    private readonly System.Windows.Forms.Timer animation = new() { Interval = 60 };
    private readonly BirdsEyeIndicators indicators;
    private readonly Func<bool> animate;
    private readonly Font versionFont;
    private readonly CancellationTokenSource stop = new();
    private readonly Func<CancellationToken, Task<NestAdminMachine[]>> read;
    private readonly BirdsEyeHeader heading;
    public event EventHandler? BirdBoxRequested;
    public event EventHandler? CodexActivityRequested;
    public void SetAgenticVisible(bool visible) => heading.SetAgenticVisible(visible);
    private readonly Func<NestAdminMachine, Task> connect, chat;
    private readonly Func<NestAdminMachine, Task>? configureRouting;
    private readonly Func<NestAdminMachine, Task>? configureHostUpdates;
    private readonly Func<NestAdminMachine, Task>? restartHost;
    private readonly Action<string, ViewerPresence?, Func<ViewerPresence?>> showViewers;
    private readonly ContextMenuStrip machineMenu = new();
    private readonly ToolStripMenuItem routing = new("Connection routing…");
    private readonly ToolStripMenuItem hostUpdates = new("Host updates…");
    private readonly ToolStripMenuItem restartHostItem = new("Restart Host");
    private NestAdminMachine[] inventory = [];
    private readonly Dictionary<string, LocalHostStatus> local = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BirdsEyeRecentDetails> recentDetails = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BirdsEyeStatusDetails> statusDetails = new(StringComparer.Ordinal);
    private BirdsEyeRowLayout RowLayout => new(RowWidth, Math.Max(versionFont.Height + 3, (int)Math.Ceiling(19 * DeviceDpi / 96f)), DeviceDpi / 96f);
    private int RowWidth => Math.Max(1, machines.ClientSize.Width - (machines.Controls.OfType<VScrollBar>().Any(bar => bar.Visible) ? SystemInformation.VerticalScrollBarWidth : 0));
    private int MachineHeight => RowLayout.Height;
    private readonly ToolTip rowTip = new();
    private string? shownTip;
    private bool polling, opening;
    private int hoveredRow = -1;

    public BirdsEyePanel(Func<CancellationToken, Task<NestAdminMachine[]>> read,
        Func<NestAdminMachine, Task> connect, Func<NestAdminMachine, Task> chat, Func<NestAdminMachine, Task>? configureRouting = null,
        Func<NestAdminMachine, Task>? configureHostUpdates = null, Func<NestAdminMachine, Task>? restartHost = null)
        : this(read, connect, chat, TimeProvider.System, BirdsEyeIndicators.AnimationAllowed, configureRouting, configureHostUpdates: configureHostUpdates, restartHost: restartHost) { }

    internal BirdsEyePanel(Func<CancellationToken, Task<NestAdminMachine[]>> read,
        Func<NestAdminMachine, Task> connect, Func<NestAdminMachine, Task> chat, TimeProvider clock, Func<bool> animate,
        Func<NestAdminMachine, Task>? configureRouting = null,
        Action<string, ViewerPresence?, Func<ViewerPresence?>>? showViewers = null,
        Func<NestAdminMachine, Task>? configureHostUpdates = null,
        Func<NestAdminMachine, Task>? restartHost = null)
    {
        this.animate = animate; indicators = new(clock);
        this.read = read; this.connect = connect; this.chat = chat;
        this.configureRouting = configureRouting;
        this.configureHostUpdates = configureHostUpdates;
        this.restartHost = restartHost;
        this.showViewers = showViewers ?? ((name, presence, refresh) => ViewerPresenceUi.Show(this, presence, refresh, name));
        var design = BirdsEyeDesign.Shared;
        Font = new Font("Segoe UI", design.NameFontPoints); AutoScaleMode = AutoScaleMode.Dpi;
        versionFont = new Font(Font.FontFamily, design.VersionFontPoints);
        search.PlaceholderText = design.Labels["search"];
        search.BackColor = AppAppearance.Surface;
        search.ForeColor = AppAppearance.Text;
        Dock = DockStyle.Fill; BackColor = AppAppearance.Background; ForeColor = AppAppearance.Text;
        AccessibleName = "Bird's Eye Nest machines";
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(10, 14, 10, 10), ColumnCount = 1, RowCount = 4 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize)); layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize)); layout.RowStyles.Add(new(SizeType.AutoSize));
        heading = new BirdsEyeHeader(design.Labels["title"]);
        heading.BirdBoxRequested += (_, _) => BirdBoxRequested?.Invoke(this, EventArgs.Empty);
        heading.CodexActivityRequested += (_, _) => CodexActivityRequested?.Invoke(this, EventArgs.Empty);
        layout.Controls.Add(heading); layout.Controls.Add(machines); layout.Controls.Add(status); layout.Controls.Add(search); Controls.Add(layout);
        machines.BackgroundColor = AppAppearance.Background; machines.ScrollBars = ScrollBars.Vertical;
        machines.DefaultCellStyle = new DataGridViewCellStyle { BackColor = AppAppearance.Background, ForeColor = AppAppearance.Text,
            SelectionBackColor = AppAppearance.Selection, SelectionForeColor = AppAppearance.SelectedText, Padding = new Padding(3), Font = Font };
        machines.RowTemplate.Height = design.RowHeight;
        machines.Columns.Add(new DataGridViewTextBoxColumn { Name = "Online", Width = design.Width("online"), AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        machines.Columns.Add(new DataGridViewTextBoxColumn { Name = "Machine", FillWeight = 100 });
        machines.Columns.Add(new DataGridViewButtonColumn { Name = "Viewers", Width = design.Width("viewers"), FlatStyle = FlatStyle.Flat, AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        machines.Columns.Add(new DataGridViewTextBoxColumn { Name = "Agentic", Width = design.Width("activity"), AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        machines.Columns.Add(new DataGridViewTextBoxColumn { Name = "Notifications", Width = design.Width("notice"), AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        machines.Columns.Add(new DataGridViewTextBoxColumn { Name = "Local", Width = design.Width("local"), AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        machines.MouseMove += (_, e) =>
        {
            var hit = machines.HitTest(e.X, e.Y); HoverRow(hit.RowIndex);
            if (hit.RowIndex < 0) { machines.Cursor = Cursors.Default; return; }
            var bounds = machines.GetRowDisplayRectangle(hit.RowIndex, false);
            int column = RowLayout.Hit(new(e.X, e.Y - bounds.Top));
            machines.Cursor = Cursors.Hand;
            string tip = machines.Rows[hit.RowIndex].Cells[column].ToolTipText;
            if (tip != shownTip) { rowTip.SetToolTip(machines, tip); shownTip = tip; }
        };
        machines.ShowCellToolTips = false;
        machines.MouseLeave += (_, _) => { HoverRow(-1); machines.Cursor = Cursors.Default; rowTip.Hide(machines); shownTip = null; };
        machines.CellPainting += (_, e) => { if (e.RowIndex >= 0) e.Handled = true; };
        machines.RowPostPaint += (_, e) => PaintMachine(e.Graphics, e.RowIndex, e.RowBounds);
        machines.Scroll += (_, _) => PositionRecentDetails();
        machines.SizeChanged += (_, _) => ResizeRows();
        AppAppearance.StyleStrip(machineMenu); machineMenu.Items.Add(routing);
        if (configureHostUpdates is not null) machineMenu.Items.Add(hostUpdates);
        if (restartHost is not null) machineMenu.Items.Add(restartHostItem);
        if (configureRouting is not null || configureHostUpdates is not null || restartHost is not null) machines.ContextMenuStrip = machineMenu;
        machineMenu.Opening += (_, e) =>
        {
            routing.Enabled = !opening && configureRouting is not null && machines.CurrentRow?.Tag is NestAdminMachine { Allowed: true };
            hostUpdates.Enabled = !opening && configureHostUpdates is not null && machines.CurrentRow?.Tag is NestAdminMachine { Allowed: true };
            restartHostItem.Enabled = !opening && restartHost is not null && machines.CurrentRow?.Tag is NestAdminMachine { Allowed: true, Online: true };
            e.Cancel = !routing.Enabled && !hostUpdates.Enabled && !restartHostItem.Enabled;
        };
        routing.Click += async (_, _) => { if (machines.CurrentRow?.Tag is NestAdminMachine host) await ConfigureRouting(host); };
        hostUpdates.Click += async (_, _) =>
        {
            if (opening || configureHostUpdates is null || machines.CurrentRow?.Tag is not NestAdminMachine { Allowed: true } host) return;
            opening = true;
            try { await configureHostUpdates(host); }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
            { if (!IsDisposed) status.Text = "Could not check host updates. Check the connection and try again."; }
            finally { opening = false; }
        };
        restartHostItem.Click += async (_, _) =>
        {
            if (opening || restartHost is null || machines.CurrentRow?.Tag is not NestAdminMachine { Allowed: true, Online: true } host) return;
            opening = true;
            try { await restartHost(host); }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException)
            { if (!IsDisposed) status.Text = "Could not restart " + host.Name + ". " + ex.Message; }
            finally { opening = false; }
        };
        machines.CellMouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            machines.ClearSelection();
            machines.CurrentCell = e.RowIndex < 0 ? null : machines.Rows[e.RowIndex].Cells[1];
            if (e.RowIndex >= 0) machines.Rows[e.RowIndex].Selected = true;
        };
        machines.MouseClick += async (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            var hit = machines.HitTest(e.X, e.Y);
            if (hit.RowIndex < 0) return;
            var bounds = machines.GetRowDisplayRectangle(hit.RowIndex, false);
            if (e.Y - bounds.Top >= MachineHeight) return;
            int column = RowLayout.Hit(new(e.X, e.Y - bounds.Top));
            machines.CurrentCell = machines.Rows[hit.RowIndex].Cells[column];
            await Activate(machines.Rows[hit.RowIndex], column);
        };
        machines.KeyDown += async (_, e) =>
        {
            if ((configureRouting is not null || configureHostUpdates is not null || restartHost is not null) && (e.KeyCode == Keys.Apps || e.KeyCode == Keys.F10 && e.Shift))
            {
                e.Handled = e.SuppressKeyPress = true;
                if (machines.CurrentCell is { } cell)
                {
                    var bounds = machines.GetCellDisplayRectangle(cell.ColumnIndex, cell.RowIndex, true);
                    machineMenu.Show(machines, new Point(bounds.Left, bounds.Bottom));
                }
                return;
            }
            if (machines.CurrentRow is null || !(e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space && machines.CurrentCell?.ColumnIndex == 2)) return;
            e.Handled = e.SuppressKeyPress = true; await Activate(machines.CurrentRow, machines.CurrentCell?.ColumnIndex ?? 1);
        };
        search.TextChanged += (_, _) => Display();
        timer.Tick += async (_, _) => await RefreshMachines();
        animation.Tick += (_, _) =>
        {
            UpdateAnimation();
            if (!animation.Enabled) { Display(); machines.Invalidate(); return; }
            foreach (DataGridViewRow row in machines.Rows)
                if (row.Tag is NestAdminMachine host && indicators.Transferring(host)) machines.InvalidateRow(row.Index);
        };
        VisibleChanged += async (_, _) =>
        { timer.Enabled = Visible; UpdateAnimation(); if (Visible) await RefreshMachines(); };
        AppAppearance.ThemeChanged += RefreshAppearance;
        timer.Start();
    }

    private void ResizeRows()
    {
        // Semantic cells retain keyboard/accessibility actions. Painting and pointer
        // hit testing share pane geometry instead of reserving fixed name columns.
        if (machines.Columns.Count != 6) return;
        int fixedWidth = Math.Max(2, Math.Min(28, RowWidth / 8));
        foreach (int column in new[] { 0, 2, 3, 4, 5 }) machines.Columns[column].Width = fixedWidth;
        foreach (DataGridViewRow row in machines.Rows)
            if (row.Tag is NestAdminMachine host && recentDetails.TryGetValue(host.Id, out var recent) && statusDetails.TryGetValue(host.Id, out var details))
            { recent.Width = details.Width = RowWidth; row.Height = MachineHeight + details.DesiredHeight + recent.DesiredHeight; }
        PositionRecentDetails(); machines.Invalidate();
    }

    private void PaintMachine(Graphics graphics, int index, Rectangle rowBounds)
    {
        if (machines.Rows[index].Tag is not NestAdminMachine host) return;
        var geometry = RowLayout.At(rowBounds.Top);
        var state = graphics.Save();
        graphics.SetClip(new Rectangle(0, rowBounds.Top, RowWidth, MachineHeight));
        bool selected = machines.Rows[index].Selected;
        Color background = index == hoveredRow ? ControlPaint.Light(AppAppearance.Selection, .2f) : selected ? AppAppearance.Selection : AppAppearance.Background;
        using (var fill = new SolidBrush(background)) graphics.FillRectangle(fill, 0, rowBounds.Top, RowWidth, MachineHeight);
        using (var border = new Pen(AppAppearance.Border)) graphics.DrawLine(border, 0, rowBounds.Top, RowWidth, rowBounds.Top);
        var presence = Presence(host);
        Color text = AppAppearance.Text;
        void Text(string value, Rectangle bounds, Font font, Color color) => TextRenderer.DrawText(graphics, value, font, bounds, color,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        MachineStatusIndicator.Paint(graphics, geometry.Online, host.Online);
        Text(host.Name, geometry.Name, Font, presence.Controller is null ? text : AppAppearance.Online);
        var route = host.Online && host.Allowed && !host.ReviewRequired ? local.GetValueOrDefault(host.Id) : null;
        ViewerCountIcon.Paint(graphics, geometry.Viewers, ViewerDetails(host)?.Count, text);
        if (presence.BadgeActor is { } actor)
        {
            int badge = LogicalToDeviceUnits(26);
            CodexBadge.Paint(graphics, text, new Rectangle(geometry.Activity.Left + (geometry.Activity.Width - badge) / 2,
                geometry.Activity.Top + (geometry.Activity.Height - badge) / 2, badge, badge), presence.BadgeActive, actor);
        }
        if (indicators.Notification(host) is { } notification) BirdsEyeIndicators.Paint(graphics, geometry.Notice, notification.Kind);
        if (host.Online && host.Allowed && !host.ReviewRequired && route?.Verified == true)
            Text(BirdsEyeDesign.Shared.Labels["verifiedLocal"], geometry.Local, versionFont, AppAppearance.Online);
        if (indicators.Transferring(host)) PaintTransfer(graphics, new Rectangle(geometry.Name.Left, rowBounds.Top, geometry.Name.Width, geometry.Height), host);
        if (machines.Focused && machines.CurrentCell is { } cell && cell.RowIndex == index)
            ControlPaint.DrawFocusRectangle(graphics, geometry.Cell(cell.ColumnIndex), text, background);
        graphics.Restore(state);
    }

    private ViewerPresence Presence(NestAdminMachine host) => indicators.Fresh(host)
        ? new(host.Viewers ?? [], host.Controller, host.Activity) : new([], null);

    private ViewerPresence? ViewerDetails(NestAdminMachine? host) => host?.Viewers is { } viewers && indicators.Fresh(host)
        ? new(viewers, host.Controller, host.Activity) : null;

    private void ShowViewerDetails(NestAdminMachine host)
    {
        var presence = ViewerDetails(host);
        ViewerPresence? Refresh()
        {
            var next = ViewerDetails(inventory.FirstOrDefault(machine => machine.Id == host.Id));
            if (next != presence) presence = next;
            return presence;
        }
        showViewers(host.Name, presence, Refresh);
    }

    private void PaintTransfer(Graphics graphics, Rectangle bounds, NestAdminMachine host)
    {
        int left = bounds.Left + 3, width = Math.Max(0, bounds.Width - 6), height = Math.Max(2, (int)Math.Round(DeviceDpi / 96f * 3));
        if (width == 0) return;
        bool moving = animate();
        int pulse = moving ? Math.Max(1, width / 3) : width;
        double phase = indicators.TransferElapsed(host).TotalMilliseconds % 1100 / 550;
        int offset = moving ? (int)((width - pulse) * (phase <= 1 ? phase : 2 - phase)) : 0;
        using var track = new SolidBrush(AppAppearance.TabBorder);
        using var progress = new SolidBrush(AppAppearance.Accent);
        graphics.FillRectangle(track, left, bounds.Bottom - height - 5, width, height);
        graphics.FillRectangle(progress, left + offset, bounds.Bottom - height - 5, pulse, height);
    }

    private void UpdateAnimation() => animation.Enabled = Visible && animate() && machines.Rows.Cast<DataGridViewRow>()
        .Any(row => row.Tag is NestAdminMachine host && indicators.Transferring(host));

    private void RefreshAppearance(object? sender, EventArgs e)
    {
        if (IsDisposed) return;
        search.BackColor = AppAppearance.Surface;
        search.ForeColor = AppAppearance.Text;
        Display(); machines.Invalidate();
    }

    public void HoverRow(int row)
    {
        if (hoveredRow == row) return;
        int old = hoveredRow; hoveredRow = row;
        if (old >= 0 && old < machines.Rows.Count) machines.InvalidateRow(old);
        if (row >= 0 && row < machines.Rows.Count) machines.InvalidateRow(row);
    }

    private async Task RefreshMachines()
    {
        if (polling || IsDisposed || !Visible) return;
        polling = true;
        try
        {
            var reply = await read(stop.Token);
            if (IsDisposed) return;
            inventory = reply;
            indicators.Observe(reply); Display(); status.Text = $"{reply.Count(m => m.Online)} online · {reply.Length} machines";
            foreach (var removed in local.Keys.Where(id => !reply.Any(m => m.Id == id && m.Online && m.Allowed)).ToArray()) local.Remove(removed);
            foreach (var host in reply.Where(m => m.Online && m.Allowed))
            {
                local[host.Id] = await QuietLocalProbe.Shared.Check(host.LocalTarget, stop.Token);
                if (IsDisposed) return;
            }
            Display();
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            if (IsDisposed) return;
            inventory = [];
            indicators.Clear(); machines.Rows.Clear(); PositionRecentDetails(); UpdateAnimation(); status.Text = "Could not refresh Nest. " + ex.Message;
        }
        finally { polling = false; }
    }

    private void Display()
    {
        var visible = inventory.Where(m => m.Name.Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        string? selectedId = (machines.CurrentRow?.Tag as NestAdminMachine)?.Id;
        string? focusedDetails = recentDetails.FirstOrDefault(pair => pair.Value.ContainsFocus).Key;
        string? focusedStatus = statusDetails.FirstOrDefault(pair => pair.Value.ContainsFocus).Key;
        int selectedColumn = machines.CurrentCell?.ColumnIndex ?? 1;
        int scrollIndex = machines.FirstDisplayedScrollingRowIndex;
        string? scrollId = scrollIndex >= 0 ? (machines.Rows[scrollIndex].Tag as NestAdminMachine)?.Id : null;
        bool same = machines.Rows.Cast<DataGridViewRow>().Select(r => (r.Tag as NestAdminMachine)?.Id).SequenceEqual(visible.Select(m => m.Id));
        if (!same) machines.Rows.Clear();
        for (int i = 0; i < visible.Length; i++)
        {
            var host = visible[i];
            var activityPresence = Presence(host);
            var notification = indicators.Notification(host);
            object[] values = [host.Online ? "Online" : "Offline", host.Name + "\n" + VersionCaption(host), ViewerDetails(host)?.Count.ToString() ?? BirdsEyeDesign.Shared.Labels["unknownViewers"],
                activityPresence.BadgeActor is null ? "" : activityPresence.BadgeActive ? "Active Agentic connection" : "CLI activity",
                notification?.Description ?? "", local.GetValueOrDefault(host.Id)?.Verified == true ? BirdsEyeDesign.Shared.Labels["verifiedLocal"] : ""];
            if (!same) machines.Rows.Add(values); else machines.Rows[i].SetValues(values);
            var row = machines.Rows[i]; row.Tag = host;
            if (!recentDetails.TryGetValue(host.Id, out var recent))
            {
                recent = new BirdsEyeRecentDetails { Font = versionFont };
                recent.ExpansionChanged += Display; recentDetails.Add(host.Id, recent); machines.Controls.Add(recent);
            }
            if (!statusDetails.TryGetValue(host.Id, out var details))
            {
                details = new BirdsEyeStatusDetails(configureRouting is not null || configureHostUpdates is not null || restartHost is not null) { Font = versionFont };
                details.ExpansionChanged += Display;
                string id = host.Id;
                details.Settings.Click += (_, _) => ShowMachineSettings(id);
                statusDetails.Add(id, details); machines.Controls.Add(details);
            }
            var route = host.Online && host.Allowed && !host.ReviewRequired ? local.GetValueOrDefault(host.Id) : null;
            string routeText = !host.Online ? "Offline" : route?.Verified == true ? "Online · LAN" : "Online · Nest";
            if (route?.Milliseconds is { } milliseconds) routeText += $" · {milliseconds} ms";
            string controllerText = !indicators.Fresh(host) ? "Controller unavailable" :
                activityPresence.Controller is { } owner ? "Control: " + owner.Name : "No active controller";
            details.Update(host.Name, routeText, controllerText, VersionCaption(host), "Build: " + (host.HostBuild ?? "Not reported"), host.Allowed);
            recent.Update(host); recent.Width = details.Width = RowWidth;
            row.Height = MachineHeight + details.DesiredHeight + recent.DesiredHeight;
            row.Cells[1].Style.ForeColor = row.Cells[1].Style.SelectionForeColor = activityPresence.Controller is not null ? AppAppearance.Online : AppAppearance.Text;
            row.Cells[1].ToolTipText = host.Name + " · " + (!host.Allowed ? "Blocked in Nest" : activityPresence.Controller is { } controller ? $"Controlled by {controller.Name}" : "Open connection") +
                (indicators.Transferring(host) ? " · Agentic transferring files" : "") +
                "\nLast reported host version: " + (host.HostVersion ?? "Not reported") +
                "\nHost build: " + (host.HostBuild ?? "Not reported") +
                "\nLast check-in: " + (host.LastCheckIn?.ToLocalTime().ToString("g") ?? "Not reported");
            row.Cells[0].ToolTipText = (host.Online ? "Host connected to Nest" : "Host offline") +
                (host.LastCheckIn is { } seen ? "\nLast check-in: " + seen.ToLocalTime().ToString("g") : "\nNo host check-in reported");
            row.Cells[2].ToolTipText = (ViewerDetails(host) is { } viewerInfo ? $"{viewerInfo.Count} connected · {viewerInfo.Description}" : "Viewer details unavailable") + "\nClick to list connected users.";
            row.Cells[3].Style.BackColor = host.Controller?.ClientKind == "codex" ? AppAppearance.Selection : AppAppearance.Background;
            row.Cells[3].ToolTipText = activityPresence is { BadgeActor: not null } ? activityPresence.BadgeDescription : "No recent Agentic or CLI activity";
            row.Cells[4].ToolTipText = notification?.Description ?? "No notifications";
            row.Cells[5].ToolTipText = local.GetValueOrDefault(host.Id)?.Description ?? "Local route has not been verified.";
            row.Cells[5].Style.ForeColor = row.Cells[5].Style.SelectionForeColor = AppAppearance.Online;
        }
        foreach (string removed in recentDetails.Keys.Where(id => !inventory.Any(host => host.Id == id)).ToArray())
        {
            recentDetails[removed].Dispose(); recentDetails.Remove(removed);
            statusDetails[removed].Dispose(); statusDetails.Remove(removed);
        }
        if (!same && selectedId is not null)
        {
            var selected = machines.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => (row.Tag as NestAdminMachine)?.Id == selectedId);
            if (selected is not null) machines.CurrentCell = selected.Cells[selectedColumn];
        }
        if (!same && machines.Rows.Count > 0)
        {
            var anchor = scrollIndex > 0 ? machines.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => (row.Tag as NestAdminMachine)?.Id == scrollId) : null;
            machines.FirstDisplayedScrollingRowIndex = anchor?.Index ?? 0;
        }
        PositionRecentDetails();
        if (focusedDetails is not null && recentDetails.TryGetValue(focusedDetails, out var focused) && focused.Visible && !focused.ContainsFocus)
            focused.Expander.Focus();
        if (focusedStatus is not null && statusDetails.TryGetValue(focusedStatus, out var focusedInfo) && focusedInfo.Visible && !focusedInfo.ContainsFocus)
            focusedInfo.Expander.Focus();
        UpdateAnimation();
    }

    private void PositionRecentDetails()
    {
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (DataGridViewRow row in machines.Rows)
        {
            if (row.Tag is not NestAdminMachine host || !recentDetails.TryGetValue(host.Id, out var recent) ||
                !statusDetails.TryGetValue(host.Id, out var details)) continue;
            Rectangle bounds = machines.GetRowDisplayRectangle(row.Index, false);
            if (bounds.Bottom <= 0 || bounds.Top >= machines.ClientSize.Height) continue;
            shown.Add(host.Id);
            int width = Math.Max(0, machines.ClientSize.Width - (machines.Controls.OfType<VScrollBar>().Any(bar => bar.Visible) ? SystemInformation.VerticalScrollBarWidth : 0));
            details.SetBounds(0, bounds.Top + MachineHeight, width, details.DesiredHeight);
            details.Visible = true; details.BringToFront();
            recent.SetBounds(0, details.Bottom, width, recent.DesiredHeight);
            recent.Visible = true; recent.BringToFront();
        }
        foreach (var pair in recentDetails) if (!shown.Contains(pair.Key)) pair.Value.Visible = false;
        foreach (var pair in statusDetails) if (!shown.Contains(pair.Key)) pair.Value.Visible = false;
    }

    private void ShowMachineSettings(string id)
    {
        if (opening || !statusDetails.TryGetValue(id, out var details)) return;
        var row = machines.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => r.Tag is NestAdminMachine host && host.Id == id && host.Allowed);
        if (row is null) return;
        machines.CurrentCell = row.Cells[1];
        machineMenu.Show(details.Settings, new Point(0, details.Settings.Height));
    }

    internal static string VersionCaption(NestAdminMachine host)
    {
        string? version = host.HostVersion;
        var labels = BirdsEyeDesign.Shared.Labels;
        if (string.IsNullOrWhiteSpace(version)) return labels["unknownVersion"];
        string brief = version.Split('+', 2)[0];
        return (host.Online ? labels["versionPrefix"] : labels["offlineVersionPrefix"]) + brief;
    }

    private async Task Activate(DataGridViewRow row, int column)
    {
        if (opening || row.Tag is not NestAdminMachine host) return;
        if (column == 5) { status.Text = host.Name + " · " + (local.GetValueOrDefault(host.Id)?.Description ?? "Local route has not been verified."); return; }
        if (column == 4)
        { if (indicators.Notification(host) is { } notification) status.Text = host.Name + " · " + notification.Description; return; }
        if (column == 2)
        {
            opening = true;
            try { ShowViewerDetails(host); }
            finally { opening = false; }
            return;
        }
        if (!host.Allowed || !host.Online) { status.Text = host.Allowed ? "This machine is offline." : "This machine is blocked in Nest."; return; }
        opening = true;
        try
        {
            if (column == 3 && Presence(host).Controller is { ClientKind: "codex", AgentThread: not null }) await chat(host); else await connect(host);
            if (!IsDisposed) { indicators.Succeeded(host.Id); Display(); }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        { if (!IsDisposed) { indicators.Failed(host.Id, "Could not open connection or chat. " + ex.Message); Display(); status.Text = ex.Message; } }
        finally { opening = false; }
    }

    private async Task ConfigureRouting(NestAdminMachine host)
    {
        if (opening || !host.Allowed || configureRouting is null) return;
        opening = true;
        try { await configureRouting(host); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        { if (!IsDisposed) status.Text = "Could not change connection routing. " + ex.Message; }
        finally { opening = false; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        { AppAppearance.ThemeChanged -= RefreshAppearance; machineMenu.Dispose(); timer.Dispose(); animation.Dispose(); versionFont.Dispose(); rowTip.Dispose(); indicators.Clear(); stop.Cancel(); stop.Dispose(); }
        base.Dispose(disposing);
    }
}
