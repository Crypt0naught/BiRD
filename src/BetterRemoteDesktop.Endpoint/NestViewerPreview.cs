using System.Reflection;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestViewerWindow
{
    internal static void RenderPreview(string output)
    {
        TestRouting();
        Directory.CreateDirectory(output);
        var controller = new ConnectedViewer("fixture-codex", "build-codex", true, true, "codex", "fixture-thread");
        NestAdminMachine[] inventory = [new("workstation", "Workstation", true, true, false, controller, DateTimeOffset.UtcNow, true, [controller]),
            new("laptop", "Laptop", true, true, false, new("human", "Tester", true, true), DateTimeOffset.UtcNow, true, []),
            new("vm", "Build VM", true, true, false, null, DateTimeOffset.UtcNow, true, []),
            new("old", "Older desktop", true, false, false, null, null, false)];
        var grants = new HashSet<Guid>();
        int opened = 0, revoked = 0;
        Task<NestReply> Send(NestCommand command, CancellationToken ct)
        {
            if (command.Op == "admin-view-open")
            {
                opened++;
                var id = Guid.NewGuid(); grants.Add(id);
                string key = NestProtocol.BirdSeedKeyPrefix + new string('F', 64);
                var endpoint = new Connection("127.0.0.1", 1, new string('A', 64), key)
                    { Cloud = [new("Fixture", "ws://127.0.0.1:1/relay", command.HostId!, key)], Route = "cloud" };
                return Task.FromResult(new NestReply(Profiles: [new(id, command.HostId!, endpoint)]));
            }
            if (command.Op == "admin-view-close") { if (grants.Remove(command.Id)) revoked++; return Task.FromResult(new NestReply()); }
            throw new IOException("Preview never authorizes real desktop input.");
        }
        using var window = new NestViewerWindow(_ => Task.FromResult(inventory), Send)
            { StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000), ShowInTaskbar = false };
        window.Show(); Application.DoEvents();
        Pump(window.OpenDesktop(inventory[0])); Pump(window.OpenDesktop(inventory[1]));
        Check(window.sessions.Count == 2 && opened == 2, "Nest window keeps multiple full Viewer connections");
        Pump(window.OpenDesktop(inventory[0]));
        Check(window.sessions.Count == 2 && opened == 2, "reselecting a machine reuses its Viewer and authority");
        var viewer = window.ActiveViewer!;
        var border = window.FormBorderStyle; var bounds = window.Bounds;
        viewer.SetWorkspaceFullScreen(true); Application.DoEvents();
        Check(window.FormBorderStyle == border && window.Bounds == bounds && window.ControlBox && window.MaximizeBox,
            "fullscreen preserves the Nest Viewer Windows frame, bounds and Close button");
        Check(viewer.FloatingToolbar.Items.Cast<ToolStripItem>().Any(i => i.Text == "Select monitor"),
            "fullscreen uses the actual Viewer toolbar");
        viewer.SetWorkspaceFullScreen(false); Application.DoEvents();
        Check(window.toolbar.Items.Cast<ToolStripItem>().Any(i => i.Text == "Select monitor"), "normal mode restores full Viewer controls");
        var activity = (AgentActivityPanel)Activator.CreateInstance(typeof(AgentActivityPanel), BindingFlags.Instance | BindingFlags.NonPublic, null,
            [new Connection("127.0.0.1", 1, "", ""), "Workstation", controller.Id, controller.AgentThread!, null,
                (Func<ConnectedViewer?>)(() => controller), true], null)!;
        activity.Dock = DockStyle.Fill;
        typeof(AgentActivityPanel).GetField("signedIn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(activity, true);
        typeof(AgentActivityPanel).GetMethod("Render", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(activity,
            [new AgentPanelState(controller.Id, controller.AgentThread!, "Build validation", true,
                [new("1", "user", "Check the current build and report any failures."),
                 new("2", "assistant", "The build passed. I’m checking the machine’s settings next."), new("3", "status", "Controlling Workstation")], [], true)]);
        var chat = (AdminAgentPanel)Activator.CreateInstance(typeof(AdminAgentPanel), nonPublic: true)!;
        chat.Controls.Add(activity); window.Workspace.SetChat(chat, inventory[0]);
        window.Workspace.Machines.HoverRow(1); Application.DoEvents();
        Check(window.Workspace.Machines.Visible && activity.Visible && !viewer.Visible && !window.Workspace.DesktopInputAllowed,
            "shared Bird's Eye chat replaces desktop and prevents desktop input");
        using (var bitmap = new Bitmap(window.Width, window.Height))
        { window.DrawToBitmap(bitmap, new(Point.Empty, bitmap.Size)); bitmap.Save(Path.Combine(output, "nest-viewer-birds-eye.png")); }
        window.Workspace.ShowMachines(false); Application.DoEvents();
        using (var bitmap = new Bitmap(window.Width, window.Height))
        { window.DrawToBitmap(bitmap, new(Point.Empty, bitmap.Size)); bitmap.Save(Path.Combine(output, "nest-viewer-collapsed.png")); }
        window.Workspace.ShowMachines(true);
        Pump(window.Workspace.OpenChat(inventory[0])); Application.DoEvents();
        Check(viewer.Visible && !activity.Visible && window.sessions.Count == 2, "shared chat toggle restores the same live desktop");
        var search = Descendants(window.Workspace.Machines).OfType<TextBox>().Single(); search.Text = "Game";
        int listWidth = window.Workspace.Split.SplitterDistance, desktopWidth = viewer.Width;
        Descendants(window.Workspace).OfType<Button>().Single(b => b.AccessibleName == "Hide Bird's Eye machine list").PerformClick();
        Application.DoEvents();
        Check(window.Workspace.Split.Panel1Collapsed && viewer.Width > desktopWidth && !window.machines.Checked,
            "right edge tab collapses the machine list and gives the desktop its full width");
        Descendants(window.Workspace).OfType<Button>().Single(b => b.AccessibleName == "Show Bird's Eye machine list").PerformClick();
        Application.DoEvents();
        Check(!window.Workspace.Split.Panel1Collapsed && window.Workspace.Split.SplitterDistance == listWidth && search.Text == "Game" &&
            window.sessions.Count == 2 && window.machines.Checked, "left edge tab restores the same search, width and connections");
        window.Workspace.ShowChat(true);
        window.Close();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!window.IsDisposed && DateTime.UtcNow < deadline) { Application.DoEvents(); Thread.Sleep(10); }
        Check(window.IsDisposed && window.sessions.Count == 0 && chat.IsDisposed && grants.Count == 0 && revoked == 2,
            "Windows Close disposes chat, closes every Viewer, and revokes all window grants");
        Console.WriteLine("Nest Viewer preview passed.");

        static void Pump(Task task)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!task.IsCompleted && DateTime.UtcNow < deadline) { Application.DoEvents(); Thread.Sleep(10); }
            if (!task.IsCompleted) throw new TimeoutException("Nest Viewer preview timed out.");
            task.GetAwaiter().GetResult(); Application.DoEvents();
        }
        static void Check(bool pass, string message) { if (!pass) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
        static IEnumerable<Control> Descendants(Control parent) => parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
    }
}
