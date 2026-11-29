using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private async Task OpenMachineCodex(string id)
    {
        var machine = await ReadMachine(id);
        using var panel = await AdminAgentPanel.Open(id, machine.Name,
            (command, _) => Post<NestCommand, NestReply>("/admin/seeds", command), async _ =>
            {
                var current = await ReadMachine(id);
                return MachineCard.Fresh(current) ? current.Report?.Controller : null;
            }, CancellationToken.None);
        using var dialog = new Form { Text = $"Agentic · {machine.Name}", Font = Font, ClientSize = new Size(650, 720),
            MinimumSize = new Size(420, 420), StartPosition = FormStartPosition.CenterParent, AutoScaleMode = AutoScaleMode.Dpi };
        dialog.Controls.Add(panel); panel.CloseRequested += (_, _) => dialog.Close(); dialog.ShowDialog(this);
    }

    private async Task<NestEnrollmentInfo> ReadMachine(string id)
    {
        var inventory = await Post<NestEnrollmentCommand, NestEnrollmentReply>("/admin/enrollments", new("list", IncludeAssigned: true));
        return inventory.Machines.FirstOrDefault(m => m.Id == id) ?? throw new IOException("This enrollment is no longer available.");
    }

    private Task OpenMachine(string? id) => string.IsNullOrEmpty(id) ? Task.CompletedTask : RunRequest(async () =>
    {
        await ShowMachineCard(id);
        if (!IsDisposed && refreshPage is { } read) await read();
    });

    private async Task ShowMachineCard(string id)
    {
        var machine = await ReadMachine(id);
        if (IsDisposed) return;
        using var card = new MachineCard(machine, () => ReadMachine(id), async command =>
        {
            var result = await Post<NestEnrollmentCommand, NestEnrollmentReply>("/admin/enrollments", command);
            return result.Machines.Single(m => m.Id == id);
        }, async owner => await GrantMachineAccess(await ReadMachine(id), owner),
            RevokeMachineAccess, () => OpenMachineCodex(id),
            owner => RemoveMachine(machine, owner), agenticEnabled: agenticEnabled);
        card.ShowDialog(this);
    }

    private async Task<bool> RevokeMachineAccess(NestEnrollmentInfo machine, string username, IWin32Window owner)
    {
        if (MessageBox.Show(owner, $"Remove {username}’s Nest access to {machine.Name}? Its managed connections will close. Other accounts keep their access.",
            "Remove machine access", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return false;
        await Post<NestCommand, NestReply>("/admin/seeds", new("account-machine-revoke", Username: username, HostId: machine.Id));
        return true;
    }

    private async Task<bool> RemoveMachine(NestEnrollmentInfo machine, IWin32Window owner)
    {
        if (MessageBox.Show(owner, $"Remove '{machine.Name}' from Nest?\n\nEnrollment: {machine.Id}\n\n" +
            "This ends its Nest connections and removes saved Nest access for every account. " +
            "Software on the computer stays installed. Connecting it again will require a new enrollment.",
            "Remove machine", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return false;
        await Post<NestEnrollmentCommand, NestEnrollmentReply>("/admin/enrollments", new("remove", machine.Id, IncludeAssigned: true));
        return true;
    }

    private Task OpenRequestCard(DeploymentRequestInfo request) => RunRequest(async () =>
    {
        using var card = new Form { Text = $"Machine · {request.Name}", Font = Font, ClientSize = new Size(620, 300),
            StartPosition = FormStartPosition.CenterParent, AutoScaleMode = AutoScaleMode.Dpi, ShowInTaskbar = false,
            BackColor = Surface, ForeColor = Ink, FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false };
        var content = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22), FlowDirection = FlowDirection.TopDown, WrapContents = false };
        content.Controls.Add(new Label { Text = request.Name, Font = new Font(Font.FontFamily, 19, FontStyle.Bold), AutoSize = true });
        content.Controls.Add(new Label { Text = $"Awaiting approval  ·  {MachineCard.TypeLabel(request.MachineKind)}", AutoSize = true });
        content.Controls.Add(new Label { Text = "Approve this request to enroll the machine. No approval code is required.\nYou can inspect it in a temporary administrator preview first.", AutoSize = true, Margin = new Padding(3, 16, 3, 10) });
        var result = new Label { AutoSize = true, MaximumSize = new Size(555, 0) };
        var actions = Toolbar();
        string? enrolled = null;
        bool submitting = false;
        var approve = new Button { Text = "Approve enrollment", AutoSize = true };
        AppAppearance.StyleButton(approve, true);
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        AppAppearance.StyleButton(close);
        approve.Click += async (_, _) =>
        {
            if (submitting) return;
            submitting = true; approve.Enabled = close.Enabled = false;
            try
            {
                var reply = await DeploymentRequest(new("approve", Id: request.Id));
                enrolled = reply.EnrollmentId;
                submitting = false;
                card.DialogResult = DialogResult.OK;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
            { result.Text = ex.Message; }
            finally { submitting = false; approve.Enabled = close.Enabled = true; }
        };
        card.FormClosing += (_, e) => { if (submitting) e.Cancel = true; };
        actions.Controls.AddRange([approve, close]); content.Controls.Add(actions); content.Controls.Add(result);
        card.Controls.Add(content); card.AcceptButton = approve; card.CancelButton = close;
        card.ShowDialog(this);
        if (enrolled is not null && !IsDisposed) await ShowMachineCard(enrolled);
        if (!IsDisposed) await ReadDeploymentRequests();
    });

    private void LinkMachine(DataGridView grid, int column, Func<DataGridViewRow, string?> identify, int? codexColumn = null)
    {
        var old = grid.Columns[column];
        var link = new DataGridViewLinkColumn { HeaderText = old.HeaderText, FillWeight = old.FillWeight,
            SortMode = DataGridViewColumnSortMode.NotSortable, TrackVisitedState = false,
            LinkColor = AppAppearance.Accent, ActiveLinkColor = AppAppearance.Accent,
            LinkBehavior = LinkBehavior.HoverUnderline };
        grid.Columns.RemoveAt(column); grid.Columns.Insert(column, link);
        grid.CellClick += async (_, e) =>
        { if (e.RowIndex >= 0 && e.ColumnIndex >= 0) await Open(grid.Rows[e.RowIndex], e.ColumnIndex); };
        grid.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || grid.CurrentRow is null) return;
            e.Handled = e.SuppressKeyPress = true; await Open(grid.CurrentRow, grid.CurrentCell?.ColumnIndex ?? column);
        };
        Task Open(DataGridViewRow row, int clicked) => clicked == codexColumn && row.Tag is NestEnrollmentInfo machine && MachineCard.ControlLabel(machine) == "Agentic"
            ? RunRequest(() => OpenMachineCodex(machine.Id)) : OpenMachine(identify(row));
    }
}
