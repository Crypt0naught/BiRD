using System.Reflection;

namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    internal static void RenderAdminPreview(string output)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Directory.CreateDirectory(output);
        var controller = new ConnectedViewer(Guid.NewGuid().ToString("N"), "build-codex", true, true, "codex", Guid.NewGuid().ToString());
        NestAdminMachine[] inventory = [new("workstation", "Workstation", true, true, false, controller, DateTimeOffset.UtcNow, true, [controller]),
            new("pocket", "Laptop", true, true, true, new("human", "Tester", true, true), DateTimeOffset.UtcNow, true, []),
            new("vm", "Build VM", true, true, false, null, DateTimeOffset.UtcNow, true, []),
            new("offline", "Older desktop", true, false, false, null, null, false)];
        using var window = new ConnectionPicker(new ConnectionLibrary(Path.Combine(output, "fixture-library")), preview: true)
        { StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000), ShowInTaskbar = false, ClientSize = new(1350, 780) };
        foreach (Control child in window.adminSplit.Panel1.Controls.OfType<BirdsEyePanel>().ToArray()) child.Dispose();
        var sidebar = new BirdsEyePanel(_ => Task.FromResult(inventory), _ => Task.CompletedTask, _ => Task.CompletedTask);
        window.adminSplit.Panel1.Controls.Add(sidebar); sidebar.SendToBack();
        window.adminWorkspace.SetMachineListAvailable(true); window.adminWorkspace.ShowMachines(true);
        window.adminSplit.SplitterDistance = 275; window.birdsEye.Available = true; window.birdsEye.Checked = true;
        var page = new TabPage("Workstation");
        page.Controls.Add(new Label { Text = "Workstation\nRemote desktop", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 24), BackColor = Color.FromArgb(28, 43, 57), ForeColor = Color.FromArgb(191, 217, 233) });
        var second = new TabPage("Laptop");
        window.workspace.TabPages.AddRange([page, second]); window.workspace.SelectedTab = page;
        window.Show(); Application.DoEvents();
        var panel = (AgentActivityPanel)Activator.CreateInstance(typeof(AgentActivityPanel), BindingFlags.Instance | BindingFlags.NonPublic, null,
            [new Connection("127.0.0.1", 1, "", ""), "Workstation", controller.Id, controller.AgentThread!, null,
                (Func<ConnectedViewer?>)(() => controller), true], null)!;
        panel.Dock = DockStyle.Fill;
        typeof(AgentActivityPanel).GetField("signedIn", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(panel, true);
        typeof(AgentActivityPanel).GetMethod("Render", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel,
            [new AgentPanelState(controller.Id, controller.AgentThread!, "Build validation", true,
                [new("1", "user", "Check the current build and report any failures."), new("2", "assistant", "The build passed. I’m checking the machine’s settings next."),
                 new("3", "status", "Controlling Workstation")], [], true)]);
        var wrapper = (AdminAgentPanel)Activator.CreateInstance(typeof(AdminAgentPanel), nonPublic: true)!;
        wrapper.Controls.Add(panel);
        window.adminWorkspace.SetChat(wrapper, inventory[0]);
        window.Show(); Application.DoEvents();
        window.adminSplit.SplitterDistance = 275; Application.DoEvents();
        sidebar.HoverRow(1); Save("admin-sidebar-normal.png");
        Check(sidebar.Visible && panel.Visible && !window.workspaceArea.Visible && !window.workspace.TabPages.Cast<TabPage>().Any(p => p.Text.Contains("Agentic") || p.Text.Contains("Codex")),
            "chat replaces the desktop beside Bird's Eye without adding a tab");
        var search = Descendants(sidebar).OfType<TextBox>().Single(); search.Text = "Game";
        window.workspace.SelectedTab = second; Application.DoEvents();
        Check(sidebar.Visible && window.adminSplit.Panel1.Controls.Contains(sidebar) && search.Text == "Game" && panel.Visible,
            "changing the underlying session preserves sidebar and chat state");
        search.Clear(); window.workspace.SelectedTab = page;
        window.adminSplit.SplitterDistance = 340;
        window.OpenAdminCodex(inventory[0]).GetAwaiter().GetResult(); Application.DoEvents();
        Check(window.workspaceArea.Visible && !panel.Visible && window.workspace.SelectedTab == page,
            "toggling chat off restores the existing desktop");
        window.OpenAdminCodex(inventory[0]).GetAwaiter().GetResult(); Application.DoEvents();
        Check(panel.Visible && !window.workspaceArea.Visible && window.adminSplit.SplitterDistance == 340,
            "toggling chat on preserves the chosen sidebar width and same conversation");
        window.FormBorderStyle = FormBorderStyle.None; window.ClientSize = new(1600, 900);
        window.adminSplit.SplitterDistance = 275; Application.DoEvents();
        Save("admin-sidebar-fullscreen.png");
        Check(window.adminChatArea.Width > sidebar.Width * 2 && !window.workspaceArea.Visible,
            "fullscreen gives the active chat most of the screen without a desktop overlay");
        using var offlineViewer = new Viewer(new Connection("127.0.0.1", 1, "", ""), "Fixture", tabbed: true);
        offlineViewer.SetWorkspaceFullScreen(true); window.UpdateWorkspaceToolbar(offlineViewer);
        Check(window.nestButton.Owner == offlineViewer.FloatingToolbar && window.accountMenu.Items.Contains(window.birdsEye),
            "Bird's Eye stays inside the Nest menu in fullscreen");
        window.birdsEye.PerformClick();
        Check(window.adminSplit.Panel1Collapsed && !window.birdsEye.Checked, "Bird's Eye menu click hides the sidebar and clears the check");
        window.birdsEye.PerformClick();
        Check(!window.adminSplit.Panel1Collapsed && window.birdsEye.Checked, "Bird's Eye menu click restores the sidebar and check");
        Check(window.adminSplit.SplitterDistance == 275, "Bird's Eye toggle preserves the adjusted separator position");
        window.UpdateWorkspaceToolbar(null);
        window.Close(); Console.WriteLine("Admin sidebar preview passed.");

        void Save(string name) { using var bitmap = new Bitmap(window.Width, window.Height); window.DrawToBitmap(bitmap, new(Point.Empty, bitmap.Size)); bitmap.Save(Path.Combine(output, name)); }
        static IEnumerable<Control> Descendants(Control parent) => parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
        static void Check(bool passed, string message) { if (!passed) throw new Exception(message); Console.WriteLine("PASS " + message); }
    }
}
