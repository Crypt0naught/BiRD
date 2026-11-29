namespace BetterRemoteDesktop;

// Shared by the Viewer and Nest. Hosts supply authority and desktop connections;
// inventory, layout and conversation switching stay in this module.
public sealed class BirdsEyeWorkspace : UserControl
{
    public SplitContainer Split { get; } = new() { Dock = DockStyle.Fill, Size = new(1000, 600),
        Panel1MinSize = 180, Panel2MinSize = 200, SplitterDistance = 275, SplitterWidth = 6,
        FixedPanel = FixedPanel.Panel1, AccessibleName = "Resize Bird's Eye and the workspace", TabStop = true };
    public BirdsEyePanel Machines { get; }
    public Panel ChatArea { get; } = new() { Dock = DockStyle.Fill, Visible = false };
    public bool ChatShowing { get; private set; }
    public string? ChatHostId { get; private set; }
    public bool HasChat => chat is not null;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<bool>? DesktopSelected { get; set; }
    public bool DesktopInputAllowed => (DesktopSelected?.Invoke() ?? true) && Visible && !ChatShowing && !Split.Panel1.ContainsFocus && !showMachines.ContainsFocus;
    public event EventHandler? ChatVisibilityChanged;
    public event EventHandler? SidebarVisibilityChanged;
    private readonly SidebarTab hideMachines = new() { Text = "hide", Width = 24, Height = 76, Location = new(0, 60),
        AccessibleName = "Hide Bird's Eye machine list", TabStop = true };
    private readonly SidebarTab showMachines = new() { Text = "show", Width = 24, Height = 76, Location = new(0, 60),
        AccessibleName = "Show Bird's Eye machine list", Visible = false, TabStop = true };
    private readonly Panel revealEdge = new() { Dock = DockStyle.Left, Width = 24, Visible = false, BackColor = AppAppearance.Background };
    private readonly Control desktop;
    private readonly Func<NestAdminMachine, CancellationToken, Task<AdminAgentPanel>> openChat;
    private readonly CancellationTokenSource stop = new();
    private AdminAgentPanel? chat;
    private string? chatSession;
    private int sidebarWidth = 275, chatGeneration, layoutWidth;
    private bool openingChat;
    private bool machineListAvailable = true, machineListRequested = true, updatingSidebar;
    private Task pendingChat = Task.CompletedTask;

    public BirdsEyeWorkspace(Control desktop, Func<CancellationToken, Task<NestAdminMachine[]>> read,
        Func<NestAdminMachine, Task> connect, Func<NestAdminMachine, CancellationToken, Task<AdminAgentPanel>> openChat,
        Func<NestAdminMachine, Task>? configureRouting = null, Func<NestAdminMachine, Task>? configureHostUpdates = null,
        Func<NestAdminMachine, Task>? restartHost = null)
    {
        this.desktop = desktop; this.openChat = openChat; Dock = DockStyle.Fill;
        Machines = new BirdsEyePanel(read, connect, OpenChat, configureRouting, configureHostUpdates, restartHost);
        Split.Panel1.Controls.Add(Machines); desktop.Dock = DockStyle.Fill;
        var edge = new Panel { Dock = DockStyle.Right, Width = 24, BackColor = AppAppearance.Background };
        hideMachines.ResizeSidebar = showMachines.ResizeSidebar = ResizeSidebar;
        hideMachines.ResizeFinished = showMachines.ResizeFinished = () => UpdateSidebar();
        edge.Controls.Add(hideMachines); Split.Panel1.Controls.Add(edge);
        Split.Panel2.Controls.Add(desktop); Split.Panel2.Controls.Add(ChatArea); Controls.Add(Split);
        revealEdge.Controls.Add(showMachines); Controls.Add(revealEdge);
        hideMachines.Click += (_, _) => ShowMachines(false);
        showMachines.Click += (_, _) => ShowMachines(true);
        layoutWidth = Split.ClientSize.Width;
        Split.SplitterMoved += (_, _) =>
        {
            if (!updatingSidebar && !Split.Panel1Collapsed && layoutWidth == Split.ClientSize.Width)
                sidebarWidth = Split.SplitterDistance;
        };
        Split.SizeChanged += (_, _) => UpdateSidebar();
        UpdateSidebar();
    }

    private void ResizeSidebar(int screenX)
    {
        if (!machineListAvailable) return;
        machineListRequested = true;
        UpdateSidebar(screenX);
    }

    private sealed class SidebarTab : Button
    {
        internal Action<int>? ResizeSidebar;
        internal Action? ResizeFinished;
        private Point? pressed;
        private bool dragging, releasing;
        private int startRight;

        internal SidebarTab()
        {
            FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 1;
            Cursor = Cursors.SizeWE; Padding = Padding.Empty;
            AccessibleDescription = "Click to show or hide Bird's Eye; drag left or right to resize it.";
            AppAppearance.ThemeChanged += RefreshTheme;
            RefreshTheme(null, EventArgs.Empty);
        }

