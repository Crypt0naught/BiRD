using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private readonly TextBox configurationDomain = new() { ReadOnly = true, Width = 430 };
    private readonly NumericUpDown uploadLimit = BandwidthInput();
    private readonly NumericUpDown downloadLimit = BandwidthInput();
    private readonly CheckBox separateDownloadLimit = new() { AutoSize = true, Text = "Set a separate download limit" };
    private readonly CheckBox enableCaddy = new() { AutoSize = true, Text = "Enable Caddy" };
    private readonly Label caddyStatus = new() { AutoSize = true, MaximumSize = new Size(600, 0) };
    private readonly CheckBox enableAgentic = new() { AutoSize = true, Text = "Enable Agentic features" };
    private readonly Label agenticStatus = new() { AutoSize = true, MaximumSize = new Size(600, 0) };
    private readonly CheckBox enableMediaHub = new() { AutoSize = true, Text = "Enable Nest GPU Media Hub (opt-in passthrough & transcode)" };
    private readonly Label mediaHubStatus = new() { AutoSize = true, MaximumSize = new Size(600, 0) };
    private readonly Label mediaHubHardwareStatus = new() { AutoSize = true, MaximumSize = new Size(600, 0), Margin = new Padding(22, 2, 3, 2) };
    private readonly Label configurationSummary = new() { AutoSize = true, ForeColor = Muted, Text = "Internet bandwidth, optional components, and current public domain." };
    private readonly Label bandwidthTestStatus = new() { AutoSize = true, MaximumSize = new Size(650, 0),
        Text = "The speed test sends up to 12 MiB of sample traffic to Cloudflare from this computer." };
    private bool configurationEdited, loadingConfiguration;

    private static NumericUpDown BandwidthInput() => new()
    {
        DecimalPlaces = 3, Increment = 1, Minimum = .128m, Maximum = 10_000, Width = 160
    };

    private Panel ConfigurationPage()
    {
        var form = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(8, 8, 8, 18) };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        DeploymentField(form, "Current public domain", configurationDomain);
        enableCaddy.Margin = new Padding(3, 10, 3, 3);
        form.Controls.Add(enableCaddy);
        form.Controls.Add(caddyStatus);
        enableAgentic.Margin = new Padding(3, 12, 3, 3);
        form.Controls.Add(enableAgentic);
        form.Controls.Add(agenticStatus);
        enableMediaHub.Margin = new Padding(3, 12, 3, 3);
        form.Controls.Add(enableMediaHub);
        form.Controls.Add(mediaHubStatus);
        form.Controls.Add(mediaHubHardwareStatus);
        var limits = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2,
            Margin = new Padding(0, 12, 0, 0) };
        limits.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        limits.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        limits.Controls.Add(new Label { AutoSize = true, Text = "Total upload limit (Mbps)" }, 0, 0);
        limits.Controls.Add(new Label { AutoSize = true, Text = "External download limit (Mbps)" }, 1, 0);
        limits.Controls.Add(uploadLimit, 0, 1);
        limits.Controls.Add(downloadLimit, 1, 1);
        limits.Controls.Add(separateDownloadLimit, 1, 2);
        form.Controls.Add(limits);
        form.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(600, 0), Margin = new Padding(3, 7, 3, 12),
            Text = "Viewers and external downloads share the upload limit, with viewers taking priority. Downloads use that limit unless a separate limit is checked. Local downloads use the LAN connection." });
        form.Controls.Add(bandwidthTestStatus);
        downloadLimit.Enabled = false;
        uploadLimit.ValueChanged += Edited;
        downloadLimit.ValueChanged += Edited;
        separateDownloadLimit.CheckedChanged += (_, _) => { downloadLimit.Enabled = separateDownloadLimit.Checked; Edited(null, EventArgs.Empty); };
        enableCaddy.CheckedChanged += async (_, _) =>
        {
            if (loadingConfiguration || previewMode) return;
            if (busy) { DisplayCaddyStatus(NestCaddyStatus.Read()); return; }
            bool enable = enableCaddy.Checked;
            await RunRequest(() => ApplyCaddyConfiguration(enable));
        };
        enableAgentic.CheckedChanged += async (_, _) =>
        {
            if (loadingConfiguration || previewMode) return;
            if (busy) { DisplayAgenticStatus(agenticEnabled); return; }
            bool enable = enableAgentic.Checked;
            await RunRequest(() => ApplyAgenticConfiguration(enable));
        };
        enableMediaHub.CheckedChanged += async (_, _) =>
        {
            if (loadingConfiguration || previewMode) return;
            if (busy) { DisplayMediaHubStatus(mediaHubEnabled); return; }
            bool enable = enableMediaHub.Checked;
            await RunRequest(() => ApplyMediaHubConfiguration(enable));
        };
        var tools = Toolbar();
        tools.Controls.AddRange([
            Action("Save limits", () => RunRequest(SaveConfiguration), primary: true),
            Action("Reload", () => RunRequest(async () => { configurationEdited = false; lastCaddyTlsProbeTicks = 0; await ReadConfiguration(); })),
            Action("Re-check GPU", () => RunRequest(() => RefreshMediaHubHardwareStatus(force: true))),
            Action("Test internet speed", () => RunRequest(TestConfigurationSpeed))]);
        var content = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        content.Controls.Add(form);
        return Page("Configuration", "Nest configuration", configurationSummary, tools, content);

        void Edited(object? sender, EventArgs e) { if (!loadingConfiguration) configurationEdited = true; }
    }

    internal static string ConfigurationDomain(DeploymentReply current) => current.LocalOnly ? "Local only" :
        Uri.TryCreate(current.Settings?.Relay, UriKind.Absolute, out var relay) ? relay.IdnHost : "Not configured";

    private MediaHubHardwareReport? cachedMediaHubHardware;
    private long lastCaddyTlsProbeTicks;
    private string? lastCaddyProbeDomain;

    private async Task ReadConfiguration()
    {
        var current = await DeploymentRequest(new("status"));
        if (IsDisposed) return;
        ApplyConfiguration(current);
        await RefreshMediaHubHardwareStatus();
        await RefreshCaddyStatus(current, allowThrottledProbe: true);
    }

    private async Task RefreshMediaHubHardwareStatus(bool force = false)
    {
        if (previewMode || IsDisposed) return;
        if (!force && cachedMediaHubHardware is { } cached)
        {
            DisplayMediaHubHardware(cached);
            return;
        }
        mediaHubHardwareStatus.ForeColor = Muted;
        mediaHubHardwareStatus.Text = "Hardware: checking GPU capabilities…";
        var report = await Task.Run(MediaHubHardwareProbe.Probe);
        if (IsDisposed) return;
        cachedMediaHubHardware = report;
        DisplayMediaHubHardware(report);
    }

    private void DisplayMediaHubHardware(MediaHubHardwareReport report)
    {
        if (report.HardwareTranscodeSupported)
        {
            mediaHubHardwareStatus.ForeColor = AppAppearance.Online;
            mediaHubHardwareStatus.Text = "Hardware: ✓ " + report.Summary;
        }
        else
        {
            mediaHubHardwareStatus.ForeColor = Color.FromArgb(150, 75, 16);
            mediaHubHardwareStatus.Text = "Hardware: ⚠ " + report.Summary + "\n" + report.Resolution;
        }
    }

    internal static Uri CaddyAddress(DeploymentReply current)
    {
        if (current.LocalOnly || !Uri.TryCreate(current.Settings?.Relay, UriKind.Absolute, out var relay) ||
            relay.Scheme != "wss" || relay.HostNameType != UriHostNameType.Dns || relay.Port != 443 || relay.AbsolutePath != "/relay")
            throw new NestAdminRequestException("Set a public domain in Nest deployment settings before enabling Caddy.");
        return NestProtocol.AccountUri(relay.AbsoluteUri);
    }

    private void DisplayCaddyStatus(NestCaddyStatus status)
    {
        loadingConfiguration = true;
        try { enableCaddy.Checked = status.Installed; }
        finally { loadingConfiguration = false; }
        caddyStatus.Text = status.State + " · " + status.Detail;
        caddyStatus.ForeColor = status.State == "Working" ? AppAppearance.Online :
            status.State == "Needs attention" ? Color.FromArgb(150, 75, 16) : Muted;
    }

    private async Task RefreshCaddyStatus(DeploymentReply current, bool allowThrottledProbe = false)
    {
        if (previewMode || IsDisposed) return;
        var status = NestCaddyStatus.Read();
        if (!status.Running)
        {
            lastCaddyTlsProbeTicks = 0;
            DisplayCaddyStatus(status);
            return;
        }
        string domainKey = ConfigurationDomain(current);
        long now = Environment.TickCount64;
        if (allowThrottledProbe && lastCaddyTlsProbeTicks != 0 &&
            string.Equals(lastCaddyProbeDomain, domainKey, StringComparison.OrdinalIgnoreCase) &&
            (now - lastCaddyTlsProbeTicks) < 30_000)
            return;
        DisplayCaddyStatus(status);
        lastCaddyTlsProbeTicks = now;
        lastCaddyProbeDomain = domainKey;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        FormClosedEventHandler closed = (_, _) => stop.Cancel();
        FormClosed += closed;
        try
        {
            var address = CaddyAddress(current);
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
                ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    try { await socket.ConnectAsync(IPAddress.Loopback, 443, ct); return new NetworkStream(socket, ownsSocket: true); }
                    catch { socket.Dispose(); throw; }
                }
            };
            // URI controls Host/SNI and normal certificate validation. Only the
            // TCP destination is fixed to local Caddy, never the external proxy.
            using var probe = new HttpClient(handler) { MaxResponseContentBufferSize = 4096 };
            string challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            using var response = await probe.PostAsJsonAsync(address, new NestCommand("deployment-probe", Code: challenge), Wire.Json, stop.Token);
            var proof = response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<DeploymentProbe>(Wire.Json, stop.Token) : null;
            string expected = DeploymentTickets.Prove(client.DefaultRequestHeaders.Authorization!.Parameter!, challenge);
            if (!Wire.SecretEquals(proof?.Proof, expected)) throw new IOException("Caddy did not reach this Nest.");
            if (!IsDisposed) DisplayCaddyStatus(status with { State = "Working", Detail = "HTTPS is valid for the current domain and reaches this Nest." });
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            if (!IsDisposed) DisplayCaddyStatus(status with { State = "Needs attention",
                Detail = "Caddy is running, but HTTPS did not verify. Check the domain’s DNS and certificate, then try again." });
        }
        finally { FormClosed -= closed; }
    }

    private async Task ApplyCaddyConfiguration(bool enable)
    {
        string manager = Path.Combine(AppContext.BaseDirectory, "Manage-BRDEndpoint.ps1");
        bool completed = false;
        try
        {
            if (!File.Exists(manager) || enable && !NestCaddyStatus.Read().Installed && !File.Exists(Path.Combine(AppContext.BaseDirectory, "Caddy", "caddy.exe")))
                throw new NestAdminRequestException("The Nest Caddy component is unavailable. Install the bundled Nest Caddy component, then enable it here.");
            var current = await DeploymentRequest(new("status"));
            string host = enable ? CaddyAddress(current).IdnHost : "";
            caddyStatus.Text = enable ? "Starting · Setting up Caddy for the current domain…" : "Stopping · Disabling Caddy…";
            enableCaddy.Enabled = false;
            await ConfigureCaddy(manager, enable, host);
            await RefreshCaddyStatus(await DeploymentRequest(new("status")));
            feedback.Text = enable ? "Caddy enabled. See its status for HTTPS verification." : "Caddy disabled.";
            completed = true;
        }
        finally
        {
            if (!IsDisposed)
            {
                enableCaddy.Enabled = true;
                if (!completed) DisplayCaddyStatus(NestCaddyStatus.Read());
            }
        }
    }

    private void DisplayAgenticStatus(bool enabled)
    {
        loadingConfiguration = true;
        try { enableAgentic.Checked = enabled; }
        finally { loadingConfiguration = false; }
        agenticStatus.Text = enabled
            ? "Enabled · Agentic panel, MCP downloads, BirdBox, and AI worker roles are active."
            : "Disabled · Remote desktop only. Enable this to use Agentic coding tools, MCP, and BirdBox.";
        agenticStatus.ForeColor = enabled ? AppAppearance.Online : Muted;
    }

    private async Task ApplyAgenticConfiguration(bool enable)
    {
        bool completed = false;
        try
        {
            enableAgentic.Enabled = false;
            var reply = await DeploymentRequest(new("agentic", AgenticEnabled: enable));
            if (IsDisposed) return;
            ApplyEmergencyState(reply.AgenticEnabled, reply.WireGuardEnabled, reply.QuicRelayEnabled, reply.MediaHubEnabled);
            feedback.Text = reply.AgenticEnabled ? "Agentic features enabled." : "Agentic features disabled.";
            completed = true;
        }
        finally
        {
            if (!IsDisposed)
            {
                enableAgentic.Enabled = true;
                if (!completed) DisplayAgenticStatus(agenticEnabled);
            }
        }
    }

    private void DisplayMediaHubStatus(bool enabled)
    {
        loadingConfiguration = true;
        try { enableMediaHub.Checked = enabled; }
        finally { loadingConfiguration = false; }
        mediaHubStatus.Text = enabled
            ? "Enabled · Opted-in viewers get 1080p passthrough (1× Host upload) and on-demand GPU transcoding for slow/mobile links. Zero disk capture or recording."
            : "Disabled · All viewers use zero-knowledge end-to-end encrypted tunnels directly to Hosts.";
        mediaHubStatus.ForeColor = enabled ? AppAppearance.Online : Muted;
    }

    private async Task ApplyMediaHubConfiguration(bool enable)
    {
        bool completed = false;
        try
        {
            enableMediaHub.Enabled = false;
            var reply = await DeploymentRequest(new("media-hub", MediaHubEnabled: enable));
            if (IsDisposed) return;
            ApplyEmergencyState(reply.AgenticEnabled, reply.WireGuardEnabled, reply.QuicRelayEnabled, reply.MediaHubEnabled);
            feedback.Text = reply.MediaHubEnabled
                ? "Nest GPU Media Hub enabled for opted-in viewers."
                : "Nest GPU Media Hub disabled; active hub streams disconnected.";
            completed = true;
        }
        finally
        {
            if (!IsDisposed)
            {
                enableMediaHub.Enabled = true;
                if (!completed) DisplayMediaHubStatus(mediaHubEnabled);
            }
        }
    }

    private void ApplyConfiguration(DeploymentReply current)
    {
        configurationDomain.Text = ConfigurationDomain(current);
        ApplyEmergencyState(current.AgenticEnabled, current.WireGuardEnabled, current.QuicRelayEnabled, current.MediaHubEnabled);
        if (configurationEdited) return; // Dashboard refresh must not discard an edit.
        loadingConfiguration = true;
        try
        {
            uploadLimit.Value = Math.Clamp((current.UploadKbps ?? 10_000) / 1000m, uploadLimit.Minimum, uploadLimit.Maximum);
            downloadLimit.Value = Math.Clamp((current.DownloadKbps ?? current.UploadKbps ?? 10_000) / 1000m, downloadLimit.Minimum, downloadLimit.Maximum);
            separateDownloadLimit.Checked = current.DownloadKbps is not null;
            downloadLimit.Enabled = separateDownloadLimit.Checked;
        }
        finally { loadingConfiguration = false; }
    }

    private async Task SaveConfiguration()
    {
        var reply = await DeploymentRequest(new("bandwidth", UploadKbps: (int)(uploadLimit.Value * 1000),
            DownloadKbps: separateDownloadLimit.Checked ? (int)(downloadLimit.Value * 1000) : null,
            UseUploadForDownloads: !separateDownloadLimit.Checked));
        configurationEdited = false;
        ApplyConfiguration(reply);
        feedback.Text = "Upload and download limits saved.";
    }

    private async Task TestConfigurationSpeed()
    {
        bandwidthTestStatus.Text = "Measuring this computer’s internet connection…";
        using var stop = new CancellationTokenSource();
        FormClosedEventHandler closed = (_, _) => stop.Cancel();
        FormClosed += closed;
        try
        {
            var (down, up) = await MeasureInternetSpeed(stop.Token);
            if (IsDisposed || stop.IsCancellationRequested) return;
            uploadLimit.Value = Math.Clamp(Math.Floor((decimal)up * 80) / 100, uploadLimit.Minimum, uploadLimit.Maximum);
            bandwidthTestStatus.Text = $"Download {down:F1} Mbps · Upload {up:F1} Mbps. Suggested upload limit {uploadLimit.Value:F2} Mbps (80% of measured upload). Choose Save limits to apply.";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            if (!IsDisposed && !stop.IsCancellationRequested) bandwidthTestStatus.Text = "The speed test failed. You can enter limits manually.";
        }
        finally { FormClosed -= closed; }
    }

    internal static void RenderConfigurationPreview(string output)
    {
        // Offscreen disposable fixtures only: no service/proxy calls or input.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Directory.CreateDirectory(output);
        string config = Path.Combine(output, "fixture-config.json");
        new EndpointConfig(EndpointConfig.NewKey(), [], [], []).Save(config);
        using var window = new MonitorWindow(config, 1, preview: true)
            { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000) };
        var reply = new DeploymentReply(new("Fixture Nest", "wss://nest.example.test/relay"), UploadKbps: 900_000, DownloadKbps: 900_000);
        window.ApplyConfiguration(reply);
        var item = window.navigation.Controls.OfType<RadioButton>().Single(b => b.Text == "Configuration");
        item.Checked = true;
        if (!window.configurationDomain.ReadOnly || window.configurationDomain.Text != "nest.example.test" ||
            window.uploadLimit.Value != 900 || window.downloadLimit.Value != 900 || !window.separateDownloadLimit.Checked || !window.downloadLimit.Enabled)
            throw new InvalidOperationException("Configuration page did not load canonical domain and limits.");
        Console.WriteLine("PASS configuration page loads canonical domain and independent upload/download Mbps values");
        window.uploadLimit.Value = 123.456m;
        window.ApplyConfiguration(reply with { Settings = new("Changed Nest", "wss://changed.example.test/relay") });
        if (window.uploadLimit.Value != 123.456m || window.configurationDomain.Text != "changed.example.test")
            throw new InvalidOperationException("Refresh discarded an edit or failed to refresh the canonical domain.");
        Console.WriteLine("PASS dashboard refresh preserves pending bandwidth edits while refreshing current domain");
        window.separateDownloadLimit.Checked = false;
        if (window.downloadLimit.Enabled) throw new InvalidOperationException("Inherited download option remained editable.");
        Console.WriteLine("PASS optional download limit toggles its editor without an implicit save");
        if (CaddyAddress(reply).Host != "nest.example.test") throw new InvalidOperationException("Caddy did not use current domain.");
        foreach (var invalid in new[] { new DeploymentReply(null), reply with { LocalOnly = true },
            reply with { Settings = new("Invalid", "wss://192.0.2.1/relay") },
            reply with { Settings = new("Invalid", "wss://nest.example.test:444/relay") } })
        {
            try { _ = CaddyAddress(invalid); throw new InvalidOperationException("Invalid Caddy domain was accepted."); }
            catch (NestAdminRequestException) { }
        }
        Console.WriteLine("PASS Caddy checkbox backend accepts canonical domain and rejects missing/local-only/IP/wrong-port settings");
        window.configurationEdited = false;
        window.ApplyConfiguration(reply);
        window.DisplayCaddyStatus(new(false, false, "Disabled", "Nest is not using Caddy."));
        window.Show(); Application.DoEvents();
        foreach (var size in new[] { new Size(1200, 700), new Size(900, 550) })
        {
            window.ClientSize = size; window.PerformLayout(); Application.DoEvents();
            if (!item.Visible || item.Bottom > item.Parent!.ClientSize.Height || window.enableCaddy.Checked ||
                window.caddyStatus.Text != "Disabled · Nest is not using Caddy.")
                throw new InvalidOperationException("Configuration entry or disabled Caddy status is not visible.");
            using var image = new Bitmap(window.Width, window.Height);
            window.DrawToBitmap(image, new(Point.Empty, image.Size));
            image.Save(Path.Combine(output, $"nest-configuration-{size.Width}.png"));
        }
        Console.WriteLine("PASS offscreen configuration previews at normal and minimum sizes, with Caddy disabled");
        window.Close();
        File.Delete(config);
    }
}
