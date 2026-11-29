using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private readonly ToolTip emergencyToolTip = new();

    private Button CreateEmergencyKillButton(bool preview)
    {
        var button = new Button
        {
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            MinimumSize = new Size(0, 38),
            Padding = new Padding(11, 0, 11, 0),
            Margin = new Padding(0, 0, 2, 0),
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
            AccessibleName = "Emergency Kill Switch for WireGuardNT, QUIC Relay, and Agentic features"
        };
        button.Click += async (_, _) =>
        {
            if (preview) return;
            await ShowEmergencyKillSwitchDialog();
        };
        StyleEmergencyButton(button, agenticEnabled, wireGuardEnabled, quicRelayEnabled);
        return button;
    }

    private void ApplyEmergencyState(bool agenticOn, bool wireGuardOn, bool quicRelayOn = true, bool? mediaHubOn = null)
    {
        wireGuardEnabled = wireGuardOn;
        quicRelayEnabled = quicRelayOn;
        if (mediaHubOn is { } mh) mediaHubEnabled = mh;
        ApplyAgenticVisibility(agenticOn);
        DisplayAgenticStatus(agenticOn);
        DisplayMediaHubStatus(mediaHubEnabled);
        UpdateEmergencyKillButton();
    }

    private void UpdateEmergencyKillButton()
    {
        if (emergencyKillButton is not { IsDisposed: false } button) return;
        StyleEmergencyButton(button, agenticEnabled, wireGuardEnabled, quicRelayEnabled);
    }

    private void StyleEmergencyButton(Button button, bool agenticOn, bool wireGuardOn, bool quicOn)
    {
        int killedCount = (!wireGuardOn ? 1 : 0) + (!agenticOn ? 1 : 0) + (!quicOn ? 1 : 0);
        if (killedCount >= 2)
        {
            button.Text = "⛔ KILL SWITCH ON";
            button.BackColor = Color.FromArgb(220, 38, 38);
            button.ForeColor = Color.White;
            button.FlatAppearance.BorderSize = 2;
            button.FlatAppearance.BorderColor = Color.FromArgb(254, 240, 138);
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(239, 68, 68);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(185, 28, 28);
            emergencyToolTip.SetToolTip(button,
                $"EMERGENCY KILL SWITCH ACTIVE (WireGuard={(wireGuardOn ? "ON" : "KILLED")}, QUIC={(quicOn ? "ON" : "KILLED")}, Agentic={(agenticOn ? "ON" : "KILLED")}). Click to inspect or restore.");
        }
        else if (!wireGuardOn)
        {
            button.Text = "⛔ WG KILLED";
            button.BackColor = Color.FromArgb(220, 38, 38);
            button.ForeColor = Color.White;
            button.FlatAppearance.BorderSize = 2;
            button.FlatAppearance.BorderColor = Color.FromArgb(254, 240, 138);
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(239, 68, 68);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(185, 28, 28);
            emergencyToolTip.SetToolTip(button, "WireGuardNT is disabled by the Emergency Kill Switch. Click to manage or restore.");
        }
        else if (!quicOn)
        {
            button.Text = "⛔ QUIC KILLED";
            button.BackColor = Color.FromArgb(220, 38, 38);
            button.ForeColor = Color.White;
            button.FlatAppearance.BorderSize = 2;
            button.FlatAppearance.BorderColor = Color.FromArgb(254, 240, 138);
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(239, 68, 68);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(185, 28, 28);
            emergencyToolTip.SetToolTip(button, "QUIC Relay (MsQuic) is disabled by the Emergency Kill Switch; WebSocket TCP 443 remains online.");
        }
        else if (!agenticOn)
        {
            button.Text = "⚠ Kill Switch (AI Off)";
            button.BackColor = Color.FromArgb(185, 28, 28);
            button.ForeColor = Color.White;
            button.FlatAppearance.BorderSize = 2;
            button.FlatAppearance.BorderColor = Color.FromArgb(252, 165, 165);
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(220, 38, 38);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(153, 27, 27);
            emergencyToolTip.SetToolTip(button, "Agentic features are disabled; WireGuardNT and QUIC Relay are active. Click for Emergency Kill Switch controls.");
        }
        else
        {
            button.Text = "⚠ Kill Switch";
            button.BackColor = Color.FromArgb(185, 28, 28);
            button.ForeColor = Color.White;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = Color.FromArgb(248, 113, 113);
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(220, 38, 38);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(153, 27, 27);
            emergencyToolTip.SetToolTip(button, "Emergency Kill Switch: immediately shut down WireGuardNT, QUIC Relay, and Agentic features fleet-wide.");
        }
    }

    private async Task ShowEmergencyKillSwitchDialog()
    {
        if (busy) return;
        try
        {
            var status = await DeploymentRequest(new("status"));
            if (IsDisposed) return;
            ApplyEmergencyState(status.AgenticEnabled, status.WireGuardEnabled, status.QuicRelayEnabled, status.MediaHubEnabled);
        }
        catch { /* Proceed with last known state if transient status poll failed */ }

        using var dialog = new Form
        {
            Text = "Emergency Kill Switch — BiRD Nest",
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ClientSize = new Size(570, 520),
            BackColor = AppAppearance.Background,
            ForeColor = Ink,
            Font = new Font("Segoe UI", 10),
            Icon = windowIcon
        };

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(18),
            ColumnCount = 1,
            RowCount = 5
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        dialog.Controls.Add(root);

        bool anyKilled = !wireGuardEnabled || !agenticEnabled || !quicRelayEnabled;
        var banner = new Panel
        {
            Dock = DockStyle.Top,
            BackColor = Color.FromArgb(185, 28, 28),
            Padding = new Padding(14, 10, 14, 10),
            AutoSize = true
        };
        banner.Controls.Add(new Label
        {
            Text = anyKilled
                ? "⛔ EMERGENCY KILL SWITCH CONTROLS — LOCKDOWN ACTIVE"
                : "⚠ EMERGENCY KILL SWITCH — IMMEDIATE FLEET SHUTDOWN",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 11, FontStyle.Bold),
            AutoSize = true,
            Dock = DockStyle.Fill
        });
        root.Controls.Add(banner, 0, 0);

        root.Controls.Add(new Label
        {
            Text = "Immediately disconnects active sessions and blocks new connections for the selected subsystems. Human remote desktop viewing over Caddy TCP 443 (Bird's Eye, Windows Viewer, Perch TV, Android Phone) remains online.",
            AutoSize = true,
            MaximumSize = new Size(530, 0),
            ForeColor = Muted,
            Margin = new Padding(0, 10, 0, 8)
        }, 0, 1);

        var checksPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Surface,
            Padding = new Padding(14, 10, 14, 10),
            ColumnCount = 1,
            RowCount = 8
        };
        var killWireGuardCheck = new CheckBox
        {
            Text = wireGuardEnabled
                ? "Kill WireGuardNT (wireguard.dll) — Currently ACTIVE"
                : "WireGuardNT (wireguard.dll) — CURRENTLY KILLED",
            Checked = true,
            AutoSize = true,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            ForeColor = wireGuardEnabled ? Ink : Color.FromArgb(220, 38, 38)
        };
        var killWireGuardDetail = new Label
        {
            Text = "Drops all WireGuard relay sessions, blocks leases/packets, and commands enrolled hosts to tear down local WireGuardNT adapters immediately.",
            AutoSize = true,
            MaximumSize = new Size(495, 0),
            ForeColor = Muted,
            Margin = new Padding(22, 0, 0, 8)
        };
        var killQuicCheck = new CheckBox
        {
            Text = quicRelayEnabled
                ? "Kill QUIC Relay (MsQuic UDP) — Currently ACTIVE"
                : "QUIC Relay (MsQuic UDP) — CURRENTLY KILLED",
            Checked = !quicRelayEnabled,
            AutoSize = true,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            ForeColor = quicRelayEnabled ? Ink : Color.FromArgb(220, 38, 38)
        };
        var killQuicDetail = new Label
        {
            Text = "Stops the Nest QUIC UDP listener and drops all QUIC connections immediately; hosts and viewers fall back seamlessly to Caddy TCP 443 WebSockets.",
            AutoSize = true,
            MaximumSize = new Size(495, 0),
            ForeColor = Muted,
            Margin = new Padding(22, 0, 0, 8)
        };
        var killAgenticCheck = new CheckBox
        {
            Text = agenticEnabled
                ? "Kill Agentic Features (MCP, BirdBox, CLI/Codex) — Currently ACTIVE"
                : "Agentic Features (MCP, BirdBox, CLI/Codex) — CURRENTLY KILLED",
            Checked = true,
            AutoSize = true,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            ForeColor = agenticEnabled ? Ink : Color.FromArgb(220, 38, 38)
        };
        var killAgenticDetail = new Label
        {
            Text = "Disables Agentic APIs, reservations, BirdBox collaboration, and Agentic logins, and forcefully disconnects every active Agentic/Codex relay session.",
            AutoSize = true,
            MaximumSize = new Size(495, 0),
            ForeColor = Muted,
            Margin = new Padding(22, 0, 0, 8)
        };
        var killMediaHubCheck = new CheckBox
        {
            Text = mediaHubEnabled
                ? "Kill Nest GPU Media Hub — Currently ACTIVE"
                : "Nest GPU Media Hub — Currently OFF (Opt-In)",
            Checked = !mediaHubEnabled,
            AutoSize = true,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            ForeColor = mediaHubEnabled ? Ink : Muted
        };
        var killMediaHubDetail = new Label
        {
            Text = "Stops all GPU passthrough/transcode streams immediately and returns opted-in viewers to direct zero-knowledge E2E encryption.",
            AutoSize = true,
            MaximumSize = new Size(495, 0),
            ForeColor = Muted,
            Margin = new Padding(22, 0, 0, 4)
        };
        checksPanel.Controls.Add(killWireGuardCheck, 0, 0);
        checksPanel.Controls.Add(killWireGuardDetail, 0, 1);
        checksPanel.Controls.Add(killQuicCheck, 0, 2);
        checksPanel.Controls.Add(killQuicDetail, 0, 3);
        checksPanel.Controls.Add(killAgenticCheck, 0, 4);
        checksPanel.Controls.Add(killAgenticDetail, 0, 5);
        checksPanel.Controls.Add(killMediaHubCheck, 0, 6);
        checksPanel.Controls.Add(killMediaHubDetail, 0, 7);
        root.Controls.Add(checksPanel, 0, 2);

        bool? chosenWireGuard = null;
        bool? chosenAgentic = null;
        bool? chosenQuic = null;
        bool? chosenMediaHub = null;

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Margin = new Padding(0, 12, 0, 0)
        };

        var cancelBtn = new Button { Text = "Cancel", AutoSize = true, MinimumSize = new Size(88, 36) };
        AppAppearance.StyleButton(cancelBtn, primary: false);
        cancelBtn.Click += (_, _) => dialog.DialogResult = DialogResult.Cancel;

        var engageBtn = new Button
        {
            Text = "⛔ ENGAGE KILL SWITCH",
            AutoSize = true,
            MinimumSize = new Size(190, 36),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(185, 28, 28),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            Padding = new Padding(12, 0, 12, 0),
            UseVisualStyleBackColor = false
        };
        engageBtn.FlatAppearance.BorderSize = 1;
        engageBtn.FlatAppearance.BorderColor = Color.FromArgb(248, 113, 113);
        engageBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(220, 38, 38);
        engageBtn.Click += (_, _) =>
        {
            chosenWireGuard = !killWireGuardCheck.Checked;
            chosenQuic = !killQuicCheck.Checked;
            chosenAgentic = !killAgenticCheck.Checked;
            chosenMediaHub = !killMediaHubCheck.Checked;
            dialog.DialogResult = DialogResult.OK;
        };

        actions.Controls.Add(cancelBtn);
        actions.Controls.Add(engageBtn);

        if (anyKilled)
        {
            var restoreBtn = new Button
            {
                Text = "Restore All Normal Operations",
                AutoSize = true,
                MinimumSize = new Size(190, 36),
                Padding = new Padding(10, 0, 10, 0)
            };
            AppAppearance.StyleButton(restoreBtn, primary: true);
            restoreBtn.Click += (_, _) =>
            {
                chosenWireGuard = true;
                chosenQuic = true;
                chosenAgentic = true;
                chosenMediaHub = mediaHubEnabled;
                dialog.DialogResult = DialogResult.OK;
            };
            actions.Controls.Add(restoreBtn);
        }

        root.Controls.Add(actions, 0, 4);

        if (dialog.ShowDialog(this) != DialogResult.OK || chosenWireGuard is null || chosenAgentic is null || chosenQuic is null || chosenMediaHub is null)
            return;

        await RunRequest(async () =>
        {
            bool wasMediaHubEnabled = mediaHubEnabled;
            var reply = await DeploymentRequest(new(
                "emergency-kill",
                AgenticEnabled: chosenAgentic.Value,
                WireGuardEnabled: chosenWireGuard.Value,
                QuicRelayEnabled: chosenQuic.Value,
                MediaHubEnabled: chosenMediaHub.Value));
            if (IsDisposed) return;
            ApplyEmergencyState(reply.AgenticEnabled, reply.WireGuardEnabled, reply.QuicRelayEnabled, reply.MediaHubEnabled);
            var killed = new List<string>();
            if (!reply.WireGuardEnabled) killed.Add("WireGuardNT");
            if (!reply.QuicRelayEnabled) killed.Add("QUIC Relay");
            if (!reply.AgenticEnabled) killed.Add("Agentic");
            if (!reply.MediaHubEnabled && wasMediaHubEnabled) killed.Add("GPU Media Hub");
            feedback.Text = killed.Count > 0
                ? $"⛔ EMERGENCY KILL SWITCH ENGAGED: {string.Join(", ", killed)} shut down."
                : "Normal operations restored (WireGuardNT, QUIC Relay, and Agentic enabled).";
            await RefreshDashboard();
        });
    }
}
