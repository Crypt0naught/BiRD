using System.Net.Http.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private readonly TextBox wireGuardPool = new() { Width = 200 };
    private readonly NumericUpDown wireGuardPort = new() { Minimum = 1, Maximum = 65535, Value = WireGuardConfig.SuggestedDefaultPort, Width = 120 };
    private readonly DataGridView wireGuardLeases = Grid();
    private readonly Label wireGuardSummary = new() { AutoSize = true, ForeColor = Muted,
        Text = "Private WireGuard overlay network (default UDP 443; UDP 51820 is prohibited)." };
    private bool wireGuardEdited, loadingWireGuard;

    private Panel WireGuardPage()
    {
        AddColumns(wireGuardLeases,
            ("Owner", 24), ("Assigned IPv4", 14), ("Status", 12), ("Endpoint", 18), ("Public key", 18), ("Updated UTC", 14));

        var settings = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Padding = new Padding(8, 6, 8, 10) };
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        settings.Controls.Add(new Label { AutoSize = true, Text = "Private /16 pool", Padding = new Padding(0, 5, 8, 0) }, 0, 0);
        settings.Controls.Add(wireGuardPool, 1, 0);
        settings.Controls.Add(new Label { AutoSize = true, Text = "Default UDP port", Padding = new Padding(16, 5, 8, 0) }, 2, 0);
        settings.Controls.Add(wireGuardPort, 3, 0);

        wireGuardPool.TextChanged += (_, _) => { if (!loadingWireGuard) wireGuardEdited = true; };
        wireGuardPort.ValueChanged += (_, _) => { if (!loadingWireGuard) wireGuardEdited = true; };

        var tools = Toolbar();
        tools.Controls.AddRange([
            Action("Save network", () => RunRequest(SaveWireGuardNetwork), primary: true),
            Action("Revoke lease", () => RunRequest(RevokeSelectedWireGuardLease)),
            Action("Release tombstone", () => RunRequest(ReleaseSelectedWireGuardTombstone)),
            Action("Refresh", () => RunRequest(async () => { wireGuardEdited = false; await ReadWireGuard(); }))
        ]);

        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.Controls.Add(settings, 0, 0);
        content.Controls.Add(wireGuardLeases, 0, 1);

        return Page("WireGuard", "WireGuard network", wireGuardSummary, tools, content);
    }

    private async Task<NestWireGuardReply> WireGuardAdminRequest(NestWireGuardCommand command)
    {
        using var response = await client.PostAsJsonAsync("/admin/wireguard", command, Wire.Json);
        var reply = await response.Content.ReadFromJsonAsync<NestReply>(Wire.Json);
        if (!response.IsSuccessStatusCode)
            throw new NestAdminRequestException(reply?.Error ?? $"WireGuard request failed ({(int)response.StatusCode}).");
        return reply?.WireGuard ?? throw new NestAdminRequestException("Nest did not return WireGuard state.");
    }

    private async Task ReadWireGuard()
    {
        var reply = await WireGuardAdminRequest(new NestWireGuardCommand("list"));
        if (IsDisposed) return;
        ApplyWireGuardState(reply);
    }

    private void ApplyWireGuardState(NestWireGuardReply reply)
    {
        var leases = reply.Leases ?? [];
        int activeCount = leases.Count(l => !l.Tombstoned);
        int tombstoneCount = leases.Count(l => l.Tombstoned);
        bool wgOn = reply.Enabled ?? wireGuardEnabled;
        if (wgOn != wireGuardEnabled)
        {
            wireGuardEnabled = wgOn;
            UpdateEmergencyKillButton();
        }
        wireGuardSummary.Text = wgOn
            ? $"Pool {reply.PrivatePool} · Default UDP {reply.DefaultUdpPort} · {activeCount} active · {tombstoneCount} tombstoned (UDP 51820 prohibited)."
            : $"⛔ EMERGENCY KILL SWITCH ACTIVE · WireGuardNT disabled globally ({activeCount} stored lease(s), {tombstoneCount} tombstoned).";
        wireGuardSummary.ForeColor = wgOn ? Muted : Color.FromArgb(220, 38, 38);

        if (!wireGuardEdited)
        {
            loadingWireGuard = true;
            try
            {
                wireGuardPool.Text = reply.PrivatePool;
                wireGuardPort.Value = Math.Clamp(reply.DefaultUdpPort, (int)wireGuardPort.Minimum, (int)wireGuardPort.Maximum);
            }
            finally { loadingWireGuard = false; }
        }

        string? selectedKey = wireGuardLeases.SelectedRows.Count > 0 && wireGuardLeases.SelectedRows[0].Tag is WireGuardLeaseRecord sel
            ? sel.Ipv4 : null;
        wireGuardLeases.Rows.Clear();
        foreach (var lease in leases)
        {
            string endpoint = string.IsNullOrWhiteSpace(lease.EndpointHost)
                ? "(roaming)"
                : $"{lease.EndpointHost}:{lease.EndpointPort}";
            string shortKey = lease.PublicKey.Length > 16 ? lease.PublicKey[..16] + "…" : lease.PublicKey;
            int idx = wireGuardLeases.Rows.Add(
                lease.OwnerId,
                lease.Ipv4,
                lease.Tombstoned ? "Tombstoned" : "Active",
                endpoint,
                shortKey,
                lease.UpdatedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss"));
            wireGuardLeases.Rows[idx].Tag = lease;
            if (selectedKey is not null && string.Equals(lease.Ipv4, selectedKey, StringComparison.Ordinal))
                wireGuardLeases.Rows[idx].Selected = true;
        }
    }

    internal static (string Pool, ushort Port) ValidateWireGuardInputs(string poolText, decimal portValue)
    {
        string pool = poolText.Trim();
        _ = WireGuardConfig.ParseRfc1918Pool16(pool);
        ushort port = WireGuardConfig.ValidatePort((int)portValue, nameof(portValue));
        return (pool, port);
    }

    private async Task SaveWireGuardNetwork()
    {
        (string pool, ushort port) = ValidateWireGuardInputs(wireGuardPool.Text, wireGuardPort.Value);
        var reply = await WireGuardAdminRequest(new NestWireGuardCommand("pool-set", PrivatePool: pool, DefaultUdpPort: port));
        wireGuardEdited = false;
        ApplyWireGuardState(reply);
        feedback.Text = $"WireGuard network updated ({reply.PrivatePool}, UDP {reply.DefaultUdpPort}).";
    }

    private async Task RevokeSelectedWireGuardLease()
    {
        if (wireGuardLeases.SelectedRows.Count == 0 || wireGuardLeases.SelectedRows[0].Tag is not WireGuardLeaseRecord lease || lease.Tombstoned)
            throw new NestAdminRequestException("Select an active WireGuard lease to revoke.");
        var reply = await WireGuardAdminRequest(new NestWireGuardCommand("revoke", TargetOwnerId: lease.OwnerId));
        ApplyWireGuardState(reply);
        feedback.Text = $"Revoked WireGuard lease for {lease.OwnerId} ({lease.Ipv4} tombstoned).";
    }

    private async Task ReleaseSelectedWireGuardTombstone()
    {
        if (wireGuardLeases.SelectedRows.Count == 0 || wireGuardLeases.SelectedRows[0].Tag is not WireGuardLeaseRecord lease || !lease.Tombstoned)
            throw new NestAdminRequestException("Select a tombstoned WireGuard IPv4 address to release.");
        var reply = await WireGuardAdminRequest(new NestWireGuardCommand("tombstone-release", ReleaseIpv4: lease.Ipv4));
        ApplyWireGuardState(reply);
        feedback.Text = $"Released tombstoned WireGuard IPv4 {lease.Ipv4}.";
    }

    internal static void RenderWireGuardPreview()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        string dir = Path.Combine(Path.GetTempPath(), "bird-wg-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string config = Path.Combine(dir, "fixture-config.json");
            new EndpointConfig(EndpointConfig.NewKey(), [], [], []).Save(config);
            using var window = new MonitorWindow(config, 1, preview: true)
                { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000) };
            var now = DateTimeOffset.UtcNow;
            var reply = new NestWireGuardReply("10.214.0.0/16", 443, Leases:
            [
                new WireGuardLeaseRecord("host:h1", "10.214.0.2", "mKbLXJSOvF1p5V29yPb49Po16d0PamRjFQ/XdbFjO2Q=", "192.0.2.12", 443, now),
                new WireGuardLeaseRecord("user:bob:laptop", "10.214.0.3", "jXh1YelQnjfuLCQ+pRvDvoqlTmzvF+KUIe/jvyBtOnI=", null, 0, now, Tombstoned: true)
            ]);
            window.ApplyWireGuardState(reply);
            if (window.wireGuardPool.Text != "10.214.0.0/16" || window.wireGuardPort.Value != 443 || window.wireGuardLeases.Rows.Count != 2)
                throw new InvalidOperationException("WireGuard page did not bind pool, port, and leases.");
            try
            {
                _ = ValidateWireGuardInputs("10.214.0.0/16", 51820);
                throw new InvalidOperationException("WireGuard UI accepted prohibited port 51820.");
            }
            catch (ArgumentException) { }
            Console.WriteLine("PASS WireGuard Monitor UI renders pool/UDP 443/leases and rejects UDP 51820");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
