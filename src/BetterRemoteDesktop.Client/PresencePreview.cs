using System.Reflection;

namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    private sealed class PreviewWindow : Form
    {
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000; return cp; } }
    }
    // Isolated render fixture: uses no saved connections or live hosts.
    internal static void RenderPresencePreview(string output)
    {
        Directory.CreateDirectory(output);
        using var window = new PreviewWindow { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000), ClientSize = new Size(1050, 450), Font = new Font("Segoe UI", 10),
            BackColor = AppAppearance.Background };
        var list = new ConnectionList { Dock = DockStyle.Fill };
        var controller = new ConnectedViewer("1", "Alex", true, true);
        var roster = new ViewerPresence([controller, new("2", "Morgan", true, false), new("3", "Jamie", false, false)], controller);
        var profile = new SavedConnection(Guid.NewGuid(), "LabHost", new Connection("127.0.0.1", 1, "", ""));
        var row = list.Rows[list.Rows.Add(profile.Name, "Online via Direct", "Alex", "12 ms", "3")];
        row.Tag = profile;
        list.Presence[profile.Id] = roster;
        window.Controls.Add(list);
        using var viewer = new Viewer(profile.Endpoint, profile.Name, tabbed: true);
        typeof(Viewer).GetMethod("ShowPresence", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(viewer, [roster, 12.0]);
        var tabs = new ToolStrip { Dock = DockStyle.Top };
        AppAppearance.StyleStrip(tabs);
        tabs.Items.Add(new FileTabButton("LabHost", viewer, false) { Checked = true });
        var eyes = (ToolStripItem)typeof(Viewer).GetField("viewerCounter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
        tabs.Items.Add(eyes);
        window.Controls.Add(tabs);
        window.Show(); Application.DoEvents();
        window.CreateControl(); list.CreateControl(); tabs.CreateControl();
        window.PerformLayout(); list.FitColumns();
        using var bitmap = new Bitmap(window.Width, window.Height);
        window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
        bitmap.Save(Path.Combine(output, "presence-connections.png"));
        tabs.Items.Clear();
        tabs.Items.Add(new FileTabButton("LabHost", viewer, true) { Checked = true });
        tabs.Items.Add(eyes);
        tabs.Font = new Font("Segoe UI", 14);
        tabs.PerformLayout();
        using var full = new Bitmap(tabs.Width, tabs.Height);
        tabs.DrawToBitmap(full, tabs.ClientRectangle);
        full.Save(Path.Combine(output, "presence-fullscreen.png"));
        using var cliViewer = new Viewer(profile.Endpoint, "CLI activity", tabbed: true);
        using var agentViewer = new Viewer(profile.Endpoint, "Connected observer", tabbed: true);
        using var ownedViewer = new Viewer(profile.Endpoint, "Human owns input", tabbed: true);
        using var transferViewer = new Viewer(profile.Endpoint, "Codex file transfer", tabbed: true);
        var cliActor = new ConnectedViewer(Guid.NewGuid().ToString("N"), "CLI operator", false, false, "cli");
        var linkedActor = cliActor with { ClientKind = "codex", AgentThread = Guid.NewGuid().ToString() };
        Set(cliViewer, new([], null, new(cliActor, DateTimeOffset.UtcNow, false)));
        Set(agentViewer, new([], null, new(linkedActor, DateTimeOffset.UtcNow, true)));
        Set(ownedViewer, new([controller], controller, new(linkedActor, DateTimeOffset.UtcNow, true)));
        Set(transferViewer, new([controller], controller, new(linkedActor, DateTimeOffset.UtcNow, true, Transferring: true)));
        if (cliViewer.Presence!.BadgeActive || !agentViewer.Presence!.BadgeActive || agentViewer.Presence.Controller is not null || ownedViewer.Presence!.Controller != controller)
            throw new InvalidOperationException("Badge connection state changed control ownership.");
        tabs.Items.Clear(); tabs.Font = window.Font;
        tabs.Items.Add(new FileTabButton("CLI activity", cliViewer, false));
        tabs.Items.Add(new FileTabButton("Connected observer", agentViewer, false));
        tabs.Items.Add(new FileTabButton("Human owns input", ownedViewer, false));
        var transferTab = new FileTabButton("Codex file transfer", transferViewer, false);
        tabs.Items.Add(transferTab);
        tabs.PerformLayout();
        using var activity = new Bitmap(tabs.Width, tabs.Height); tabs.DrawToBitmap(activity, tabs.ClientRectangle);
        activity.Save(Path.Combine(output, "cli-activity-tabs.png"));
        if (!transferViewer.Presence!.CodexTransferring || transferTab.ToolTipText?.Contains("Agentic transferring files") != true)
            throw new InvalidOperationException("The host transfer state did not enable the tab loading indicator.");
        var timer = (System.Windows.Forms.Timer)typeof(FileTabButton).GetField("progressTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transferTab)!;
        if (!timer.Enabled) throw new InvalidOperationException("Transfer animation timer was not started.");
        Set(transferViewer, new([controller], controller, new(linkedActor, DateTimeOffset.UtcNow, true)));
        if (timer.Enabled) throw new InvalidOperationException("Transfer animation timer did not stop on completion.");
        Console.WriteLine("PASS host-reported Codex file transfer starts and stops the tab loading animation");
        Console.WriteLine("PASS normal CLI badge, connected observer glow, and independent human control color");
        static void Set(Viewer target, ViewerPresence presence) => typeof(Viewer).GetMethod("ShowPresence", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, [presence, 12.0]);
    }
}
