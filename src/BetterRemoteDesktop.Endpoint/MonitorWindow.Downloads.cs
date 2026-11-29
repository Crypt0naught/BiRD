using BetterRemoteDesktop;
using System.Net;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private readonly TextBox publicRelay = new() { Dock = DockStyle.Fill, MaxLength = 2048, PlaceholderText = "wss://nest.example.com/relay" };
    private readonly TextBox viewerLink = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly TextBox standaloneViewerLink = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly TextBox hostOnlyLink = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly TextBox watcherLink = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly TextBox perchLink = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly LinkLabel viewerOrigin = new() { AutoSize = true, Visible = false };
    private readonly TextBox viewerHash = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly Label downloadSummary = new() { AutoSize = true, ForeColor = Muted };
    private readonly Label viewerVersion = new() { AutoSize = true, ForeColor = Muted };
    private NestDownloadStatus? download;
    private Button? publishViewer, unpublishViewer, copyViewerLink;

    private Panel DownloadsPage()
    {
        var tools = Toolbar();
        publishViewer = Action("Publish downloads", PublishViewer, primary: true);
        unpublishViewer = Action("Unpublish", () => RunRequest(() => ReadDownloads(new NestDownloadCommand("unpublish"))));
        copyViewerLink = Action("Copy installer link", CopyViewerLink);
        tools.Controls.AddRange([publishViewer, copyViewerLink, unpublishViewer,
            Action("Bandwidth…", () => RunRequest(ConfigureBandwidth))]);
        var form = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(6, 12, 6, 0), ColumnCount = 1, RowCount = 14 };
        for (int i = 0; i < 13; i++) form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var tips = new ToolTip();
        form.Disposed += (_, _) => tips.Dispose();
        Add("Public relay URL", publicRelay);
        Add("BiRD Setup download launcher · Windows viewer and optional host service", viewerLink);
        AddOrigin(viewerOrigin);
        Add("BiRD Viewer Setup", standaloneViewerLink);
        Add("Watcher · Android phone and tablet", watcherLink);
        Add("Perch · Android TV", perchLink);
        Add("Final package SHA-256 · Verify the downloaded package", viewerHash);
        form.Controls.Add(viewerVersion);
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var packages = new TabPage("Downloads") { BackColor = Surface, ForeColor = Ink }; packages.Controls.Add(form);
        tools.Dock = DockStyle.Top; packages.Controls.Add(tools);
        var deployment = new TabPage("Deployment") { BackColor = Surface, ForeColor = Ink }; deployment.Controls.Add(CreateDeploymentPanel());
        tabs.TabPages.AddRange([packages, deployment]);
        return Page("Downloads", "Installer downloads and deployments", downloadSummary, Toolbar(), tabs);

        void Add(string label, TextBox field)
        {
            form.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Ink, Margin = new Padding(3, 10, 3, 3) });
            form.Controls.Add(field);
        }
        void AddOrigin(LinkLabel origin)
        {
            origin.LinkColor = Muted;
            origin.Margin = new Padding(3, 1, 3, 3);
            origin.LinkClicked += (_, _) =>
            {
                if (origin.Tag is not string url) return;
                try { Clipboard.SetText(url); feedback.Text = "Local reverse-proxy URL copied."; }
                catch (System.Runtime.InteropServices.ExternalException) { }
            };
            origin.TextChanged += (_, _) => tips.SetToolTip(origin, origin.Tag is string url
                ? url + "\nClick to copy this local reverse-proxy URL." : "");
            form.Controls.Add(origin);
        }
    }

    private Task PublishViewer()
    {
        string relay = publicRelay.Text.Trim();
        try { _ = NestProtocol.AccountUri(relay); }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, "Publish viewer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return Task.CompletedTask;
        }
        return RunRequest(() => ReadDownloads(new NestDownloadCommand("publish", relay)));
    }

    private Task CopyViewerLink()
    {
        if (download?.Url is not null && viewerLink.Text is { Length: > 0 } url)
        {
            try { Clipboard.SetText(url); feedback.Text = "Download link copied."; }
            catch (System.Runtime.InteropServices.ExternalException) { viewerLink.Focus(); viewerLink.SelectAll(); }
        }
        return Task.CompletedTask;
    }

    private async Task ReadDownloads(NestDownloadCommand command)
    {
        var result = await Post<NestDownloadCommand, NestDownloadStatus>("/admin/downloads", command);
        var deployment = await DeploymentRequest(new("status"));
        if (IsDisposed) return;
        download = result;
        string? relay = deployment.LocalOnly ? null : deployment.Settings?.Relay ?? result.Relay;
        if (string.IsNullOrWhiteSpace(publicRelay.Text) && relay is not null) publicRelay.Text = relay;
        var publicAddress = relay is null ? null : NestProtocol.AccountUri(relay);
        viewerLink.Text = publicAddress is null ? "" : new Uri(publicAddress, "/download/get/client").AbsoluteUri;
        standaloneViewerLink.Text = publicAddress is null ? "" : new Uri(publicAddress, "/download/get/viewer").AbsoluteUri;
        var androidAddress = result.Relay is null || deployment.LocalOnly ? null : NestProtocol.AccountUri(result.Relay);
        watcherLink.Text = androidAddress is null ? "" : new Uri(androidAddress, NestAndroidDownloads.Route).AbsoluteUri;
        perchLink.Text = androidAddress is null ? "" : new Uri(androidAddress, NestAndroidDownloads.TvRoute).AbsoluteUri;
        hostOnlyLink.Text = publicAddress is null ? "" : new Uri(publicAddress, "/download/get/host").AbsoluteUri;
        SetOrigin(viewerOrigin, "/download/");
        viewerHash.Text = result.Sha256 ?? "";
        viewerVersion.Text = result.Version is { Length: > 0 } version ? "Bundled build " + version : "";
        downloadSummary.Text = deployment.LocalOnly ? "Local Only  ·  Set an external address in Deployment settings to publish links." : result switch
        {
            { Bundled: false } => "Install the Nest package that includes the Windows downloads.",
            { Url: null } => "Unpublished  ·  Choose Publish downloads to make the link available.",
            _ => "Published  ·  Anyone with the link can download the Windows build."
        };
        UpdateDownloadActions();

        void SetOrigin(LinkLabel label, string path)
        {
            if (!IPAddress.TryParse(result.ListenAddress, out var address) || result.ListenPort is < 1 or > 65535) return;
            if (address.Equals(IPAddress.Any)) address = IPAddress.Loopback;
            if (address.Equals(IPAddress.IPv6Any)) address = IPAddress.IPv6Loopback;
            string url = new UriBuilder("http", address.ToString(), result.ListenPort, path).Uri.AbsoluteUri;
            if (Equals(label.Tag, url)) return;
            label.Tag = url;
            label.Text = $"Local Nest IP  ·  {address}";
            label.Visible = true;
        }
    }

    private void UpdateDownloadActions()
    {
        if (publishViewer is null || unpublishViewer is null || copyViewerLink is null) return;
        publishViewer.Enabled = !busy && download is { Bundled: true };
        copyViewerLink.Enabled = unpublishViewer.Enabled = !busy && download?.Url is not null;
    }
}
