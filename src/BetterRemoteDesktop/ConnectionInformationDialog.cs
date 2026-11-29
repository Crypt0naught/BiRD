using System.Diagnostics;

namespace BetterRemoteDesktop;

internal sealed class ConnectionInformationDialog : Form
{
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 500 };
    private readonly TableLayoutPanel details = new() { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(16) };
    private readonly Dictionary<string, Label> values = [];
    private readonly CancellationTokenSource lifetime = new();
    private bool checkingClocks;
    internal sealed record ClockReadings(PublicTimeResult Viewer, PublicTimeResult? Host, string? HostProblem = null)
    {
        internal string Difference => Viewer.OffsetMs is { } viewer && Host?.OffsetMs is { } host &&
            double.IsFinite(viewer) && double.IsFinite(host)
            ? $"{viewer - host:+0.0;-0.0;0.0} ms estimated (positive means Host ahead)" : "Unavailable";
    }
    internal ConnectionInformationDialog(string computer, Func<(string Name, string Value)[]> read,
        Func<bool> connected, Func<CancellationToken, Task<ClockReadings>> checkClocks)
    {
        Text = $"Connection information · {computer}";
        Icon = AppBrand.WindowIcon;
        Font = new Font("Segoe UI", 10);
        BackColor = AppAppearance.Background;
        ForeColor = AppAppearance.Text;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        ClientSize = new Size(620, 620);
        MinimumSize = new Size(420, 300);
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36));
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 64));
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(details);
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK };
        var clocks = new Button { Text = "Check clocks", AutoSize = true, Enabled = connected() };
        AppAppearance.StyleButton(close);
        AppAppearance.StyleButton(clocks);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(12) };
        footer.Controls.Add(close);
        footer.Controls.Add(clocks);
        Controls.Add(scroll); Controls.Add(footer);
        AcceptButton = CancelButton = close;
        foreach (var row in read().Concat(new (string Name, string Value)[] {
            ("Viewer public clock", "Select Check clocks"), ("Host public clock", "Select Check clocks"),
            ("Host − viewer clock", "Select Check clocks") }))
        {
            int index = details.RowCount++;
            details.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            details.Controls.Add(Cell(row.Name, AppAppearance.Muted), 0, index);
            var value = Cell(row.Value, AppAppearance.Text);
            values.Add(row.Name, value);
            details.Controls.Add(value, 1, index);
        }
        details.SizeChanged += (_, _) => Wrap();
        clocks.Click += async (_, _) =>
        {
            checkingClocks = true;
            clocks.Enabled = false;
            foreach (string key in new[] { "Viewer public clock", "Host public clock", "Host − viewer clock" }) values[key].Text = "Checking…";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                var result = await checkClocks(deadline.Token);
                if (lifetime.IsCancellationRequested) return;
                values["Viewer public clock"].Text = result.Viewer.ToString();
                values["Host public clock"].Text = result.Host?.ToString() ?? result.HostProblem ?? "Not supported by this Host";
                values["Host − viewer clock"].Text = result.Difference;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or
                System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException or System.Text.Json.JsonException)
            {
                if (lifetime.IsCancellationRequested) return;
                values["Viewer public clock"].Text = "Clock check unavailable";
                values["Host public clock"].Text = "Clock check unavailable";
                values["Host − viewer clock"].Text = ex is OperationCanceledException ? "Check timed out. Try again." : "Check failed. Try again.";
            }
            finally
            {
                checkingClocks = false;
                if (!lifetime.IsCancellationRequested) clocks.Enabled = connected();
            }
        };
        FormClosed += (_, _) => lifetime.Cancel();
        Shown += (_, _) => { Height = Math.Min(Height, Screen.FromControl(this).WorkingArea.Height); Wrap(); refresh.Start(); };
        refresh.Tick += (_, _) =>
        {
            clocks.Enabled = !checkingClocks && connected();
            details.SuspendLayout();
            try
            {
                foreach (var row in read())
                    if (values.TryGetValue(row.Name, out var value) && value.Text != row.Value) value.Text = row.Value;
            }
            finally { details.ResumeLayout(true); }
        };
        Wrap();
    }

    private static Label Cell(string text, Color color) => new()
    {
        Text = text, ForeColor = color, AutoSize = true, UseMnemonic = false,
        Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, 5, 10, 5)
    };

    private void Wrap()
    {
        int width = Math.Max(1, details.ClientSize.Width - details.Padding.Horizontal);
        foreach (Label label in details.Controls)
        {
            int column = details.GetColumn(label);
            var maximum = new Size(Math.Max(1, (int)(width * (column == 0 ? .36 : .64)) - label.Margin.Horizontal), 0);
            if (label.MaximumSize != maximum) label.MaximumSize = maximum;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed) { lifetime.Cancel(); refresh.Dispose(); lifetime.Dispose(); }
        base.Dispose(disposing);
    }
}

