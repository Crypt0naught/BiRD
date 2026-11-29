using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;
using Microsoft.Win32;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private Task<DeploymentReply> DeploymentRequest(DeploymentCommand command) =>
        Post<DeploymentCommand, DeploymentReply>("/admin/deployments", command);

    private async Task<NestDeploymentSettings?> ConfigureDeployments()
    {
        var current = await DeploymentRequest(new("status"));
        var existing = current.Settings;
        using var dialog = DeploymentDialog("Nest deployment settings", out var grid);
        dialog.ClientSize = new Size(570, 410);
        var name = new TextBox { Dock = DockStyle.Fill, MaxLength = 80, Text = existing?.Name ?? "" };
        var address = new TextBox { Dock = DockStyle.Fill, MaxLength = 2048,
            PlaceholderText = "nest.example.com", Text = existing?.Relay ?? publicRelay.Text.Trim() };
        var detected = new Label { AutoSize = true, Text = "Looking up public IP…" };
        var result = new Label { AutoSize = true, MaximumSize = new Size(510, 0) };
        var test = new Button { Text = "Test", AutoSize = true };
        var publicEnrollment = new CheckBox { AutoSize = true, Checked = existing?.PublicEnrollment == true,
            Text = "Allow public installers to request admin approval" };
        using var proxyService = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\BetterRemoteDesktopNestCaddy");
        bool caddyEnabled = proxyService is not null;
        string proxyManager = Path.Combine(AppContext.BaseDirectory, "Manage-BRDEndpoint.ps1");
        bool canManageCaddy = File.Exists(proxyManager) &&
            (caddyEnabled || File.Exists(Path.Combine(AppContext.BaseDirectory, "Caddy", "caddy.exe")));
        var caddy = new CheckBox { AutoSize = true, Checked = caddyEnabled, Enabled = canManageCaddy,
            Text = "Use bundled Caddy for HTTPS" };
        var localOnly = new CheckBox { AutoSize = true, Checked = current.LocalOnly, Text = "Local Only" };
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.Controls.Add(address, 0, 0);
        row.Controls.Add(test, 1, 0);
        DeploymentField(grid, "Nest name", name);
        DeploymentField(grid, "Public domain, IP address, or relay URL", row);
        grid.Controls.Add(detected);
        grid.Controls.Add(result);
        grid.Controls.Add(localOnly);
        grid.Controls.Add(publicEnrollment);
        grid.Controls.Add(caddy);
        grid.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(510, 0),
            Text = canManageCaddy
                ? "Forward TCP 443 to your HTTPS proxy. When you enable Caddy, forward it to this computer."
                : "Forward TCP 443 to your HTTPS proxy. Caddy is available with the bundled Nest Caddy component." });
        var save = DeploymentButtons(dialog, grid, "Save");
        localOnly.CheckedChanged += (_, _) => UpdateMode();
        UpdateMode();
        save.DialogResult = DialogResult.None;
        NestDeploymentSettings? selected = null;
        save.Click += (_, _) =>
        {
            if (localOnly.Checked) { dialog.DialogResult = DialogResult.OK; return; }
            try
            {
                selected = NestDeploymentSettings.FromAddress(name.Text, address.Text) with { PublicEnrollment = publicEnrollment.Checked };
                if (caddy.Checked)
                {
                    var uri = new Uri(selected.Relay);
                    if (uri.Scheme != "wss" || uri.HostNameType != UriHostNameType.Dns || uri.Port != 443 || uri.AbsolutePath != "/relay")
                        throw new ArgumentException("Caddy uses a public DNS name on TCP 443.");
                }
            }
            catch (ArgumentException ex) { result.Text = ex.Message; return; }
            dialog.DialogResult = DialogResult.OK;
        };
        using var lifetime = new CancellationTokenSource();
        dialog.FormClosed += (_, _) => lifetime.Cancel();
        dialog.Shown += async (_, _) =>
        {
            try
            {
                using var lookup = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                    { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 256 };
                string ip = (await lookup.GetStringAsync("https://api64.ipify.org", lifetime.Token)).Trim();
                if (!IPAddress.TryParse(ip, out var parsed)) throw new FormatException();
                if (dialog.IsDisposed || lifetime.IsCancellationRequested) return;
                detected.Text = $"Detected public IP  ·  {parsed}";
                if (existing is null && !localOnly.Checked && string.IsNullOrWhiteSpace(address.Text)) address.Text = parsed.ToString();
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or FormatException)
            {
                if (!dialog.IsDisposed && !lifetime.IsCancellationRequested) detected.Text = "Public IP could not be detected.";
            }
        };
        address.TextChanged += (_, _) => result.Text = "";
        test.Click += async (_, _) =>
        {
            try
            {
                string relay = NestDeploymentSettings.FromAddress(null, address.Text).Relay;
                var uri = NestProtocol.AccountUri(relay);
                if (uri.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("Test requires an HTTPS relay address.");
                result.Text = "Testing HTTPS and the Nest relay…";
                test.Enabled = address.Enabled = save.Enabled = localOnly.Enabled = false;
                using var probe = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                    { Timeout = TimeSpan.FromSeconds(7), MaxResponseContentBufferSize = HostDeploymentProtocol.MaxBytes };
                string challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                using var reply = await probe.PostAsJsonAsync(uri, new NestCommand("deployment-probe", Code: challenge), Wire.Json, lifetime.Token);
                var proof = reply.IsSuccessStatusCode
                    ? await reply.Content.ReadFromJsonAsync<DeploymentProbe>(Wire.Json, lifetime.Token) : null;
                string expected = DeploymentTickets.Prove(client.DefaultRequestHeaders.Authorization!.Parameter!, challenge);
                if (dialog.IsDisposed || lifetime.IsCancellationRequested) return;
                if (!Wire.SecretEquals(proof?.Proof, expected))
                {
                    result.Text = "The address responded, but it did not verify as this Nest.";
                    return;
                }
                using var upgradeLimit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                upgradeLimit.CancelAfter(TimeSpan.FromSeconds(5));
                using var socket = new ClientWebSocket();
                try { await socket.ConnectAsync(new Uri(relay), upgradeLimit.Token); }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
                {
                    if (!dialog.IsDisposed && !lifetime.IsCancellationRequested)
                        result.Text = "HTTPS reached this Nest, but the WebSocket upgrade failed. Check the reverse proxy.";
                    return;
                }
                if (!dialog.IsDisposed && !lifetime.IsCancellationRequested)
                    result.Text = "Verified. HTTPS and WebSocket both reach this Nest.";
            }
            catch (ArgumentException ex) { result.Text = ex.Message; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                if (!dialog.IsDisposed && !lifetime.IsCancellationRequested)
                    result.Text = "Could not verify Nest. Check DNS, TCP 443 forwarding, and the HTTPS certificate.";
            }
            finally
            {
                if (!dialog.IsDisposed && !lifetime.IsCancellationRequested)
                {
                    save.Enabled = localOnly.Enabled = true;
                    UpdateMode();
                }
            }
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return null;
        if (localOnly.Checked)
        {
            if (canManageCaddy && caddyEnabled) await ConfigureCaddy(proxyManager, false, "");
            await DeploymentRequest(new("local-only"));
            feedback.Text = "Nest is now Local Only.";
            return null;
        }
        if (selected is null) return null;
        if (canManageCaddy && (caddy.Checked != caddyEnabled ||
            (caddy.Checked && selected.Relay != existing?.Relay)))
            await ConfigureCaddy(proxyManager, caddy.Checked, new Uri(selected.Relay).Host);
        var saved = (await DeploymentRequest(new("configure", selected))).Settings;
        feedback.Text = "Deployment settings saved.";
        return saved;

        void UpdateMode()
        {
            address.Enabled = test.Enabled = publicEnrollment.Enabled = !localOnly.Checked;
            caddy.Enabled = !localOnly.Checked && canManageCaddy;
        }
    }

    private async Task ConfigureCaddy(string manager, bool enable, string host)
    {
        var launch = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-File", manager, "-ConfigureProxyOnly",
            enable ? "-UseCaddy" : "-DisableCaddy" })
            launch.ArgumentList.Add(argument);
        if (enable)
        {
            launch.ArgumentList.Add("-PublicDomain");
            launch.ArgumentList.Add(host);
        }
        using var process = Process.Start(launch) ?? throw new IOException("Could not start the Caddy manager.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0)
            throw new NestAdminRequestException("Caddy setup failed. Check that TCP 443 is available and that the selected domain is valid.");
        for (int attempt = 0; ; attempt++)
        {
            try { await DeploymentRequest(new("status")); return; }
            catch (HttpRequestException) when (attempt < 12) { await Task.Delay(250); }
        }
    }

    private async Task ExportDeployment(bool hostOnly)
    {
        var current = await DeploymentRequest(new("status"));
        var settings = current.LocalOnly ? await ConfigureDeployments() : current.Settings ?? await ConfigureDeployments();
        if (settings is null) return;
        string downloads = Path.Combine(AppContext.BaseDirectory, "Downloads");
        string executable = hostOnly ? "BiRD-HostOnly.exe" : "brd-client.exe";
        string source = Path.Combine(downloads, executable);
        if (!File.Exists(source)) throw new IOException("Install the Nest package that contains the deployment executables.");

        int devices = 0, hours = 0;
        string kind = "physical";
        if (hostOnly)
        {
            using var options = DeploymentDialog("Create Host Only deployment", out var grid);
            grid.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(510, 0),
                Text = "This installer includes a private enrollment ticket. Share it only with the computers you intend to enroll." });
            var deviceLimit = new NumericUpDown { Minimum = 1, Maximum = 500, Value = 1 };
            var lifetime = new NumericUpDown { Minimum = 1, Maximum = 168, Value = 48 };
            var type = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
            type.Items.AddRange(["Physical computer", "Virtual machine"]);
            type.SelectedIndex = 0;
            DeploymentField(grid, "Machine type", type);
            DeploymentField(grid, "Maximum machines", deviceLimit);
            DeploymentField(grid, "Ticket lifetime in hours", lifetime);
            DeploymentButtons(options, grid, "Continue");
            if (options.ShowDialog(this) != DialogResult.OK) return;
            devices = (int)deviceLimit.Value;
            hours = (int)lifetime.Value;
            kind = type.SelectedIndex == 1 ? "vm" : "physical";
        }
        using var file = new SaveFileDialog { Filter = hostOnly ? "Windows installer (*.exe)|*.exe" : "ZIP bundle (*.zip)|*.zip",
            AddExtension = true, FileName = hostOnly ? "BiRD-HostOnly-deployment.exe" : "BiRD-client-bundle.zip" };
        if (file.ShowDialog(this) != DialogResult.OK) return;
        IssuedDeployment? issued = null;
        string staged = file.FileName + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            if (hostOnly)
                issued = (await DeploymentRequest(new("issue", MachineKind: kind, Devices: devices, Hours: hours))).Issued
                    ?? throw new IOException("Nest did not issue a deployment ticket.");
            await Task.Run(() =>
            {
                if (issued is not null)
                {
                    bool signedTemplate;
                    using (var probe = File.OpenRead(source)) signedTemplate = ExecutableOverlay.IsSigned(probe);
                    if (signedTemplate)
                    {
                        using (var ticketZip = ZipFile.Open(staged, ZipArchiveMode.Create))
                        {
                            ticketZip.CreateEntryFromFile(source, executable, CompressionLevel.NoCompression);
                            using var ticketJson = ticketZip.CreateEntry("bird-ticket.json").Open();
                            JsonSerializer.Serialize(ticketJson, issued.Ticket, Wire.Json);
                        }
                        return;
                    }
                    File.Copy(source, staged);
                    using var installer = File.Open(staged, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    DeploymentEnvelope.Append(installer, JsonSerializer.SerializeToUtf8Bytes(issued.Ticket, Wire.Json));
                    return;
                }
                using var zip = ZipFile.Open(staged, ZipArchiveMode.Create);
                zip.CreateEntryFromFile(source, executable, CompressionLevel.NoCompression);
                using var json = zip.CreateEntry(NestDeploymentSettings.ClientFileName).Open();
                JsonSerializer.Serialize(json, settings, Wire.Json);
            });
            File.Move(staged, file.FileName, overwrite: true);
        }
        catch
        {
            if (issued is not null) await DeploymentRequest(new("revoke", Id: issued.Id));
            throw;
        }
        finally { File.Delete(staged); }
        feedback.Text = issued is null ? "Preconfigured client bundle saved." : "Host Only installer saved.";
        if (issued is not null)
            MessageBox.Show(this, $"Ticket {issued.Id}\nExpires {issued.Expires.LocalDateTime:g}.",
                "Host Only installer saved", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static Form DeploymentDialog(string title, out TableLayoutPanel grid)
    {
        var dialog = new Form { Text = title, AutoScaleMode = AutoScaleMode.Dpi, ClientSize = new Size(570, 350),
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, MaximizeBox = false,
            MinimizeBox = false, AutoScroll = true, Font = new Font("Segoe UI", 10) };
        grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(18) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        dialog.Controls.Add(grid);
        return dialog;
    }

    private static void DeploymentField(TableLayoutPanel grid, string caption, Control field)
    {
        grid.Controls.Add(new Label { Text = caption, AutoSize = true, Margin = new Padding(3, 9, 3, 0) });
        grid.Controls.Add(field);
    }

    private static Button DeploymentButtons(Form dialog, TableLayoutPanel grid, string caption)
    {
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 12, 0, 0) };
        var accept = new Button { Text = caption, AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([accept, cancel]);
        grid.Controls.Add(buttons);
        dialog.AcceptButton = accept;
        dialog.CancelButton = cancel;
        return accept;
    }
}
