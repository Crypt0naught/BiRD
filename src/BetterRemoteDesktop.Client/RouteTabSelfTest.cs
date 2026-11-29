using System.Reflection;

namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    internal static void TestRouteTab(string output)
    {
        Directory.CreateDirectory(output);
        using var viewer = new Viewer(new Connection("127.0.0.1", 1, "", ""), "Fixture", tabbed: true);
        var routeMenu = (ContextMenuStrip)typeof(Viewer).GetField("routeMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
        int menus = 0, selected = 0;
        routeMenu.Opening += (_, e) => { menus++; e.Cancel = true; }; // Keep all menus off the physical desktop.
        var network = typeof(Viewer).GetMethod("SetNetworkStatus", BindingFlags.Instance | BindingFlags.NonPublic)!;
        network.Invoke(viewer, [Enum.Parse(network.GetParameters()[0].ParameterType, "NetworkRemote"), "Cloud relay"]);
        using var window = new Form { ClientSize = new(1050, 130), StartPosition = FormStartPosition.Manual,
            Location = new(-20000, -20000), ShowInTaskbar = false };
        using var strip = new ToolStrip { Dock = DockStyle.Top, AutoSize = true, GripStyle = ToolStripGripStyle.Hidden };
        AppAppearance.StyleStrip(strip); window.Controls.Add(strip);
        var tab = new FileTabButton("Example machine", viewer, false);
        tab.Click += (_, _) => selected++;
        strip.Items.Add(tab); window.Show(); Application.DoEvents();
        int plainWidth = tab.Width;
        Mouse("OnMouseDown", MouseButtons.Left, tab.Width - 8); Raise(tab, "OnClick", EventArgs.Empty);
        Mouse("OnMouseUp", MouseButtons.Left, tab.Width - 8);
        Check(menus == 1 && selected == 0 && !viewer.IsDisposed, "tab route-icon click opens route actions without selecting or disconnecting a desktop");
        Mouse("OnMouseDown", MouseButtons.Right, tab.Width / 2); Mouse("OnMouseUp", MouseButtons.Right, tab.Width / 2);
        Check(menus == 2 && !viewer.IsDisposed, "tab right-click provides the same route actions");
        var actor = new ConnectedViewer("fixture", "Fixture agent", false, true, "codex", "fixture-thread");
        var presence = new ViewerPresence([actor], actor, new(actor, DateTimeOffset.UtcNow, true));
        ShowPresence(presence); Application.DoEvents();
        Check(tab.Width > plainWidth, "a Codex badge reserves separate space while retaining the route icon");
        Mouse("OnMouseDown", MouseButtons.Left, tab.Width - 40);
        Check(Field("agentPressed") && !Field("routePressed"), "Codex badge retains its separate conversation hit target");
        Raise(tab, "OnMouseLeave", EventArgs.Empty);
        Mouse("OnMouseDown", MouseButtons.Left, tab.Width - 8);
        Check(Field("routePressed") && !Field("agentPressed"), "route hit target stays independent of Codex activity and control");
        Mouse("OnMouseUp", MouseButtons.Left, tab.Width - 8);
        var full = new FileTabButton("Fullscreen example", viewer, true); strip.Items.Add(full); strip.PerformLayout();
        MouseOn(full, "OnMouseDown", MouseButtons.Left, full.Width - 8); MouseOn(full, "OnMouseUp", MouseButtons.Left, full.Width - 8);
        Check(menus == 4, "fullscreen tab exposes the route icon alongside its Codex badge");
        using (var bitmap = new Bitmap(window.Width, window.Height))
        { window.DrawToBitmap(bitmap, new(Point.Empty, bitmap.Size)); bitmap.Save(Path.Combine(output, "route-tab-actions.png")); }
        ShowPresence(new([], null)); Application.DoEvents();
        Check(tab.Width == plainWidth, "removing activity relayouts the tab without wasting badge space");
        Console.WriteLine("Route tab UI checks passed.");

        bool Field(string name) => (bool)typeof(FileTabButton).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tab)!;
        void Mouse(string method, MouseButtons button, int x) => MouseOn(tab, method, button, x);
        static void MouseOn(FileTabButton item, string method, MouseButtons button, int x) => Raise(item, method, new MouseEventArgs(button, 1, x, item.Height / 2, 0));
        void ShowPresence(ViewerPresence value) => typeof(Viewer).GetMethod("ShowPresence", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(viewer, [value, 10.0]);
        static void Raise(object control, string method, object argument) => control.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, [argument]);
        static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
    }
}
