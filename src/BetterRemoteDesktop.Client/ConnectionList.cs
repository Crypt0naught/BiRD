namespace BetterRemoteDesktop.Client;

internal sealed class ConnectionList : DataGridView
{
    internal const int ControllerColumn = 2, PingColumn = 3, ViewersColumn = 4, SettingsColumn = 5;
    internal readonly Dictionary<Guid, ViewerPresence?> Presence = [];
    private readonly int?[] manualWidths = new int?[SettingsColumn];
    private bool sizing, compactAction;
    internal bool Compact => ClientSize.Width < LogicalToDeviceUnits(620);
    internal readonly Dictionary<Guid, string> HostVersions = [];
    private readonly ToolTip compactTip = new();
    private int CompactWidth => Math.Max(1, ClientSize.Width - (Controls.OfType<VScrollBar>().Any(bar => bar.Visible) ? SystemInformation.VerticalScrollBarWidth : 0));
    internal Rectangle CompactCell(int column, int top = 0)
    {
        int line = Math.Max(Font.Height + LogicalToDeviceUnits(3), LogicalToDeviceUnits(22));
        int pad = LogicalToDeviceUnits(5), band = line * 5;
        Rectangle Slot(int index)
        {
            int icon = LogicalToDeviceUnits(44), columns = Math.Max(1, Math.Min(3, (CompactWidth - pad * 2) / icon));
            return new(pad + index % columns * icon, top + band + index / columns * icon, icon, icon);
        }
        return column switch {
            0 => new(LogicalToDeviceUnits(28), top, Math.Max(1, CompactWidth - LogicalToDeviceUnits(32)), line),
            ViewersColumn => Slot(1), SettingsColumn => Slot(2),
            _ => new(pad, top + line * column, Math.Max(1, CompactWidth - pad * 2), line)
        };
    }
    internal int CompactHit(Point point) => CompactCell(ViewersColumn).Contains(point) ? ViewersColumn : CompactCell(SettingsColumn).Contains(point) ? SettingsColumn : 0;