public sealed partial class Viewer
{
    private sealed record VideoStatistics(VideoFormat Format, VideoBackend Decoder, double? Fps, double Kbps, int Bitrate, long At);
    private VideoStatistics? videoStatistics;

    private async Task<ConnectionInformationDialog.ClockReadings> CheckConnectionClocks(CancellationToken ct)
    {
        if (!HostConnectionReady) throw new InvalidOperationException("Connect to a Host before checking clocks.");
        var endpoint = HostAboutConnection;
        var viewer = await PublicTimeCheck.Run(ct);
        try
        {
            await using var remote = await Remote.Open(endpoint, ct);
            return new(viewer, await remote.CheckPublicTime(ct));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException or
            System.Security.Authentication.AuthenticationException or System.Text.Json.JsonException)
        { return new(viewer, null, "Host clock unavailable"); }
    }

    private (string Name, string Value)[] ReadConnectionInformation()
    {
        var sample = videoStatistics;
        var format = sample?.Format;
        string relay = Uri.TryCreate(RelayUrl, UriKind.Absolute, out var url)
            ? url.GetComponents(UriComponents.SchemeAndServer, UriFormat.SafeUnescaped) : "—";
        return [
            ("Computer", name),
            ("Connection", inputs is null ? "Connecting or reconnecting" : "Connected"),
            ("Route", RouteDescription),
            ("Direct handover", activeMigration?.DescribeStatus(RelayUrl is not null) ?? (RelayUrl is null ? "Connected directly" : "—")),
            ("Host address", $"{connection.Host}:{connection.Port}"),
            ("Cloud relay", relay),
            ("Latency", PingMilliseconds is { } ping ? $"{ping:F0} ms round trip" : "Measuring…"),
            ("Connected viewers", Presence?.Count.ToString() ?? "Unavailable"),
            ("Control", PresenceDescription),
            ("Video mode", format is null ? "Waiting for video" : format.Focused ? "Focused window · readability priority" : "Desktop"),
            ("Capture resolution", format is null ? "—" : $"{format.SourceWidth} × {format.SourceHeight}"),
            ("Video resolution", format is null ? "—" : $"{format.Width} × {format.Height}"),
            ("Displayed frame rate", sample?.Fps is { } fps ? $"{fps:F1} FPS (idle pictures send fewer frames)" : "Measuring…"),
            ("Received video", sample is null ? "—" : $"{sample.Kbps:F0} kb/s"),
            ("Encoder target", sample is null ? "—" : $"{sample.Bitrate / 1000:N0} kb/s"),
            ("Video codec", format?.CodecLabel ?? "—"),
            ("Encoder", format?.Encoder?.ToString() ?? "Unreported"),
            ("Decoder", sample?.Decoder.ToString() ?? "—"),
            ("Last video sample", sample is null ? "Waiting for video" : $"{Stopwatch.GetElapsedTime(sample.At).TotalSeconds:F1} seconds ago"),
            ("Audio sync", DescribeAudioSync())
        ];
    }

    private string DescribeAudioSync()
    {
        if (!audio.Checked) return "Off";
        if (!Volatile.Read(ref audioScheduledActive))
        {
            if (audioPlayback is not null) return "Local timing";
            return audioLifetime is { IsCancellationRequested: false } && audioAttemptLifetime == audioLifetime
                ? "Stopped (right-click Audio → Resync local audio)"
                : "Starting…";
        }
        if (Volatile.Read(ref audioSyncSnapshot) is not { } s) return "Shared timing · Waiting for audio…";
        string clk = (s.PumpClock ? "PUMP" : s.DeviceClock ? "HW" : "FB") + (s.EventDriven ? "/EV" : "/POLL");
        string baseStr = s.BaselineExtraMs >= 0 ? $"base {s.BaselineExtraMs} ms" : $"lat {s.OutputLatencyMs} ms";
        return $"Shared · {s.DelayMs} ms · clk={clk} (age {s.SampleAgeMs} ms) · q={s.QueuedMs} ms · extra={s.RawExtraMs} ms ({baseStr}) · tail={s.TailLeadMs} ms · tgt={s.TargetLeadMs} ms · Δ={s.DeltaMs:+#;-#;0} ms · dq={s.DecodedQueueDepth} · rtt={s.ClockRttMs} ms · resets={s.StreamResets}";
    }
}
