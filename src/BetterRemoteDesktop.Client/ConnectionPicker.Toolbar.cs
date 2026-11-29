using System.Diagnostics;

namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    private readonly ToolStrip workspaceToolbar = new ControlRequestToolStrip()
    {
        Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden,
        LayoutStyle = ToolStripLayoutStyle.HorizontalStackWithOverflow, ShowItemToolTips = true,
        ImageScalingSize = new Size(38, 38), Padding = new Padding(4, 2, 2, 2)
    };
    private readonly List<FileTabButton> toolbarTabs = [];
    private readonly ToolStripButton exitFullScreen = new("Exit full screen") { Available = false };
    private Viewer? toolbarViewer;
    private Viewer? selectedViewer;
    private bool changingWorkspacePage;

    private void UpdateWindowTitle() => Text = adminChatShowing ? adminChatArea.Text + " · BiRD" : ActiveViewer?.Text ?? (feeds.Pages.Contains(workspace.SelectedTab) ? workspace.SelectedTab!.Text + " · BiRD" : AppBrand.ProductName);

    private void UpdateWorkspaceToolbar(Viewer? viewer)
    {
        var floating = viewer is { IsFullScreen: true } ? viewer.FloatingToolbar : null;
        var target = floating ?? workspaceToolbar;
        var nextViewer = floating is null ? viewer : null;
        workspaceToolbar.SuspendLayout();
        floating?.SuspendLayout();
        try
        {
            if (nestButton.Owner != target) { nestButton.Owner?.Items.Remove(nestButton); target.Items.Insert(0, nestButton); }
            foreach (var tab in toolbarTabs) tab.Dispose();
            toolbarTabs.Clear();
            if (toolbarViewer != nextViewer)
            {
                toolbarViewer?.PlaceSessionTools(null);
                toolbarViewer = nextViewer;
                toolbarViewer?.PlaceSessionTools(workspaceToolbar);
            }
            workspaceToolbar.Visible = floating is null;
            exitFullScreen.Available = viewer is null && (fullScreenWindow.Active || adminChatShowing);
            exitFullScreen.Text = fullScreenWindow.Active ? "Exit full screen" : "Full screen";

            foreach (var page in feeds.Pages) Add(page, page.Text, close: () => feeds.Close(page));
            if (viewer is null && workspace.TabPages.Contains(hosting)) Add(hosting, "Server");
            if (sessions.Count == 0) Add(connections, "Connections");
            else
            {
                foreach (var page in sessions.Values) Add(page, page.Text, (Viewer)page.Controls[0]);
                Add(connections, "+");
            }
        }
        finally
        {
            floating?.ResumeLayout(true);
            workspaceToolbar.ResumeLayout(true);
            viewer?.LayoutSessionToolbar();
        }

        void Add(TabPage page, string label, Viewer? session = null, Action? close = null)
        {
            var tab = new FileTabButton(label, session, floating is not null, close) { Checked = workspace.SelectedTab == page };
            if (floating is not null) tab.Overflow = ToolStripItemOverflow.Never;
            tab.Click += (_, _) => { SetAdminChatVisible(false); workspace.SelectedTab = page; };
            toolbarTabs.Add(tab);
            target.Items.Add(tab);
        }
    }

    private sealed class FileTabButton : ToolStripButton
    {
        private readonly Viewer? viewer;
        private readonly Action? close;
        private readonly bool large;
        private readonly System.Windows.Forms.Timer progressTimer = new() { Interval = 60 };
        private bool disconnectPressed, agentPressed, routePressed;
        private long codexTransferStarted;
        private int lastReservedWidth;
        private int ReservedWidth => viewer is null ? (close is null ? 20 : 50) : viewer.Presence?.BadgeActor is not null ? 102 : 74;
        private int DisconnectWidth => 34;
        private int Scale(int pixels) => (pixels * (Owner?.DeviceDpi ?? 96) + 48) / 96;

        public FileTabButton(string label, Viewer? viewer, bool large, Action? close = null) : base(label)
        {
            this.viewer = viewer; this.close = close;
            this.large = large;
            AccessibleName = label == "+" ? "Open connections" : label;
            AutoToolTip = false;
            ToolTipText = AccessibleName;
            Margin = new Padding(0, 0, 2, 0);
            if (viewer is not null) viewer.SessionIndicatorsChanged += RefreshIndicators;
            progressTimer.Tick += RefreshIndicators;
            RefreshIndicators(null, EventArgs.Empty);
        }

        private void RefreshIndicators(object? sender, EventArgs e)
        {
            if (lastReservedWidth != ReservedWidth) { lastReservedWidth = ReservedWidth; Owner?.PerformLayout(); }
            if (viewer?.Presence?.CodexTransferring == true) { if (codexTransferStarted == 0) codexTransferStarted = Stopwatch.GetTimestamp(); }
            else codexTransferStarted = 0;
            bool transferring = viewer is { ClipboardTransferStarted: not 0 } || codexTransferStarted != 0;
            if (progressTimer.Enabled != transferring) progressTimer.Enabled = transferring;
            if (viewer is not null) ToolTipText = codexTransferStarted != 0 ? $"{Text} · Agentic transferring files · {viewer.PresenceDescription}" : $"{Text} · {viewer.PresenceDescription}";
            Invalidate();
        }

        public override Size GetPreferredSize(Size constrainingSize)
        {
            int width = Text == "+" ? Scale(34) : Math.Min(Scale(156), TextRenderer.MeasureText(Text, Font).Width) +
                Scale(ReservedWidth);
            return new Size(width, Scale(40));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int width = Width - 1, height = Height - 1;
            int corner = Scale(4);
            Point[] edge = [new(0, height), new(0, corner), new(corner, 0),
                new(width - corner, 0), new(width, corner), new(width, height)];
            Color text = Checked ? AppAppearance.SelectedText : AppAppearance.Text;
            using var fill = new SolidBrush(Checked || Selected ? AppAppearance.Selection : AppAppearance.Surface);
            using var border = new Pen(Checked ? AppAppearance.Accent : AppAppearance.TabBorder);
            e.Graphics.FillPolygon(fill, edge);
            e.Graphics.DrawLines(border, edge);
            if (Checked) e.Graphics.DrawLine(border, corner, 1, width - corner, 1);

            var label = new Rectangle(Scale(10), 0, Math.Max(1, width - Scale(20)), height);
            if (close is not null)
            {
                using var pen = new Pen(text, 1.5f);
                int x = width - Scale(20), y = height / 2;
                e.Graphics.DrawLine(pen, x - Scale(4), y - Scale(4), x + Scale(4), y + Scale(4));
                e.Graphics.DrawLine(pen, x + Scale(4), y - Scale(4), x - Scale(4), y + Scale(4));
                label.Width = Math.Max(1, label.Width - Scale(26));
            }
            if (viewer is not null)
            {
                int iconSize = Scale(25), top = (height - iconSize) / 2;
                DrawDisconnect(e.Graphics, text, Scale(4), top, iconSize);
                using var separator = new Pen(AppAppearance.TabBorder);
                e.Graphics.DrawLine(separator, Scale(DisconnectWidth), top, Scale(DisconnectWidth), top + iconSize);
                label = new Rectangle(Scale(DisconnectWidth + 7), 0, Math.Max(1, width - Scale(ReservedWidth)), height);
                var indicator = new Rectangle(width - Scale(28), top, iconSize, iconSize);
                if (viewer.RouteImage is { } route) e.Graphics.DrawImage(route, indicator);
                if (viewer.Presence?.BadgeActor is not null)
                    CodexBadge.Paint(e.Graphics, text, new Rectangle(width - Scale(56), top, iconSize, iconSize), viewer.Presence.BadgeActive, viewer.Presence.BadgeActor);
            }
            if (viewer is { ClipboardTransferStarted: > 0 } session &&
                Stopwatch.GetElapsedTime(session.ClipboardTransferStarted) is { TotalMilliseconds: >= 180 } elapsed)
            {
                int barHeight = Scale(5), barWidth = label.Width;
                int pulse = Math.Clamp(barWidth / 3, 1, barWidth);
                int span = barWidth - pulse;
                double phase = elapsed.TotalMilliseconds % 1100 / 550;
                int offset = (int)(span * (phase <= 1 ? phase : 2 - phase));
                int y = (label.Height - barHeight) / 2;
                using var track = new SolidBrush(AppAppearance.TabBorder);
                using var progress = new SolidBrush(AppAppearance.Accent);
                e.Graphics.FillRectangle(track, label.Left, y, barWidth, barHeight);
                e.Graphics.FillRectangle(progress, label.Left + offset, y, pulse, barHeight);
                return;
            }
            var align = viewer is null ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left;
            if (codexTransferStarted != 0)
            {
                // Keep the machine name and its input-control color readable above the pulse.
                int barHeight = Scale(3), pulse = Math.Max(1, label.Width / 3), span = Math.Max(0, label.Width - pulse);
                double phase = Stopwatch.GetElapsedTime(codexTransferStarted).TotalMilliseconds % 1100 / 550;
                int offset = (int)(span * (phase <= 1 ? phase : 2 - phase));
                using var track = new SolidBrush(AppAppearance.TabBorder);
                using var progress = new SolidBrush(AppAppearance.Accent);
                e.Graphics.FillRectangle(track, label.Left, height - barHeight - Scale(2), label.Width, barHeight);
                e.Graphics.FillRectangle(progress, label.Left + offset, height - barHeight - Scale(2), pulse, barHeight);
            }
            ViewerPresenceUi.DrawName(e.Graphics, Text, Font, label, text, viewer?.Presence?.Controller is not null, align | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }

        private static void DrawDisconnect(Graphics graphics, Color color, int left, int top, int size)
        {
            var state = graphics.Save();
            try
            {
                graphics.TranslateTransform(left, top);
                graphics.ScaleTransform(size / 20f, size / 20f);
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var pen = new Pen(color, 1.35f);
                graphics.DrawRectangle(pen, 2, 3, 16, 11);
                graphics.DrawLine(pen, 10, 14, 10, 17);
                graphics.DrawLine(pen, 6, 17, 14, 17);
                graphics.DrawLine(pen, 8, 6, 12, 11);
                graphics.DrawLine(pen, 12, 6, 8, 11);
            }
            finally { graphics.Restore(state); }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (close is not null) ToolTipText = e.X >= Width - Scale(34) ? $"Close {Text}" : Text;
            if (viewer is not null)
                ToolTipText = e.X < Scale(DisconnectWidth) ? $"Disconnect {Text}" :
                    e.X >= Width - Scale(28) ? viewer.RouteDescription + " · Click to try Direct or Cloud" :
                    e.X >= Width - Scale(56) && viewer.Presence?.BadgeActor is not null ? $"{viewer.Presence.BadgeDescription} · {viewer.PresenceDescription}" :
                    viewer.Presence?.CodexTransferring == true ? $"{Text} · Agentic transferring files · {viewer.PresenceDescription}" :
                    !large && viewer.ClipboardTransferStarted != 0 ? $"{Text} · Transferring clipboard · {viewer.PresenceDescription}" : $"{Text} · {viewer.PresenceDescription}";
            base.OnMouseMove(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            disconnectPressed = close is not null && e.Button == MouseButtons.Left && e.X >= Width - Scale(34) || viewer is not null && e.Button == MouseButtons.Left && e.X < Scale(DisconnectWidth);
            agentPressed = viewer?.Presence?.Controller is { ClientKind: "codex", AgentThread: not null } && e.Button == MouseButtons.Left && e.X >= Width - Scale(56) && e.X < Width - Scale(28);
            routePressed = viewer is not null && e.Button == MouseButtons.Left && e.X >= Width - Scale(28);
            base.OnMouseDown(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            disconnectPressed = false;
            agentPressed = false;
            routePressed = false;
            base.OnMouseLeave(e);
        }

        protected override void OnClick(EventArgs e)
        {
            if (!disconnectPressed && !routePressed) base.OnClick(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            bool closeFeed = close is not null && disconnectPressed && e.Button == MouseButtons.Left && e.X >= Width - Scale(34);
            bool disconnect = disconnectPressed && e.Button == MouseButtons.Left && e.X < Scale(DisconnectWidth);
            bool agent = agentPressed && e.Button == MouseButtons.Left && e.X >= Width - Scale(56) && e.X < Width - Scale(28);
            bool route = routePressed && e.Button == MouseButtons.Left && e.X >= Width - Scale(28);
            agentPressed = false;
            disconnectPressed = false;
            routePressed = false;
            base.OnMouseUp(e);
            if (closeFeed) close?.Invoke();
            if (disconnect && viewer is { IsDisposed: false }) viewer.BeginInvoke(viewer.Close);
            if (agent && viewer is { IsDisposed: false }) viewer.BeginInvoke(viewer.ToggleAgentPanel);
            if ((route || e.Button == MouseButtons.Right) && viewer is { IsDisposed: false } && Owner is { } owner)
                viewer.ShowRouteMenu(owner, new Point(Bounds.Left + e.X, Bounds.Bottom));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                progressTimer.Dispose();
                if (viewer is not null) viewer.SessionIndicatorsChanged -= RefreshIndicators;
            }
            base.Dispose(disposing);
        }
    }
}
