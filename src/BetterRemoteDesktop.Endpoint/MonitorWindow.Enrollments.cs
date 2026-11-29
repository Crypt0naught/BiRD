using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private readonly DataGridView newEnrollments = Grid(), enrolledMachines = Grid();
    private readonly Label enrollmentSummary = new() { AutoSize = true, ForeColor = Muted };
    private readonly Label inventorySummary = new() { AutoSize = true, ForeColor = Muted };
    private readonly TextBox machineSearch = new() { Width = 210, PlaceholderText = "Search machines, users, addresses", AccessibleName = "Search enrolled machines" };
    private readonly ComboBox machineFilter = new() { Width = 155, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Machine filter" };
    private NestEnrollmentInfo[] machineInventory = [];

    private static NestEnrollmentInfo? Selected(DataGridView grid) => grid.SelectedRows.Count == 1 ? grid.SelectedRows[0].Tag as NestEnrollmentInfo : null;

    private Panel NewEnrollmentsPage(bool includeAssigned = false)
    {
        var grid = includeAssigned ? enrolledMachines : newEnrollments;
        AddColumns(grid, ("Machine", 21), ("Type", 9), ("Status", 7), ("Control", 13), ("Build", 10), ("Address", 16), ("Users", 6), ("Viewers", 7), ("Workers", 13));
        grid.Columns.RemoveAt(3);
        grid.Columns.Insert(3, new DataGridViewButtonColumn { HeaderText = "Control", FillWeight = 13, FlatStyle = FlatStyle.Flat,
            SortMode = DataGridViewColumnSortMode.NotSortable });
        int[] minimums = [150, 72, 58, 90, 65, 105, 46, 56, 120];
        for (int i = 0; i < minimums.Length; i++) grid.Columns[i].MinimumWidth = minimums[i];
        grid.Columns[2].HeaderText = "Online";
        LinkMachine(grid, 0, row => (row.Tag as NestEnrollmentInfo)?.Id, 3);
        grid.CellPainting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex is not (2 or 7) || grid.Rows[e.RowIndex].Tag is not NestEnrollmentInfo machine) return;
            e.PaintBackground(e.ClipBounds, true);
            if (e.ColumnIndex == 2) MachineStatusIndicator.Paint(e.Graphics!, e.CellBounds, machine.Online);
            else ViewerCountIcon.Paint(e.Graphics!, e.CellBounds, MachineCard.Fresh(machine) ? machine.Report?.Viewers?.Length : null, Ink);
            e.Handled = true;
        };
        var tools = Toolbar();
        if (includeAssigned)
        {
            machineFilter.Items.AddRange(["All machines", "Online", "Offline", "Agentic controlled", "Not For Agentic", "Runs Nest"]);
            machineFilter.SelectedIndex = 0;
            machineSearch.TextChanged += (_, _) => DisplayMachines(enrolledMachines, machineInventory);
            machineFilter.SelectedIndexChanged += (_, _) => DisplayMachines(enrolledMachines, machineInventory);
            tools.Controls.AddRange([machineSearch, machineFilter]);
        }
        tools.Controls.Add(Action("Refresh", RefreshDashboard));
        var remove = Action("Remove machine…", () => RunRequest(async () =>
        {
            if (Selected(grid) is not { } machine) return;
            if (await RemoveMachine(machine, this)) await RefreshDashboard();
        }));
        remove.Enabled = Selected(grid) is not null;
        grid.SelectionChanged += (_, _) => remove.Enabled = Selected(grid) is not null;
        tools.Controls.Add(remove);
        return includeAssigned ? Page("Enrolled Machines", "Enrolled machine settings", inventorySummary, tools, grid)
            : Page("New Enrollments", "Machines awaiting assignment", enrollmentSummary, tools, grid);
    }

    private async Task ReadEnrollments(NestEnrollmentCommand command)
    {
        var reply = await Post<NestEnrollmentCommand, NestEnrollmentReply>("/admin/enrollments", command);
        if (IsDisposed) return;
        if (command.IncludeAssigned) machineInventory = reply.Machines;
        DisplayMachines(command.IncludeAssigned ? enrolledMachines : newEnrollments, reply.Machines);
    }

    private void DisplayMachines(DataGridView grid, NestEnrollmentInfo[] all)
    {
        var rows = all.AsEnumerable();
        if (grid == enrolledMachines)
        {
            string query = machineSearch.Text.Trim();
            if (query.Length > 0) rows = rows.Where(m => string.Join(" ", new[] { m.Name, m.Id, m.HostAddress, m.Report?.Hostname, m.Custody?.Name, m.Custody?.Thread }
                .Concat(m.AssignedTo).Concat(m.Report?.Addresses ?? []).Concat(m.Report?.Domains ?? []))
                .Contains(query, StringComparison.OrdinalIgnoreCase));
            rows = rows.Where(m => machineFilter.SelectedIndex switch
            { 1 => m.Online, 2 => !m.Online, 3 => MachineCard.ControlLabel(m) == "Agentic", 4 => m.NotForCodex, 5 => m.IsNest == true, _ => true });
        }
        var machines = rows.ToArray();
        var selected = Selected(grid)?.Id;
        int scroll = grid.FirstDisplayedScrollingRowIndex;
        bool same = grid.Rows.Cast<DataGridViewRow>().Select(r => (r.Tag as NestEnrollmentInfo)?.Id).SequenceEqual(machines.Select(m => m.Id));
        if (!same) grid.Rows.Clear();
        for (int i = 0; i < machines.Length; i++)
        {
            var machine = machines[i];
            string control = MachineCard.ControlLabel(machine);
            object[] cells = [machine.Name + (machine.IsNest == true ? " · Nest" : ""), MachineCard.TypeLabel(machine.Kind),
                !machine.Allowed ? "Blocked" : machine.Online ? "Online" : "Offline", control,
                machine.Report?.Version ?? "Unknown", machine.HostAddress ?? machine.Report?.Addresses.FirstOrDefault() ?? "Unknown",
                (machine.AccessUsers ?? machine.AssignedTo).Length, MachineCard.Fresh(machine) ? machine.Report?.Viewers?.Length.ToString() ?? "Unknown" : "Unknown",
                machine.NotForCodex ? "Not For Agentic" : "Allowed"];
            if (!same) grid.Rows.Add(cells); else grid.Rows[i].SetValues(cells);
            var row = grid.Rows[i]; row.Tag = machine;
            row.Cells[0].Style.ForeColor = row.Cells[0].Style.SelectionForeColor = MachineCard.Fresh(machine) && machine.Report?.Controller is not null
                ? AppAppearance.Online : Ink;
            if (row.Cells[0] is DataGridViewLinkCell nameCell)
                nameCell.LinkColor = nameCell.ActiveLinkColor = nameCell.VisitedLinkColor = row.Cells[0].Style.ForeColor;
            row.Cells[0].ToolTipText = "Open machine card";
            row.Cells[2].ToolTipText = "Last host report: " + (machine.LastCheckIn?.LocalDateTime.ToString("g") ?? "Not reported") +
                (machine.Report is not null && !MachineCard.Fresh(machine) ? " (stale)" : "");
            row.Cells[3].ToolTipText = control == "Agentic" ? "Open the controlling Agentic session" : "Open machine card";
            row.Cells[3].Style.BackColor = control == "Agentic" ? AppAppearance.Accent : Surface;
            row.Cells[3].Style.ForeColor = control == "Agentic" ? AppAppearance.AccentText : Ink;
            row.Cells[4].ToolTipText = machine.Report?.Build ?? "Update this host to report its build and control status.";
            if (machine.Report?.VideoCapacity is { } benchmark)
                row.Cells[4].ToolTipText += "\n" + (benchmark.Profiles.Length == 0 ? "No profiles qualified at 30 fps." :
                    "30 fps profiles: " + string.Join(", ", benchmark.Profiles.Select(p => $"{p.Width}×{p.Height}")));
            if (MachineCard.Fresh(machine) && machine.Report?.VideoTiming is { } timing)
                row.Cells[4].ToolTipText += $"\n{timing.Width}×{timing.Height} · {timing.OutputFps:g} fps output · " +
                    $"{timing.CaptureMs:g} ms capture · {timing.EncodeMs:g} ms encode";
            row.Cells[6].ToolTipText = string.Join(", ", machine.AccessUsers ?? machine.AssignedTo);
        }
        if (!same)
        {
            RestoreSelection(grid, row => selected is not null && (row.Tag as NestEnrollmentInfo)?.Id == selected);
            if (scroll >= 0 && grid.Rows.Count > 0) grid.FirstDisplayedScrollingRowIndex = Math.Min(scroll, grid.Rows.Count - 1);
        }
        var summary = grid == enrolledMachines ? inventorySummary : enrollmentSummary;
        summary.Text = agenticEnabled
            ? $"{all.Length} machines  ·  {all.Count(m => m.Online)} online  ·  {all.Count(m => !m.Online)} offline  ·  " +
              $"{all.Count(m => MachineCard.ControlLabel(m) == "Agentic")} Agentic controlled  ·  {all.Count(m => m.NotForCodex)} Not For Agentic" +
              $"\nClick a row for its card. Click an Agentic badge for its session.  {machines.Length} shown."
            : $"{all.Length} machines  ·  {all.Count(m => m.Online)} online  ·  {all.Count(m => !m.Online)} offline\nClick a row for its card.  {machines.Length} shown.";
    }
}
