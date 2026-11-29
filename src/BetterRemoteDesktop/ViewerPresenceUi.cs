using System.Diagnostics;
using System.Text.Json;

namespace BetterRemoteDesktop;

public static class ViewerPresenceUi
{
    public static void Show(IWin32Window owner, ViewerPresence? presence, Func<ViewerPresence?>? refresh = null, string? machineName = null)
    {
        using var dialog = new PresenceDialog(presence, refresh, machineName);
        dialog.ShowDialog(owner);
    }

    internal sealed class PresenceDialog : Form
    {
        private ViewerPresence? presence;
        private readonly Func<ViewerPresence?>? refresh;
        private readonly Label heading = new() { Dock = DockStyle.Top, Height = 55, Padding = new Padding(12), AutoEllipsis = true };
        internal readonly ListView People = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, ShowItemToolTips = true,
            BackColor = AppAppearance.Surface, ForeColor = AppAppearance.Text, BorderStyle = BorderStyle.None };

        internal PresenceDialog(ViewerPresence? presence, Func<ViewerPresence?>? refresh, string? machineName)
        {
            this.presence = presence; this.refresh = refresh;
            Text = machineName is null ? "Connected viewers" : $"Connected viewers · {machineName}";
            Size = new Size(820, 360); MinimumSize = new Size(660, 260); StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi; BackColor = AppAppearance.Background; ForeColor = AppAppearance.Text;
            Font = new Font("Segoe UI", 10); MinimizeBox = MaximizeBox = false;
            People.Columns.Add("User"); People.Columns.Add("Role"); People.Columns.Add("Identity"); People.Columns.Add("Viewer version");
            People.ClientSizeChanged += (_, _) => SizeColumns(); People.FontChanged += (_, _) => SizeColumns();
            var close = new Button { Text = "Close", Dock = DockStyle.Bottom, Height = 36, DialogResult = DialogResult.OK };
            AppAppearance.StyleButton(close);
            Controls.Add(People); Controls.Add(heading); Controls.Add(close); AcceptButton = CancelButton = close;
            Render();
            var timer = new System.Windows.Forms.Timer { Interval = 1000, Enabled = refresh is not null };
            timer.Tick += (_, _) => RefreshViewers(); Disposed += (_, _) => timer.Dispose();
        }

        internal void RefreshViewers()
        {
            var next = refresh?.Invoke();
            if (ReferenceEquals(next, presence)) return;
            presence = next; Render();
        }
        private void Render()
        {
            heading.Text = presence is null ? "Viewer details are currently unavailable." : $"{presence.Count} connected  ·  {presence.Description}";
            People.BeginUpdate(); People.Items.Clear();
            foreach (var person in presence?.Viewers ?? [])
            {
                string? version = person.Version?.Trim();
                string displayed = string.IsNullOrEmpty(version) ? "Not reported" : version.Split('+', 2)[0];
                var item = new ListViewItem([person.Name, person.Controlling ? "Controlling" : "Viewing",
                    person.Verified ? "Verified Nest account" : "Device-reported", displayed])
                { ToolTipText = string.IsNullOrEmpty(version) ? "This viewer did not report its version." : "Viewer version: " + version };
                if (person.Controlling) item.ForeColor = AppAppearance.Online;
                People.Items.Add(item);
            }
            People.EndUpdate(); SizeColumns();
        }
        private void SizeColumns()
        {
            int role = TextRenderer.MeasureText("Controlling", People.Font).Width + 20;
            int identity = TextRenderer.MeasureText("Verified Nest account", People.Font).Width + 20;
            int version = TextRenderer.MeasureText("Not reported", People.Font).Width + 20;
            int room = Math.Max(0, People.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4);
            int user = Math.Max(120, room / 4);
            People.Columns[0].Width = user; People.Columns[1].Width = role; People.Columns[2].Width = identity;
            People.Columns[3].Width = Math.Max(version, room - user - role - identity);
        }
    }

    public static void DrawName(Graphics graphics, string? text, Font font, Rectangle bounds, Color normal, bool controlled,
        TextFormatFlags flags)
    {
        if (controlled && !SystemInformation.HighContrast)
        {
            foreach (var offset in new[] { new Point(-1, 0), new Point(1, 0), new Point(0, -1), new Point(0, 1) })
            {
                var glow = bounds; glow.Offset(offset);
                TextRenderer.DrawText(graphics, text, font, glow, Color.FromArgb(40, 100, 65), flags);
            }
            normal = AppAppearance.Online;
        }
        TextRenderer.DrawText(graphics, text, font, bounds, normal, flags);
    }
}

internal sealed class ViewerCounter : ToolStripButton
{
    internal int? Count;
    public ViewerCounter()
    {
        AutoToolTip = false;
        Overflow = ToolStripItemOverflow.Never;
        AccessibleName = "Connected viewers";
    }
    public override Size GetPreferredSize(Size constrainingSize)
    {
        int dpi = Owner?.DeviceDpi ?? 96;
        int size = Owner?.ImageScalingSize.Width >= 40 * dpi / 96 ? 44 : 40;
        return new Size(size * dpi / 96, size * dpi / 96);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        ViewerCountIcon.Paint(e.Graphics, new Rectangle(0, 0, Width, Height), Count, AppAppearance.Text);
    }
}

public sealed partial class Viewer
{
    private readonly ViewerCounter viewerCounter = new();
    public ViewerPresence? Presence { get; private set; }
    public double? PingMilliseconds { get; private set; }
    public string PresenceDescription => Presence?.Description ?? "Control status unavailable";
    private bool sharedHost;

    private void ShowPresence(ViewerPresence? value, double? ping)
    {
        Presence = value;
        PingMilliseconds = ping;
        viewerCounter.Count = value?.Count;
        viewerCounter.ToolTipText = viewerCounter.AccessibleName = value is null ? "Connected viewers unavailable" :
            $"{value.Count} connected · {value.Description}\nClick to list connected users.";
        viewerCounter.Invalidate();
        SessionIndicatorsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task RegisterViewer(Remote remote, CancellationToken ct)
    {
        sharedHost = remote.SupportsSharedVideo;
        if (!remote.SupportsViewerPresence) return;
        NestControlProof? proof = null;
        if (remote.ControlChallenge is { } challenge && controlProofProvider is { } prove)
        {
            try { proof = await prove(challenge, ct); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Http.HttpRequestException) { }
        }
        var reply = await CallInput(remote, new Request(ViewerRegistry.Register, Text: Environment.UserName,
            ControlProof: proof, FollowDesktopControl: true), ct);
        ShowPresence(ViewerPresence.Read(reply), null);
    }

    private async Task PollPresence(Remote remote, CancellationToken ct)
    {
        lastControlCheck = Stopwatch.GetTimestamp();
        var reply = await CallInput(remote, new Request("status"), ct);
        ShowPresence(ViewerPresence.Read(reply), Stopwatch.GetElapsedTime(lastControlCheck).TotalMilliseconds);
    }
}
