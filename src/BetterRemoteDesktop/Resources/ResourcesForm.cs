using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

public sealed partial class ResourcesForm : Form
{
    private static ResourcesForm? activeInstance;

    private AnuLanPalette palette = AnuLanPalette.Dark;

    private readonly Panel topBar = new() { Dock = DockStyle.Top, Height = 44 };
    private readonly AnuLanIconButton themeBtn = new(AnuLanGlyph.Sun) { Size = new Size(30, 30) };
    private readonly AnuLanIconButton refreshBtn = new(AnuLanGlyph.Refresh) { Size = new Size(30, 30) };
    private readonly AnuLanIconButton addBtn = new(AnuLanGlyph.Plus) { Size = new Size(30, 30) };
    private readonly AnuLanIconButton closeBtn = new(AnuLanGlyph.Close) { Size = new Size(30, 30) };

    private readonly Panel heroPanel = new() { Dock = DockStyle.Top, Height = 206 };
    private readonly AnuLanToggleSwitch statusToggle = new();
    private readonly AnuLanSegmentedTabs segmentedTabs = new();
    private readonly Panel searchHost = new();
    private readonly TextBox searchBox = new() { BorderStyle = BorderStyle.None, PlaceholderText = "Search resources..." };

    private readonly Panel feedScroll = new() { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(14, 4, 14, 10) };
    private readonly Panel footerBar = new() { Dock = DockStyle.Bottom, Height = 34 };

    private readonly Dictionary<string, bool> collapsedGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Font cardTitleFont = new("Segoe UI Semibold", 9.6f);
    private readonly Font cardBodyFont = new("Segoe UI", 8.8f);
    private readonly Font cardSubFont = new("Segoe UI", 8.6f);
    private readonly Font menuFont = new("Segoe UI", 9.2f);
    private List<LocalWorkstationResource> localResources = [];
    private HashSet<Guid> hiddenNativeIds = [];
    private HostResourceBridgeResponse? hostStatus;
    private NestResourceDescriptor[] sharedToMe = [];
    private readonly Dictionary<Guid, char> mountedSmbDrives = new();
    private string? activeNestRelay;
    private NestLogin? activeNestLogin;
    private string? footerNotice;
    private bool dragging;
    private Point dragOrigin;

    // CRS-scoped mode (null in standard BiRD mode).
    private CrsPanelSession? crsSession;
    private readonly CrsResourceApiClient? crsApi;
    private readonly Dictionary<string, CrsResourceTunnelClient> crsTunnels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, string> crsRemoteResourceIds = new();
    private CrsOrgUserDto[] crsOrgUsers = [];
    private bool crsSharingEnabled = true;
    private bool crsConnected;
    private string crsThemeName = "default";

    private bool IsCrsMode => crsSession is not null;
    private string BrandName => IsCrsMode ? "CRS" : "BiRD";
    private string CatalogPath => IsCrsMode ? CrsResourceSecretStore.CatalogPath : WorkstationResourceCatalog.DefaultStorePath;

    public static void ShowOrDelegateToLeader(string role)
    {
        if (!SessionBinaryElection.RefreshLeadership(role) && SessionBinaryElection.TrySignalLeaderShowResources())
            return;
        ShowSingleton();
    }

    public static void ShowSingleton()
    {
        WorkstationResourceRuntime.Shared.EnsureStarted();
        if (activeInstance is { IsDisposed: false })
        {
            AppTray.ShowWindow(activeInstance);
            activeInstance.PositionNearTrayIfOffscreen();
            return;
        }
        activeInstance = new ResourcesForm();
        activeInstance.FormClosed += (_, _) => activeInstance = null;
        activeInstance.Show();
        activeInstance.Activate();
    }

    private float DpiScale => Math.Max(1f, DeviceDpi / 96f);
    private int S(int logicalPx) => Math.Max(1, (int)Math.Round(logicalPx * DpiScale));
    private float Sf(float logicalPx) => logicalPx * DpiScale;

    private readonly record struct HeroMetrics(
        int HostTop,
        int HostH,
        int StatusTop,
        int StatusH,
        int VpnTop,
        int MetaH,
        int NestTop,
        int TitleTop,
        int TitleH,
        int TabsTop,
        int TabsH,
        int SearchTop,
        int SearchH,
        int TotalH);

