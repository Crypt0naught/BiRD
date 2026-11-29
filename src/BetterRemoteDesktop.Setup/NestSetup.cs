using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace BetterRemoteDesktop.Setup;

internal static partial class Program
{
    private static string ValidatePublicAddress(string value)
    {
        value = value.Trim();
        if (IPAddress.TryParse(value, out var ip) && !IPAddress.IsLoopback(ip) &&
            !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any) && !ip.IsIPv6LinkLocal)
            return ip.ToString();
        if (value.Length <= 253 && value.Contains('.') && Uri.CheckHostName(value) == UriHostNameType.Dns &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
            return value.ToLowerInvariant();
        throw new ArgumentException("Enter a domain name or external IP address.");
    }

    private static Selection? ChooseNestAddress(Selection selection)
    {
        using var payload = OpenPayload();
        bool caddyAvailable = payload.Entries.Any(e => e.FullName.Replace('\\', '/').Equals("Nest/App/Caddy/caddy.exe", StringComparison.OrdinalIgnoreCase));
        using var dialog = new Form
        {
            Text = "Set up Nest", ClientSize = new Size(600, 520), StartPosition = FormStartPosition.CenterScreen,
            AutoScaleMode = AutoScaleMode.Dpi, MaximizeBox = false, MinimizeBox = false, FormBorderStyle = FormBorderStyle.FixedDialog
        };
        var content = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(18), AutoScroll = true };
        dialog.Controls.Add(content);
        var heading = new Label { Text = "Domain or External IP", AutoSize = true };
        var address = new TextBox { Width = 530, MaxLength = 253, PlaceholderText = "nest.example.com" };
        var caddy = new CheckBox { Text = "Set up HTTPS with Caddy (optional)", AutoSize = true, Enabled = caddyAvailable };
        var agentic = new CheckBox { Text = "Enable Agentic features (optional)", AutoSize = true };
        var local = new CheckBox { Text = "Local Only", AutoSize = true };
        var mediaHub = new CheckBox
        {
            Text = "Enable Nest GPU Media Hub (optional, opt-in per viewer)",
            AutoSize = true,
            Enabled = false,
            Margin = new Padding(3, 10, 3, 2)
        };
        var gpuStatus = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(535, 0),
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(22, 2, 3, 4),
            Text = "Checking GPU hardware for Nest GPU Media Hub…"
        };
        var gpuDetailsBox = new Panel
        {
            AutoSize = true,
            MaximumSize = new Size(535, 0),
            MinimumSize = new Size(520, 0),
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(245, 248, 250),
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(22, 2, 3, 4),
            Visible = false
        };
        var gpuDetailsLabel = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(505, 0),
            ForeColor = SystemColors.ControlText
        };
        gpuDetailsBox.Controls.Add(gpuDetailsLabel);
        var recheckGpu = new Button
        {
            Text = "Re-check GPU hardware",
            AutoSize = true,
            Enabled = false,
            Margin = new Padding(22, 2, 3, 6)
        };
        var note = new Label { AutoSize = true, MaximumSize = new Size(535, 0), Margin = new Padding(3, 8, 3, 8),
            Text = caddyAvailable
                ? "Use a domain name when setting up Caddy. Agentic adds MCP, CLI, BirdBox, and AI coding worker tools (can be toggled later in Nest Configuration)."
                : "The Caddy option is available in Nest packages that include Caddy. Agentic adds MCP, CLI, BirdBox, and AI coding worker tools (can be toggled later in Nest Configuration)." };
        var instructions = new Label { AutoSize = true, MaximumSize = new Size(535, 0), Visible = false };
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
        var back = new Button { Text = "Back", AutoSize = true, Visible = false };
        var next = new Button { Text = "Next", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([back, next, cancel]);
        content.Controls.AddRange([heading, address, caddy, agentic, local, mediaHub, gpuStatus, gpuDetailsBox, recheckGpu, note, instructions, buttons]);
        dialog.AcceptButton = next;
        dialog.CancelButton = cancel;
        Selection? configured = null;
        MediaHubHardwareReport? gpuReport = null;
        local.CheckedChanged += (_, _) =>
        {
            address.Enabled = !local.Checked;
            caddy.Enabled = !local.Checked && caddyAvailable;
            if (local.Checked) caddy.Checked = false;
        };
        async Task RunGpuCheckAsync()
        {
            if (dialog.IsDisposed) return;
            recheckGpu.Enabled = false;
            mediaHub.Enabled = false;
            gpuStatus.ForeColor = SystemColors.GrayText;
            gpuStatus.Text = "Checking GPU hardware for Nest GPU Media Hub…";
            gpuDetailsBox.Visible = false;
            var report = await Task.Run(MediaHubHardwareProbe.Probe);
            if (dialog.IsDisposed) return;
            gpuReport = report;
            recheckGpu.Enabled = true;
            if (report.HardwareTranscodeSupported)
            {
                mediaHub.Enabled = true;
                gpuStatus.ForeColor = Color.FromArgb(16, 118, 66);
                gpuStatus.Text = "✓ " + report.Summary;
                gpuDetailsBox.BackColor = Color.FromArgb(238, 249, 242);
                gpuDetailsLabel.Text = report.Detail + " Zero disk capture or recording; viewers opt in individually in their settings.";
                gpuDetailsBox.Visible = !back.Visible;
            }
            else
            {
                mediaHub.Checked = false;
                mediaHub.Enabled = false;
                gpuStatus.ForeColor = Color.FromArgb(164, 82, 16);
                gpuStatus.Text = "⚠ " + report.Summary;
                gpuDetailsBox.BackColor = Color.FromArgb(255, 249, 236);
                gpuDetailsLabel.Text = report.Detail + "\n\n" + report.Resolution;
                gpuDetailsBox.Visible = !back.Visible;
            }
        }
        recheckGpu.Click += async (_, _) => await RunGpuCheckAsync();
        back.Click += (_, _) => ShowReview(false);
        next.Click += (_, _) =>
        {
            if (back.Visible) { dialog.DialogResult = DialogResult.OK; return; }
            try
            {
                string? host = local.Checked ? null : ValidatePublicAddress(address.Text);
                if (caddy.Checked && IPAddress.TryParse(host, out _)) throw new ArgumentException("Enter a domain name for the bundled Caddy setup.");
                bool enableHub = mediaHub.Enabled && mediaHub.Checked;
                configured = selection with { NestAddress = host, UseCaddy = caddy.Checked, EnableAgentic = agentic.Checked, EnableMediaHub = enableHub };
                string agenticNote = agentic.Checked
                    ? "\n\nAgentic features (MCP, CLI, BirdBox, and worker access) will be enabled."
                    : "\n\nAgentic features are disabled (you can enable them later in Nest → Configuration).";
                string mediaHubNote = enableHub
                    ? $"\n\nNest GPU Media Hub will be enabled ({gpuReport?.PrimaryGpuName ?? "Hardware GPU"}). Viewers stay on end-to-end encryption until they opt in individually."
                    : gpuReport is { HardwareTranscodeSupported: true }
                        ? "\n\nNest GPU Media Hub is disabled (compatible GPU detected; you can enable it anytime in Nest → Configuration)."
                        : "\n\nNest GPU Media Hub is disabled (hardware GPU transcoding not currently available on this machine; resolve later and enable anytime in Nest → Configuration).";
                instructions.Text = (host is null
                    ? "No port forwarding is needed. To enable external access later, open Nest and choose Downloads → Deployment settings."
                    : $"Forward inbound TCP port 443 to {ForwardingAddress()} port 443. Point public DNS to this site's external IP if you entered a domain.\n\n" +
                        (caddy.Checked ? "Caddy will handle HTTPS and pass BiRD traffic to Nest." :
                            "Your HTTPS proxy should pass /relay, /relay/*, /media-hub/*, /download, and /deploy to Nest. If the proxy runs on a different computer, forward TCP 443 to that proxy.")) + agenticNote + mediaHubNote;
                ShowReview(true);
            }
            catch (ArgumentException ex) { note.Text = ex.Message; }
        };
        using var stop = new CancellationTokenSource();
        dialog.FormClosed += (_, _) => stop.Cancel();
        dialog.Shown += async (_, _) =>
        {
            _ = RunGpuCheckAsync();
            try
            {
                using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                    { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 256 };
                var detected = (await http.GetStringAsync("https://api64.ipify.org", stop.Token)).Trim();
                if (!dialog.IsDisposed && !back.Visible && !local.Checked && string.IsNullOrWhiteSpace(address.Text) &&
                    IPAddress.TryParse(detected, out var ip)) address.Text = ip.ToString();
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        };
        return dialog.ShowDialog() == DialogResult.OK ? configured : null;

        void ShowReview(bool review)
        {
            heading.Text = review ? (configured?.NestAddress is null ? "Local Nest" : "Forward TCP 443") : "Domain or External IP";
            address.Visible = caddy.Visible = agentic.Visible = local.Visible = mediaHub.Visible = gpuStatus.Visible = recheckGpu.Visible = note.Visible = !review;
            gpuDetailsBox.Visible = !review && gpuReport is not null;
            instructions.Visible = back.Visible = review;
            next.Text = review ? "Install" : "Next";
        }
    }

    private static string ForwardingAddress()
    {
        return NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Select(n => n.GetIPProperties()).Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(p => p.UnicastAddresses).Select(p => p.Address)
            .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))?.ToString()
            ?? "the Nest computer’s local IP address";
    }
}
