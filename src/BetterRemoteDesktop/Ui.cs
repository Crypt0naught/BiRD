using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using ToolbarIcon = BetterRemoteDesktop.ViewerIcons.Icon;

namespace BetterRemoteDesktop;

public sealed partial class Viewer : Form
{
    static readonly TimeSpan InputFrameLifetime = TimeSpan.FromMilliseconds(1500);
    static readonly TimeSpan ControlPollInterval = TimeSpan.FromSeconds(2);
    readonly Connection connection;
    readonly Func<NestControlChallenge, CancellationToken, Task<NestControlProof?>>? controlProofProvider;
    readonly string name;
    readonly bool tabbed;
    readonly FullScreenWindow? standaloneFullScreen;
    readonly FullScreenKeyboard fullScreenKeyboard;
    readonly Font fullScreenToolbarFont = new("Segoe UI", 10f);
    readonly ViewerPicture picture = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(16, 20, 28), TabStop = true };
    readonly Panel viewport = new() { Dock = DockStyle.Fill, BackColor = Color.FromArgb(16, 20, 28) };
    readonly Label connectionNotice = new()
    {
        Dock = DockStyle.Top, Padding = new Padding(16, 10, 16, 10), TextAlign = ContentAlignment.MiddleLeft,
        AccessibleName = "Connection progress", BackColor = AppAppearance.Surface, ForeColor = AppAppearance.Text
    };
    readonly ToolStripLabel status = new("Connecting…") { AutoToolTip = true };
    readonly ToolStrip toolbar = new ControlRequestToolStrip() { Dock = DockStyle.Top, LayoutStyle = ToolStripLayoutStyle.HorizontalStackWithOverflow,
        GripStyle = ToolStripGripStyle.Hidden, CanOverflow = true, ShowItemToolTips = true, ImageScalingSize = new Size(38, 38) };
    readonly ToolStripItem[] sessionTools;
    readonly ToolStripButton control = ToolButton(ToolbarIcon.Input, "Enable input", "Enable or release remote mouse and keyboard control.", toggle: true, enabled: false);
    readonly ControlRequestButton requestControl = new();
    readonly ToolStripButton sendSecureAttention = ToolButton(ToolbarIcon.SecureAttention, "Send Ctrl+Alt+Delete",
        "Send Ctrl+Alt+Delete to the remote computer.", enabled: false);
    readonly ToolStripButton fullScreen = ToolButton(ToolbarIcon.FullScreen, "Full screen", "Enter or leave full screen. Enabling also copies the remote desktop to the synced clipboard.", toggle: true);
    readonly Button toolbarTab = new()
    {
        Text = "⌄", AccessibleName = "Show session toolbar", Size = new Size(68, 20),
        BackColor = Color.FromArgb(29, 53, 78), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Visible = false
    };
    bool toolbarCollapsed;
    long leftToolbar;
    readonly ToolStripDropDownButton monitorPicker = new() { Enabled = false, ShowDropDownArrow = false };
    RemoteMonitor[] monitors = [];
    string? selectedMonitor;
    Action? switchVideo;
    long lastDisplaySwitch;
    readonly CancellationTokenSource stop = new();
    readonly ViewerMediaLifecycle media = new();
    readonly record struct InputWork(Request Command, long Queued, DragGesture? Drag = null, TaskCompletionSource<bool>? Completion = null);
    static readonly Request HoverMarker = new("ui-hover");
    Channel<InputWork>? inputs;
    (Point Point, long Queued, long ZoomRevision, long DesktopGeneration)? pendingHover;
    bool hoverQueued;
    VideoFormat? frame;
    (Point Local, Point Remote)? press;
    DragGesture? drag;
    bool supportsDrag;
    bool supportsControl, controlGranted, syncingControl;
    bool restoreControlAfterReconnect;
    bool supportsSecureAttention;
    bool controlCommandPending;
    ControlState controlState = new(false, false, null, null);
    string? controlError;
    long lastControlCheck;
    Action? abortInput;
    long lastFrame;
    Task? session;
    public string? RelayUrl { get; private set; }
    public bool IsFullScreen => fullScreen.Checked;
    public ToolStrip FloatingToolbar => toolbar;
    public void LayoutSessionToolbar() => PositionToolbar();
    public event EventHandler? WorkspaceChromeChanged;
    public event EventHandler? SessionIndicatorsChanged;
    public event EventHandler? ControlRequestReceived;

    public void SetWorkspaceFullScreen(bool enabled)
    {
        if (!tabbed || IsDisposed || Disposing || IsFullScreen == enabled) return;
        fullScreen.Checked = enabled;
        if (enabled) SetToolbarCollapsed(false);
    }

    public void PlaceSessionTools(ToolStrip? shared)
    {
        var target = shared ?? toolbar;
        if (sessionTools[0].Owner == target) return;
        int index = shared is null ? toolbar.Items.IndexOf(status) : shared.Items.Count;
        foreach (var item in sessionTools)
        {
            item.Owner?.Items.Remove(item);
            target.Items.Insert(index++, item);
        }
    }

    public Viewer(Connection connection) : this(connection, connection.Host) { }

    public Viewer(Connection connection, string name) : this(connection, name, tabbed: false) { }

    public Viewer(Connection connection, string name, bool tabbed,
        Func<NestControlChallenge, CancellationToken, Task<NestControlProof?>>? controlProofProvider = null,
        Action<string>? openCollaboration = null)
    {
        this.connection = connection;
        this.name = name;
        this.tabbed = tabbed;
        standaloneFullScreen = tabbed ? null : new FullScreenWindow(this);
        fullScreenKeyboard = new(KeyboardCaptureWindow, chord => Enqueue(new Request("key", Text: chord)));
        this.controlProofProvider = controlProofProvider;
        this.openCollaboration = openCollaboration;
        UpdateTitle();
        Icon = AppBrand.WindowIcon; Width = 1100; Height = 760; KeyPreview = true;
        AppAppearance.StyleStrip(toolbar);
        var disconnect = ToolButton(ToolbarIcon.Disconnect, "Disconnect", "Disconnect and close this viewer.");
        if (NestProtocol.IsPresentationKey(connection.Token))
        {
            control.Available = false;
        }
        sendSecureAttention.ImageScaling = ToolStripItemImageScaling.None;
        sendSecureAttention.Click += (_, _) => Enqueue(new Request(SecureAttention.Operation));
        UpdateSecureAttentionButton();
        requestControl.Available = false;
        requestControl.AlertEnd = clipboardToggle;
        SetIcon(monitorPicker, ToolbarIcon.Monitors, "Select monitor", "Select a remote monitor or View All.");
        SetNetworkStatus(ToolbarIcon.NetworkOffline, "Connecting…");
        viewerCounter.Click += (_, _) => ViewerPresenceUi.Show(this, Presence, () => Presence);
        InitializeVideoIndicators();
        ResetVideoIndicators();
        sessionTools = [viewerCounter, speedIndicator, monitorPicker, new ToolStripSeparator(),
            control, requestControl, sendSecureAttention, new ToolStripSeparator(), focusZoom, fullScreen,
            new ToolStripSeparator(), audio, clipboardToggle];
        toolbar.Items.AddRange([disconnect, routeIndicator, chipIndicator, .. sessionTools, status, screenshotStatus]);
        if (tabbed) disconnect.Available = routeIndicator.Available = chipIndicator.Available = status.Available = false;
        toolbar.Visible = !tabbed;
        UpdateToolbarAppearance();
        InitializeClipboard();
        audio.CheckedChanged += async (_, _) => await UpdateAudio();
        InitializeAudioMenu();
        var hideToolbar = new System.Windows.Forms.Timer { Interval = 125 };
        viewport.Controls.Add(picture);
        viewport.Controls.Add(connectionNotice);
        connectionNotice.BringToFront();
        connectionNotice.SizeChanged += (_, _) => SizeConnectionNotice();
        connectionNotice.FontChanged += (_, _) => SizeConnectionNotice();
        ShowConnectionNotice("Connecting…");
        Controls.Add(viewport); Controls.Add(toolbar); Controls.Add(toolbarTab);
        toolbarTab.FlatAppearance.BorderColor = Color.FromArgb(100, 133, 167);
        AppAppearance.RoundCorners(toolbarTab, 7);
        toolbarTab.BringToFront();
        Resize += (_, _) => PositionToolbar();
        toolbar.Layout += (_, _) => PositionToolbar();
        toolbarAnimation.Tick += (_, _) => AnimateToolbar();
        DpiChangedAfterParent += (_, _) => { UpdateToolbarAppearance(); PositionToolbar(); };
        DpiChanged += (_, _) => { UpdateToolbarAppearance(); PositionToolbar(); };
        toolbarTab.Click += (_, _) => SetToolbarCollapsed(false);
        toolbarTab.MouseEnter += (_, _) => { if (IsFullScreen) SetToolbarCollapsed(false); };
        hideToolbar.Tick += (_, _) =>
        {
            if (!media.Visible) return;
            if (!IsFullScreen || controlState.Incoming is not null || toolbarCollapsed || toolbarAnimation.Enabled ||
                toolbar.RectangleToScreen(toolbar.ClientRectangle).Contains(MousePosition) ||
                toolbarTab.RectangleToScreen(toolbarTab.ClientRectangle).Contains(MousePosition) ||
                toolbar.OverflowButton.DropDown.Visible || toolbar.Items.OfType<ToolStripDropDownItem>().Any(item => item.DropDown.Visible))
            {
                leftToolbar = 0;
                return;
            }
            if (leftToolbar == 0) leftToolbar = Stopwatch.GetTimestamp();
            else if (Stopwatch.GetElapsedTime(leftToolbar) >= TimeSpan.FromMilliseconds(500)) SetToolbarCollapsed(true);
        };
        viewport.Resize += (_, _) => LayoutPicture();
        disconnect.Click += (_, _) => Close();
        fullScreen.CheckedChanged += (_, _) =>
        {
            UpdateToolbarAppearance();
            speedIndicator.Available = !IsFullScreen;
            clipboardMenu.Available = false;
            chipIndicator.Available = !tabbed && !IsFullScreen;
            routeIndicator.Available = status.Available = !tabbed && !IsFullScreen;
            screenshotStatus.Available = !tabbed && !IsFullScreen && !string.IsNullOrEmpty(screenshotStatus.Text);
            toolbar.Font = IsFullScreen ? fullScreenToolbarFont : Font;
            toolbar.AutoSize = !IsFullScreen;
            toolbar.LayoutStyle = IsFullScreen ? ToolStripLayoutStyle.Flow : ToolStripLayoutStyle.HorizontalStackWithOverflow;
            if (toolbar.LayoutSettings is FlowLayoutSettings flow) flow.WrapContents = true;
            toolbar.Dock = IsFullScreen ? DockStyle.None : DockStyle.Top;
            if (!IsFullScreen) Controls.SetChildIndex(toolbar, Controls.Count - 1);
            hideToolbar.Enabled = IsFullScreen && media.Visible;
            FinishDrag(null);
            standaloneFullScreen?.Set(IsFullScreen);
            SetToolbarCollapsed(IsFullScreen);
            WorkspaceChromeChanged?.Invoke(this, EventArgs.Empty);
            LayoutPicture();
            UpdateKeyboardCapture();
        };
        // CheckedChanged also runs for workspace/tab projection. Capture only a user click.
        fullScreen.Click += (_, _) => QueueModeScreenshot(ClipboardWire.Screen, !fullScreen.Checked, fullScreen.Checked);
        focusZoom.Click += (_, _) => ToggleFocusZoom();
        picture.MouseClick += (_, e) =>
        {
            picture.Focus();
            if (!supportsDrag || e.Button != MouseButtons.Left) ClickAt(e.Location, e.Button);
        };
        picture.MouseDown += (_, e) =>
        {
            if (!supportsDrag || e.Button != MouseButtons.Left || !CanSendInput() ||
                MapRemotePoint(e.Location) is not { } point) return;
            picture.Focus();
            press = (e.Location, point);
            picture.Capture = true;
        };
        picture.MouseMove += (_, e) =>
        {
            cursorOverPicture = true;
            ApplyRemoteCursor();
            if (press is not { } start)
            {
                if (e.Button == MouseButtons.None && CanSendInput() && MapRemotePoint(e.Location) is { } point) QueueHover(point);
                return;
            }
            if ((e.Button & MouseButtons.Left) == 0 || !CanSendInput()) { FinishDrag(null); return; }
            if (drag is null)
            {
                var threshold = SystemInformation.DragSize;
                int dragMinX = Math.Max(threshold.Width, 6);
                int dragMinY = Math.Max(threshold.Height, 6);
                if (Math.Abs(e.X - start.Local.X) < dragMinX &&
                    Math.Abs(e.Y - start.Local.Y) < dragMinY) return;
                var gesture = new DragGesture();
                if (!Enqueue(new Request(DragGesture.Start, X: start.Remote.X, Y: start.Remote.Y,
                    PictureZoomRevision: frame?.PictureZoomRevision ?? 0), gesture))
                { FinishDrag(null); return; }
                drag = gesture;
            }
            if (MapRemotePoint(e.Location, clamp: true) is { } dragPoint) drag.Update(dragPoint);
        };
        picture.MouseLeave += (_, _) => { pendingHover = null; ResetCursorTracking(); };
        picture.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || press is not { } start) return;
            if (drag is null) ClickRemotePoint(start.Remote, e.Button);
            var end = CanSendInput() ? MapRemotePoint(e.Location, clamp: true) : null;
            FinishDrag(end);
        };
        picture.MouseCaptureChanged += (_, _) =>
        {
            if (!picture.Capture) FinishDrag(null);
        };
        control.CheckedChanged += (_, _) => RequestControlChange();
        requestControl.Click += (_, _) => RespondOrRequestControl();
        picture.MouseWheel += (_, e) => Enqueue(new Request("scroll", Delta: Math.Clamp(e.Delta, -1200, 1200)));
        picture.PreviewKeyDown += (_, e) =>
        {
            // WinForms otherwise consumes these keys for local focus navigation.
            if (CanSendInput() && (e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down ||
                e.KeyCode == Keys.Tab && !e.Control && !e.Alt))
                e.IsInputKey = true;
        };
        KeyDown += (_, e) =>
        {
            if (fullScreenKeyboard.Active) return;
            if (picture.Focused && TryPictureZoom(e.KeyData)) { e.Handled = true; e.SuppressKeyPress = true; return; }
            if (!CanSendInput() || !picture.Focused || e.KeyCode is Keys.ControlKey or Keys.ShiftKey or Keys.Menu) return;
            var chord = (e.Control ? "Ctrl+" : "") + (e.Alt ? "Alt+" : "") + (e.Shift ? "Shift+" : "") + e.KeyCode;
            Enqueue(new Request("key", Text: chord)); e.Handled = true; e.SuppressKeyPress = true;
        };
        Shown += async (_, _) =>
        {
            var owner = tabbed ? Parent?.FindForm() : this;
            if (owner is not null)
            {
                EventHandler deactivate = (_, _) => { fullScreenKeyboard.Clear(); ResetCursorTracking(); };
                EventHandler visibility = (_, _) => UpdateMediaVisibility();
                owner.Deactivate += deactivate;
                owner.Resize += visibility;
                owner.VisibleChanged += visibility;
                Disposed += (_, _) =>
                {
                    owner.Deactivate -= deactivate;
                    owner.Resize -= visibility;
                    owner.VisibleChanged -= visibility;
                };
            }
            UpdateMediaVisibility();
            session = Run();
            await session;
        };
        VisibleChanged += (_, _) =>
        {
            UpdateMediaVisibility();
            UpdateKeyboardCapture();
            if (Visible || TopLevel) return;
            FinishDrag(null);
        };
        FormClosing += async (_, e) =>
        {
            if (!tabbed) fullScreen.Checked = false;
            if (session is { IsCompleted: false })
            {
                e.Cancel = true;
                if (stop.IsCancellationRequested) return;
                stop.Cancel();
                await session;
                Close();
            }
        };
        FormClosed += (_, _) =>
        {
            ClipboardExchange.Finish(remoteCopyExchange, false);
            clipboardTransfer?.Cancel();
            foreach (var indicator in new ToolStripItem[] { routeIndicator, speedIndicator, chipIndicator })
            {
                var icon = indicator.Image;
                indicator.Image = null;
                icon?.Dispose();
            }
            // PictureBox stops its image animator when the image is detached.
            picture.ClearGpu();
            var image = picture.Image;
            picture.Image = null;
            image?.Dispose();
            stop.Dispose();
        };
        Disposed += (_, _) => { media.Dispose(); toolbarAnimation.Dispose(); hideToolbar.Dispose(); fullScreenKeyboard.Dispose(); fullScreenToolbarFont.Dispose(); };
    }

    private void UpdateMediaVisibility()
    {
        var owner = tabbed ? Parent?.FindForm() : this;
        bool shown = Visible && owner?.WindowState != FormWindowState.Minimized;
        if (media.Visible == shown) return;
        media.SetVisible(shown);
        // Invalidate input across either edge, including a rapid hide/show. Never
        // replay a queued gesture or acquire control merely because a tab opens.
        lastDisplaySwitch = Stopwatch.GetTimestamp();
        if (shown && RelayUrl is not null) activeMigration?.Wake();
        lastFrame = 0;
        pendingHover = null;
        FinishDrag(null);
        fullScreenKeyboard.Clear();
        ResetCursorTracking();
        UpdateKeyboardCapture();
    }

    private static ToolStripButton ToolButton(ToolbarIcon icon, string label, string tip, bool toggle = false, bool enabled = true)
    {
        var button = new ToolStripButton { CheckOnClick = toggle, Enabled = enabled };
        SetIcon(button, icon, label, tip);
        return button;
    }

    private static void SetIcon(ToolStripItem item, ToolbarIcon icon, string label, string tip)
    {
        item.Image = ViewerIcons.Draw(icon);
        EventHandler refresh = (_, _) =>
        {
            var previous = item.Image;
            item.Image = icon == ToolbarIcon.SecureAttention
                ? ViewerIcons.DrawSecureAttention(item.Owner is { } owner && owner.ImageScalingSize.Width >= 40 * owner.DeviceDpi / 96,
                    item.Owner?.DeviceDpi ?? 96)
                : ViewerIcons.Draw(icon);
            previous?.Dispose();
        };
        AppAppearance.ThemeChanged += refresh;
        item.OwnerChanged += refresh;
        item.Disposed += (_, _) => { AppAppearance.ThemeChanged -= refresh; item.Image?.Dispose(); };
        item.DisplayStyle = ToolStripItemDisplayStyle.Image;
        item.Text = item.AccessibleName = label;
        item.AutoToolTip = false;
        item.ToolTipText = tip;
        item.Padding = new Padding(3, 1, 3, 1);
    }

    private IntPtr KeyboardCaptureWindow()
    {
        var owner = tabbed ? Parent?.FindForm() : this;
        return IsFullScreen && CanSendInput() && owner is { IsHandleCreated: true, Enabled: true } &&
            !toolbar.OverflowButton.DropDown.Visible && !toolbar.Items.OfType<ToolStripDropDownItem>().Any(item => item.DropDown.Visible)
            ? owner.Handle : IntPtr.Zero;
    }

    private void UpdateKeyboardCapture()
    {
        if (!IsFullScreen || !controlGranted || !media.Visible || !Visible) fullScreenKeyboard.Dispose();
        else if (!fullScreenKeyboard.Enable())
            control.ToolTipText = "Windows shortcut capture could not start. Click the remote picture to use ordinary keys.";
    }

    private void UpdateSecureAttentionButton()
    {
        sendSecureAttention.Enabled = supportsSecureAttention && controlGranted;
        sendSecureAttention.ToolTipText = !supportsSecureAttention
            ? "Requires the remote Windows host service and a policy that allows software secure attention."
            : !controlGranted ? "Take control to send Ctrl+Alt+Delete." : "Send Ctrl+Alt+Delete to the remote computer.";
    }

    private void SelectMonitor(string? monitor, bool focusSwitch = false)
    {
        if (monitor == selectedMonitor || switchVideo is not { } change) return;
        if (!focusSwitch) ClearFocusZoom(restoreMonitor: false, layout: false);
        selectedMonitor = monitor;
        lastDisplaySwitch = Stopwatch.GetTimestamp();
        frame = null;
        FinishDrag(null);
        focusZoom.Enabled = false;
        monitorPicker.Enabled = false;
        status.Text = "Switching remote monitors…";
        change();
    }

    private void ShowMonitors(VideoFormat format)
    {
        monitors = format.Monitors ?? [];
        selectedMonitor = format.Monitor;
        foreach (var item in monitorPicker.DropDownItems.Cast<ToolStripItem>().ToArray()) item.Dispose();
        monitorPicker.Enabled = monitors.Length != 0 && (!sharedHost || controlGranted);
        for (int i = 0; i < monitors.Length; i++)
        {
            var monitor = monitors[i];
            const string displayPrefix = @"\\.\DISPLAY";
            int number = monitor.Id.StartsWith(displayPrefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(monitor.Id.AsSpan(displayPrefix.Length), out int displayNumber) ? displayNumber : i + 1;
            var label = $"Monitor {number}{(monitor.Primary ? " (Primary)" : "")} · {monitor.Bounds.Width}×{monitor.Bounds.Height}";
            AddMonitorOption(label, monitor.Id);
        }
        if (monitors.Length != 0)
        {
            monitorPicker.DropDownItems.Add(new ToolStripSeparator());
            var all = AddMonitorOption("View All", DisplayLayout.All);
            all.Enabled = DisplayLayout.CanCapture(DisplayLayout.AllBounds(monitors));
            if (!all.Enabled) all.ToolTipText = "The combined desktop exceeds the capture limit.";
        }

        ToolStripMenuItem AddMonitorOption(string label, string id)
        {
            var item = new ToolStripMenuItem(label) { Checked = selectedMonitor == id };
            item.Click += (_, _) => SelectMonitor(id);
            monitorPicker.DropDownItems.Add(item);
            return item;
        }
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<bool>? WorkspaceInputAllowed { get; set; }
    private bool CanSendInput() => WorkspaceInputAllowed?.Invoke() != false && agentPanel?.Visible != true && media.Visible && Visible && control.Enabled && control.Checked && controlGranted && frame is not null &&
        Stopwatch.GetElapsedTime(lastFrame) <= InputFrameLifetime;

    private void LayoutPicture()
    {
        picture.Crop = frame is { } current ? FocusRegion(current) : null;
        picture.RedrawGpu();
        picture.Invalidate();
    }

    private void RequestControlChange()
    {
        if (syncingControl) return;
        restoreControlAfterReconnect = false;
        if (!control.Checked) FinishDrag(null);
        if (!supportsControl) return;
        controlGranted = false;
        if (!clipboardShared) clipboardTransfer?.Cancel();
        UpdateKeyboardCapture();
        UpdateSecureAttentionButton();
        UpdateTitle();
        UpdateClipboardButtons();
        QueueControl(new Request(control.Checked
            ? Presence?.Controller is { ClientKind: "codex", AgentThread: not null } ? ControlLease.RequestTransfer : ControlLease.Claim
            : ControlLease.Release));
    }

    private void RespondOrRequestControl()
    {
        if (controlState.Incoming is not { } id)
        {
            QueueControl(new Request(ControlLease.RequestTransfer));
            return;
        }
        using var dialog = new ControlRequestDialog(id, controlState, () => controlState);
        var result = dialog.ShowDialog(this);
        if (!controlState.Granted || controlState.Incoming != id || result is not (DialogResult.Yes or DialogResult.No)) return;
        QueueControl(new Request(result == DialogResult.Yes ? ControlLease.Approve : ControlLease.Decline, Text: id));
    }

    private void QueueControl(Request request)
    {
        if (inputs is not { } queue || controlCommandPending) return;
        RouteInputQueued();
        controlCommandPending = true;
        controlError = null;
        control.Enabled = requestControl.Enabled = false;
        if (!queue.Writer.TryWrite(new InputWork(request, 0))) abortInput?.Invoke();
    }

    private void ShowControl(ControlState state)
    {
        if (inputs is null) return;
        bool newRequest = state.Granted && state.Incoming is not null && state.Incoming != controlState.Incoming;
        if (state.Presence is not null) ShowPresence(state.Presence, PingMilliseconds);
        if (controlState != state) controlError = null;
        controlState = state;
        if (!state.Granted && controlGranted) FinishDrag(null);
        bool available = !controlCommandPending && !state.Waiting;
        SetControl(state.Granted, available);
        requestControl.Enabled = available && (!state.Granted || state.Incoming is not null);
        requestControl.SetPending(state.Granted && state.Incoming is not null, state.Requester?.Name);
        if (state.Incoming is not null && IsFullScreen && toolbarCollapsed) SetToolbarCollapsed(false);
        if (newRequest) ControlRequestReceived?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateTitle()
    {
        string? notice = controlError ?? (controlState.Incoming is not null ? "Another viewer is requesting control"
            : controlState.Waiting ? "Waiting for the controller to respond…" : controlState.Notice);
        string? access = controlGranted ? "You have control" : inputs is not null ? "View only" : null;
        Text = string.Join("  ·  ", new[] { AppBrand.Name, name, access, notice }.OfType<string>());
    }

    private void SetControl(bool granted, bool enabled)
    {
        syncingControl = true;
        if (!granted)
        {
            if (!clipboardShared)
            {
                clipboardTransfer?.Cancel();
                ClipboardExchange.Finish(remoteCopyExchange, false);
                remoteCopyExchange = null;
                pendingRemoteCopy = null;
            }
            lastClipboardFocus = 0;
        }
        controlGranted = control.Checked = granted;
        if (!granted) { remoteCursor = null; if (media.Visible) picture.Cursor = Cursors.Default; }
        if (sharedHost)
        {
            monitorPicker.Enabled = granted && frame?.Focused != true && monitors.Length != 0;
        }
        control.Enabled = enabled;
        if (supportsFocusVideo) focusZoom.Enabled = enabled && granted;
        syncingControl = false;
        UpdateClipboardButtons();
        UpdateTitle();
        UpdateKeyboardCapture();
        UpdateSecureAttentionButton();
    }

    private void ClickAt(Point location, MouseButtons button)
    {
        if (!CanSendInput() || MapRemotePoint(location) is not { } point) return;
        ClickRemotePoint(point, button);
    }

    private void ClickRemotePoint(Point point, MouseButtons button)
    {
        if (!CanSendInput()) return;
        pendingHover = null;
        Enqueue(new Request("click", X: point.X, Y: point.Y,
            Button: button == MouseButtons.Right ? "right" : button == MouseButtons.Middle ? "middle" : "left",
            PictureZoomRevision: frame?.PictureZoomRevision ?? 0));
    }
    private void FinishDrag(Point? point)
    {
        var active = drag;
        bool captured = press is not null;
        drag = null;
        press = null;
        active?.Finish(point);
        if (captured) picture.Capture = false;
    }
    private void QueueHover(Point point)
    {
        if (inputs is not { } queue) return;
        RouteInputQueued();
        pendingHover = (point, Stopwatch.GetTimestamp(), frame?.PictureZoomRevision ?? 0, frame?.DesktopGeneration ?? 0);
        // Keep at most one pending move so mouse traffic cannot fill the command queue.
        if (!hoverQueued) hoverQueued = queue.Writer.TryWrite(new InputWork(HoverMarker, 0));
    }

    bool Enqueue(Request request, DragGesture? gesture = null)
    {
        if (!CanSendInput() || inputs is not { } queue) return false;
        RouteInputQueued();
        request = request with { DesktopGeneration = frame?.DesktopGeneration ?? 0 };
        if (queue.Writer.TryWrite(new InputWork(request, Stopwatch.GetTimestamp(), gesture))) return true;
        status.Text = "Input queue full; command was not sent.";
        return false;
    }
    public static Point? MapPoint(Point point, Size viewport, Frame frame) => MapPoint(point, viewport,
        new VideoFormat(frame.Width, frame.Height, frame.SourceWidth, frame.SourceHeight, frame.OriginX, frame.OriginY));

    private Point? MapRemotePoint(Point point, bool clamp = false) =>
        MapPoint(point, picture.ClientSize, frame!, clamp, picture.Crop);

    internal static RectangleF FitPicture(Size viewport, Size source)
    {
        if (source.Width <= 0 || source.Height <= 0) return RectangleF.Empty;
        float width = (float)Math.Min(viewport.Width, (double)viewport.Height * source.Width / source.Height);
        float height = (float)Math.Min(viewport.Height, (double)viewport.Width * source.Height / source.Width);
        return new RectangleF((viewport.Width - width) / 2, (viewport.Height - height) / 2, width, height);
    }

    internal static Point? MapPoint(Point point, Size viewport, VideoFormat frame, bool clamp = false, Rectangle? crop = null)
    {
        var region = crop ?? frame.SourceBounds;
        var destination = FitPicture(viewport, region.Size);
        if (destination.Width <= 0 || destination.Height <= 0 || (!clamp && !destination.Contains(point))) return null;
        double x = (point.X - (double)destination.X) * region.Width / destination.Width;
        double y = (point.Y - (double)destination.Y) * region.Height / destination.Height;
        var source = new Point(region.X + (int)Math.Clamp(x, 0, region.Width - 1),
            region.Y + (int)Math.Clamp(y, 0, region.Height - 1));
        return frame.Monitor == DisplayLayout.All && frame.Monitors is { } monitors && !DisplayLayout.Contains(monitors, source)
            ? null : source;
    }
    private void SizeConnectionNotice()
    {
        var padding = connectionNotice.Padding;
        var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
        var area = new Size(Math.Max(1, connectionNotice.Width - padding.Horizontal), int.MaxValue);
        int height = TextRenderer.MeasureText(connectionNotice.Text, connectionNotice.Font, area, flags).Height + padding.Vertical;
        connectionNotice.Height = Math.Max(connectionNotice.Font.Height + padding.Vertical, height);
    }

    private void ShowConnectionNotice(string stage, string? detail = null)
    {
        string route = ConnectionIssue.RouteName(connection);
        connectionNotice.Text = $"{name}  ·  {route}\n{stage}" + (detail is null ? "" : $"\n{detail}");
        SizeConnectionNotice();
        connectionNotice.Visible = true;
        status.Text = stage;
        status.ToolTipText = detail ?? stage;
    }

    async Task Run()
    {
        VideoSession? prepared = null;
        try
        {
            int width = VideoFormat.DetailWidth;
            int bitrate = 0;
            var setup = new VideoSessionSetup { EnableFocusVideo = true };
            var migration = new ViewerRouteMigration(connection);
            activeMigration = migration;
            ConnectionIssue? lastFailure = null;
            await VideoReconnect.Run(async (connected, ct) =>
            {
                try
                {
                    while (true)
                    {
                        var route = prepared?.Connection ?? migration.OpeningConnection;
                        VideoSession? opened = null;
                        using var recovery = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        if (migration.DirectRecoveryRemaining is var remaining && remaining > TimeSpan.Zero)
                            recovery.CancelAfter(remaining);
                        try
                        {
                            bool handoff = prepared is not null;
                            if (prepared is not null) opened = prepared;
                            else
                            {
                                opened = await setup.OpenInput(route, recovery.Token,
                                    stage => ShowConnectionNotice(stage, lastFailure is null ? null : $"Last attempt: {lastFailure.Title}. {lastFailure.Detail}"));
                            }
                            prepared = null; setup = opened.Setup;
                            await using (opened)
                            {
                                if (!handoff) ShowConnectionNotice("Waiting for the first video frame…");
                                prepared = await RunSession(opened, setup, width, () =>
                                    {
                                        recovery.CancelAfter(Timeout.InfiniteTimeSpan);
                                        if (!opened.Input.UsesRelay) migration.DirectReady(opened.Input.PinnedRoute);
                                        lastFailure = null; connected();
                                    },
                                    () => bitrate, target => bitrate = target, migration, recovery.Token);
                                if (prepared is null) return;
                                status.Text = "Switching to the ready " + prepared.Connection.Route + " connection…";
                            }
                        }
                        catch (Exception ex) when (ViewerRouteMigration.Transient(ex))
                        {
                            if (ViewerRouteMigration.RouteFailure(ex) &&
                                (opened is null ? route.Route != "cloud" : !opened.Input.UsesRelay || (opened.HasVideo && !opened.Video.UsesRelay)))
                                migration.DirectFailed(recoverInPlace: opened is not null);
                            throw;
                        }
                    }
                }
                catch (VideoStartupTimeoutException)
                {
                    width = width > VideoFormat.StandardWidth ? VideoFormat.StandardWidth : width > 640 ? 640 : 480;
                    bitrate = Math.Min(bitrate, 220_000);
                    throw;
                }
                catch (VideoDetailUnavailableException)
                {
                    width = VideoFormat.StandardWidth;
                    bitrate = 0;
                    throw;
                }
                catch (HevcDecodeException)
                {
                    setup.AllowHevc = false;
                    throw;
                }
            }, remaining =>
                ShowConnectionNotice(remaining > TimeSpan.Zero
                    ? $"Reconnecting… {Math.Ceiling(remaining.TotalSeconds)} seconds left."
                    : "Reconnecting… final attempt.",
                    restoreControlAfterReconnect
                        ? "Input is paused. Your control will resume when the connection returns, unless another viewer has taken control."
                        : "Input is paused while the connection recovers."),
                stop.Token, recoveryWindow: TimeSpan.FromMinutes(2), failed: ex => lastFailure = ConnectionIssue.Describe(ex));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetNetworkStatus(ToolbarIcon.NetworkOffline, "Offline");
            var issue = ConnectionIssue.Describe(ex);
            ShowConnectionNotice(issue.Title, issue.Detail);
        }
        finally { activeMigration = null; if (prepared is not null) await prepared.DisposeAsync(); }
    }

    async Task<VideoSession?> RunSession(VideoSession remote, VideoSessionSetup setup, int width, Action connected, Func<int> bitrate,
        Action<int> updateBitrate, ViewerRouteMigration migration, CancellationToken ct)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(ct);
        activeRoute = remote.Input.PinnedRoute;
        sharedHost = remote.Input.SupportsSharedVideo;
        supportsPictureZoom = remote.Input.SupportsPictureZoom;
        var queue = Channel.CreateBounded<InputWork>(new BoundedChannelOptions(32)
            { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
        RouteInputQueued();
        lastControlCheck = Stopwatch.GetTimestamp();
        // The command connection remains a session even before (or without) a
        // video subscription. A hidden reconnect still polls its host and syncs
        // clipboard without waiting for a frame that it must not request.
        inputs = queue;
        supportsDrag = remote.Input.SupportsDrag;
        supportsControl = remote.Input.SupportsControlLease;
        supportsSecureAttention = remote.Input.SupportsSecureAttention;
        clipboardSupported = remote.Input.SupportsClipboard;
        clipboardShared = remote.Input.SupportsSharedClipboard;
        screenshotKey = remote.Input.ScreenshotKey;
        clipboardLocal = NativeClipboard.Revision; clipboardRemote = null;
        clipboardSync.ForgetShared();
        controlGranted = !supportsControl && !NestProtocol.IsPresentationKey(connection.Token);
        abortInput = active.Cancel;
        control.Enabled = !NestProtocol.IsPresentationKey(connection.Token);
        requestControl.Available = remote.Input.SupportsControlHandoff;
        if (remote.Input.SupportsControlHandoff) ShowControl(controlState);
        UpdateKeyboardCapture();
        UpdateSecureAttentionButton();
        UpdateClipboardButtons();
        supportsAudioRestart = remote.Input.SupportsAudioRestart;
        _ = SetAudioSession(remote.Input.SupportsAudio ? active.Token : null);
        RestoreControlAfterReconnect();
        bool established = false;
        void Ready()
        {
            if (established) return;
            established = true;
            connectionNotice.Visible = false;
            connected();
        }
        var streamTask = RunVideo(remote, setup, width, bitrate, format =>
        {
            ShowMonitors(format);
            supportsFocusVideo = format.FocusVideo;
            focusZoom.Enabled = supportsFocusVideo ? controlGranted : remote.Input.SupportsFocusZoom && !focusZoomPending;
            if (focusedView is not null && FocusRegion(format) is null)
            {
                ClearFocusZoom(restoreMonitor: false);
                focusZoom.ToolTipText = "The focused window is outside the available remote displays.";
            }
            else
            {
                focusZoom.ToolTipText = supportsFocusVideo ? "Follow the active window and dialogs for every viewer. Enabling also copies the focused window to the synced clipboard. With no active window, show the desktop and keep FWZ on." : remote.Input.SupportsFocusZoom ? FocusZoomHint : "Update the host to use focused-window zoom.";
            }
            Ready();
        }, updateBitrate, active.Token, Ready);
        var inputTask = InputLoop(remote.Input, queue.Reader, active.Token);
        Task<ViewerRouteCandidate<VideoSession>> BeginRouteProbe() => migration.WaitForRoute(async (target, token) =>
            {
                var candidateSetup = new VideoSessionSetup { AllowHevc = setup.AllowHevc, EnableFocusVideo = setup.EnableFocusVideo };
                string? monitor = selectedMonitor;
                using var visible = media.Activity(token);
                VideoSession candidate;
                try { candidate = await candidateSetup.OpenPrepared(target, width, bitrate(), visible.Token, monitor); }
                catch (OperationCanceledException) when (visible.IsCancellationRequested && !token.IsCancellationRequested)
                { throw new ViewerMediaSuspendedException(); }
                try
                {
                    if (monitor == selectedMonitor) return candidate;
                    throw new IOException("The selected display changed during route preparation.");
                }
                catch { await candidate.DisposeAsync(); throw; }
            }, () => (manualRoutes.Current is not null || RelayUrl is not null) && RouteIdle(queue.Reader), active.Token, manualRoutes,
                message => { if (!IsDisposed) SetRouteNotice(message); });
        Task<ViewerRouteCandidate<VideoSession>> upgradeTask = BeginRouteProbe();
        bool handedOff = false;
        try
        {
            while (true)
            {
                var ended = await Task.WhenAny(streamTask, inputTask, upgradeTask);
                if (ReferenceEquals(ended, upgradeTask))
                {
                    var candidate = await upgradeTask;
                    if (!RouteIdle(queue.Reader) || (candidate.Request is { } request
                        ? !ReferenceEquals(manualRoutes.Current, request) || !migration.CanTry(request.Route)
                        : RelayUrl is null || manualRoutes.Current is not null))
                    { await candidate.DisposeAsync(); upgradeTask = BeginRouteProbe(); continue; }
                    if (candidate.Request is { } selected) migration.SelectManualRoute(selected.Route);
                    manualRoutes.Cancel();
                    SetRouteNotice(null);
                    handedOff = true; return candidate.Session;
                }
                await ended; return null;
            }
        }
        finally
        {
            RememberControlForReconnect();
            FinishDrag(null);
            SetControl(false, false);
            controlCommandPending = false;
            controlState = new(false, false, null, null);
            controlError = null;
            requestControl.SetPending(false);
            requestControl.Available = false;
            monitorPicker.Enabled = false;
            focusZoom.Enabled = false;
            focusZoomPending = false;
            supportsFocusVideo = focusZoom.Checked = false;
            if (focusedView is { } previous) selectedMonitor = previous.Monitor;
            if (!handedOff) frame = null;
            ClearFocusZoom(restoreMonitor: false);
            inputs = null;
            DiscardPendingInputs(queue);
            UpdateTitle();
            pendingHover = null;
            hoverQueued = false;
            supportsDrag = false;
            supportsPictureZoom = false;
            supportsControl = false;
            supportsSecureAttention = false;
            UpdateSecureAttentionButton();
            clipboardSupported = false;
            screenshotKey = null;
            screenshotTransfer?.Cancel();
            if (handedOff && !clipboardTransferActive) clipboardTransfer?.Cancel();
            _ = SetAudioSession(null);
            audioClock.Reset();
            ResetSharedPlayoutClock();
            clipboardRemote = null;
            abortInput = null;
            RelayUrl = null;
            if (!handedOff)
            {
                SetNetworkStatus(ToolbarIcon.NetworkOffline, "Connecting…");
                ResetVideoIndicators();
                ShowPresence(null, null);
            }
            active.Cancel();
            try { await Task.WhenAll(streamTask, inputTask); } catch (Exception) { /* The first task's failure is propagated above. */ }
            await ViewerRouteMigration.DisposeUnused(upgradeTask, handedOff);
            manualRoutes.Cancel();
            activeRoute = null;
        }
    }

}