    private HeroMetrics ComputeHeroMetrics()
    {
        using var hostFont = new Font("Segoe UI Semibold", 13.5f);
        using var statusFont = new Font("Segoe UI Semibold", 9.6f);
        using var metaFont = new Font("Segoe UI", 8.6f);
        using var titleFont = new Font("Segoe UI Semibold", 11.5f);

        int hostTop = S(8);
        int hostH = Math.Max(S(26), hostFont.Height + S(2));
        int statusTop = hostTop + hostH + S(4);
        int statusH = Math.Max(S(20), statusFont.Height + S(2));
        int metaH = Math.Max(S(18), metaFont.Height + S(2));
        int vpnTop = statusTop + statusH + S(2);
        int nestTop = vpnTop + metaH + S(1);
        int titleTop = nestTop + metaH + S(6);
        int titleH = Math.Max(S(22), titleFont.Height + S(2));
        int tabsTop = titleTop + titleH + S(6);
        int tabsH = Math.Max(S(36), statusFont.Height + S(14));
        int searchTop = tabsTop + tabsH + S(8);
        int searchH = Math.Max(S(34), searchBox.PreferredHeight + S(12));
        int totalH = searchTop + searchH + S(8);
        return new HeroMetrics(hostTop, hostH, statusTop, statusH, vpnTop, metaH, nestTop, titleTop, titleH, tabsTop, tabsH, searchTop, searchH, totalH);
    }

