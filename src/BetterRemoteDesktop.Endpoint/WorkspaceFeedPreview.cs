using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestViewerWindow
{
    internal static void TestWorkspaceFeeds(string output)
    {
        Application.EnableVisualStyles(); Directory.CreateDirectory(output);
        var now = DateTimeOffset.Now;
        NestMessageFeedEntry[] messages = [new(new(Guid.NewGuid(), Guid.NewGuid(), "alice", Guid.NewGuid(),
            "The workspace build passed. Please review the Viewer and Nest feed tabs.", "accepted", "", now, now), "Build validation", "Release reviewer", Guid.NewGuid()),
            new(new(Guid.NewGuid(), Guid.NewGuid(), "bob", Guid.NewGuid(), "Reviewing the message permissions and live state updates.", "queued", "", now.AddMinutes(-2), now.AddMinutes(-2)), "Release reviewer", "Build validation", null)];
        NestRecentTrigger[] activity = [new("codex-tool", now, Source: "mcp", Tool: "bird_live_view", Id: Guid.NewGuid().ToString(), MachineName: "Workstation", SessionName: "Build validation"),
            new("codex-tool", now.AddSeconds(-10), Source: "cli", Tool: "status", Id: Guid.NewGuid().ToString(), MachineName: "Laptop", SessionName: "Release reviewer")];
        Task<NestReply> Send(NestCommand c, CancellationToken ct) => Task.FromResult(c.Op switch
        {
            "message-feed" => new NestReply(Collaboration: new("fixture", MessageFeed: messages)),
            "activity-feed" => new NestReply(RecentCodexTriggers: activity),
            _ => throw new IOException("This isolated preview cannot authorize connections.")
        });
        NestAdminMachine[] inventory = [new("fixture", "Workstation", true, false, false, null, now, true)];
        using var window = new NestViewerWindow(_ => Task.FromResult(inventory), Send)
        { StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000), ShowInTaskbar = false };
        window.desktops.TabPages.Add("Workstation"); // Visual placeholder, no remote connection.
        window.Show(); Application.DoEvents();
        var buttons = Descendants(window.Workspace.Machines).OfType<Button>().ToArray();
        buttons.Single(b => b.AccessibleName == "BirdBox").PerformClick();
        var page = window.desktops.SelectedTab!;
        buttons.Single(b => b.AccessibleName == "Codex Activity").PerformClick();
        buttons.Single(b => b.AccessibleName == "BirdBox").PerformClick(); Application.DoEvents();
        Check(window.desktops.SelectedTab == page && window.desktops.TabCount == 3, "Nest feed icons focus unique tabs alongside desktops");
        Check(window.disconnect.Enabled && !window.empty.Visible && window.ActiveViewer is null && !window.Workspace.DesktopInputAllowed, "feed selection has a close action and never routes desktop input");
        Save("nest-birdbox.png");
        window.disconnect.PerformClick(); Check(page.IsDisposed && window.desktops.TabCount == 2, "Nest close action removes selected feed only");
        buttons.Single(b => b.AccessibleName == "BirdBox").PerformClick(); Check(window.desktops.SelectedTab != page, "Nest reopens closed feeds");
        buttons.Single(b => b.AccessibleName == "Codex Activity").PerformClick(); Application.DoEvents(); Save("nest-codex-activity.png");
        var closePage = window.desktops.SelectedTab!;
        var closeBounds = window.desktops.GetTabRect(window.desktops.SelectedIndex);
        typeof(TabControl).GetMethod("OnMouseDown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window.desktops,
            [new MouseEventArgs(MouseButtons.Left, 1, closeBounds.Right - 10, closeBounds.Top + 8, 0)]);
        Check(closePage.IsDisposed && window.feeds.Pages.Length == 1, "Nest tab-header close button removes its feed");
        window.Close(); while (!window.IsDisposed) { Application.DoEvents(); Thread.Sleep(5); }
        Console.WriteLine("Nest workspace feed integration checks passed.");
        void Save(string name) { using var bmp = new Bitmap(window.Width, window.Height); window.DrawToBitmap(bmp, new(Point.Empty, bmp.Size)); bmp.Save(Path.Combine(output, name)); }
        static IEnumerable<Control> Descendants(Control c) => c.Controls.Cast<Control>().SelectMany(child => new[] { child }.Concat(Descendants(child)));
        static void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); }
    }
}
