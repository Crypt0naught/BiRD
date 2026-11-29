namespace BetterRemoteDesktop;

public sealed class HostUpdateDialog : Form
{
    private readonly Viewer viewer;
    private readonly Label version = new() { AutoSize = true, Text = "Reading host version…" };
    private readonly Label result = new() { AutoSize = true, MaximumSize = new Size(470, 0) };
    private readonly Button check = new() { Text = "Check for update", AutoSize = true };
    private readonly Button update = new() { Text = "Update host", AutoSize = true, Enabled = false };
    private readonly Button control = new() { Text = "Request control to update", AutoSize = true, Visible = false };
    private readonly CancellationTokenSource stop = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private BrdHostAbout? about;
    private bool busy, installing, resourcesDisposed, waitingForConnection = true;
    private DateTimeOffset started;
    private long requestedSequence;

    public static void Show(IWin32Window owner, Viewer viewer)
    { using var dialog = new HostUpdateDialog(viewer); dialog.ShowDialog(owner); }

    internal HostUpdateDialog(Viewer viewer)
    {
        this.viewer = viewer;
        Text = "Host updates · " + viewer.MachineName; Icon = AppBrand.WindowIcon;
        Font = new("Segoe UI", 10); AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new(530, 220); MinimumSize = new(450, 250);
        StartPosition = FormStartPosition.CenterParent; MinimizeBox = MaximizeBox = false;
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(16) };
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Width = 490 };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([check, update, control, close]);
        layout.Controls.AddRange([version, result, buttons]); Controls.Add(layout); CancelButton = close;
        BackColor = layout.BackColor = AppAppearance.Surface;
        ForeColor = version.ForeColor = result.ForeColor = AppAppearance.Text;
        foreach (var button in new[] { check, update, control, close }) AppAppearance.StyleButton(button);
        check.Click += async (_, _) => await RefreshStatus();
        update.Click += async (_, _) =>
        {
            if (busy || installing || !CanInstall(about, viewer.CanUpdateHost)) return;
            busy = true; UpdateActions();
            try
            {
                requestedSequence = about?.Updates.Sequence ?? 0;
                await viewer.RequestHostUpdate(stop.Token);
                installing = true; started = DateTimeOffset.UtcNow;
                result.Text = "Update requested. Viewers reconnect when the host service restarts.";
            }
            catch (Exception ex) when (Expected(ex)) { result.Text = "The update request failed. Check the connection; an older host may need its Host Only installer from Nest /deploy/."; }
            finally { busy = false; UpdateActions(); }
        };
        control.Click += (_, _) => { viewer.RequestHostUpdateControl(); result.Text = "Control requested. The current controller may need to approve it."; };
        timer.Tick += async (_, _) =>
        {
            UpdateActions();
            if (installing || waitingForConnection && viewer.HostConnectionReady) await RefreshStatus();
        };
        Shown += async (_, _) => { timer.Start(); await RefreshStatus(); };
        FormClosed += (_, _) => { if (!resourcesDisposed) stop.Cancel(); };
    }

    internal static bool UnknownVersion(BrdHostAbout? about) => about is null || string.IsNullOrWhiteSpace(about.Version) ||
        about.Version.Equals("Unknown", StringComparison.OrdinalIgnoreCase) || about.Version.Equals("Not reported", StringComparison.OrdinalIgnoreCase) ||
        about.Updates.State == BrdUpdateState.NotChecked;

    internal static bool CanInstall(BrdHostAbout? about, bool hasControl) => hasControl &&
        (UnknownVersion(about) || about is { CanRequestUpdate: true, Updates.State: BrdUpdateState.Available });

    internal static string Description(BrdHostAbout? about) => UnknownVersion(about)
        ? "Host version unknown. Treat this as an older host; you can attempt an upgrade from Nest."
        : about?.Updates.State switch
    {
        BrdUpdateState.Available => "A newer signed host release is available from Nest.",
        BrdUpdateState.Current => "This host is up to date.",
        BrdUpdateState.NotPublished => "No signed host update is published on Nest.",
        BrdUpdateState.Disabled => "This host does not support signed updates.",
        _ => "Could not check host updates. Check the connection and try again."
    };

    private async Task RefreshStatus()
    {
        if (busy || IsDisposed || stop.IsCancellationRequested) return;
        busy = true; UpdateActions();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            waitingForConnection = !viewer.HostConnectionReady;
            about = await viewer.ReadHostAbout(deadline.Token);
            if (IsDisposed || stop.IsCancellationRequested) return;
            version.Text = "Host version: " + (about?.Version ?? "Waiting for the host connection…");
            if (installing)
            {
                var progress = about?.Progress;
                result.Text = progress is null
                    ? "Waiting for the host to reconnect…"
                    : progress is { Stage: "Failed", Error: { Length: > 0 } err }
                        ? "Host update failed: " + err
                        : "Host update: " + progress.Stage + (progress.Percent is { } percent ? " · " + percent + "%" : "");
                if (progress?.Stage is "Failed" or "Current" || progress is { Stage: "Complete" } && progress.Sequence >= requestedSequence) installing = false;
                if (DateTimeOffset.UtcNow - started > TimeSpan.FromMinutes(10))
                { installing = false; result.Text = "Update monitoring timed out. Check the host again."; }
            }
            else result.Text = Description(about);
        }
        catch (Exception ex) when (Expected(ex))
        { if (!IsDisposed && !stop.IsCancellationRequested) result.Text = installing ? "Waiting for the host to reconnect…" : Description(null); }
        finally
        {
            busy = false;
            if (!IsDisposed && !stop.IsCancellationRequested)
            {
                if (installing && DateTimeOffset.UtcNow - started > TimeSpan.FromMinutes(10))
                { installing = false; result.Text = "Update monitoring timed out. Check the host again."; }
                UpdateActions();
            }
        }
    }

    private void UpdateActions()
    {
        check.Enabled = !busy && !installing;
        update.Enabled = !busy && !installing && CanInstall(about, viewer.CanUpdateHost);
        update.Text = UnknownVersion(about) ? "Upgrade host" : "Update host";
        control.Visible = !installing && (UnknownVersion(about) || about is { CanRequestUpdate: true, Updates.State: BrdUpdateState.Available }) && !viewer.CanUpdateHost;
        control.Enabled = !busy && viewer.CanRequestHostUpdateControl;
    }
    public static bool Expected(Exception ex) => ex is IOException or System.Net.Sockets.SocketException or
        System.Net.WebSockets.WebSocketException or System.Net.Http.HttpRequestException or
        InvalidOperationException or ObjectDisposedException or OperationCanceledException or
        System.Text.Json.JsonException or ArgumentException or System.Security.Authentication.AuthenticationException;
    protected override void Dispose(bool disposing)
    {
        if (disposing && !resourcesDisposed)
        { resourcesDisposed = true; timer.Dispose(); stop.Cancel(); stop.Dispose(); }
        base.Dispose(disposing);
    }
}
