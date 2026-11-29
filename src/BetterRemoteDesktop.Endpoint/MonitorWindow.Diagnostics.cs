using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private readonly Label diagnosticsSummary = new()
    {
        AutoSize = true,
        ForeColor = Muted,
        Text = "Live Nest telemetry, WireGuard peer bindings, shared resources, and persistent JSONL diagnostics."
    };
    private readonly ComboBox diagCategory = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 128 };
    private readonly ComboBox diagLevel = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 92 };
    private readonly TextBox diagSearch = new() { Width = 210, PlaceholderText = "Filter events, host, user, IP…" };
    private readonly DataGridView diagEvents = Grid();
    private readonly TextBox diagDetail = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        Multiline = true,
        ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None,
        Font = new Font("Consolas", 9.2f)
    };
    private readonly DataGridView diagHosts = Grid();
    private readonly DataGridView diagResources = Grid();
    private readonly DataGridView diagSystemInfo = Grid();
    private readonly TextBox diagRunbook = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        Multiline = true,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        BorderStyle = BorderStyle.None,
        Font = new Font("Consolas", 9.0f)
    };
    private readonly TabControl diagTabs = new() { Dock = DockStyle.Fill };
    private NestDiagnosticsSnapshot? lastDiagnosticsSnapshot;
    private long lastRenderedEventSeq = -1;
    private int lastRenderedEventCount = -1;
    private string lastRenderedEventFilter = "";
    private long lastDetailSeq = -1;

    private Panel DiagnosticsPage()
    {
        diagCategory.BackColor = AppAppearance.Background;
        diagCategory.ForeColor = Ink;
        diagLevel.BackColor = AppAppearance.Background;
        diagLevel.ForeColor = Ink;
        diagSearch.BackColor = AppAppearance.Background;
        diagSearch.ForeColor = Ink;
        diagnosticsSummary.MaximumSize = new Size(1180, 0);
        FormClosed += (_, _) => { diagDetail.Font?.Dispose(); diagRunbook.Font?.Dispose(); };

        diagCategory.Items.Add("All");
        foreach (var cat in NestDiagnostics.AllCategories) diagCategory.Items.Add(cat);
        diagCategory.SelectedIndex = 0;

        diagLevel.Items.AddRange(["All", NestDiagnostics.LevelInfo, NestDiagnostics.LevelWarn, NestDiagnostics.LevelError]);
        diagLevel.SelectedIndex = 0;

        diagCategory.SelectedIndexChanged += async (_, _) => { if (Visible && !previewMode) await RunRequest(ReadDiagnostics); };
        diagLevel.SelectedIndexChanged += async (_, _) => { if (Visible && !previewMode) await RunRequest(ReadDiagnostics); };
        diagSearch.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && Visible && !previewMode)
            {
                e.SuppressKeyPress = true;
                await RunRequest(ReadDiagnostics);
            }
        };

        AddColumns(diagEvents,
            ("Time", 13), ("Level", 7), ("Category", 11), ("Event", 16), ("Actor", 11), ("Target", 11), ("Source IP", 10), ("HTTP", 6), ("Summary", 30));
        diagEvents.SelectionChanged += (_, _) => UpdateDiagnosticsDetailBox();
        diagEvents.CellFormatting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= diagEvents.Rows.Count || e.ColumnIndex != 1) return;
            var level = diagEvents.Rows[e.RowIndex].Cells[1].Value as string;
            if (level == NestDiagnostics.LevelError)
                e.CellStyle!.ForeColor = Color.FromArgb(235, 87, 87);
            else if (level == NestDiagnostics.LevelWarn)
                e.CellStyle!.ForeColor = Color.FromArgb(242, 169, 44);
        };

        AddColumns(diagHosts,
            ("Host", 18), ("Status", 10), ("WireGuard IP", 13), ("WG Endpoint", 17), ("Active Bound Users", 22), ("Resources", 10), ("Relay Slots", 10));
        AddColumns(diagResources,
            ("Host", 15), ("Resource", 17), ("Type", 10), ("Proto:Port", 12), ("Shared With", 18), ("Status", 10), ("Access URL", 18));
        AddColumns(diagSystemInfo,
            ("Section", 18), ("Setting", 24), ("Value", 58));

        var tools = Toolbar();
        tools.Controls.AddRange([
            new Label { AutoSize = true, Text = "Category:", Padding = new Padding(0, 6, 4, 0), ForeColor = Muted },
            diagCategory,
            new Label { AutoSize = true, Text = "Level:", Padding = new Padding(10, 6, 4, 0), ForeColor = Muted },
            diagLevel,
            new Label { AutoSize = true, Text = "Search:", Padding = new Padding(10, 6, 4, 0), ForeColor = Muted },
            diagSearch,
            Action("Refresh", () => RunRequest(ReadDiagnostics), primary: true),
            Action("Copy Summary", CopyDiagnosticsSummaryAsync),
            Action("Copy Deploy Guide", CopyDeploymentGuideAsync),
            Action("Export Bundle…", ExportDiagnosticsBundleAsync),
            Action("Open Logs", OpenDiagnosticsLogFolderAsync),
            Action("Clear View", () => RunRequest(ClearDiagnosticsViewAsync))
        ]);

        // Tab 1: Live Events + detail pane
        var eventsLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        eventsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 76));
        eventsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 24));
        diagDetail.BackColor = AppAppearance.Background;
        diagDetail.ForeColor = Ink;
        var detailFrame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 6), BackColor = AppAppearance.Background };
        detailFrame.Controls.Add(diagDetail);
        eventsLayout.Controls.Add(diagEvents, 0, 0);
        eventsLayout.Controls.Add(detailFrame, 0, 1);

        var eventsTab = new TabPage("Live Event Log") { BackColor = AppAppearance.Background, ForeColor = Ink };
        eventsTab.Controls.Add(eventsLayout);

        // Tab 2: Live Mesh, Active User Bindings & Shared Resources
        var meshLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = Padding.Empty };
        meshLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        meshLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        meshLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        meshLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        meshLayout.Controls.Add(new Label { AutoSize = true, Text = "Enrolled Hosts, WireGuard Mesh & Active User Bindings", ForeColor = Muted, Padding = new Padding(4, 6, 4, 4) }, 0, 0);
        meshLayout.Controls.Add(diagHosts, 0, 1);
        meshLayout.Controls.Add(new Label { AutoSize = true, Text = "Published Shared Resources", ForeColor = Muted, Padding = new Padding(4, 8, 4, 4) }, 0, 2);
        meshLayout.Controls.Add(diagResources, 0, 3);

        var meshTab = new TabPage("WireGuard Mesh & Resources") { BackColor = AppAppearance.Background, ForeColor = Ink };
        meshTab.Controls.Add(meshLayout);

        // Tab 3: System Info & New Nest Deployment Reference (for techs standing up a new Nest)
        var sysLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = Padding.Empty };
        sysLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        sysLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 56));
        sysLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        sysLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 44));
        sysLayout.Controls.Add(new Label { AutoSize = true, Text = "Nest Server Environment, Network Topology, Paths & Release Status (all secrets redacted)", ForeColor = Muted, Padding = new Padding(4, 6, 4, 4) }, 0, 0);
        sysLayout.Controls.Add(diagSystemInfo, 0, 1);
        sysLayout.Controls.Add(new Label { AutoSize = true, Text = "New Nest Deployment Runbook (click 'Copy Deploy Guide' above to share with another tech)", ForeColor = Muted, Padding = new Padding(4, 8, 4, 4) }, 0, 2);
        diagRunbook.BackColor = AppAppearance.Background;
        diagRunbook.ForeColor = Ink;
        var runbookFrame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 6), BackColor = AppAppearance.Background };
        runbookFrame.Controls.Add(diagRunbook);
        sysLayout.Controls.Add(runbookFrame, 0, 3);

        var sysTab = new TabPage("System & Deployment Info") { BackColor = AppAppearance.Background, ForeColor = Ink };
        sysTab.Controls.Add(sysLayout);

        diagTabs.TabPages.AddRange([eventsTab, meshTab, sysTab]);

        return Page("Diagnostics", "Diagnostics & logging", diagnosticsSummary, tools, diagTabs);
    }

    private NestDiagnosticsCommand BuildDiagnosticsQueryCommand(string op = "snapshot", int limit = 250) => new(
        Op: op,
        Category: diagCategory.SelectedItem?.ToString(),
        Level: diagLevel.SelectedItem?.ToString(),
        Query: string.IsNullOrWhiteSpace(diagSearch.Text) ? null : diagSearch.Text.Trim(),
        Limit: limit);

    private async Task<NestDiagnosticsSnapshot> DiagnosticsAdminRequest(NestDiagnosticsCommand command)
    {
        using var response = await client.PostAsJsonAsync("/admin/diagnostics", command, Wire.Json);
        if (!response.IsSuccessStatusCode)
            throw new NestAdminRequestException($"Diagnostics request failed ({(int)response.StatusCode}).");
        return await response.Content.ReadFromJsonAsync<NestDiagnosticsSnapshot>(Wire.Json)
            ?? throw new NestAdminRequestException("Nest did not return diagnostics state.");
    }

    private async Task ReadDiagnostics()
    {
        var snapshot = await DiagnosticsAdminRequest(BuildDiagnosticsQueryCommand("snapshot", 250));
        if (IsDisposed) return;
        ApplyDiagnosticsSnapshot(snapshot);
    }

    private async Task ClearDiagnosticsViewAsync()
    {
        var snapshot = await DiagnosticsAdminRequest(BuildDiagnosticsQueryCommand("clear", 250));
        if (IsDisposed) return;
        ApplyDiagnosticsSnapshot(snapshot);
        feedback.Text = "Cleared in-memory diagnostics view (persistent JSONL logs retained on disk).";
    }

    private Task CopyDiagnosticsSummaryAsync()
    {
        if (lastDiagnosticsSnapshot is null)
        {
            feedback.Text = "Refresh diagnostics first before copying.";
            return Task.CompletedTask;
        }
        try
        {
            Clipboard.SetDataObject(NestDiagnostics.FormatPlainTextSummary(lastDiagnosticsSnapshot), copy: true, retryTimes: 10, retryDelay: 60);
            feedback.Text = "Copied redacted Nest diagnostics summary to clipboard.";
        }
        catch (Exception ex) { feedback.Text = "Could not copy summary: " + ex.Message; }
        return Task.CompletedTask;
    }

    private Task CopyDeploymentGuideAsync()
    {
        if (lastDiagnosticsSnapshot?.SystemInfo is not { } sys || string.IsNullOrWhiteSpace(sys.DeploymentRunbook))
        {
            feedback.Text = "Refresh diagnostics first before copying the deployment guide.";
            return Task.CompletedTask;
        }
        try
        {
            Clipboard.SetDataObject(sys.DeploymentRunbook, copy: true, retryTimes: 10, retryDelay: 60);
            feedback.Text = "Copied New Nest Deployment Runbook to clipboard (no secrets included).";
        }
        catch (Exception ex) { feedback.Text = "Could not copy deployment guide: " + ex.Message; }
        return Task.CompletedTask;
    }

    private async Task ExportDiagnosticsBundleAsync()
    {
        try
        {
            using var response = await client.PostAsJsonAsync("/admin/diagnostics", BuildDiagnosticsQueryCommand("export", 500), Wire.Json);
            if (!response.IsSuccessStatusCode)
                throw new NestAdminRequestException($"Diagnostics export failed ({(int)response.StatusCode}).");
            string payload = await response.Content.ReadAsStringAsync();
            if (IsDisposed) return;

            using var save = new SaveFileDialog
            {
                Title = "Export Nest Diagnostics Bundle",
                Filter = "JSON Diagnostics (*.json)|*.json|Text Summary (*.txt)|*.txt",
                DefaultExt = "json",
                AddExtension = true,
                FileName = $"bird-nest-diagnostics-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.json"
            };
            if (save.ShowDialog(this) != DialogResult.OK) return;

            if (save.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                string? summaryText = null;
                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    if (doc.RootElement.TryGetProperty("summaryText", out var prop) && prop.ValueKind == JsonValueKind.String)
                        summaryText = prop.GetString();
                }
                catch { }
                File.WriteAllText(save.FileName, summaryText ?? (lastDiagnosticsSnapshot is not null
                    ? NestDiagnostics.FormatPlainTextSummary(lastDiagnosticsSnapshot)
                    : payload));
            }
            else
            {
                File.WriteAllText(save.FileName, payload);
            }
            feedback.Text = $"Exported Nest diagnostics bundle to {save.FileName}";
        }
        catch (Exception ex) { feedback.Text = "Export failed: " + ex.Message; }
    }

    private Task OpenDiagnosticsLogFolderAsync()
    {
        try
        {
            string logDir = Path.Combine(stateDirectory, "Logs");
            Directory.CreateDirectory(logDir);
            Process.Start(new ProcessStartInfo(logDir) { UseShellExecute = true });
        }
        catch (Exception ex) { feedback.Text = "Could not open Logs folder: " + ex.Message; }
        return Task.CompletedTask;
    }

    private void ApplyDiagnosticsSnapshot(NestDiagnosticsSnapshot snapshot)
    {
        lastDiagnosticsSnapshot = snapshot;
        var h = snapshot.Health;
        var uptime = TimeSpan.FromSeconds(h.UptimeSeconds);
        string uptimeText = uptime.Days > 0 ? $"{uptime.Days}d {uptime.Hours}h {uptime.Minutes}m" : $"{uptime.Hours}h {uptime.Minutes}m {uptime.Seconds}s";
        diagnosticsSummary.Text =
            $"v{h.Version} · Up {uptimeText} · {h.WorkingSetMb:0.0} MB · Relay {h.ActiveConnections}/{h.MaxConnections} (Rej {h.TotalRelayRejections}) · " +
            $"Hosts {h.OnlineHosts}/{h.EnrolledHosts} · WG {h.ActiveWireGuardLeases} leases / {h.ActiveUserBindings} bound · " +
            $"Resources {h.SharedResources} · Warn {h.WarnCount} / Err {h.ErrorCount} · Log {h.LogFileBytes / 1024.0:0.0} KB";

        long topSeq = snapshot.Events.Length > 0 ? snapshot.Events[0].Sequence : 0;
        string filterSig = $"{diagCategory.SelectedItem}|{diagLevel.SelectedItem}|{diagSearch.Text.Trim()}";
        if (topSeq != lastRenderedEventSeq || snapshot.Events.Length != lastRenderedEventCount || filterSig != lastRenderedEventFilter)
        {
            lastRenderedEventSeq = topSeq;
            lastRenderedEventCount = snapshot.Events.Length;
            lastRenderedEventFilter = filterSig;
            long? selectedSeq = diagEvents.SelectedRows.Count == 1 && diagEvents.SelectedRows[0].Tag is NestDiagnosticEvent sel
                ? sel.Sequence : null;
            int prevScroll = diagEvents.FirstDisplayedScrollingRowIndex;
            diagEvents.Rows.Clear();
            foreach (var ev in snapshot.Events)
            {
                int idx = diagEvents.Rows.Add(
                    ev.Utc.ToLocalTime().ToString("HH:mm:ss"),
                    ev.Level,
                    ev.Category,
                    ev.Event,
                    ev.Actor ?? "",
                    ev.Target ?? "",
                    ev.SourceIp ?? "",
                    ev.StatusCode?.ToString() ?? "",
                    ev.Summary);
                diagEvents.Rows[idx].Tag = ev;
                if (selectedSeq.HasValue && ev.Sequence == selectedSeq.Value)
                    diagEvents.Rows[idx].Selected = true;
            }
            if (diagEvents.SelectedRows.Count == 0 && diagEvents.Rows.Count > 0)
                diagEvents.Rows[0].Selected = true;
            if (prevScroll >= 0 && prevScroll < diagEvents.Rows.Count)
            {
                try { diagEvents.FirstDisplayedScrollingRowIndex = prevScroll; } catch { }
            }
            UpdateDiagnosticsDetailBox();
        }

        diagHosts.Rows.Clear();
        var bindingsByHost = snapshot.Bindings
            .GroupBy(b => b.HostId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        foreach (var host in snapshot.Hosts)
        {
            string boundText = bindingsByHost.TryGetValue(host.HostId, out var bList) && bList.Length > 0
                ? string.Join(", ", bList.Select(b => $"{b.Username} (exp {b.ExpiresUtc.ToLocalTime():HH:mm})"))
                : "(none)";
            diagHosts.Rows.Add(
                host.HostName,
                host.Online ? "Online" : "Offline",
                host.WireGuardIpv4 ?? "Inactive",
                host.WireGuardEndpoint ?? "(none)",
                boundText,
                host.SharedResourceCount,
                host.RelaySlots);
        }

        diagResources.Rows.Clear();
        foreach (var r in snapshot.Resources)
        {
            diagResources.Rows.Add(
                r.HostName,
                r.Name,
                r.Kind,
                $"{r.Protocol}:{r.Port}",
                string.Join(", ", r.SharedWith),
                r.Online ? "Online" : "Offline",
                r.AccessUrl ?? "(waiting for WG IP)");
        }

        diagSystemInfo.Rows.Clear();
        if (snapshot.SystemInfo is { } sys)
        {
            void AddSys(string section, string key, string value) => diagSystemInfo.Rows.Add(section, key, value);
            AddSys("Server & Runtime", "Nest Version", h.Version);
            AddSys("Server & Runtime", "Machine Name", sys.MachineName);
            AddSys("Server & Runtime", "Operating System", $"{sys.OsDescription} ({sys.OsArchitecture})");
            AddSys("Server & Runtime", ".NET Runtime", sys.DotNetRuntime);
            AddSys("Server & Runtime", "Hardware / Memory", $"{sys.CpuCores} CPU cores · {sys.TotalRamGb:0.0} GB RAM (Nest working set {h.WorkingSetMb:0.0} MB, GC {h.GcHeapMb:0.0} MB)");
            AddSys("Server & Runtime", "Windows Service", $"{sys.ServiceName} (running as {sys.ProcessAccount})");
            AddSys("Server & Runtime", "Local LAN IPv4s", string.Join("  |  ", sys.LocalIpv4Addresses));
            AddSys("Network & Proxy", "Public Relay Listener", $"{sys.PublicListenEndpoint} (TLS terminated by reverse proxy)");
            AddSys("Network & Proxy", "Loopback Admin API", $"{sys.AdminListenEndpoint} (loopback only, Bearer adminKey — NEVER expose publicly)");
            AddSys("Network & Proxy", "Trusted Reverse Proxy IP", sys.TrustedReverseProxyIp ?? "(none configured — pass --account-proxy <IP> behind Caddy/Nginx)");
            AddSys("Network & Proxy", "Published Relay URL", sys.PublishedRelayUrl ?? "(not configured)");
            AddSys("Network & Proxy", "Published Download URL", sys.PublishedDownloadUrl ?? "(not configured)");
            AddSys("Network & Proxy", "Local-Only Mode", sys.LocalOnly ? "Enabled (rejects forwarded requests)" : "Disabled (public HTTPS proxy allowed)");
            AddSys("Network & Proxy", "Capacity & Budgets", $"MaxConnections={sys.MaxConnections} · Upload={sys.UploadBudgetKbps} Kbps · Download={(sys.DownloadBudgetKbps?.ToString() ?? "auto")} Kbps");
            AddSys("WireGuard Overlay", "Private /16 Pool & Port", $"{sys.WireGuardPool} · UDP {sys.WireGuardPort} (UDP 51820 strictly prohibited)");
            AddSys("Paths & Storage", "Executable Directory", sys.ExecutableDirectory);
            AddSys("Paths & Storage", "State Directory", sys.StateDirectory);
            AddSys("Paths & Storage", "Configuration File", $"{sys.ConfigFilePath} (contains AdminKey & enrollments — Administrators/SYSTEM only)");
            AddSys("Paths & Storage", "Account & WG Store", $"{sys.AccountStorePath} (DPAPI-encrypted)");
            AddSys("Paths & Storage", "Diagnostics Log File", $"{sys.LogFilePath} (rotating JSONL, 5 MB × 5)");
            AddSys("Paths & Storage", "Downloads / Updates / Android", $"{sys.DownloadsDirectory}  |  {sys.UpdatesDirectory}  |  {sys.AndroidDirectory}");
            AddSys("Releases & Signing", "Update Signing Public Key", sys.UpdateSigningPublicKey);
            AddSys("Releases & Signing", "Signed Service Feed", sys.ServiceUpdateSummary);
            AddSys("Releases & Signing", "Signed Viewer Feed", sys.ViewerUpdateSummary);
            AddSys("Releases & Signing", "/download/ Artifacts", sys.DownloadArtifactsSummary);
            if (diagRunbook.Text != sys.DeploymentRunbook)
                diagRunbook.Text = sys.DeploymentRunbook;
        }
        else
        {
            diagRunbook.Text = "System info unavailable.";
        }
    }

    private void UpdateDiagnosticsDetailBox()
    {
        if (diagEvents.SelectedRows.Count != 1 || diagEvents.SelectedRows[0].Tag is not NestDiagnosticEvent ev)
        {
            if (lastDetailSeq != 0)
            {
                lastDetailSeq = 0;
                diagDetail.Text = "Select an event above to inspect full details. All secrets, passwords, keys, and tokens are automatically redacted.";
            }
            return;
        }
        if (ev.Sequence == lastDetailSeq) return;
        lastDetailSeq = ev.Sequence;
        var lines = new List<string>
        {
            $"#{ev.Sequence}  [{ev.Utc:yyyy-MM-dd HH:mm:ss.fff} UTC]  [{ev.Level}]  [{ev.Category}]  {ev.Event}",
            $"Summary : {ev.Summary}"
        };
        if (!string.IsNullOrWhiteSpace(ev.Actor) || !string.IsNullOrWhiteSpace(ev.Target) || !string.IsNullOrWhiteSpace(ev.SourceIp) || ev.StatusCode.HasValue)
            lines.Add($"Context : actor={ev.Actor ?? "-"} | target={ev.Target ?? "-"} | sourceIp={ev.SourceIp ?? "-"} | http={ev.StatusCode?.ToString() ?? "-"}");
        if (!string.IsNullOrWhiteSpace(ev.Detail))
            lines.Add($"Detail  : {ev.Detail}");
        diagDetail.Text = string.Join(Environment.NewLine, lines);
    }

    internal static void RenderDiagnosticsPreview()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        string dir = Path.Combine(Path.GetTempPath(), "bird-diag-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string config = Path.Combine(dir, "fixture-config.json");
            new EndpointConfig(EndpointConfig.NewKey(), [], [], []).Save(config);
            using var window = new MonitorWindow(config, 1, preview: true)
            {
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new(-20000, -20000)
            };
            var now = DateTimeOffset.UtcNow;
            var sysPreview = NestDiagnostics.BuildSystemInfo(
                "192.0.2.10", 47991, 47992, System.Net.IPAddress.Parse("192.0.2.1"),
                new EndpointConfig(EndpointConfig.NewKey(), [], [], []), dir, Path.Combine(dir, "Logs", "nest-diagnostics.jsonl"),
                "wss://nest.example.invalid/relay", "10.214.0.0/16", 443, "PUBLIC-ECDSA-P256-KEY", new NestUpdatePublishStatus("PUBLIC-ECDSA-P256-KEY", null, null));
            var snap = new NestDiagnosticsSnapshot(
                new NestDiagnosticsHealth("1.0.83.6", now.AddMinutes(-12), 720, 48.2, 12.1, 24, dir, Path.Combine(dir, "Logs", "nest-diagnostics.jsonl"), 4096,
                    256, 8, 5, 3, 4, 1, 2, 2, 2, 0, 1, 1, 2, 1, 0, "10.214.0.0/16", 443),
                [new NestDiagnosticHostRow("h1", "SampleHost", true, false, false, "10.214.0.2", "192.0.2.10:443", ["alice"], 1, 2)],
                [new NestDiagnosticBindingRow("h1", "SampleHost", "10.214.0.2", "alice", now.AddMinutes(14))],
                [new NestDiagnosticResourceRow(Guid.NewGuid(), "h1", "SampleHost", "HomeRouter", "web", "http", 52101, ["alice"], true, "10.214.0.2", "http://10.214.0.2:52101/", "alice")],
                [
                    new NestDiagnosticEvent(2, now, NestDiagnostics.LevelWarn, NestDiagnostics.CatWireGuard, "wg.rejected", "Sample warning", "192.0.2.7", "alice", "SampleHost", 403, "Peer sync pending"),
                    new NestDiagnosticEvent(1, now.AddSeconds(-5), NestDiagnostics.LevelInfo, NestDiagnostics.CatSystem, "system.started", "Nest started")
                ],
                sysPreview);
            window.ApplyDiagnosticsSnapshot(snap);
            if (window.diagEvents.Rows.Count != 2 || window.diagHosts.Rows.Count != 1 || window.diagResources.Rows.Count != 1 ||
                window.diagSystemInfo.Rows.Count < 15 || !window.diagRunbook.Text.Contains("BetterRemoteDesktopEndpoint", StringComparison.Ordinal))
                throw new InvalidOperationException("Diagnostics Monitor UI did not bind events, hosts, resources, system info, and runbook.");
            Console.WriteLine("PASS Diagnostics Monitor UI renders live events, WireGuard mesh, shared resources, and System & Deployment Info");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