    private void ApplyDpiLayout(bool resizeWindowToDefault = false)
    {
        var work = Screen.FromPoint(IsHandleCreated ? Location : Cursor.Position).WorkingArea;
        MinimumSize = new Size(
            Math.Min(S(380), Math.Max(260, work.Width - S(24))),
            Math.Min(S(500), Math.Max(340, work.Height - S(24))));

        if (resizeWindowToDefault)
            PositionNearTray();

        topBar.Height = S(44);
        int btnSize = S(30);
        int btnTop = (topBar.Height - btnSize) / 2;
        themeBtn.Size = new Size(btnSize, btnSize);
        refreshBtn.Size = new Size(btnSize, btnSize);
        addBtn.Size = new Size(btnSize, btnSize);
        closeBtn.Size = new Size(btnSize, btnSize);
        themeBtn.Location = new Point(S(10), btnTop);
        refreshBtn.Location = new Point(S(10) + btnSize + S(4), btnTop);
        addBtn.Location = new Point(Math.Max(S(80), ClientSize.Width - (btnSize * 2 + S(16))), btnTop);
        closeBtn.Location = new Point(Math.Max(S(114), ClientSize.Width - (btnSize + S(12))), btnTop);

        var m = ComputeHeroMetrics();
        heroPanel.Height = m.TotalH;
        statusToggle.Size = new Size(S(44), S(24));
        statusToggle.Location = new Point(Math.Max(S(120), ClientSize.Width - statusToggle.Width - S(18)), m.StatusTop + Math.Max(0, (m.StatusH - statusToggle.Height) / 2));

        int sidePad = S(16);
        int innerW = Math.Max(S(200), ClientSize.Width - sidePad * 2 - S(2));
        segmentedTabs.Bounds = new Rectangle(sidePad, m.TabsTop, innerW, m.TabsH);
        searchHost.Bounds = new Rectangle(sidePad, m.SearchTop, innerW, m.SearchH);
        int searchBoxH = Math.Max(S(18), searchBox.PreferredHeight);
        searchBox.Bounds = new Rectangle(S(34), Math.Max(2, (searchHost.Height - searchBoxH) / 2), Math.Max(S(80), searchHost.Width - S(44)), searchBoxH);

        feedScroll.Padding = new Padding(S(14), S(4), S(14), S(10));
        footerBar.Height = Math.Max(S(34), (int)Math.Ceiling(Font.Height * 1.65f));

        heroPanel.Invalidate();
        topBar.Invalidate();
        searchHost.Invalidate();
        footerBar.Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyDpiLayout(resizeWindowToDefault: true);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyDpiLayout(resizeWindowToDefault: false);
        RebuildFeed();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (IsCrsMode)
            {
                var disconnectTasks = new List<Task>();
                foreach (var kv in crsTunnels.ToArray())
                {
                    string? ticketId = kv.Value.TicketId;
                    try { kv.Value.Dispose(); } catch { }
                    if (crsApi is not null && !string.IsNullOrWhiteSpace(ticketId))
                        disconnectTasks.Add(crsApi.DisconnectAsync(ticketId));
                }
                crsTunnels.Clear();
                try { BiRDCloudDriveManager.UnmountAll(); } catch { }
                if (disconnectTasks.Count > 0)
                {
                    try { Task.WhenAll(disconnectTasks).Wait(TimeSpan.FromMilliseconds(2500)); } catch { }
                }
                crsApi?.Dispose();
            }
            cardTitleFont.Dispose();
            cardBodyFont.Dispose();
            cardSubFont.Dispose();
            menuFont.Dispose();
        }
        base.Dispose(disposing);
    }

    public ResourcesForm() : this(null) { }

    internal ResourcesForm(CrsPanelSession? crsSession)
    {
        this.crsSession = crsSession;
        if (crsSession is not null)
        {
            crsApi = new CrsResourceApiClient(crsSession);
            crsSharingEnabled = !CrsResourceSecretStore.IsSharingPaused();
            var savedTheme = CrsResourceSecretStore.TryLoadUiTheme();
            crsThemeName = !string.IsNullOrWhiteSpace(crsSession.Theme)
                ? crsSession.Theme.Trim().ToLowerInvariant()
                : !string.IsNullOrWhiteSpace(savedTheme?.Theme)
                    ? savedTheme!.Theme
                    : "default";
            bool crsDark = crsSession.Dark ?? savedTheme?.Dark ?? true;
            palette = AnuLanPalette.ForCrsTheme(crsThemeName, crsDark);
            themeBtn.Glyph = palette.IsDark ? AnuLanGlyph.Sun : AnuLanGlyph.Moon;
        }

        Text = $"{BrandName} Resources";
        Icon = AppBrand.WindowIcon;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 9.5f);
        KeyPreview = true;
        Padding = new Padding(1);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

        EnableDoubleBuffer(heroPanel);
        EnableDoubleBuffer(topBar);
        EnableDoubleBuffer(feedScroll);
        EnableDoubleBuffer(footerBar);

        PositionNearTray();

        // --- Top Bar (Sun/Theme, Refresh on left; + Add, Close on right) ---
        topBar.Paint += PaintTopBar;
        topBar.MouseDown += BeginWindowDrag;
        topBar.MouseMove += ContinueWindowDrag;
        topBar.MouseUp += (_, _) => dragging = false;

        addBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        closeBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;

        var tips = new ToolTip();
        tips.SetToolTip(themeBtn, "Switch Dark / Light theme");
        tips.SetToolTip(refreshBtn, "Refresh host status and resources (F5)");
        tips.SetToolTip(addBtn, "Add a File Share, Printer, or Local Web Page");
        tips.SetToolTip(closeBtn, "Close panel (Esc)");
        tips.SetToolTip(statusToggle, "Enable or pause local workstation resource sharing");

        themeBtn.Click += (_, _) =>
        {
            palette = IsCrsMode
                ? AnuLanPalette.ForCrsTheme(crsThemeName, !palette.IsDark)
                : (palette.IsDark ? AnuLanPalette.Light : AnuLanPalette.Dark);
            themeBtn.Glyph = palette.IsDark ? AnuLanGlyph.Sun : AnuLanGlyph.Moon;
            ApplyPalette();
            RebuildFeed();
        };
        refreshBtn.Click += async (_, _) => await RefreshAllAsync();
        addBtn.Click += (_, _) => ShowQuickAddMenu(addBtn);
        closeBtn.Click += (_, _) => Close();

        topBar.Controls.AddRange([themeBtn, refreshBtn, addBtn, closeBtn]);

        // --- Hero Section (Host name, Connected + Toggle, VPN IP / Nest, Resources title, 2 Tabs, Search) ---
        heroPanel.Paint += PaintHeroPanel;
        heroPanel.MouseDown += BeginWindowDrag;
        heroPanel.MouseMove += ContinueWindowDrag;
        heroPanel.MouseUp += (_, _) => dragging = false;

        statusToggle.Checked = IsCrsMode ? crsSharingEnabled : WorkstationResourceRuntime.Shared.SharingEnabled;
        statusToggle.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        statusToggle.CheckedChanged += async (_, _) =>
        {
            if (IsCrsMode)
            {
                crsSharingEnabled = statusToggle.Checked;
                CrsResourceSecretStore.SetSharingPaused(!crsSharingEnabled);
                await PublishCrsLocalResourcesAsync();
                heroPanel.Invalidate();
                RebuildFeed();
                return;
            }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            hostStatus = await WorkstationResourceRuntime.Shared.SetSharingEnabledAsync(statusToggle.Checked, cts.Token);
            heroPanel.Invalidate();
            RebuildFeed();
        };

        segmentedTabs.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        segmentedTabs.SelectedIndexChanged += (_, _) =>
        {
            RebuildFeed();
            footerBar.Invalidate();
        };

        searchHost.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        searchHost.Paint += PaintSearchHost;
        EnableDoubleBuffer(searchHost);

        searchBox.Font = new Font("Segoe UI", 9.2f);
        searchBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        searchBox.TextChanged += (_, _) => { searchHost.Invalidate(); RebuildFeed(); };
        searchBox.GotFocus += (_, _) => searchHost.Invalidate();
        searchBox.LostFocus += (_, _) => searchHost.Invalidate();
        searchHost.Click += (_, _) => searchBox.Focus();
        searchHost.Controls.Add(searchBox);

        feedScroll.HandleCreated += (_, _) => ApplyScrollbarTheme();

        heroPanel.Controls.AddRange([statusToggle, segmentedTabs, searchHost]);

        // --- Footer Bar ---
        footerBar.Paint += PaintFooterBar;

        Controls.Add(feedScroll);
        Controls.Add(heroPanel);
        Controls.Add(topBar);
        Controls.Add(footerBar);

        ApplyDpiLayout();

        Resize += (_, _) =>
        {
            ApplyDpiLayout();
            RebuildFeed();
        };

        KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { e.Handled = true; Close(); }
            else if (e.KeyCode == Keys.F5) { e.Handled = true; await RefreshAllAsync(); }
            else if (e.Control && e.KeyCode == Keys.F) { e.Handled = true; searchBox.Focus(); searchBox.SelectAll(); }
        };

        ApplyPalette();

        Shown += async (_, _) =>
        {
            ApplyDpiLayout(resizeWindowToDefault: true);
            if (!IsCrsMode) LoadSavedNestSession();
            await RefreshAllAsync();
        };
    }

    internal void UpdateCrsSession(CrsPanelSession next)
    {
        if (!IsCrsMode || crsApi is null) return;
        crsSession = next;
        crsApi.UpdateSession(next);
        if (!string.IsNullOrWhiteSpace(next.Theme) || next.Dark.HasValue)
            ApplyCrsTheme(next.Theme, next.Dark);
        heroPanel.Invalidate();
        _ = RefreshCrsAllAsync();
    }

    internal void ApplyCrsTheme(string? theme, bool? dark)
    {
        if (!IsCrsMode) return;
        string nextTheme = !string.IsNullOrWhiteSpace(theme) ? theme.Trim().ToLowerInvariant() : crsThemeName;
        bool nextDark = dark ?? palette.IsDark;
        if (string.Equals(nextTheme, crsThemeName, StringComparison.OrdinalIgnoreCase) && nextDark == palette.IsDark)
            return;
        crsThemeName = nextTheme;
        palette = AnuLanPalette.ForCrsTheme(crsThemeName, nextDark);
        themeBtn.Glyph = palette.IsDark ? AnuLanGlyph.Sun : AnuLanGlyph.Moon;
        ApplyPalette();
        RebuildFeed();
    }

    private void PositionNearTray()
    {
        var work = Screen.FromPoint(Cursor.Position).WorkingArea;
        int margin = S(12);
        int w = Math.Min(S(444), Math.Max(Math.Min(S(380), work.Width - margin * 2), Math.Min(S(444), work.Width - margin * 2)));
        int h = Math.Min(S(720), Math.Max(Math.Min(S(500), work.Height - margin * 2), work.Height - margin * 2));
        ClientSize = new Size(w, h);
        Location = new Point(work.Right - w - margin, work.Bottom - h - margin);
    }

    private void PositionNearTrayIfOffscreen()
    {
        var screen = Screen.FromControl(this).WorkingArea;
        if (!screen.IntersectsWith(Bounds)) PositionNearTray();
    }

    private void BeginWindowDrag(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        dragging = true;
        dragOrigin = Cursor.Position;
    }

    private void ContinueWindowDrag(object? sender, MouseEventArgs e)
    {
        if (!dragging) return;
        var current = Cursor.Position;
        Location = new Point(Location.X + (current.X - dragOrigin.X), Location.Y + (current.Y - dragOrigin.Y));
        dragOrigin = current;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var bg = new SolidBrush(palette.Canvas);
        e.Graphics.FillRectangle(bg, ClientRectangle);
        using var border = new Pen(palette.Border, 1f);
        e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
    }

    private void ApplyPalette()
    {
        BackColor = palette.Canvas;
        ForeColor = palette.TextPrimary;
        topBar.BackColor = palette.TopBar;
        heroPanel.BackColor = palette.Canvas;
        feedScroll.BackColor = palette.Canvas;
        footerBar.BackColor = palette.Canvas;
        searchHost.BackColor = palette.Canvas;
        searchBox.BackColor = palette.Input;
        searchBox.ForeColor = palette.TextPrimary;

        themeBtn.Palette = palette;
        refreshBtn.Palette = palette;
        addBtn.Palette = palette;
        closeBtn.Palette = palette;
        statusToggle.Palette = palette;
        segmentedTabs.Palette = palette;

        ApplyScrollbarTheme();
        Invalidate(true);
    }

    private void ApplyScrollbarTheme()
    {
        if (!feedScroll.IsHandleCreated) return;
        try { _ = SetWindowTheme(feedScroll.Handle, palette.IsDark ? "DarkMode_Explorer" : "Explorer", null); }
        catch { }
    }

    private void PaintTopBar(object? sender, PaintEventArgs e)
    {
        using var bg = new SolidBrush(palette.TopBar);
        e.Graphics.FillRectangle(bg, topBar.ClientRectangle);
        using var div = new Pen(palette.Divider, 1f);
        e.Graphics.DrawLine(div, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
    }

    private void PaintHeroPanel(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using var bg = new SolidBrush(palette.Canvas);
        g.FillRectangle(bg, heroPanel.ClientRectangle);

        var m = ComputeHeroMetrics();
        int leftPad = S(16);
        int rightReserve = statusToggle.Width + S(32);

        string machine = IsCrsMode ? Environment.MachineName : (hostStatus?.HostName ?? Environment.MachineName);
        using var hostFont = new Font("Segoe UI Semibold", 13.5f);
        TextRenderer.DrawText(g, machine, hostFont, new Rectangle(leftPad, m.HostTop, Math.Max(S(120), heroPanel.Width - leftPad - S(24)), m.HostH), palette.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        // Status dot + label
        bool sharingOn = IsCrsMode ? crsSharingEnabled : WorkstationResourceRuntime.Shared.SharingEnabled;
        bool wgUp = !IsCrsMode && hostStatus?.WireGuardActive == true && !string.IsNullOrWhiteSpace(hostStatus.WireGuardIpv4);
        Color dotColor = IsCrsMode
            ? (!sharingOn ? palette.ToggleOff : crsConnected ? palette.ConnectedGreen : palette.WarningAmber)
            : (!sharingOn ? palette.ToggleOff : wgUp ? palette.ConnectedGreen : (hostStatus?.Ok == true ? palette.WarningAmber : palette.DangerRed));
        string statusText = IsCrsMode
            ? (!sharingOn ? "Sharing paused" : crsConnected ? "Connected" : "Connecting to CRS…")
            : (!sharingOn
                ? "Sharing paused"
                : wgUp
                    ? "Connected"
                    : hostStatus?.Ok == true
                        ? "Host enrolled · VPN inactive"
                        : "Host service unreachable");

        int dotD = S(10);
        int dotY = m.StatusTop + Math.Max(0, (m.StatusH - dotD) / 2);
        using (var dotBrush = new SolidBrush(dotColor))
            g.FillEllipse(dotBrush, S(17), dotY, dotD, dotD);
        using var statusFont = new Font("Segoe UI Semibold", 9.6f);
        int statusTextLeft = S(34);
        TextRenderer.DrawText(g, statusText, statusFont, new Rectangle(statusTextLeft, m.StatusTop, Math.Max(S(100), heroPanel.Width - statusTextLeft - rightReserve), m.StatusH), dotColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        // Metadata lines
        using var metaLabelFont = new Font("Segoe UI", 8.6f);
        using var metaValueFont = new Font("Segoe UI", 8.6f);
        string metaLabel1 = IsCrsMode ? "Account" : "VPN IP";
        string metaValue1 = IsCrsMode
            ? (crsSession?.Email ?? "Signed in")
            : (!string.IsNullOrWhiteSpace(hostStatus?.WireGuardIpv4) ? hostStatus!.WireGuardIpv4! : "Not active");
        string metaLabel2 = IsCrsMode ? "Server" : "Nest";
        string metaValue2 = IsCrsMode
            ? FormatRelayHost(crsSession?.CrsUrl)
            : FormatRelayHost(hostStatus?.NestRelay ?? activeNestRelay);

        int labelColW = Math.Max(S(64), TextRenderer.MeasureText(g, metaLabel1, metaLabelFont, Size.Empty, TextFormatFlags.NoPadding).Width + S(16));
        int valLeft = statusTextLeft + labelColW;
        int valW = Math.Max(S(100), heroPanel.Width - valLeft - S(16));

        TextRenderer.DrawText(g, metaLabel1, metaLabelFont, new Rectangle(statusTextLeft, m.VpnTop, labelColW, m.MetaH), palette.TextMuted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, metaValue1, metaValueFont, new Rectangle(valLeft, m.VpnTop, valW, m.MetaH), palette.TextSecondary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        TextRenderer.DrawText(g, metaLabel2, metaLabelFont, new Rectangle(statusTextLeft, m.NestTop, labelColW, m.MetaH), palette.TextMuted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, metaValue2, metaValueFont, new Rectangle(valLeft, m.NestTop, valW, m.MetaH), palette.TextSecondary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        // Section title: CRS Resources / Resources
        using var titleFont = new Font("Segoe UI Semibold", 11.5f);
        TextRenderer.DrawText(g, IsCrsMode ? "CRS Resources" : "Resources", titleFont, new Rectangle(leftPad, m.TitleTop, Math.Max(S(180), heroPanel.Width - leftPad * 2), m.TitleH), palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    private void PaintSearchHost(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var bg = new SolidBrush(palette.Canvas);
        g.FillRectangle(bg, searchHost.ClientRectangle);
        var rect = new RectangleF(0.5f, 0.5f, searchHost.Width - 1.5f, searchHost.Height - 1.5f);
        using (var fill = new SolidBrush(palette.Input))
            AnuLanDraw.FillRounded(g, fill, rect, Sf(7f));
        using (var border = new Pen(searchBox.Focused ? palette.AccentBlue : palette.Border, Math.Max(1f, DpiScale)))
            AnuLanDraw.DrawRounded(g, border, rect, Sf(7f));
        float iconSize = Sf(15f);
        AnuLanDraw.DrawGlyph(g, AnuLanGlyph.Search, new RectangleF(Sf(10f), (searchHost.Height - iconSize) / 2f, iconSize, iconSize), palette.TextMuted, Sf(1.5f));
    }

    private void PaintFooterBar(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using var bg = new SolidBrush(palette.Canvas);
        g.FillRectangle(bg, footerBar.ClientRectangle);
        using var div = new Pen(palette.Divider, 1f);
        g.DrawLine(div, S(14), 0, footerBar.Width - S(14), 0);

        float iconSize = Sf(14f);
        AnuLanDraw.DrawGlyph(g, AnuLanGlyph.Info, new RectangleF(Sf(16f), (footerBar.Height - iconSize) / 2f, iconSize, iconSize), palette.TextMuted, Sf(1.3f));
        string text = !string.IsNullOrWhiteSpace(footerNotice)
            ? footerNotice!
            : segmentedTabs.SelectedIndex == 0
                ? "Click Share on any resource · Use + to add web pages, shares, or printers"
                : "Only permitted services are shown";
        using var f = new Font("Segoe UI", 8.2f);
        int textLeft = S(35);
        TextRenderer.DrawText(g, text, f, new Rectangle(textLeft, 0, Math.Max(S(80), footerBar.Width - textLeft - S(14)), footerBar.Height), palette.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    private static string FormatRelayHost(string? relay)
    {
        if (string.IsNullOrWhiteSpace(relay)) return "Not enrolled";
        if (Uri.TryCreate(relay, UriKind.Absolute, out var uri)) return uri.Host;
        return relay;
    }

    private void ShowQuickAddMenu(Control anchor)
    {
        var menu = CreateThemedMenu();
        menu.Items.Add("Add Local Web Page…", null, async (_, _) => await ShowLocalWebDialogAsync(null));
        menu.Items.Add("Add File Share…", null, async (_, _) => await AddFileShareAsync());
        menu.Items.Add("Add Printer…", null, async (_, _) => await AddPrinterAsync());
        if (hiddenNativeIds.Count > 0)
        {
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Restore Hidden Windows Shares & Printers", null, (_, _) =>
            {
                hiddenNativeIds.Clear();
                WorkstationResourceCatalog.Save(localResources, CatalogPath, hiddenNativeIds);
                MergeLocalAndDiscoveredResources();
                UpdateTabLabels();
                RebuildFeed();
            });
        }
        menu.Show(anchor, new Point(0, anchor.Height + 4));
    }

    private ContextMenuStrip CreateThemedMenu()
    {
        return new ContextMenuStrip
        {
            Renderer = new AnuLanMenuRenderer(palette),
            BackColor = palette.Card,
            ForeColor = palette.TextPrimary,
            ShowImageMargin = false,
            Font = menuFont
        };
    }

    private void LoadSavedNestSession()
    {
        var saved = WorkstationResourceRuntime.ReadBestSavedNestSession();
        if (saved is { Relay: var relay, Login: var login })
        {
            activeNestRelay = relay;
            activeNestLogin = login;
            WorkstationResourceRuntime.Shared.SetActiveUserSession(login);
        }
    }

    private async Task RefreshAllAsync()
    {
        if (IsCrsMode)
        {
            await RefreshCrsAllAsync();
            return;
        }

        footerNotice = "Refreshing workstation resources…";
        footerBar.Invalidate();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        hostStatus = await WorkstationResourceRuntime.Shared.RefreshStatusAsync(cts.Token);
        if (string.IsNullOrEmpty(activeNestRelay) && !string.IsNullOrEmpty(hostStatus.NestRelay))
            activeNestRelay = hostStatus.NestRelay;

        MergeLocalAndDiscoveredResources();

        if (activeNestLogin is not null)
            await RefreshSharedToMeAsync(rebuild: false);

        footerNotice = !string.IsNullOrWhiteSpace(hostStatus?.Error) ? hostStatus!.Error : null;
        UpdateTabLabels();
        heroPanel.Invalidate();
        footerBar.Invalidate();
        RebuildFeed();
    }

    private async Task RefreshCrsAllAsync()
    {
        if (crsApi is null || crsSession is null) return;
        footerNotice = "Refreshing CRS resources…";
        footerBar.Invalidate();

        // Sync any theme update written by CRS Messenger.
        var savedTheme = CrsResourceSecretStore.TryLoadUiTheme();
        if (savedTheme is not null)
            ApplyCrsTheme(savedTheme.Theme, savedTheme.Dark);

        MergeLocalAndDiscoveredResources();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var list = await crsApi.ListAsync(cts.Token);
            crsConnected = true;
            crsOrgUsers = list.OrgUsers ?? [];

            // Sync any server-side SharedWith emails back onto this host's local catalog entries.
            if (list.OwnResources is { Length: > 0 } own && !string.IsNullOrWhiteSpace(crsSession.HostId))
            {
                foreach (var srv in own.Where(o => string.Equals(o.HostId, crsSession.HostId, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!Guid.TryParse(srv.ResourceId, out var id)) continue;
                    int idx = localResources.FindIndex(r => r.Id == id);
                    if (idx >= 0 && localResources[idx].SharedWith.Length == 0 && srv.SharedWith is { Length: > 0 })
                    {
                        localResources[idx] = localResources[idx] with
                        {
                            SharedWith = srv.SharedWith.Select(u => u.Email).Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                        };
                    }
                }
            }

            // Build Remote Resources list from shares shared with this Google account + user's own other CRS PCs.
            crsRemoteResourceIds.Clear();
            var remoteList = new List<NestResourceDescriptor>();

            foreach (var r in list.SharedWithMe ?? [])
            {
                remoteList.Add(MapCrsRemoteDescriptor(
                    r.ResourceId, r.HostId, r.HostName, r.HostOnline, r.Kind, r.DisplayName, r.ReadWrite,
                    string.IsNullOrWhiteSpace(r.OwnerName) ? r.OwnerEmail : $"{r.OwnerName} ({r.OwnerEmail})"));
            }
            foreach (var r in list.OwnResources ?? [])
            {
                if (!string.IsNullOrWhiteSpace(crsSession.HostId) &&
                    string.Equals(r.HostId, crsSession.HostId, StringComparison.OrdinalIgnoreCase))
                    continue;
                remoteList.Add(MapCrsRemoteDescriptor(
                    r.ResourceId, r.HostId, r.HostName, r.HostOnline, r.Kind, r.DisplayName, r.ReadWrite,
                    "Your computer"));
            }

            sharedToMe = remoteList.ToArray();
            footerNotice = null;
        }
        catch (Exception ex)
        {
            crsConnected = false;
            footerNotice = "CRS sync error: " + ex.Message;
        }

        UpdateTabLabels();
        heroPanel.Invalidate();
        footerBar.Invalidate();
        RebuildFeed();
    }

    private NestResourceDescriptor MapCrsRemoteDescriptor(
        string resourceId,
        string hostId,
        string hostName,
        bool hostOnline,
        string kind,
        string displayName,
        bool readWrite,
        string? publishedBy)
    {
        Guid id = Guid.TryParse(resourceId, out var parsed)
            ? parsed
            : DeterministicNativeResourceId("crs-resource", resourceId);
        crsRemoteResourceIds[id] = resourceId;

        string normalizedKind = CrsResourceSecretStore.FromCrsKind(kind);
        string protocol = normalizedKind switch
        {
            HostResourceProtocol.KindPrinter => HostResourceProtocol.ProtocolIpp,
            HostResourceProtocol.KindWeb => HostResourceProtocol.ProtocolHttp,
            _ => HostResourceProtocol.ProtocolWebDav
        };
        string accessMode = normalizedKind switch
        {
            HostResourceProtocol.KindPrinter => HostResourceProtocol.AccessPrint,
            HostResourceProtocol.KindWeb => HostResourceProtocol.AccessWeb,
            _ => readWrite ? HostResourceProtocol.AccessReadWrite : HostResourceProtocol.AccessReadOnly
        };

        return new NestResourceDescriptor(
            Id: id,
            HostId: hostId,
            HostName: string.IsNullOrWhiteSpace(hostName) ? hostId : hostName,
            Kind: normalizedKind,
            Name: displayName,
            AccessMode: accessMode,
            Protocol: protocol,
            Port: 0,
            Path: "/",
            SharedWith: [],
            Online: hostOnline,
            UpdatedUtc: DateTimeOffset.UtcNow,
            WireGuardIpv4: hostOnline ? "CRS Relay" : null,
            AccessUrl: hostOnline ? $"crs://{resourceId}" : null,
            PublishedBy: publishedBy);
    }

    private async Task<bool> PublishCrsLocalResourcesAsync()
    {
        if (crsApi is null) return false;
        try
        {
            WorkstationResourceCatalog.Save(localResources, CatalogPath);
            var emailMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var u in crsOrgUsers)
                if (!string.IsNullOrWhiteSpace(u.Email) && !string.IsNullOrWhiteSpace(u.UserId))
                    emailMap[u.Email] = u.UserId;
            if (crsSession is not null && !string.IsNullOrWhiteSpace(crsSession.Email) && !string.IsNullOrWhiteSpace(crsSession.UserId))
                emailMap[crsSession.Email] = crsSession.UserId;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var toPublish = crsSharingEnabled
                ? localResources.Where(r => !r.Native || r.SharedWith.Length > 0)
                : Enumerable.Empty<LocalWorkstationResource>();
            await crsApi.PublishAsync(toPublish, emailMap, cts.Token);
            crsConnected = true;
            footerNotice = null;
            return true;
        }
        catch (Exception ex)
        {
            footerNotice = "CRS publish error: " + ex.Message;
            footerBar.Invalidate();
            MessageBox.Show(this, "Could not sync sharing to CRS: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    private void UpdateTabLabels()
    {
        segmentedTabs.SetLabels(
            $"This Workstation ({localResources.Count})",
            $"Remote Resources ({sharedToMe.Length})");
    }

    private static Guid DeterministicNativeResourceId(string kind, string target)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"bird-native-resource:{kind}:{target.Trim().ToUpperInvariant()}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private void MergeLocalAndDiscoveredResources()
    {
        localResources = WorkstationResourceCatalog.Load(CatalogPath);
        hiddenNativeIds = WorkstationResourceCatalog.LoadHiddenNativeIds(CatalogPath);
        localResources.RemoveAll(r => r.Native && hiddenNativeIds.Contains(r.Id));

        if (!IsCrsMode)
        {
            var managedSmbShareNames = new HashSet<string>(
                (hostStatus?.ManagedShareNames ?? [])
                    .Concat(localResources
                        .Where(r => r.Kind == HostResourceProtocol.KindFileShare && r.Protocol == HostResourceProtocol.ProtocolSmb && (r.ManagedSmb || !r.Native) && !string.IsNullOrWhiteSpace(r.ShareName))
                        .Select(r => r.ShareName!)),
                StringComparer.OrdinalIgnoreCase);

            foreach (var smb in WorkstationResourceCatalog.DiscoverLocalSmbShares())
            {
                Guid nativeId = DeterministicNativeResourceId(HostResourceProtocol.KindFileShare, smb.ShareName);
                if (hiddenNativeIds.Contains(nativeId))
                    continue;
                if (managedSmbShareNames.Contains(smb.ShareName))
                    continue;
                if (localResources.Any(r => r.Kind == HostResourceProtocol.KindFileShare &&
                    r.Protocol == HostResourceProtocol.ProtocolSmb &&
                    (string.Equals(r.Target, smb.ShareName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(r.ShareName, smb.ShareName, StringComparison.OrdinalIgnoreCase))))
                    continue;
                localResources.Add(new LocalWorkstationResource(
                    nativeId,
                    HostResourceProtocol.KindFileShare,
                    smb.ShareName,
                    smb.ShareName,
                    HostResourceProtocol.AccessReadWrite,
                    HostResourceProtocol.ProtocolSmb,
                    0,
                    [],
                    Native: true,
                    ShareName: smb.ShareName));
            }
        }

        foreach (var printer in WorkstationResourceCatalog.DiscoverInstalledPrinters())
        {
            Guid printerId = IsCrsMode
                ? DeterministicNativeResourceId("crs-printer", $"{crsSession?.HostId ?? Environment.MachineName}:{printer}")
                : DeterministicNativeResourceId(HostResourceProtocol.KindPrinter, printer);
            if (hiddenNativeIds.Contains(printerId))
                continue;
            if (localResources.Any(r => r.Kind == HostResourceProtocol.KindPrinter &&
                string.Equals(r.Target, printer, StringComparison.OrdinalIgnoreCase)))
                continue;
            ushort port = WorkstationResourceCatalog.PickAvailablePort(localResources);
            localResources.Add(new LocalWorkstationResource(
                printerId,
                HostResourceProtocol.KindPrinter,
                printer,
                printer,
                HostResourceProtocol.AccessPrint,
                HostResourceProtocol.ProtocolIpp,
                port,
                [],
                Native: true));
        }

        if (hostStatus?.Resources is { Length: > 0 } published)
        {
            for (int i = 0; i < localResources.Count; i++)
            {
                var r = localResources[i];
                var match = published.FirstOrDefault(p => p.Id == r.Id);
                if (match is not null && match.SharedWith.Length > 0 && r.SharedWith.Length == 0)
                    localResources[i] = r with { SharedWith = match.SharedWith };
            }
        }
    }

}
