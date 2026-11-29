namespace BetterRemoteDesktop;

public sealed partial class Viewer
{
    private readonly ViewerManualRoutes manualRoutes = new();
    private Connection? activeRoute;
    private string? routeNotice;
    private Connection SessionConnection => activeRoute ?? connection;
    private readonly ContextMenuStrip routeMenu = new();
    private readonly ToolStripMenuItem tryDirect = new("Try Direct connection"), tryCloud = new("Try Cloud connection"), cancelRoute = new("Cancel pending switch");
    private readonly ToolStripMenuItem currentRoute = new() { Enabled = false };

    private void InitializeRouteMenu()
    {
        AppAppearance.StyleStrip(routeMenu);
        routeMenu.Items.AddRange([currentRoute, new ToolStripSeparator(), tryDirect, tryCloud, cancelRoute]);
        routeMenu.Opening += (_, _) =>
        {
            bool connected = inputs is not null && frame is not null && !stop.IsCancellationRequested;
            bool pending = manualRoutes.Current is not null;
            currentRoute.Text = RouteDescription;
            var policy = new ViewerRouteMigration(connection);
            tryDirect.Enabled = connected && !pending && policy.CanTry("direct");
            tryCloud.Enabled = connected && !pending && policy.CanTry("cloud");
            cancelRoute.Enabled = pending;
        };
        tryDirect.Click += (_, _) => RequestRouteSwitch("direct");
        tryCloud.Click += (_, _) => RequestRouteSwitch("cloud");
        cancelRoute.Click += (_, _) => { manualRoutes.Cancel(); SetRouteNotice("Switch canceled. Your current connection was kept."); };
        routeIndicator.Click += (_, _) =>
        {
            if (routeIndicator.Owner is { } owner) ShowRouteMenu(owner, new Point(routeIndicator.Bounds.Left, routeIndicator.Bounds.Bottom));
        };
        Disposed += (_, _) => { manualRoutes.Cancel(); routeMenu.Dispose(); };
    }

    public void ShowRouteMenu(Control owner, Point location)
    { if (!IsDisposed) routeMenu.Show(owner, location); }

    public bool RequestRouteSwitch(string route)
    {
        if (inputs is null || frame is null || stop.IsCancellationRequested || !new ViewerRouteMigration(connection).CanTry(route) || !manualRoutes.TryRequest(route)) return false;
        SetRouteNotice("Waiting to try " + route + ". Leave input idle briefly; your current connection stays open.");
        return true;
    }

    private void SetRouteNotice(string? message)
    {
        routeNotice = message;
        if (message is not null) status.Text = message;
        routeIndicator.DisplayStyle = message is null ? ToolStripItemDisplayStyle.Image : ToolStripItemDisplayStyle.ImageAndText;
        routeIndicator.Text = message is null ? "" : message.StartsWith("Waiting", StringComparison.Ordinal) ? "Waiting…" :
            message.StartsWith("Checking", StringComparison.Ordinal) ? "Checking…" : "Switch not completed";
        routeIndicator.ToolTipText = routeIndicator.AccessibleName = RouteDescription;
        routeIndicator.Owner?.PerformLayout();
        SessionIndicatorsChanged?.Invoke(this, EventArgs.Empty);
    }
}
