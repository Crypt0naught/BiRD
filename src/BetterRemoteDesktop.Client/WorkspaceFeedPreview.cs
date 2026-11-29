using System.Reflection;

namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    internal static void TestWorkspaceFeeds(string output)
    {
        Directory.CreateDirectory(output);
        string root = Path.Combine(Path.GetTempPath(), "bird-viewer-feed-fixture-" + Guid.NewGuid().ToString("N"));
        using var window = new ConnectionPicker(new ConnectionLibrary(root), preview: true)
        { ClientSize = new(1350, 750), StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000), ShowInTaskbar = false };
        var now = DateTimeOffset.Now;
        NestMessageFeedEntry[] messages = [new(new(Guid.NewGuid(), Guid.NewGuid(), "alice", Guid.NewGuid(),
            "The workspace build passed. Please review the Viewer and Nest feed tabs.", "accepted", "", now, now), "Build validation", "Release reviewer", Guid.NewGuid()),
            new(new(Guid.NewGuid(), Guid.NewGuid(), "bob", Guid.NewGuid(), "Reviewing the message permissions and live state updates.", "queued", "", now.AddMinutes(-2), now.AddMinutes(-2)), "Release reviewer", "Build validation", null)];
        NestRecentTrigger[] actions = [new("codex-tool", now, Source: "mcp", Tool: "bird_live_view", Id: Guid.NewGuid().ToString(), MachineName: "Workstation", SessionName: "Build validation"),
            new("codex-tool", now.AddSeconds(-10), Source: "cli", Tool: "status", Id: Guid.NewGuid().ToString(), MachineName: "Laptop", SessionName: "Release reviewer")];
        window.feeds.Dispose();
        window.feeds = new WorkspaceFeedTabs(window.workspace, _ => Task.FromResult(messages), _ => Task.FromResult(actions),
            (_, _, id, _, _) => Task.FromResult(new NestMessageReceipt(id, "queued")),
            (id, _) => Task.FromResult(new NestMessageReceipt(id, "unknown")), () => "Preview operator");
        window.feeds.Changed += (_, _) => window.UpdateWorkspaceChrome();
        window.adminWorkspace.SetMachineListAvailable(true); window.adminWorkspace.ShowMachines(true);
        var machinePage = new TabPage("Workstation");
        using var viewer = new Viewer(new Connection("127.0.0.1", 1, "", ""), "Workstation", tabbed: true) { TopLevel = false };
        machinePage.Controls.Add(viewer); window.workspace.TabPages.Add(machinePage); window.sessions.Add(Guid.NewGuid(), machinePage);
        NestAdminMachine[] inventory = [new("fixture", "Workstation", true, false, false, null, now, true)];
        typeof(BirdsEyePanel).GetField("read", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window.adminWorkspace.Machines,
            (Func<CancellationToken, Task<NestAdminMachine[]>>)(_ => Task.FromResult(inventory)));
        window.Show(); Application.DoEvents();
        window.feeds.Open("BirdBox"); window.feeds.Open("Codex Activity"); window.feeds.Open("BirdBox"); Application.DoEvents();
        Check(window.toolbarTabs.Count(t => t.Text == "BirdBox") == 1 && window.toolbarTabs.Any(t => t.Text == "Workstation"), "Viewer feed tabs coexist with desktop tabs and remain unique");
        Check(!window.adminWorkspace.DesktopInputAllowed, "Viewer feed selection blocks desktop input");
        Save("viewer-birdbox.png");
        var page = window.workspace.SelectedTab!;
        var tab = window.toolbarTabs.Single(t => t.Text == "BirdBox");
        Raise(tab, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, tab.Width - 10, tab.Height / 2, 0));
        Raise(tab, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, tab.Width - 10, tab.Height / 2, 0));
        Check(page.IsDisposed && window.feeds.Pages.Length == 1 && window.sessions.Count == 1, "Viewer tab close button disposes only its feed");
        window.feeds.Open("BirdBox"); Check(window.workspace.SelectedTab != page, "Viewer reopens a closed feed tab");
        window.feeds.Open("Codex Activity"); Application.DoEvents(); Save("viewer-codex-activity.png");
        window.sessions.Clear(); window.workspace.TabPages.Remove(machinePage); machinePage.Controls.Remove(viewer); machinePage.Dispose();
        window.Close(); Console.WriteLine("Viewer workspace feed integration checks passed.");
        void Save(string name) { using var bmp = new Bitmap(window.Width, window.Height); window.DrawToBitmap(bmp, new(Point.Empty, bmp.Size)); bmp.Save(Path.Combine(output, name)); }
        static void Raise(FileTabButton tab, string method, object argument) => typeof(FileTabButton).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(tab, [argument]);
        static void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); }
    }
}
