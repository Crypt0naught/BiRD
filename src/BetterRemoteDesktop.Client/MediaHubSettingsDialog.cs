using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Client;

internal sealed class MediaHubSettingsDialog : Form
{
    private readonly Label nestStatusLabel;

    internal MediaHubSettingsDialog(string? relayUrl, Font? parentFont = null)
    {
        Text = "Nest GPU Media Hub";
        Icon = AppBrand.WindowIcon;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        if (parentFont is not null) Font = parentFont;
        ClientSize = new Size(560, 310);
        BackColor = AppAppearance.Surface;
        ForeColor = AppAppearance.Text;

        var current = ViewerMediaHubSettings.Load();

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(16, 14, 16, 8) };
        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 4
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var heading = new Label
        {
            Text = "GPU Passthrough and Multi-Viewer Acceleration (Opt-In)",
            UseMnemonic = false,
            Font = new Font(Font, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 10)
        };
        content.Controls.Add(heading, 0, 0);

        var optInCheck = new CheckBox
        {
            Text = "Use Nest GPU Media Hub (Passthrough and Transcode)",
            UseMnemonic = false,
            Checked = current.Enabled,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 10)
        };
        content.Controls.Add(optInCheck, 0, 1);

        var disclosureLabel = new Label
        {
            Text = MediaHubProtocol.PrivacyDisclosure,
            UseMnemonic = false,
            AutoSize = true,
            ForeColor = AppAppearance.Muted,
            Margin = new Padding(0, 0, 0, 12)
        };
        content.Controls.Add(disclosureLabel, 0, 2);

        nestStatusLabel = new Label
        {
            Text = "Nest status: Checking GPU Media Hub availability…",
            UseMnemonic = false,
            AutoSize = true,
            ForeColor = AppAppearance.Muted,
            Margin = new Padding(0, 0, 0, 4)
        };
        content.Controls.Add(nestStatusLabel, 0, 3);

        scroll.Controls.Add(content);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(12)
        };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var save = new Button { Text = "Save", AutoSize = true };
        AppAppearance.StyleButton(cancel, primary: false);
        AppAppearance.StyleButton(save, primary: true);
        save.Click += (_, _) =>
        {
            ViewerMediaHubSettings.Save(new ViewerMediaHubSettings(optInCheck.Checked));
            DialogResult = DialogResult.OK;
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(save);

        AcceptButton = save;
        CancelButton = cancel;
        Controls.Add(scroll);
        Controls.Add(buttons);

        void UpdateWrapWidths()
        {
            int max = Math.Max(220, scroll.ClientSize.Width - scroll.Padding.Horizontal - 8);
            heading.MaximumSize = new Size(max, 0);
            disclosureLabel.MaximumSize = new Size(max, 0);
            nestStatusLabel.MaximumSize = new Size(max, 0);
        }

        scroll.SizeChanged += (_, _) => UpdateWrapWidths();
        Shown += async (_, _) =>
        {
            UpdateWrapWidths();
            await ProbeNestAsync(relayUrl);
        };
    }

    private async Task ProbeNestAsync(string? relayUrl)
    {
        if (string.IsNullOrWhiteSpace(relayUrl))
        {
            nestStatusLabel.Text = "Nest status: Sign in to a Nest server to check GPU Media Hub availability.";
            return;
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var info = await MediaHubProtocol.FetchInfoAsync(relayUrl, cts.Token, bypassCache: true);
            if (IsDisposed) return;
            if (info is { Enabled: true })
            {
                nestStatusLabel.Text = info.HardwareTranscode
                    ? $"Nest status: Available ({info.GpuName ?? "Hardware GPU"}) — applies to newly opened sessions."
                    : "Nest status: Available (Passthrough + Software Transcode) — applies to newly opened sessions.";
                nestStatusLabel.ForeColor = AppAppearance.Online;
            }
            else if (info is not null)
            {
                nestStatusLabel.Text = "Nest status: Currently disabled by Nest administration (sessions will use E2E automatically).";
                nestStatusLabel.ForeColor = AppAppearance.Muted;
            }
            else
            {
                nestStatusLabel.Text = "Nest status: Could not reach Nest GPU Media Hub info right now.";
                nestStatusLabel.ForeColor = AppAppearance.Muted;
            }
        }
        catch
        {
            if (!IsDisposed)
            {
                nestStatusLabel.Text = "Nest status: Could not check availability right now.";
                nestStatusLabel.ForeColor = AppAppearance.Muted;
            }
        }
    }
}
