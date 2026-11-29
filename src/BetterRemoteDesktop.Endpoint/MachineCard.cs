using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed class MachineCard : Form
{
    private NestEnrollmentInfo machine;
    private readonly TextBox name = new() { Dock = DockStyle.Fill, MaxLength = 80, AccessibleName = "Machine name" };
    private readonly ComboBox kind = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Machine type" };
    private readonly CheckBox excluded = new() { Text = "Not For Agentic", AutoSize = true, AccessibleName = "Not For Agentic" };
    private readonly TextBox tags = new() { Dock = DockStyle.Fill, MaxLength = 272, AccessibleName = "Worker tags" };
    private readonly Label heading = new() { AutoSize = true, Font = new Font("Segoe UI", 19, FontStyle.Bold) };
    private readonly Label status = new() { AutoSize = true };
    private readonly TextBox details = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, AccessibleName = "Machine details" };
    private readonly ListBox users = new() { Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = "Users with access" };
    private readonly Label accessHint = new() { AutoSize = true };
    private readonly Label feedback = new() { AutoSize = true, MaximumSize = new Size(625, 0), AccessibleName = "Machine settings result" };
    private readonly Button save = Button("Save settings", true), addUser = Button("Add user…"), codex = Button("Open Agentic panel…"), remove = Button("Remove machine…");
    private readonly Button revokeUser = Button("Remove access…");
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 3000 };
    private readonly bool agenticEnabled;
    private bool working;

    internal MachineCard(NestEnrollmentInfo initial, Func<Task<NestEnrollmentInfo>> read,
        Func<NestEnrollmentCommand, Task<NestEnrollmentInfo>> update,
        Func<IWin32Window, Task> grant, Func<NestEnrollmentInfo, string, IWin32Window, Task<bool>> revoke, Func<Task> openCodex,
        Func<IWin32Window, Task<bool>>? removeMachine = null, bool agenticEnabled = true)
    {
        this.agenticEnabled = agenticEnabled;
        machine = initial;
        Text = $"Machine · {initial.Name}";
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(690, 620);
        MinimumSize = new Size(620, 550);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        BackColor = AppAppearance.Surface;
        ForeColor = AppAppearance.Text;
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22), ColumnCount = 1, RowCount = 5 };
        root.RowStyles.Add(new(SizeType.AutoSize)); root.RowStyles.Add(new(SizeType.AutoSize));
        root.RowStyles.Add(new(SizeType.Percent, 100)); root.RowStyles.Add(new(SizeType.AutoSize)); root.RowStyles.Add(new(SizeType.AutoSize));
        root.Controls.Add(heading); root.Controls.Add(status);
        var tabs = new TabControl { Dock = DockStyle.Fill, Margin = new Padding(0, 16, 0, 12) };
        var overview = new TabPage("Overview") { Padding = new Padding(14), BackColor = AppAppearance.Surface };
        var overviewLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        overviewLayout.RowStyles.Add(new(SizeType.Percent, 100)); overviewLayout.RowStyles.Add(new(SizeType.AutoSize));
        details.BackColor = AppAppearance.Surface; details.ForeColor = AppAppearance.Text;
        overviewLayout.Controls.Add(details);
        codex.Visible = agenticEnabled;
        overviewLayout.Controls.Add(codex); overview.Controls.Add(overviewLayout);
        var settings = new TabPage("Settings") { Padding = new Padding(14), BackColor = AppAppearance.Surface };
        var fields = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
        fields.ColumnStyles.Add(new(SizeType.Absolute, 125)); fields.ColumnStyles.Add(new(SizeType.Percent, 100));
        kind.Items.AddRange(["Desktop (unspecified)", "Physical", "VM"]);
        Field("Machine name", name); Field("Machine type", kind);
        if (agenticEnabled)
        {
            Field("Worker access", excluded); Field("Worker tags", tags);
            var note = new Label { Text = "Not For Agentic blocks worker discovery, reservations, jobs and Agentic Seeds. Saving ends existing worker reservations and Agentic Seed access. Ordinary user access stays available.",
                AutoSize = true, MaximumSize = new Size(555, 0), Margin = new Padding(3, 16, 3, 10) };
            fields.Controls.Add(note, 0, fields.RowCount); fields.SetColumnSpan(note, 2); fields.RowCount++;
        }
        settings.Controls.Add(fields);
        var access = new TabPage("Access") { Padding = new Padding(14), BackColor = AppAppearance.Surface };
        var accessLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        accessLayout.RowStyles.Add(new(SizeType.AutoSize)); accessLayout.RowStyles.Add(new(SizeType.Percent, 100)); accessLayout.RowStyles.Add(new(SizeType.AutoSize));
        var accessActions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        accessActions.Controls.AddRange([addUser, revokeUser]);
        accessLayout.Controls.Add(accessHint); accessLayout.Controls.Add(users); accessLayout.Controls.Add(accessActions); access.Controls.Add(accessLayout);
        tabs.TabPages.AddRange([overview, settings, access]); root.Controls.Add(tabs);
        root.Controls.Add(feedback);
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var close = Button("Close"); close.DialogResult = DialogResult.Cancel;
        actions.Controls.AddRange([close, save, remove]); root.Controls.Add(actions);
        remove.Visible = removeMachine is not null;
        Controls.Add(root); CancelButton = close;
        LoadSettings(initial); ShowSnapshot(initial);
        save.Click += async (_, _) => await Work(async () =>
        {
            var requested = new NestEnrollmentCommand("settings", machine.Id,
                tags.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), true,
                name.Text.Trim(), kind.SelectedIndex switch { 1 => "physical", 2 => "vm", _ => null }, excluded.Checked);
            var result = await update(requested);
            if (IsDisposed) return;
            LoadSettings(result); ShowSnapshot(result); feedback.Text = "Settings saved.";
        });
        addUser.Click += async (_, _) => await Work(async () => { await grant(this); if (!IsDisposed) ShowSnapshot(await read()); });
        users.SelectedIndexChanged += (_, _) => SetActions();
        revokeUser.Click += async (_, _) =>
        {
            if (users.SelectedItem is not string username || !CanRevoke(username)) return;
            await Work(async () =>
            {
                if (!await revoke(machine, username, this) || IsDisposed) return;
                ShowSnapshot(await read());
                feedback.Text = $"Access removed for {username}.";
            });
        };
        codex.Click += async (_, _) => await Work(openCodex);
        remove.Click += async (_, _) =>
        {
            bool removed = false;
            await Work(async () => { if (removeMachine is not null) removed = await removeMachine(this); });
            if (removed && !IsDisposed) { refresh.Stop(); DialogResult = DialogResult.OK; Close(); }
        };
        refresh.Tick += async (_, _) => await Work(async () => ShowSnapshot(await read()), silent: true);
        Shown += (_, _) => refresh.Start();
        FormClosing += (_, e) => { if (working && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
        FormClosed += (_, _) => refresh.Dispose();

        void Field(string label, Control input)
        {
            int row = fields.RowCount++;
            fields.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 10, 3, 10) }, 0, row);
            input.Margin = new Padding(3, 8, 3, 8); fields.Controls.Add(input, 1, row);
        }
    }

    private void LoadSettings(NestEnrollmentInfo value)
    { name.Text = value.Name; kind.SelectedIndex = value.Kind switch { "physical" => 1, "vm" => 2, _ => 0 }; excluded.Checked = value.NotForCodex; tags.Text = string.Join(", ", value.WorkerTags); }

    internal static bool Fresh(NestEnrollmentInfo value) => value.Online && value.LastCheckIn is { } seen && DateTimeOffset.UtcNow - seen < TimeSpan.FromSeconds(20);
    internal static string ControlLabel(NestEnrollmentInfo value) => !Fresh(value) ? "Unknown" : value.Report?.Controller switch
    { { ClientKind: "codex" or "agentic" } => "Agentic", { } person => person.Name, _ => "Available" };
    internal static string TypeLabel(string? value) => value switch { "physical" => "Physical", "vm" => "VM", _ => "Desktop" };

    private void ShowSnapshot(NestEnrollmentInfo value)
    {
        if (IsDisposed) return;
        machine = value;
        heading.Text = value.Name;
        status.Text = $"{(!value.Allowed ? "Blocked" : value.Online ? "Online" : "Offline")}  ·  {TypeLabel(value.Kind)}" +
            (value.IsNest == true ? "  ·  Nest" : "") + (agenticEnabled && value.NotForCodex ? "  ·  Not For Agentic" : "");
        var report = value.Report;
        string network = string.Join(", ", (report?.Addresses ?? []).Concat(value.ObservedAddresses ?? []).Distinct());
        details.Text = $"Control: {ControlLabel(value)}\r\n" +
            (agenticEnabled ? (value.Custody is { } custody
                ? $"{(custody.CheckedIn is null ? "Current custodian" : "Last custodian")}: {custody.Name} ({custody.Owner})\r\n" +
                    $"Agentic session: {custody.Thread}\r\nChecked out: {custody.CheckedOut.LocalDateTime:g}\r\n" +
                    (custody.CheckedIn is { } checkedIn ? $"Checked in: {checkedIn.LocalDateTime:g}\r\n" : "")
                : "Custody: No check-out recorded\r\n") : "") +
            $"Last report: {value.LastCheckIn?.LocalDateTime.ToString("g") ?? "Not reported"}{(report is not null && !Fresh(value) ? " (stale)" : "")}\r\n\r\n" +
            $"Host version: {report?.Version ?? "Not reported"}\r\nHost build: {report?.Build ?? "Not reported"}\r\nNest version: {value.NestVersion ?? "Not reported"}\r\n" +
            $"Runs this Nest: {(value.IsNest is null ? "Unknown" : value.IsNest.Value ? "Yes" : "No")}\r\nNest address: {value.NestAddress ?? "Not configured"}\r\n\r\n" +
            $"Hostname: {report?.Hostname ?? "Not reported"}\r\nHost address: {value.HostAddress ?? "Not reported"}\r\n" +
            $"IP addresses: {(network.Length == 0 ? "Not reported" : network)}\r\nDomains: {(report?.Domains is { Length: > 0 } domains ? string.Join(", ", domains) : "Not reported")}\r\n\r\n" +
            $"Enrollment: {value.Id}\r\nEnrolled: {value.EnrolledAt?.LocalDateTime.ToString("g") ?? "Unknown"}\r\n" +
            $"Check-in registration: {(value.Registered ? "Registered" : "Awaiting host check-in")}\r\n";
        var access = value.AccessUsers ?? value.AssignedTo;
        if (!users.Items.Cast<string>().SequenceEqual(access))
        {
            string? selected = users.SelectedItem as string;
            users.Items.Clear(); users.Items.AddRange(access);
            if (selected is not null) users.SelectedIndex = Array.IndexOf(access, selected);
        }
        accessHint.Text = access.Length == 0 ? "No accounts currently have access." : $"{access.Length} account(s) with access (including Admins)";
        SetActions();
    }

    private void SetActions()
    {
        save.Enabled = !working;
        remove.Enabled = !working;
        addUser.Enabled = !working && machine.Allowed;
        revokeUser.Enabled = !working && users.SelectedItem is string username && CanRevoke(username);
        codex.Enabled = agenticEnabled && !working && Fresh(machine) && machine.Report?.Controller?.ClientKind is "codex" or "agentic";
    }
    private bool CanRevoke(string username) => machine.RevocableUsers?.Contains(username, StringComparer.OrdinalIgnoreCase) == true;
    private async Task Work(Func<Task> action, bool silent = false)
    {
        if (working || IsDisposed) return;
        working = true; SetActions();
        try { await action(); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or System.Text.Json.JsonException or OperationCanceledException or ArgumentException)
        { if (!IsDisposed) { if (silent) ShowSnapshot(machine); feedback.Text = silent ? "Status refresh failed; displayed details may be stale." : ex.Message; } }
        finally { working = false; if (!IsDisposed) SetActions(); }
    }
    private static Button Button(string text, bool primary = false)
    { var button = new Button { Text = text, AutoSize = true }; AppAppearance.StyleButton(button, primary); return button; }
}
