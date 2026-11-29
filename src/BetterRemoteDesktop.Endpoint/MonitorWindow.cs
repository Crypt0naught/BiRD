using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow : Form
{
    private static Color Ink => AppAppearance.Text;
    private static Color Muted => AppAppearance.Muted;
    private static Color Surface => AppAppearance.Surface;
    private readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(5) };
    private readonly DataGridView connections = Grid();
    private readonly DataGridView accounts = Grid();
    private readonly DataGridView reservations = Grid();
    private readonly DataGridView seeds = Grid();
    private readonly Label service = new() { AutoSize = true, Text = "●  Connecting to Nest", ForeColor = Muted };
    private readonly Label relaySummary = new() { AutoSize = true, ForeColor = Muted };
    private readonly Label accountSummary = new() { AutoSize = true, ForeColor = Muted };
    private readonly Label reservationSummary = new() { AutoSize = true, ForeColor = Muted };
    private readonly Label seedSummary = new() { AutoSize = true, ForeColor = Muted };
    private readonly Label feedback = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Muted };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 3000 };
    private readonly TableLayoutPanel navigation = new() { Dock = DockStyle.Top, AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, AccessibleName = "Nest navigation" };
    private readonly Panel pageHost = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    private Panel? activePage;
    private Func<Task>? refreshPage;
    private readonly Button ban;
    private readonly Button reset;
    private readonly Button changeRole;
    private readonly Button collaborationAccess;
    private RadioButton? agenticNavButton, reservationsNavButton;
    private Button? emergencyKillButton;
    private bool agenticEnabled = true;
    private bool wireGuardEnabled = true;
    private bool quicRelayEnabled = true;
    private bool mediaHubEnabled = false;
    private readonly Image mark;
    private readonly Icon windowIcon;
    private bool busy;
    private readonly string stateDirectory;
    private readonly string configurationPath;
    private readonly bool previewMode;
    protected override bool ShowWithoutActivation => previewMode;
    private sealed class NestAdminRequestException(string message) : IOException(message);

    public MonitorWindow(string configPath, int port, bool preview = false)
    {
        stateDirectory = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        configurationPath = Path.GetFullPath(configPath);
        previewMode = preview;
        Text = "Nest | BiRD Remote Desktop";
        ClientSize = new Size(1200, 700);
        MinimumSize = new Size(900, 550);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10);
        BackColor = AppAppearance.Background;
        ForeColor = Ink;
        client.BaseAddress = new Uri($"http://127.0.0.1:{port}");
        var loadedConfig = EndpointConfig.Load(configPath);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loadedConfig.AdminKey);
        agenticEnabled = loadedConfig.AgenticEnabled ?? true;
        wireGuardEnabled = loadedConfig.WireGuardEnabled ?? true;
        quicRelayEnabled = loadedConfig.QuicRelayEnabled ?? true;
        mediaHubEnabled = loadedConfig.MediaHubEnabled ?? false;

        var assembly = typeof(MonitorWindow).Assembly;
        using (var stream = assembly.GetManifestResourceStream("NestMark.png")!)
        using (var source = Image.FromStream(stream)) mark = new Bitmap(source);
        using (var stream = assembly.GetManifestResourceStream("Nest.ico")!) windowIcon = new Icon(stream);
        Icon = windowIcon;

        var shell = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22, 16, 22, 10), ColumnCount = 1, RowCount = 3 };
        shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 124));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        Controls.Add(shell);
        shell.Controls.Add(Header(port, preview), 0, 0);
        var workspace = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 2, RowCount = 1 };
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 174));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var sidebar = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sidebar.Controls.Add(navigation);
        workspace.Controls.Add(sidebar, 0, 0);
        workspace.Controls.Add(pageHost, 1, 0);
        navigation.BackColor = AppAppearance.Background;
        shell.Controls.Add(workspace, 0, 1);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var android = Action("Install Android client…", InstallAndroidClient);
        android.AccessibleName = "Install Android phone or TV client over USB or Wi-Fi";
        footer.Controls.Add(android, 0, 0); footer.Controls.Add(feedback, 1, 0);
        shell.Controls.Add(footer, 0, 2);

        AddColumns(connections, ("Connection", 24), ("Host ID", 23), ("Role", 10), ("Peer address", 16), ("State", 10), ("Connected UTC", 17));
        LinkMachine(connections, 1, row => row.Cells[1].Value as string);
        AddColumns(accounts, ("Username", 24), ("Role", 10), ("Account status", 17), ("Password", 19), ("Saved hosts", 12), ("Collaboration", 18));
        var relayTools = Toolbar();
        relayTools.Controls.AddRange([
            Action("Disconnect", () => SelectedRelay("disconnect", 0)),
            Action("Ban host", () => SelectedRelay("ban", 1)),
            Action("Allow host…", () => EnterHost("allow", "Allow host")),
            Action("Remove allowed host…", () => EnterHost("unallow", "Remove allowed host")),
            Action("Unban host…", () => EnterHost("unban", "Unban host")),
            Action("Enable allowlist", () => RelayAction(new AdminCommand("allow-only", "true"))),
            Action("Disable allowlist", () => RelayAction(new AdminCommand("allow-only", "false")))
        ]);
        AddPage(Page("Relay", "Live connections", relaySummary, relayTools, connections), () => ReadRelay(new AdminCommand("status")));
        AddPage(ConfigurationPage(), ReadConfiguration);
        AddPage(WireGuardPage(), ReadWireGuard);

        var accountTools = Toolbar();
        ban = Action("Ban account", ChangeBan);
        reset = Action("Reset password…", ResetPassword, primary: true);
        changeRole = Action("Change role…", ChangeRole);
        collaborationAccess = Action("Allow collaboration", () =>
        {
            if (SelectedAccount is not { } account) return Task.CompletedTask;
            return RunRequest(async () => { await ReadAccounts(new NestAdminCommand(
                account.Collaboration ? "collaboration-disable" : "collaboration-enable", account.Username)); });
        });
        accountTools.Controls.AddRange([changeRole, reset, ban, collaborationAccess, Action("Refresh", RefreshDashboard)]);
        accounts.SelectionChanged += (_, _) => UpdateActions();
        AddPage(Page("Accounts", "Nest accounts", accountSummary, accountTools, accounts), () => ReadAccounts(new NestAdminCommand("list")));
        agenticNavButton = AddPage(CodexPage(), ReadCodexPanel);
        AddPage(DownloadsPage(), () => ReadDownloads(new NestDownloadCommand("status")));
        AddColumns(reservations, ("Machine", 21), ("Enrollment", 25), ("Type", 9), ("Check-in", 12), ("Reserved by", 16), ("Expires", 17));
        LinkMachine(reservations, 0, row => (row.Tag as NestMachine)?.Id);
        var reservationTools = Toolbar();
        reservationTools.Controls.AddRange([Action("Revoke reservation…", RevokeReservation), Action("Refresh", RefreshDashboard)]);
        reservationsNavButton = AddPage(Page("Reservations", "Machine reservations", reservationSummary, reservationTools, reservations),
            () => ReadReservations(new NestCommand("machines")));
        AddColumns(seeds, ("Machine", 26), ("Access ID", 25), ("Account", 18), ("Status", 13), ("Expires", 18));
        LinkMachine(seeds, 0, row => (row.Tag as BirdSeedAccess)?.HostId);
        var seedTools = Toolbar();
        seedTools.Controls.AddRange([Action("Issue Bird Seed…", IssueSeed, primary: true),
            Action("Revoke access…", RevokeSeed), Action("Refresh", RefreshDashboard)]);
        AddPage(Page("Bird Seeds", "Bird Seeds and account access", seedSummary, seedTools, seeds), () => ReadSeeds(new NestCommand("seeds")));
        AddPage(NewEnrollmentsPage(), () => ReadEnrollments(new NestEnrollmentCommand("list")));
        AddPage(NewEnrollmentsPage(includeAssigned: true), () => ReadEnrollments(new NestEnrollmentCommand("list", IncludeAssigned: true)));
        AddPage(EnrollmentRequestsPage(), ReadDeploymentRequests);
        AddPage(BackupPage(), ReadBackupSettings);
        AddPage(DiagnosticsPage(), ReadDiagnostics);
        ((RadioButton)navigation.Controls[0]).Checked = true;
        timer.Tick += async (_, _) => await RefreshDashboard(background: true);
        Shown += async (_, _) =>
        {
            if (!preview)
            {
                timer.Start();
                await RefreshDashboard();
                try
                {
                    var dep = await DeploymentRequest(new("status"));
                    if (!IsDisposed) ApplyEmergencyState(dep.AgenticEnabled, dep.WireGuardEnabled, dep.QuicRelayEnabled, dep.MediaHubEnabled);
                }
                catch { }
            }
        };
        FormClosed += (_, _) => { timer.Dispose(); client.Dispose(); mark.Dispose(); windowIcon.Dispose(); emergencyToolTip.Dispose(); };
        bool closingViewer = false;
        FormClosing += async (_, e) =>
        {
            if (closingViewer || nestViewer is not { IsDisposed: false } viewer) return;
            e.Cancel = true; closingViewer = true;
            await viewer.CloseWorkspace(); viewer.Close(); Close();
        };
        ApplyAgenticVisibility(agenticEnabled);
        UpdateActions();

        RadioButton AddPage(Panel page, Func<Task>? refresh = null)
        {
            pageHost.Controls.Add(page);
            var item = new RadioButton
            {
                Text = page.Text, Appearance = Appearance.Button, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleLeft,
                Dock = DockStyle.Fill, AutoSize = true, MinimumSize = new Size(0, 34), Padding = new Padding(12, 0, 5, 0),
                Margin = new Padding(0, 0, 3, 0), UseVisualStyleBackColor = false, AutoEllipsis = true
            };
            item.FlatAppearance.BorderSize = 0;
            void UpdateColors()
            {
                item.BackColor = item.Checked ? AppAppearance.Selection : AppAppearance.Background;
                item.ForeColor = item.Checked ? AppAppearance.SelectedText : Ink;
                item.FlatAppearance.CheckedBackColor = item.FlatAppearance.MouseOverBackColor = AppAppearance.Selection;
            }
            UpdateColors();
            EventHandler themeChanged = (_, _) => UpdateColors();
            AppAppearance.ThemeChanged += themeChanged;
            item.Disposed += (_, _) => AppAppearance.ThemeChanged -= themeChanged;
            item.CheckedChanged += async (_, _) =>
            {
                UpdateColors();
                if (!item.Checked) return;
                activePage?.Hide();
                activePage = page;
                refreshPage = refresh;
                page.Show();
                if (Visible && !preview) await RefreshDashboard();
            };
            navigation.Controls.Add(item, 0, navigation.RowCount++);
            return item;
        }
    }

    private void ApplyAgenticVisibility(bool enabled)
    {
        agenticEnabled = enabled;
        if (agenticNavButton is not null) agenticNavButton.Visible = enabled;
        if (reservationsNavButton is not null) reservationsNavButton.Visible = enabled;
        collaborationAccess.Visible = enabled;
        if (accounts.Columns.Count > 5) accounts.Columns[5].Visible = enabled;
        if (enrolledMachines.Columns.Count > 8) enrolledMachines.Columns[8].Visible = enabled;
        if (newEnrollments.Columns.Count > 8) newEnrollments.Columns[8].Visible = enabled;
        if (!enabled && ((agenticNavButton is { Checked: true }) || (reservationsNavButton is { Checked: true })))
            ((RadioButton)navigation.Controls[0]).Checked = true;
    }

    private Control Header(int port, bool preview)
    {
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(14, 8, 14, 8),
            ColumnCount = 5, RowCount = 1, Margin = new Padding(0, 0, 0, 12) };
        AppAppearance.RoundCorners(header, 14);
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
        header.Controls.Add(new PictureBox { Image = mark, SizeMode = PictureBoxSizeMode.Zoom, Dock = DockStyle.Fill, TabStop = false,
            Margin = new Padding(3, 3, 3, 29) }, 0, 0);
        var labels = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            Padding = new Padding(9, 18, 10, 0) };
        labels.Controls.Add(new Label { Text = "Nest", Font = new Font("Segoe UI", 25, FontStyle.Bold), AutoSize = true,
            ForeColor = Ink, Margin = new Padding(3, 3, 3, 1) });
        labels.Controls.Add(new Label { Text = "BiRD Remote Desktop endpoint", AutoSize = true,
            ForeColor = Muted, Margin = new Padding(3, 1, 3, 3) });
        header.Controls.Add(labels, 1, 0);
        var headerActions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(6, 0, 6, 8),
            Padding = Padding.Empty
        };
        var birdsEyeButton = new Button
        {
            Text = "Bird's Eye ↗",
            AutoSize = true,
            Margin = new Padding(0, 0, 8, 0),
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            AccessibleName = "Open Bird's Eye Viewer"
        };
        AppAppearance.StyleButton(birdsEyeButton, primary: true);
        birdsEyeButton.MinimumSize = new Size(0, 38);
        birdsEyeButton.Padding = new Padding(11, 0, 11, 0);
        birdsEyeButton.Click += (_, _) => OpenBirdsEye(preview);
        headerActions.Controls.Add(birdsEyeButton);
        emergencyKillButton = CreateEmergencyKillButton(preview);
        headerActions.Controls.Add(emergencyKillButton);
        header.Controls.Add(headerActions, 2, 0);
        var health = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(9, 14, 4, 0) };
        health.Controls.Add(service);
        health.Controls.Add(new Label { Text = $"Local administration  ·  {port}", AutoSize = true, ForeColor = Muted });
        header.Controls.Add(health, 3, 0);
        header.Controls.Add(AppAppearance.ThemeToggle(this), 4, 0);
        return header;
    }

    private static Panel Page(string title, string heading, Label summary, Control tools, Control grid)
    {
        var page = new Panel { Text = title, Dock = DockStyle.Fill, BackColor = Surface, Visible = false };
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(13), ColumnCount = 1, RowCount = 4 };
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.Controls.Add(new Label { Text = heading, Font = new Font("Segoe UI", 15, FontStyle.Bold), AutoSize = true, ForeColor = Ink });
        content.Controls.Add(summary);
        content.Controls.Add(tools);
        content.Controls.Add(grid);
        page.Controls.Add(content);
        return page;
    }

    private static FlowLayoutPanel Toolbar() => new()
        { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(0, 8, 0, 9) };

    private static Button Action(string label, Func<Task> action, bool primary = false)
    {
        var button = new Button { Text = label, AutoSize = true };
        AppAppearance.StyleButton(button, primary);
        button.Click += async (_, _) => await action();
        return button;
    }

    private static DataGridView Grid() => new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, BackgroundColor = Surface,
        BorderStyle = BorderStyle.None, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
        GridColor = AppAppearance.Border, EnableHeadersVisualStyles = false,
        ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = AppAppearance.Background, ForeColor = Muted,
            SelectionBackColor = AppAppearance.Background, SelectionForeColor = Muted, Padding = new Padding(6) },
        DefaultCellStyle = new DataGridViewCellStyle { BackColor = Surface, ForeColor = Ink, SelectionBackColor = AppAppearance.Selection,
            SelectionForeColor = AppAppearance.SelectedText, Padding = new Padding(6, 0, 6, 0) },
        AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle { BackColor = AppAppearance.Background },
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
        RowTemplate = { Height = 33 }
    };

    private static void AddColumns(DataGridView grid, params (string Name, int Width)[] columns)
    {
        foreach (var (name, width) in columns)
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, FillWeight = width, SortMode = DataGridViewColumnSortMode.NotSortable });
    }

    private NestAccountInfo? SelectedAccount => accounts.SelectedRows.Count == 1 ? accounts.SelectedRows[0].Tag as NestAccountInfo : null;

    private void UpdateActions()
    {
        var selected = SelectedAccount;
        ban.Text = selected is { Banned: true } ? "Unban account" : "Ban account";
        changeRole.Enabled = ban.Enabled = reset.Enabled = selected is not null && !busy;
        collaborationAccess.Text = selected is { Collaboration: true } ? "Disable collaboration" : "Allow collaboration";
        collaborationAccess.Enabled = selected is not null && !busy;
        UpdateDownloadActions();
        UpdateDeploymentRequestActions();
        UpdateCodexActions();
    }

    private static void RestoreSelection(DataGridView grid, Func<DataGridViewRow, bool> match)
    {
        grid.ClearSelection();
        foreach (DataGridViewRow row in grid.Rows)
        {
            if (match(row))
            {
                var firstVisible = row.Cells.Cast<DataGridViewCell>().FirstOrDefault(c => c.Visible);
                if (firstVisible is not null) grid.CurrentCell = firstVisible;
                row.Selected = true;
                break;
            }
        }
    }

    private Task RefreshDashboard() => RefreshDashboard(background: false);
    private Task RefreshDashboard(bool background) => refreshPage is { } refresh ? RunRequest(refresh, background) : Task.CompletedTask;
    private Task RevokeSeed()
    {
        if (seeds.SelectedRows.Count != 1 || seeds.SelectedRows[0].Tag is not BirdSeedAccess seed) return Task.CompletedTask;
        string recipient = seed.Owner is { } account ? $" for {account}" : "";
        string message = seed.Mode == "presentation" ? $"Revoke the Presentation Seed and disconnect its viewers from {seed.Machine}?"
            : $"Revoke access{recipient} to {seed.Machine}?";
        if (MessageBox.Show(this, message, "Revoke access",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return Task.CompletedTask;
        return RunRequest(() => ReadSeeds(new NestCommand("seed-revoke", Id: seed.Id)));
    }

    private async Task ReadSeeds(NestCommand command)
    {
        var response = await Post<NestCommand, BirdSeedAdminReply>("/admin/seeds", command);
        if (IsDisposed) return;
        Guid? selected = seeds.SelectedRows.Count == 1 ? (seeds.SelectedRows[0].Tag as BirdSeedAccess)?.Id : null;
        int scroll = seeds.FirstDisplayedScrollingRowIndex;
        bool same = seeds.Rows.Cast<DataGridViewRow>().Select(r => (r.Tag as BirdSeedAccess)?.Id)
            .SequenceEqual(response.Access.Select(s => (Guid?)s.Id));
        if (!same) seeds.Rows.Clear();
        for (int i = 0; i < response.Access.Length; i++)
        {
            var seed = response.Access[i];
            string state = seed.Mode switch
            {
                "presentation" => "Presentation · view only",
                "codex" => "Agentic · claimed",
                "codex-pending" => "Agentic · unclaimed",
                _ => seed.Managed ? "Granted" : seed.Owner is null ? "Pending" : "Redeemed"
            };
            object[] values = [seed.Machine, seed.Id, seed.Owner ?? "", state,
                seed.Expires?.LocalDateTime.ToString("g") ?? ""];
            int row = same ? i : seeds.Rows.Add(values);
            if (same) seeds.Rows[row].SetValues(values);
            seeds.Rows[row].Tag = seed;
        }
        if (!same)
        {
            RestoreSelection(seeds, row => selected is not null && (row.Tag as BirdSeedAccess)?.Id == selected);
            if (scroll >= 0 && seeds.Rows.Count > 0) seeds.FirstDisplayedScrollingRowIndex = Math.Min(scroll, seeds.Rows.Count - 1);
        }
        int pending = response.Access.Count(s => s.Mode is null or "codex-pending" && s.Owner is null);
        seedSummary.Text = $"{response.Access.Length - pending} active  ·  {pending} pending";
    }
    private Task RevokeReservation()
    {
        if (reservations.SelectedRows.Count != 1 || reservations.SelectedRows[0].Tag is not NestMachine { ReservationId: { } id } machine)
            return Task.CompletedTask;
        if (MessageBox.Show(this, $"Revoke the reservation on {machine.Name}? A running job will be stopped.",
            "Revoke reservation", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return Task.CompletedTask;
        return RunRequest(() => ReadReservations(new NestCommand("reservation-revoke", HostId: machine.Id, Id: id)));
    }

    private async Task ReadReservations(NestCommand command)
    {
        var response = await Post<NestCommand, NestReply>("/admin/reservations", command);
        if (IsDisposed) return;
        string? selected = reservations.SelectedRows.Count == 1 ? (reservations.SelectedRows[0].Tag as NestMachine)?.Id : null;
        int scroll = reservations.FirstDisplayedScrollingRowIndex;
        var machines = response.Machines ?? [];
        bool same = reservations.Rows.Cast<DataGridViewRow>().Select(r => (r.Tag as NestMachine)?.Id)
            .SequenceEqual(machines.Select(m => m.Id));
        if (!same) reservations.Rows.Clear();
        for (int i = 0; i < machines.Length; i++)
        {
            var machine = machines[i];
            object[] values = [machine.Name, machine.Id, machine.Kind, machine.Online ? "Online" : "Offline",
                machine.ReservedBy ?? "Available", machine.ReservedUntil?.LocalDateTime.ToString("g") ?? ""];
            int row = same ? i : reservations.Rows.Add(values);
            if (same) reservations.Rows[row].SetValues(values);
            reservations.Rows[row].Tag = machine;
        }
        if (!same)
        {
            RestoreSelection(reservations, row => selected is not null && (row.Tag as NestMachine)?.Id == selected);
            if (scroll >= 0 && reservations.Rows.Count > 0) reservations.FirstDisplayedScrollingRowIndex = Math.Min(scroll, reservations.Rows.Count - 1);
        }
        reservationSummary.Text = $"{machines.Length} machines  ·  {machines.Count(m => m.Online)} online  ·  {machines.Count(m => m.ReservedUntil is not null)} reserved";
    }
    private Task RelayAction(AdminCommand command) => RunRequest(() => ReadRelay(command));
    private Task SelectedRelay(string op, int index) => connections.SelectedRows.Count == 1
        ? RelayAction(new AdminCommand(op, (string)connections.SelectedRows[0].Cells[index].Value!)) : Task.CompletedTask;
    private Task EnterHost(string op, string title)
    {
        string id = Microsoft.VisualBasic.Interaction.InputBox("Host ID", title);
        return string.IsNullOrWhiteSpace(id) ? Task.CompletedTask : RelayAction(new AdminCommand(op, id.Trim()));
    }

    private Task ChangeBan()
    {
        if (SelectedAccount is not { } account) return Task.CompletedTask;
        if (!account.Banned && MessageBox.Show(this, $"Ban {account.Username} and end their Nest account sessions?",
            "Ban Nest account", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return Task.CompletedTask;
        return RunRequest(async () => { await ReadAccounts(new NestAdminCommand(account.Banned ? "unban" : "ban", account.Username)); });
    }

    private Task ResetPassword()
    {
        if (SelectedAccount is not { } account ||
            MessageBox.Show(this, $"Reset the password for {account.Username}? Their existing Nest sign-ins will end.",
                "Reset Nest password", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return Task.CompletedTask;
        return RunRequest(async () =>
        {
            var reply = await ReadAccounts(new NestAdminCommand("reset", account.Username));
            if (!IsDisposed && reply.TemporaryPassword is { } temporary)
                ShowCopyableValue($"Temporary password for {account.Username}", "The account owner must choose a new password at sign-in.",
                    temporary, "Copy password");
        });
    }

    private void ShowCopyableValue(string title, string description, string text, string copyLabel, bool multiline = false)
    {
        using var dialog = new Form { Text = title, StartPosition = FormStartPosition.CenterParent,
            Font = Font, ClientSize = multiline ? new Size(675, 480) : new Size(510, 155), FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false };
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16) };
        var value = new TextBox { Text = text, ReadOnly = true, Dock = DockStyle.Fill, Multiline = multiline,
            Height = multiline ? 350 : 25, ScrollBars = multiline ? ScrollBars.Vertical : ScrollBars.None };
        var result = new Label { AutoSize = true, LiveSetting = System.Windows.Forms.Automation.AutomationLiveSetting.Polite };
        panel.Controls.Add(new Label { Text = description, AutoSize = true });
        panel.Controls.Add(value);
        panel.Controls.Add(Action(copyLabel, () => { Copy(value.Text); return Task.CompletedTask; }, primary: true));
        panel.Controls.Add(result);
        value.KeyDown += (_, e) =>
        {
            if (!e.Control || e.Alt || e.Shift || e.KeyCode is not (Keys.C or Keys.Insert) || value.SelectionLength == 0) return;
            e.SuppressKeyPress = true;
            Copy(value.SelectedText);
        };
        dialog.Shown += (_, _) => { value.Focus(); value.SelectAll(); };
        dialog.Controls.Add(panel);
        dialog.ShowDialog(this);

        void Copy(string selection)
        {
            try
            {
                Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, selection), copy: true, retryTimes: 10, retryDelay: 60);
                result.Text = "Copied to this computer’s clipboard.";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                result.Text = "Windows clipboard is unavailable. Try again or type the value.";
                value.Focus();
                value.SelectAll();
            }
        }
    }

    private async Task RunRequest(Func<Task> action, bool background = false)
    {
        if (busy || IsDisposed) return;
        busy = true;
        if (!background) UpdateActions();
        string previousFeedback = feedback.Text;
        try
        {
            await action();
            if (!IsDisposed)
            {
                service.Text = "●  Endpoint online";
                service.ForeColor = AppAppearance.Online;
                if (feedback.Text == previousFeedback) feedback.Text = "Refreshed " + DateTime.Now.ToString("t");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or TaskCanceledException or ObjectDisposedException)
        {
            if (!IsDisposed)
            {
                service.Text = "●  Check endpoint";
                service.ForeColor = Color.FromArgb(150, 75, 16);
                feedback.Text = ex is NestAdminRequestException ? ex.Message :
                    "Request failed. Check the service and the local administration settings.";
            }
        }
        finally { busy = false; if (!IsDisposed) UpdateActions(); }
    }

    private async Task ReadRelay(AdminCommand command)
    {
        var data = await Post<AdminCommand, JsonElement>("/admin", command);
        if (IsDisposed) return;
        string? selected = connections.SelectedRows.Count == 1 ? (string?)connections.SelectedRows[0].Cells[0].Value : null;
        int scroll = connections.FirstDisplayedScrollingRowIndex;
        var peers = data.GetProperty("connections").EnumerateArray().ToArray();
        bool same = connections.Rows.Cast<DataGridViewRow>().Select(r => (string?)r.Cells[0].Value)
            .SequenceEqual(peers.Select(p => p.GetProperty("id").ToString()));
        if (!same) connections.Rows.Clear();
        for (int i = 0; i < peers.Length; i++)
        {
            object[] values = new[] { "id", "host", "role", "address", "state", "since" }.Select(k => (object)peers[i].GetProperty(k).ToString()).ToArray();
            if (same) connections.Rows[i].SetValues(values);
            else connections.Rows.Add(values);
        }
        if (!same)
        {
            RestoreSelection(connections, row => selected is not null && (string?)row.Cells[0].Value == selected);
            if (scroll >= 0 && connections.Rows.Count > 0) connections.FirstDisplayedScrollingRowIndex = Math.Min(scroll, connections.Rows.Count - 1);
        }
        relaySummary.Text = $"{connections.Rows.Count} connections  ·  Allowlist {(data.GetProperty("allowOnly").GetBoolean() ? "enabled" : "disabled")}  ·  {data.GetProperty("deny").GetArrayLength()} banned hosts";
    }

    private async Task<NestAdminReply> ReadAccounts(NestAdminCommand command)
    {
        var reply = await Post<NestAdminCommand, NestAdminReply>("/admin/accounts", command);
        if (IsDisposed) return reply;
        string? selected = SelectedAccount?.Username;
        int scroll = accounts.FirstDisplayedScrollingRowIndex;
        bool same = accounts.Rows.Cast<DataGridViewRow>().Select(r => (r.Tag as NestAccountInfo)?.Username)
            .SequenceEqual(reply.Accounts.Select(a => a.Username));
        if (!same) accounts.Rows.Clear();
        for (int i = 0; i < reply.Accounts.Length; i++)
        {
            var account = reply.Accounts[i];
            object[] values = [account.Username, NestProtocol.RoleDisplayName(account.Role), account.Banned ? "Banned" : "Active",
                account.MustChange ? "Change required" : "Set", account.SavedHosts, account.Collaboration ? "Allowed" : "Disabled"];
            int index = same ? i : accounts.Rows.Add(values);
            if (same) accounts.Rows[index].SetValues(values);
            accounts.Rows[index].Tag = account;
        }
        if (!same)
        {
            RestoreSelection(accounts, row => selected is not null && (row.Tag as NestAccountInfo)?.Username == selected);
            if (scroll >= 0 && accounts.Rows.Count > 0) accounts.FirstDisplayedScrollingRowIndex = Math.Min(scroll, accounts.Rows.Count - 1);
        }
        accountSummary.Text = $"{reply.Accounts.Length} accounts  ·  {reply.Accounts.Count(a => a.Banned)} banned  ·  {reply.Accounts.Sum(a => a.SavedHosts)} saved hosts";
        return reply;
    }

    private async Task<TReply> Post<TCommand, TReply>(string path, TCommand command)
    {
        using var response = await client.PostAsJsonAsync(path, command, Wire.Json);
        if (!response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType == "application/json" &&
            await response.Content.ReadFromJsonAsync<NestReply>(Wire.Json) is { Error: { Length: > 0 and <= 200 } message })
        {
            if (command is NestCommand { Op: "message-reply" } && response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound)
                throw new NestHumanReplyRejectedException(message);
            throw new NestAdminRequestException(message);
        }
        if (command is NestCommand { Op: "message-reply" } && response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound)
            throw new NestHumanReplyRejectedException("Nest rejected the reply before sending it.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TReply>(Wire.Json) ?? throw new IOException("Nest returned no data.");
    }
}