    internal ConnectionList()
    {
        Dock = DockStyle.Fill;
        AccessibleName = "Saved connections";
        ReadOnly = true;
        MultiSelect = false;
        SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        RowHeadersVisible = false;
        AllowUserToAddRows = AllowUserToDeleteRows = AllowUserToResizeRows = false;
        AllowUserToResizeColumns = true;
        BorderStyle = BorderStyle.None;
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        EnableHeadersVisualStyles = false;
        BackgroundColor = AppAppearance.Surface;
        GridColor = AppAppearance.Border;
        DefaultCellStyle.BackColor = AppAppearance.Surface;
        DefaultCellStyle.ForeColor = AppAppearance.Text;
        DefaultCellStyle.SelectionBackColor = AppAppearance.Selection;
        DefaultCellStyle.SelectionForeColor = AppAppearance.SelectedText;
        DefaultCellStyle.Padding = new Padding(9, 2, 9, 2);
        ColumnHeadersDefaultCellStyle.BackColor = AppAppearance.Surface;
        ColumnHeadersDefaultCellStyle.ForeColor = AppAppearance.Muted;
        ColumnHeadersDefaultCellStyle.SelectionBackColor = AppAppearance.Surface;
        ColumnHeadersDefaultCellStyle.SelectionForeColor = AppAppearance.Muted;
        ColumnHeadersDefaultCellStyle.Padding = new Padding(9, 2, 9, 2);
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Computer", MinimumWidth = 65, Resizable = DataGridViewTriState.True,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None, SortMode = DataGridViewColumnSortMode.NotSortable });
        Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Status", MinimumWidth = 65, Resizable = DataGridViewTriState.True,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None, SortMode = DataGridViewColumnSortMode.NotSortable });
        foreach (var title in new[] { "Controlling", "Ping" })
            Columns.Add(new DataGridViewTextBoxColumn { HeaderText = title, MinimumWidth = 65,
                SortMode = DataGridViewColumnSortMode.NotSortable });
        Columns.Add(new DataGridViewButtonColumn { HeaderText = "Viewers", MinimumWidth = 75, FlatStyle = FlatStyle.Flat,
            SortMode = DataGridViewColumnSortMode.NotSortable });
        Columns.Add(new DataGridViewButtonColumn { HeaderText = "", Name = "Host settings", Text = "⚙", UseColumnTextForButtonValue = true,
            Width = 46, Resizable = DataGridViewTriState.False, FlatStyle = FlatStyle.Flat, SortMode = DataGridViewColumnSortMode.NotSortable,
            DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleCenter, Padding = new Padding(3) } });
        FontChanged += (_, _) => SizeRows();
        DpiChangedAfterParent += (_, _) => SizeRows();
        SizeChanged += (_, _) => FitColumns();
        ColumnWidthChanged += (_, e) =>
        {
            if (sizing || e.Column.Index is < 0 or >= SettingsColumn) return;
            manualWidths[e.Column.Index] = e.Column.Width;
            FitColumns();
        };
        ColumnDividerDoubleClick += (_, e) =>
        {
            if (e.ColumnIndex is < 0 or >= SettingsColumn) return;
            e.Handled = true;
            manualWidths[e.ColumnIndex] = null;
            FitColumns();
        };
        SizeRows();
        CellPainting += PaintCell;
        RowPostPaint += (_, e) => { if (Compact) PaintCompact(e.Graphics, e.RowIndex, e.RowBounds.Top); };
        MouseMove += (_, e) =>
        {
            if (!Compact) return;
            var hit = HitTest(e.X, e.Y); if (hit.RowIndex < 0) return;
            int column = CompactHit(new(e.X, e.Y - GetRowDisplayRectangle(hit.RowIndex, false).Top));
            compactTip.SetToolTip(this, Rows[hit.RowIndex].Cells[column].ToolTipText);
            Cursor = column is ViewersColumn or SettingsColumn ? Cursors.Hand : Cursors.Default;
        };
    }

    private void PaintCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (Compact && e.RowIndex >= 0) { e.Handled = true; return; }
        if (e.RowIndex >= 0 && e.ColumnIndex == ViewersColumn && e.Graphics is { } eyeGraphics)
        {
            e.PaintBackground(e.ClipBounds, true);
            ViewerCountIcon.Paint(eyeGraphics, e.CellBounds, int.TryParse(Convert.ToString(e.Value), out int count) ? count : null, AppAppearance.Text);
            e.Handled = true; return;
        }
        if (e.RowIndex < 0 || e.ColumnIndex is < 0 or > 1 || e.Graphics is not { } graphics ||
            Rows[e.RowIndex].Tag is not SavedConnection profile) return;
        e.Paint(e.ClipBounds, e.PaintParts & ~DataGridViewPaintParts.ContentForeground);
        const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
        bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
        Color text = selected ? AppAppearance.SelectedText : AppAppearance.Text;
        Color secondary = selected && SystemInformation.HighContrast ? text : AppAppearance.Muted;
        var area = Rectangle.Inflate(e.CellBounds, -LogicalToDeviceUnits(10), 0);
        if (e.ColumnIndex == 0)
        {
            DrawMonitor(graphics, area.Left, area.Top + (area.Height - 15) / 2, secondary);
            area.X += IconSpacing(0);
            area.Width = Math.Max(0, area.Width - IconSpacing(0));
            ViewerPresenceUi.DrawName(graphics, profile.Name, Font, area, text, Presence.GetValueOrDefault(profile.Id)?.Controller is not null,
                flags | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
        else
        {
            string status = Convert.ToString(e.FormattedValue) ?? "";
            using var dot = new SolidBrush(status.StartsWith("Online", StringComparison.Ordinal) && !SystemInformation.HighContrast ? AppAppearance.Online : secondary);
            graphics.FillEllipse(dot, area.X, area.Top + (area.Height - 7) / 2, 7, 7);
            area.X += IconSpacing(1);
            area.Width = Math.Max(0, area.Width - IconSpacing(1));
            TextRenderer.DrawText(graphics, status, Font, area, text, flags | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
        e.Handled = true;
    }

    private void PaintCompact(Graphics graphics, int index, int top)
    {
        if (Rows[index].Tag is not SavedConnection profile) return;
        var row = Rows[index];
        Color background = row.Selected ? AppAppearance.Selection : AppAppearance.Surface;
        using (var brush = new SolidBrush(background)) graphics.FillRectangle(brush, 0, top, CompactWidth, row.Height);
        using (var border = new Pen(AppAppearance.Border)) graphics.DrawLine(border, 0, top + row.Height - 1, CompactWidth, top + row.Height - 1);
        Color text = row.Selected ? AppAppearance.SelectedText : AppAppearance.Text;
        using var secondary = new Font(Font.FontFamily, Math.Max(8, Font.Size - 1));
        var presence = Presence.GetValueOrDefault(profile.Id);
        void Text(string value, Rectangle bounds, Font font) => TextRenderer.DrawText(graphics, value, font, bounds, text,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        string status = Convert.ToString(row.Cells[1].Value) ?? "Unavailable";
        MachineStatusIndicator.Paint(graphics, new Rectangle(0, top, LogicalToDeviceUnits(26), CompactCell(0).Height), status.StartsWith("Online", StringComparison.Ordinal));
        ViewerPresenceUi.DrawName(graphics, profile.Name, Font, CompactCell(0, top), text, presence?.Controller is not null,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        Text(status, CompactCell(1, top), secondary);
        Text("Control: " + Convert.ToString(row.Cells[ControllerColumn].Value), CompactCell(2, top), secondary);
        Text("Ping: " + Convert.ToString(row.Cells[PingColumn].Value), CompactCell(3, top), secondary);
        var version = CompactCell(0, top); version.Y += version.Height * 4; version.X = LogicalToDeviceUnits(5); version.Width = CompactWidth - version.X * 2;
        Text(HostVersions.TryGetValue(profile.Id, out var reported) ? (status.StartsWith("Online", StringComparison.Ordinal) ? "Host " : "Last host ") + reported : "Host version not reported", version, secondary);
        ViewerCountIcon.Paint(graphics, CompactCell(ViewersColumn, top), presence?.Count, text);
        if (presence?.BadgeActor is { } actor)
        {
            int bandTop = CompactCell(0, top).Bottom + CompactCell(0).Height * 4;
            CodexBadge.Paint(graphics, text, new Rectangle(LogicalToDeviceUnits(8), bandTop + LogicalToDeviceUnits(7), LogicalToDeviceUnits(28), LogicalToDeviceUnits(28)), presence.BadgeActive, actor);
            if (presence.CodexTransferring)
                using (var transfer = new SolidBrush(AppAppearance.Accent)) graphics.FillRectangle(transfer, 5, bandTop + LogicalToDeviceUnits(41), 30, 3);
        }
        Text("⚙", CompactCell(SettingsColumn, top), Font);
        if (Focused && CurrentCell is { } cell && cell.RowIndex == index) ControlPaint.DrawFocusRectangle(graphics, CompactCell(cell.ColumnIndex, top), text, background);
    }

    protected override void OnCellContentClick(DataGridViewCellEventArgs e)
    { if (!Compact || compactAction) base.OnCellContentClick(e); }
    protected override void OnCellDoubleClick(DataGridViewCellEventArgs e)
    { if (!Compact || compactAction) base.OnCellDoubleClick(e); }
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (!Compact || e.Button != MouseButtons.Left) return;
        var hit = HitTest(e.X, e.Y); if (hit.RowIndex < 0) return;
        int column = CompactHit(new(e.X, e.Y - GetRowDisplayRectangle(hit.RowIndex, false).Top));
        CurrentCell = Rows[hit.RowIndex].Cells[column];
        if (column is ViewersColumn or SettingsColumn) CompactActivate(hit.RowIndex, column);
    }
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (!Compact || e.Button != MouseButtons.Left) return;
        var hit = HitTest(e.X, e.Y); if (hit.RowIndex < 0) return;
        int column = CompactHit(new(e.X, e.Y - GetRowDisplayRectangle(hit.RowIndex, false).Top));
        compactAction = true;
        try { OnCellDoubleClick(new(column, hit.RowIndex)); }
        finally { compactAction = false; }
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Compact && e.KeyCode is Keys.Space or Keys.Enter && CurrentCell is { ColumnIndex: ViewersColumn or SettingsColumn } cell)
        { e.Handled = e.SuppressKeyPress = true; CompactActivate(cell.RowIndex, cell.ColumnIndex); }
        base.OnKeyDown(e);
    }
    private void CompactActivate(int row, int column)
    { compactAction = true; try { OnCellContentClick(new(column, row)); } finally { compactAction = false; } }
    protected override void Dispose(bool disposing)
    { if (disposing) compactTip.Dispose(); base.Dispose(disposing); }

    private void SizeRows()
    {
        ColumnHeadersHeight = Math.Max(LogicalToDeviceUnits(29), Font.Height + LogicalToDeviceUnits(8));
        RowTemplate.Height = Math.Max(LogicalToDeviceUnits(33), Font.Height + LogicalToDeviceUnits(12));
        foreach (DataGridViewRow row in Rows) row.Height = RowTemplate.Height;
        Columns[SettingsColumn].Width = LogicalToDeviceUnits(46);
        FitColumns();
    }

    private int IconSpacing(int column) => LogicalToDeviceUnits(column == 0 ? 24 : column == 1 ? 13 : 0);

    internal void FitColumns()
    {
        if (sizing || Columns.Count <= SettingsColumn || Disposing || IsDisposed) return;
        sizing = true;
        try
        {
            ColumnHeadersVisible = !Compact; AllowUserToResizeColumns = !Compact; ShowCellToolTips = !Compact;
            ScrollBars = Compact ? ScrollBars.Vertical : ScrollBars.Both;
            for (int index = 0; index <= SettingsColumn; index++) Columns[index].MinimumWidth = Compact ? 2 : index == ViewersColumn ? 75 : index == SettingsColumn ? 2 : 65;
            if (Compact)
            {
                int width = Math.Max(2, CompactWidth / 6);
                for (int index = 0; index <= SettingsColumn; index++) Columns[index].Width = width;
                RowTemplate.Height = CompactCell(SettingsColumn).Bottom + LogicalToDeviceUnits(4);
                foreach (DataGridViewRow row in Rows) row.Height = RowTemplate.Height;
                Invalidate(); return;
            }
            RowTemplate.Height = Math.Max(LogicalToDeviceUnits(33), Font.Height + LogicalToDeviceUnits(12));
            foreach (DataGridViewRow row in Rows) row.Height = RowTemplate.Height;
            Columns[SettingsColumn].Width = LogicalToDeviceUnits(46);
            int computer = manualWidths[0] ?? ContentWidth(0);
            int other = Columns[SettingsColumn].Width;
            for (int index = 1; index < SettingsColumn; index++)
            {
                Columns[index].Width = manualWidths[index] ?? Math.Min(LogicalToDeviceUnits(index == ControllerColumn ? 220 : 200), ContentWidth(index));
                other += Columns[index].Width;
            }
            if (manualWidths[0] is null)
                computer = Math.Max(computer, ClientSize.Width - other - SystemInformation.VerticalScrollBarWidth);
            Columns[0].Width = computer;
        }
        finally { sizing = false; }
    }

    private int ContentWidth(int index)
    {
        int Measure(string text) => TextRenderer.MeasureText(text, Font, Size.Empty,
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
        int width = Math.Max(Columns[index].MinimumWidth, Measure(Columns[index].HeaderText) + LogicalToDeviceUnits(24));
        foreach (DataGridViewRow row in Rows)
            if (row.Cells[index].Value is string label)
                width = Math.Max(width, Measure(label) + LogicalToDeviceUnits(22) + IconSpacing(index));
        return Math.Min(width, 65536);
    }

    internal static void DrawMonitor(Graphics graphics, int x, int y, Color color)
    {
        using var pen = new Pen(color);
        graphics.DrawRectangle(pen, x, y, 15, 10);
        graphics.DrawLine(pen, x + 7, y + 10, x + 7, y + 14);
        graphics.DrawLine(pen, x + 4, y + 14, x + 11, y + 14);
    }
}