        private void RefreshTheme(object? sender, EventArgs e)
        {
            BackColor = AppAppearance.Surface; ForeColor = AppAppearance.Text;
            FlatAppearance.BorderColor = AppAppearance.TabBorder;
            FlatAppearance.MouseOverBackColor = AppAppearance.Selection;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using var background = new SolidBrush(ClientRectangle.Contains(PointToClient(MousePosition))
                ? FlatAppearance.MouseOverBackColor : BackColor);
            e.Graphics.FillRectangle(background, ClientRectangle);
            ControlPaint.DrawBorder(e.Graphics, ClientRectangle, FlatAppearance.BorderColor, ButtonBorderStyle.Solid);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -3, -3));
            // A rotated word remains readable in the narrow, square-cornered tab.
            var state = e.Graphics.Save();
            e.Graphics.TranslateTransform(Width / 2f, Height / 2f);
            e.Graphics.RotateTransform(-90);
            using var ink = new SolidBrush(ForeColor);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            e.Graphics.DrawString(Text, Font, ink, new Rectangle(-Height / 2, -Width / 2, Height, Width), format);
            e.Graphics.Restore(state);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                pressed = PointToScreen(e.Location); startRight = PointToScreen(new Point(Width, 0)).X; dragging = false;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (pressed is not { } start) return;
            var current = PointToScreen(e.Location);
            if (!dragging && Math.Abs(current.X - start.X) * 2 < SystemInformation.DragSize.Width) return;
            dragging = true;
            ResizeSidebar?.Invoke(startRight + current.X - start.X);
        }

        protected override void OnClick(EventArgs e)
        {
            if (!dragging) base.OnClick(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            bool finished = dragging;
            releasing = true;
            try { base.OnMouseUp(e); }
            finally { releasing = false; pressed = null; dragging = false; }
            if (finished) ResizeFinished?.Invoke();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            bool finished = !releasing && pressed is not null && dragging;
            if (!releasing) { pressed = null; dragging = false; }
            base.OnMouseCaptureChanged(e);
            if (finished) ResizeFinished?.Invoke();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) AppAppearance.ThemeChanged -= RefreshTheme;
            base.Dispose(disposing);
        }
    }

    public void ShowMachines(bool visible)
    {
        machineListRequested = visible && machineListAvailable;
        UpdateSidebar();
    }

    public void SetMachineListAvailable(bool available)
    {
        machineListAvailable = available;
        if (!available) machineListRequested = false;
        UpdateSidebar();
    }

    private void UpdateSidebar(int? resizeScreenX = null)
    {
        if (updatingSidebar) return;
        bool wasCollapsed = Split.Panel1Collapsed;
        updatingSidebar = true;
        try
        {
            int remaining = Split.Panel2MinSize + Split.SplitterWidth;
            bool fits = ClientSize.Width - remaining >= Split.Panel1MinSize;
            bool visible = machineListAvailable && machineListRequested && fits;
            if (visible)
            {
                revealEdge.Visible = false;
                int maximum = Split.ClientSize.Width - remaining;
                visible = maximum >= Split.Panel1MinSize;
                if (visible)
                {
                    Split.Panel1Collapsed = false;
                    int width = resizeScreenX is { } x
                        ? Split.PointToClient(new Point(x, 0)).X + Split.SplitterWidth / 2 : sidebarWidth;
                    int bounded = Math.Clamp(width, Split.Panel1MinSize, maximum);
                    if (Split.SplitterDistance != bounded) Split.SplitterDistance = bounded;
                    if (resizeScreenX.HasValue) sidebarWidth = bounded;
                }
            }
            if (!visible) Split.Panel1Collapsed = true;
            showMachines.Visible = revealEdge.Visible = machineListAvailable && fits && !visible;
            layoutWidth = Split.ClientSize.Width;
        }
        finally { updatingSidebar = false; }
        if (wasCollapsed != Split.Panel1Collapsed) SidebarVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task OpenChat(NestAdminMachine host)
    {
        if (openingChat || IsDisposed || stop.IsCancellationRequested) return Task.CompletedTask;
        return pendingChat = OpenChatCore(host);
    }

    private async Task OpenChatCore(NestAdminMachine host)
    {
        if (openingChat || IsDisposed) return;
        if (chat is not null && ChatHostId == host.Id && chatSession == host.Controller?.Id)
        { ShowChat(!ChatShowing); return; }
        openingChat = true; int generation = chatGeneration;
        try
        {
            var panel = await openChat(host, stop.Token);
            if (IsDisposed || stop.IsCancellationRequested || generation != chatGeneration) { panel.Dispose(); return; }
            SetChat(panel, host);
        }
        finally { openingChat = false; }
    }

    public void SetChat(AdminAgentPanel panel, NestAdminMachine host)
    {
        chat?.Dispose(); chat = panel; ChatHostId = host.Id; chatSession = host.Controller?.Id;
        panel.Dock = DockStyle.Fill; ChatArea.Text = $"Agentic · {host.Name}"; ChatArea.Controls.Add(panel);
        panel.CloseRequested += (_, _) => { if (chat == panel) ShowChat(false); };
        ShowChat(true);
    }

    public void ShowChat(bool visible)
    {
        ChatShowing = visible && chat is not null;
        desktop.Visible = !ChatShowing; ChatArea.Visible = ChatShowing;
        if (ChatShowing) ChatArea.BringToFront(); else desktop.BringToFront();
        ChatVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CloseChat()
    {
        chatGeneration++; chat?.Dispose(); chat = null; ChatHostId = chatSession = null; ShowChat(false);
    }

    public async Task CloseConnections()
    {
        stop.Cancel(); CloseChat();
        try { await pendingChat; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { stop.Cancel(); stop.Dispose(); }
        base.Dispose(disposing);
    }
}
